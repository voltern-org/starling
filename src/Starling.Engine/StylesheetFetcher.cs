using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Starling.Common.Diagnostics;
using Starling.Common.Encoding;
using Starling.Css;
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Dom;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

/// <summary>
/// Fetches every <c>&lt;link rel="stylesheet" href="..."&gt;</c> referenced by
/// a <see cref="Document"/>, parses each response as CSS, and associates the
/// result with its <c>&lt;link&gt;</c> element (<c>link.sheet</c>) so the
/// painter can drop the parsed sheet into the cascade at the correct
/// document-order position.
/// </summary>
/// <remarks>
/// Fail-soft like <see cref="ImageFetcher"/>: a network/parse failure leaves
/// the <c>&lt;link&gt;</c> with no associated sheet — the cascade proceeds
/// without it. A by-URL cache de-duplicates fetches: a repeated href resolves
/// to the already-parsed sheet, or to the earlier failure, rather than
/// re-downloading. (Two <em>identical</em>
/// hrefs discovered in the same pass both miss the cache probe and each fetch,
/// since the parallel kick-off starts before either completes — matching
/// <see cref="ScriptFetcher"/>; the cache still prevents a re-fetch on the
/// engine's later post-script pass.)
///
/// Cross-origin rules and Content Security Policy are not enforced yet. The HTTP charset, BOM,
/// and <c>@charset</c> rules are all best-effort: we honour the
/// <c>Content-Type</c> charset, then a UTF-16 BOM, then the leading
/// <c>@charset</c> rule, else UTF-8 per [CSS Syntax 3 §3.2].
/// </remarks>
internal sealed class StylesheetFetcher : IDisposable, IStyleSheetImportFetcher
{
    // Concurrent because FetchAllAsync starts multiple external fetches in
    // parallel; their cache writes (on the network continuation) can race.
    private readonly ConcurrentDictionary<string, (FetchedSheet Fetched, StarlingUrl Url)> _byUrl = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _failed = new(StringComparer.Ordinal);
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly Func<StarlingHttpClient> _httpFactory;
    private StarlingHttpClient? _sharedHttp;
    private readonly bool _ownsHttp;

    private readonly FetchClient _client;
    private readonly Document _document;
    private CssImportLoader? _imports;

    /// <summary>The <c>@import</c> loader of the document, with its limits.</summary>
    public CssImportLoader Imports => _imports ??= new CssImportLoader(this);

    public StylesheetFetcher(ILoggerFactory loggerFactory, Func<StarlingHttpClient> httpFactory, FetchClient client, Document document)
    {
        _client = client;
        _document = document;
        _loggerFactory = loggerFactory;
        _log = _loggerFactory.CreateLogger<StylesheetFetcher>();
        _httpFactory = httpFactory;
        _ownsHttp = true;
    }

    /// <summary>
    /// Use a caller-owned <see cref="StarlingHttpClient"/> so resource fetches
    /// share one connection pool — same-origin requests reuse the keep-alive
    /// transport instead of paying a fresh DNS+TCP+TLS handshake each time. The
    /// shared client is owned by the caller and is not disposed by this fetcher.
    /// </summary>
    public StylesheetFetcher(ILoggerFactory loggerFactory, StarlingHttpClient sharedHttp, FetchClient client, Document document)
    {
        _client = client;
        _document = document;
        _loggerFactory = loggerFactory;
        _log = _loggerFactory.CreateLogger<StylesheetFetcher>();
        _sharedHttp = sharedHttp;
        _httpFactory = () => sharedHttp;
        _ownsHttp = false;
    }

    /// <summary>
    /// Number of stylesheets fetched + parsed so far. The engine snapshots this
    /// before and after the post-script resource fetch: a newly loaded sheet
    /// changes the cascade (and therefore layout), so a growth here forces a
    /// full re-layout instead of reusing the pre-script box tree.
    /// </summary>
    public int LoadedCount => _byUrl.Count;

    public StyleSheet? Resolve(Element element) => element.Sheet?.CascadeSheet;

    /// <summary>
    /// Enumerates every loaded sheet paired with the absolute URL it was
    /// fetched from. Subresource fetchers (currently <see cref="FontFaceFetcher"/>)
    /// use this so relative <c>url()</c> values resolve against the sheet's
    /// origin, not the document's.
    /// </summary>
    public IEnumerable<(StyleSheet Sheet, StarlingUrl BaseUrl)> EnumerateLoaded()
    {
        foreach (var entry in _byUrl.Values)
        {
            if (IsStyleSheet(entry.Fetched))
            {
                yield return (entry.Fetched.Sheet, entry.Url);
            }
        }
    }

    public async Task FetchAllAsync(Document document, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);

        // Two-pass fetch so external stylesheets download in parallel while
        // still being applied in document order. The cascade orders sheets by
        // the position of their <link> element (CSS Cascade "Order of
        // Appearance"), not by which response arrives first — so fetch order is
        // free to overlap. Pass 1 walks in document order and kicks off each
        // fetch without awaiting (the synchronous prefix — attribute reads, URL
        // resolve, cache probe — still runs sequentially here; only the network
        // I/O overlaps). Pass 2 awaits them all, then records each sheet against
        // its element in document order.
        var pending = new List<(Element Link, StarlingUrl Url, Task<FetchedSheet?> Task)>();
        foreach (var link in document.ElementsByTagName("link"))
        {
            ct.ThrowIfCancellationRequested();

            if (TryGetSheetUrl(link) is not { } absolute)
            {
                continue;
            }

            pending.Add((link, absolute, FetchLinkSheetAsync(absolute, link, ct)));
        }

        // Await all fetches before recording. Task.WhenAll observes every task,
        // so a cancellation can't leave an unobserved faulted task behind; it
        // also surfaces cancellation the same way the old sequential loop did.
        await Task.WhenAll(pending.Select(static p => p.Task)).ConfigureAwait(false);

        var responseUrls = new Dictionary<CssomStyleSheet, StarlingUrl>(ReferenceEqualityComparer.Instance);
        foreach (var (link, url, task) in pending)
        {
            var sheet = task.Result; // completed; null = fetch/parse failed
            if (sheet is null)
            {
                continue;
            }

            DocumentStyleSheets.SetLinkSheet(link, sheet.Sheet, url.ToString(), sheet.CorsSameOrigin);
            if (link.Sheet is { } cssom)
            {
                responseUrls[cssom] = sheet.Url;
            }
        }

        await LoadImportsAsync(document, responseUrls, ct).ConfigureAwait(false);
    }

    /// <summary>The absolute URL to fetch for <paramref name="link"/>, or null
    /// when the link has no sheet to fetch: it is not a stylesheet link, it is
    /// disabled, or its <c>href</c> is empty or does not parse (HTML §4.2.4
    /// "create a link request" returns null, so no event fires). The href
    /// resolves against the link's document base URL.</summary>
    internal StarlingUrl? TryGetSheetUrl(Element link)
    {
        if (!IsStylesheetLink(link) || link.HasAttribute("disabled"))
        {
            return null;
        }

        var href = link.GetAttribute("href");
        if (string.IsNullOrWhiteSpace(href))
        {
            return null;
        }

        var absolute = link.OwnerDocument?.ResolveUrl(href);
        if (absolute is null)
        {
            StylesheetFetcherLog.CannotResolveStylesheetHref(_log, href);
        }

        return absolute;
    }

    private static bool IsStylesheetLink(Element link)
    {
        var rel = link.GetAttribute("rel");
        if (string.IsNullOrWhiteSpace(rel))
        {
            return false;
        }

        // rel is a space-separated set of tokens per HTML spec; "stylesheet"
        // anywhere in the set counts.
        foreach (var token in rel.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Equals("stylesheet", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal sealed record LoadedLinkSheet(FetchedSheet Fetched, LoadedImports Imports);

    internal async Task<LoadedLinkSheet?> LoadLinkSheetAsync(StarlingUrl url, Element link, CancellationToken ct)
    {
        var fetched = await FetchLinkSheetAsync(url, link, ct).ConfigureAwait(false);
        if (fetched is null)
        {
            return null;
        }

        var imports = await Imports.LoadAsync(fetched.Sheet, fetched.Url, ct).ConfigureAwait(false);
        return new LoadedLinkSheet(fetched, imports);
    }

    private async Task<FetchedSheet?> FetchLinkSheetAsync(StarlingUrl url, Element link, CancellationToken ct) =>
        AsStyleSheet(await FetchSheetAsync(url, SubresourceFetch.ModeOf(link), link, ct).ConfigureAwait(false));

    /// <summary>Fetches and parses the sheet at <paramref name="url"/> with the
    /// CORS settings <paramref name="mode"/>. Null when it cannot be fetched.
    /// The response's MIME type does not decide the result: a preload fetches
    /// the resource and does not process it as a style sheet.</summary>
    internal Task<FetchedSheet?> FetchSheetAsync(StarlingUrl url, CorsSettings mode, Element link, CancellationToken ct) =>
        FetchSheetAsync(url, mode, SubresourceFetch.ClientFor(_client, link), SubresourceFetch.MetadataOf(link, RequestDestination.Style), ct);

    /// <summary>CSSOM §6.1.3: an import is a no-cors fetch whose referrer is
    /// the importing sheet, for the document's origin.</summary>
    public async Task<ImportedStyleSheet?> FetchAsync(StarlingUrl url, StarlingUrl referrer, CancellationToken ct)
    {
        var fetched = AsStyleSheet(
            await FetchSheetAsync(url, CorsSettings.NoCors, _client with { Url = referrer }, RequestMetadata.ScriptApi(RequestDestination.Style), ct).ConfigureAwait(false));
        return fetched is null ? null : new ImportedStyleSheet(fetched.Url, fetched.Sheet, fetched.CorsSameOrigin);
    }

    private FetchedSheet? AsStyleSheet(FetchedSheet? fetched)
    {
        if (fetched is null || IsStyleSheet(fetched))
        {
            return fetched;
        }

        StylesheetFetcherLog.StylesheetTypeRefused(_log, fetched.Url.ToString());
        return null;
    }

    // HTML "link type stylesheet" and CSS Cascade 5 section 2.3: a response is
    // a style sheet when its type is text/css, and a quirks-mode document takes
    // any type from its own origin. A response that a cross-origin redirect
    // tainted does not count as from that origin. The document's mode is read
    // at each use because document.open() resets it.
    private bool IsStyleSheet(FetchedSheet fetched) =>
        fetched.TypedAsCss
        || (_document.Mode == QuirksMode.Quirks && fetched.CorsSameOrigin && Origin.Of(fetched.Url) == _client.Origin);

    // CSS Cascade 5 section 2.3: a response without Content-Type metadata is taken as text/css.
    private static bool IsCssType(string? contentType) =>
        contentType is null || MimeTypeRecord.Parse(contentType) is not { } type || type.Essence == "text/css";

    // Loads and attaches the imports of every sheet of the document. A fetched
    // sheet's imports resolve against its response URL, an inline sheet's
    // against the document base.
    private async Task LoadImportsAsync(
        Document document, Dictionary<CssomStyleSheet, StarlingUrl> responseUrls, CancellationToken ct)
    {
        var baseUrl = document.BaseUrl;
        var loads = new List<(CssomStyleSheet Sheet, Task<LoadedImports> Imports)>();
        foreach (var sheet in document.StyleSheets)
        {
            var sheetUrl = responseUrls.TryGetValue(sheet, out var responseUrl) ? responseUrl
                : sheet.Href is { } href && UrlParser.Parse(href) is { IsOk: true } parsed ? parsed.Value : baseUrl;
            if (sheetUrl is not null)
            {
                loads.Add((sheet, Imports.LoadAsync(sheet.CascadeSheet, sheetUrl, ct)));
            }
        }

        await Task.WhenAll(loads.Select(static l => l.Imports)).ConfigureAwait(false);
        foreach (var (sheet, imports) in loads)
        {
            CssImportLoader.Attach(sheet, imports.Result);
        }
    }

    private async Task<FetchedSheet?> FetchSheetAsync(StarlingUrl url, CorsSettings mode, FetchClient client, RequestMetadata metadata, CancellationToken ct)
    {
        var key = mode == CorsSettings.NoCors ? url.ToString() : $"{mode}|{url}";
        if (_byUrl.TryGetValue(key, out var cached))
        {
            return SubresourceFetch.BlockedForCachedResponse(client, metadata, url, cached.Url) ? null : cached.Fetched;
        }

        if (_failed.ContainsKey(key))
        {
            return null;
        }

        var (sheet, policyBlocked) = await FetchAndParseAsync(url, key, mode, client, metadata, ct).ConfigureAwait(false);
        // A block is the policy's answer, not the URL's: another document's policy may allow it.
        if (sheet is null && !policyBlocked)
        {
            _failed.TryAdd(key, 0);
        }

        return sheet;
    }

    private async Task<(FetchedSheet? Sheet, bool PolicyBlocked)> FetchAndParseAsync(StarlingUrl url, string key, CorsSettings mode, FetchClient client, RequestMetadata metadata, CancellationToken ct)
    {
        using var _ = StarlingTelemetry.Span("engine", "fetch_stylesheet");
        Activity.Current?.SetTag("url", key);

        var fetched = await GuardedFetch.FetchSubresourceAsync(
            () => _sharedHttp ??= _httpFactory(), url, client, mode, "text/css,*/*;q=0.1", metadata, RequestCache.Default, ct).ConfigureAwait(false);
        if (fetched.IsErr)
        {
            StylesheetFetcherLog.StylesheetFetchFailed(_log, url.ToString(), fetched.Error);
            StarlingTelemetry.Counter("engine.fetch.stylesheet.failed", 1);
            return (null, fetched.Error == SubresourceFetch.CspBlocked);
        }

        Activity.Current?.SetTag("bytes", fetched.Value.Bytes.Length);
        var text = DecodeCss(fetched.Value.ContentType, fetched.Value.Bytes);
        var sheet = new FetchedSheet(
            CssParser.ParseStyleSheet(text, StyleOrigin.Author) with { BaseUrl = fetched.Value.Url }, fetched.Value.CorsSameOrigin, fetched.Value.Url,
            IsCssType(fetched.Value.ContentType));
        _byUrl[key] = (sheet, fetched.Value.Url);
        StarlingTelemetry.Counter("engine.fetch.stylesheet", 1);
        return (sheet, false);
    }

    private static string DecodeCss(string? contentType, byte[] bytes)
    {
        // Honour BOM first (CSS Syntax 3 §3.2), then HTTP charset, else UTF-8.
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (contentType is { Length: > 0 })
        {
            var charset = ExtractCharset(contentType);
            if (charset is not null && TryResolveEncoding(charset) is { } encoding)
            {
                return encoding.GetString(bytes);
            }
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static string? ExtractCharset(string headerValue)
    {
        foreach (var raw in headerValue.Split(';'))
        {
            var part = raw.Trim();
            const string prefix = "charset=";
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return part[prefix.Length..].Trim().Trim('"', '\'');
            }
        }
        return null;
    }

    private static Encoding? TryResolveEncoding(string name)
    {
        var canonical = WhatwgEncodingLabels.TryGetCanonicalName(name);
        if (canonical is null)
        {
            return null;
        }

        return canonical switch
        {
            "UTF-8" => Encoding.UTF8,
            "UTF-16LE" => Encoding.Unicode,
            "UTF-16BE" => Encoding.BigEndianUnicode,
            _ => TryGetEncodingByName(canonical),
        };
    }

    private static Encoding? TryGetEncodingByName(string name)
    {
        try { return Encoding.GetEncoding(name); }
        catch (ArgumentException) { return null; }
    }

    public void Dispose()
    {
        _byUrl.Clear();
        _failed.Clear();
        if (_ownsHttp)
        {
            _sharedHttp?.Dispose();
        }

        _sharedHttp = null;
    }
}

internal static partial class StylesheetFetcherLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not resolve <link href='{Href}'>")]
    public static partial void CannotResolveStylesheetHref(ILogger logger, string href);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stylesheet fetch failed {Url}: {Error}")]
    public static partial void StylesheetFetchFailed(ILogger logger, string url, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stylesheet {Url} refused: its MIME type is not text/css")]
    public static partial void StylesheetTypeRefused(ILogger logger, string url);
}

/// <summary>A parsed sheet and whether its response was CORS-same-origin,
/// which sets the CSSOM origin-clean flag, and the response URL its relative URLs resolve against.
/// <see cref="TypedAsCss"/> is false when the response's MIME type is not <c>text/css</c>:
/// only a quirks-mode document then takes it as a style sheet, and only from its own origin.</summary>
internal sealed record FetchedSheet(StyleSheet Sheet, bool CorsSameOrigin, StarlingUrl Url, bool TypedAsCss);
