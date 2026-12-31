using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Starling.Common.Diagnostics;

using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Dom;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Paint;
using Starling.Url;
using CssFontFace = Starling.Css.FontLoading.FontFace;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

/// <summary>
/// Walks the document's parsed stylesheets, extracts every
/// <c>@font-face</c> rule, fetches each rule's <c>url()</c> sources, and
/// loads them as typefaces into a <see cref="FontFaceRegistry"/>. The
/// registry is then passed to the painter so the cascade's font-family
/// declarations can resolve to web fonts before falling back to system
/// faces. Fail-soft: a missing or unreadable font drops the source and
/// tries the next entry in the same <c>@font-face</c> block.
/// </summary>
internal sealed class FontFaceFetcher : IDisposable
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly Func<StarlingHttpClient> _httpFactory;
    // Concurrent because FetchAllAsync warms the url() fetches in parallel;
    // their cache writes (on the network continuation) can race.
    private readonly ConcurrentDictionary<string, (byte[] Bytes, StarlingUrl Url)> _byUrl = new(StringComparer.Ordinal);
    private StarlingHttpClient? _sharedHttp;
    private readonly bool _ownsHttp;

    private readonly FetchClient _client;

    public bool UsesLiveLoads { get; private set; }

    public FontFaceFetcher(ILoggerFactory loggerFactory, Func<StarlingHttpClient> httpFactory, FetchClient client)
    {
        _client = client;
        _loggerFactory = loggerFactory;
        _log = _loggerFactory.CreateLogger<FontFaceFetcher>();
        _httpFactory = httpFactory;
        _ownsHttp = true;
    }

    /// <summary>
    /// Use a caller-owned <see cref="StarlingHttpClient"/> so resource fetches
    /// share one connection pool — same-origin requests reuse the keep-alive
    /// transport instead of paying a fresh DNS+TCP+TLS handshake each time. The
    /// shared client is owned by the caller and is not disposed by this fetcher.
    /// </summary>
    public FontFaceFetcher(ILoggerFactory loggerFactory, StarlingHttpClient sharedHttp, FetchClient client)
    {
        _client = client;
        _loggerFactory = loggerFactory;
        _log = _loggerFactory.CreateLogger<FontFaceFetcher>();
        _sharedHttp = sharedHttp;
        _httpFactory = () => sharedHttp;
        _ownsHttp = false;
    }

    /// <summary>
    /// Resolves the <c>@font-face</c> rules in <paramref name="sheets"/> that
    /// the text in <paramref name="uses"/> draws with, and registers the loaded
    /// typefaces under <paramref name="registry"/>. Other rules are not
    /// fetched. Each sheet entry carries its own base URL so relative
    /// <c>url()</c> values resolve against the sheet that declared them, not
    /// the document (per CSS Cascade §4). <paramref name="uses"/> is called
    /// once for a snapshot with a <c>@font-face</c> rule. On a live page,
    /// layout supplies demand to <see cref="LiveFontLoads"/> instead.
    /// </summary>
    /// <returns>Each fetched rule with whether one of its sources loaded, in
    /// document order.</returns>
    public async Task<IReadOnlyList<(FontFaceRule Rule, bool Loaded)>> FetchAllAsync(
        IEnumerable<(StyleSheet Sheet, StarlingUrl? BaseUrl)> sheets,
        MediaContext media,
        FontFaceRegistry registry,
        Func<IReadOnlyList<FontUse>> uses,
        bool firstPaint,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        ArgumentNullException.ThrowIfNull(media);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(uses);

        UsesLiveLoads = firstPaint;
        if (firstPaint)
        {
            return [];
        }

        // Flatten every @font-face rule with the base URL of the sheet that
        // declared it, enumerating the (possibly lazily-parsed) sheet sequence
        // exactly once.
        var declared = new List<FontFaceRule>();
        var baseUrls = new List<StarlingUrl?>();
        foreach (var (sheet, baseUrl) in sheets)
        {
            foreach (var rule in FontFaceParser.ParseAll(sheet, media))
            {
                declared.Add(rule);
                baseUrls.Add(baseUrl);
            }
        }

        if (declared.Count == 0)
        {
            return [];
        }

        var needed = FontFaceDemand.Needed(declared, static r => r.FamilyName, static r => r.UnicodeRange, uses());
        var rules = new List<(FontFaceRule Rule, StarlingUrl? BaseUrl)>();
        for (var i = 0; i < declared.Count; i++)
        {
            if (needed[i])
            {
                rules.Add((declared[i], baseUrls[i]));
            }
        }

        // Warm each rule's first supported URL. RegisterAsync still tries the
        // sources in declaration order, including any preceding local source.
        var warm = rules.Select(pair => WarmFirstSource(pair.Rule, pair.BaseUrl, ct)).ToArray();
        var outcomes = new List<(FontFaceRule Rule, bool Loaded)>(rules.Count);
        // Drain every started download even when registration fails or is canceled.
        await Task.WhenAll(warm.Select(static source => (Task)source.Fetch).Append(RegisterInOrderAsync())).ConfigureAwait(false);
        return outcomes;

        async Task RegisterInOrderAsync()
        {
            // Registration order breaks ties between faces. Decode and register each
            // rule while later downloads are still in flight.
            for (var i = 0; i < rules.Count; i++)
            {
                await warm[i].Fetch.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var (rule, baseUrl) = rules[i];
                outcomes.Add((rule, await RegisterAsync(rule, baseUrl, registry, warm[i], ct).ConfigureAwait(false)));
            }
        }
    }

    // The request for a rule's first supported url() source, started before registration reaches the rule.
    // Source is null when the rule has no such source.
    private readonly record struct WarmedSource(UrlFontSource? Source, Task<byte[]?> Fetch);

    private WarmedSource WarmFirstSource(FontFaceRule rule, StarlingUrl? baseUrl, CancellationToken ct)
    {
        foreach (var source in rule.Sources)
        {
            if (source is UrlFontSource url && IsSupported(url))
            {
                return new(url, FetchBytesAsync(url.Url, baseUrl, ct));
            }
        }

        return new(null, Task.FromResult<byte[]?>(null));
    }

    /// <summary>
    /// Records each outcome on the matching CSS-connected <c>FontFace</c> of
    /// <paramref name="document"/>, so <c>document.fonts</c> reports the
    /// engine's loads. A face matches a rule with the same family and
    /// <c>src</c> list. Call before page script runs.
    /// </summary>
    public static void RecordOutcomes(Document document, IReadOnlyList<(FontFaceRule Rule, bool Loaded)> outcomes)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(outcomes);
        if (outcomes.Count == 0)
        {
            return;
        }

        foreach (var face in document.Fonts.Entries)
        {
            if (!face.IsCssConnected)
            {
                continue;
            }

            foreach (var (rule, loaded) in outcomes)
            {
                if (string.Equals(rule.FamilyName, face.FamilyName, StringComparison.OrdinalIgnoreCase)
                    && rule.Sources.SequenceEqual(face.Sources))
                {
                    face.RecordUserAgentLoad(loaded);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Loads the CSS-connected faces of <paramref name="document"/> that are
    /// still unloaded and that font matching picks for a request text layout
    /// made (CSS Font Loading 3 §2.2: the user agent loads a face when it is
    /// needed to render content).
    /// Each face tries its sources in order and settles as <c>loaded</c> only
    /// when <paramref name="registry"/> decodes the data. Call between script
    /// session pumps.
    /// </summary>
    /// <returns>True when at least one load ran.</returns>
    public async Task<bool> LoadRequestedFacesAsync(Document document, FontFaceRegistry registry, StarlingUrl baseUrl, List<CssFontFace>? requested, CancellationToken ct,
        IReadOnlyDictionary<string, Task<byte[]?>>? warming = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(baseUrl);

        var faces = requested ?? [];
        faces.RemoveAll(static face => face.Status != FontFaceLoadStatus.Loading);
        faces.AddRange(RequestedFaces(document, registry).Where(static face => face.TryBeginLoad()));
        foreach (var face in faces)
        {
            var sheetBase = face.BaseUrl is { } sheetUrl && UrlParser.Parse(sheetUrl) is { IsOk: true } parsed ? parsed.Value : baseUrl;
            if (!await LoadFaceAsync(face, sheetBase, registry, warming, ct).ConfigureAwait(false))
            {
                face.FailLoad();
            }
        }

        return faces.Count > 0;
    }

    // Only the first usable source can be requested before normal source selection. A preceding
    // local() must be tried on the script thread, so leave that chain to LoadFaceAsync.
    internal void WarmRequestedUrls(Document document, FontFaceRegistry registry,
        Dictionary<string, Task<byte[]?>> warming, CancellationToken ct)
    {
        foreach (var face in RequestedFaces(document, registry))
        {
            var sheetBase = face.BaseUrl is { } sheetUrl && UrlParser.Parse(sheetUrl) is { IsOk: true } parsed ? parsed.Value : document.BaseUrl;
            foreach (var source in face.Sources)
            {
                if (source is LocalFontSource)
                {
                    break;
                }

                if (source is not UrlFontSource url || !IsSupported(url))
                {
                    continue;
                }

                if (ResolveAbsolute(url.Url, sheetBase) is { } absolute && (absolute.IsHttp || absolute.IsHttps))
                {
                    var key = absolute.ToString();
                    if (!warming.ContainsKey(key) && !_byUrl.ContainsKey(key))
                    {
                        warming.Add(key, FetchBytesAsync(url.Url, sheetBase, ct));
                    }
                }

                break;
            }
        }
    }

    private static IEnumerable<CssFontFace> RequestedFaces(Document document, FontFaceRegistry registry)
    {
        // Matching runs over every face of a family, loaded or not, so a
        // loaded face that wins keeps an unloaded one from loading.
        var connected = new List<CssFontFace>();
        foreach (var face in document.Fonts.Entries)
        {
            if (face.IsCssConnected)
            {
                connected.Add(face);
            }
        }

        var requested = registry.RequestedFonts().Select(static spec => new FontUse(spec, CodePoints: null));
        var needed = FontFaceDemand.Needed(connected, static f => f.FamilyName, static f => f.UnicodeRanges, requested);
        for (var i = 0; i < connected.Count; i++)
        {
            if (needed[i] && connected[i].Status == FontFaceLoadStatus.Unloaded)
            {
                yield return connected[i];
            }
        }
    }

    private async Task<bool> LoadFaceAsync(CssFontFace face, StarlingUrl baseUrl, FontFaceRegistry registry,
        IReadOnlyDictionary<string, Task<byte[]?>>? warming, CancellationToken ct)
    {
        foreach (var source in face.Sources)
        {
            ct.ThrowIfCancellationRequested();
            if (source is LocalFontSource local && TryAddLocal(face, local, registry))
            {
                return true;
            }

            if (source is not UrlFontSource url || !IsSupported(url))
            {
                continue;
            }

            if (warming is { Count: > 0 } && ResolveAbsolute(url.Url, baseUrl) is { } absolute
                && warming.TryGetValue(absolute.ToString(), out var pending) && await pending.ConfigureAwait(false) is null)
            {
                continue;
            }

            // Even warmed bytes must pass the current document's cached-response policy check.
            if (await FetchBytesAsync(url.Url, baseUrl, ct).ConfigureAwait(false) is { } bytes
                && face.CompleteLoad(bytes, registry.CanDecode))
            {
                StarlingTelemetry.Counter("engine.fetch.font", 1);
                return true;
            }
        }

        return false;
    }

    /// <summary>Settles a loading <paramref name="face"/> as loaded from the
    /// first of its <c>local()</c> sources that names an installed font.
    /// Call on the thread that runs the page's script.</summary>
    public static bool TryLoadLocal(CssFontFace face, FontFaceRegistry registry)
    {
        foreach (var source in face.Sources)
        {
            if (source is LocalFontSource local && TryAddLocal(face, local, registry))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryAddLocal(CssFontFace face, LocalFontSource local, FontFaceRegistry registry)
    {
        var descriptors = new WebFontFace(face.FamilyName, DeclaredFontFaceTraits.Of(face.Traits), face.UnicodeRanges, FontFaceParser.ParseDisplay(face.Display))
        {
            Settings = FontFaceSettings.From(face),
        };
        if (!registry.TryAddLocal(descriptors, local.Name))
        {
            return false;
        }

        face.RecordUserAgentLoad(loaded: true);
        return true;
    }

    /// <summary>The data of the first supported <c>url()</c> source of
    /// <paramref name="face"/> that <paramref name="accepts"/> takes, or null
    /// when none does. Safe to call off the script thread.</summary>
    public async Task<byte[]?> FetchFaceDataAsync(CssFontFace face, StarlingUrl baseUrl, Func<byte[], bool> accepts, CancellationToken ct)
    {
        foreach (var source in face.Sources)
        {
            ct.ThrowIfCancellationRequested();
            if (source is UrlFontSource url && IsSupported(url)
                && await FetchBytesAsync(url.Url, baseUrl, ct).ConfigureAwait(false) is { } bytes
                && accepts(bytes))
            {
                return bytes;
            }
        }

        return null;
    }

    private async Task<bool> RegisterAsync(
        FontFaceRule rule,
        StarlingUrl? baseUrl,
        FontFaceRegistry registry,
        WarmedSource warmed,
        CancellationToken ct)
    {
        // CSS Fonts 4 §4.3: the user agent tries each entry in `src` in order
        // and uses the first that loads. A source in a format or tech this
        // engine does not support is skipped without a request.
        var triedUrl = false;
        foreach (var source in rule.Sources)
        {
            if (source is LocalFontSource local
                && registry.TryAddLocal(Descriptors(rule), local.Name))
            {
                return true;
            }

            if (source is not UrlFontSource url || !IsSupported(url))
            {
                continue;
            }

            triedUrl = true;
            // The warmed request is this source's request. A second one would run the policy check twice.
            var bytes = ReferenceEquals(url, warmed.Source)
                ? await warmed.Fetch.ConfigureAwait(false)
                : await FetchBytesAsync(url.Url, baseUrl, ct).ConfigureAwait(false);
            if (bytes is null)
            {
                continue;
            }

            if (registry.TryAdd(Descriptors(rule), bytes))
            {
                StarlingTelemetry.Counter("engine.fetch.font", 1);
                return true;
            }

            FontFaceFetcherLog.FontDecodeFailed(_log, ResolveAbsolute(url.Url, baseUrl)?.ToString() ?? url.Url);
        }

        if (triedUrl)
        {
            FontFaceFetcherLog.FontFaceNoUsableSource(_log, rule.FamilyName);
        }
        else
        {
            FontFaceFetcherLog.FontFaceNoSupportedSource(_log, rule.FamilyName);
        }

        return false;
    }

    private static WebFontFace Descriptors(FontFaceRule rule) =>
        new(rule.FamilyName, rule.Declared, rule.UnicodeRange, rule.Display) { Settings = rule.Settings };

    private static bool IsSupported(UrlFontSource source) => FontSourceSupport.IsSupported(source);

    private async Task<byte[]?> FetchBytesAsync(string href, StarlingUrl? baseUrl, CancellationToken ct)
    {
        var absolute = ResolveAbsolute(href, baseUrl);
        if (absolute is null)
        {
            FontFaceFetcherLog.CannotResolveFontUrl(_log, href);
            return null;
        }

        var key = absolute.ToString();
        var metadata = RequestMetadata.ScriptApi(RequestDestination.Font);
        if (_byUrl.TryGetValue(key, out var cached))
        {
            return SubresourceFetch.BlockedForCachedResponse(_client, metadata, absolute, cached.Url) ? null : cached.Bytes;
        }

        using var _ = StarlingTelemetry.Span("engine", "fetch_font");
        Activity.Current?.SetTag("url", key);

        // CSS Fonts 4 §4.8.2: font requests are CORS requests with same-origin credentials.
        // A file: page's own files are the exception: a style sheet only renders
        // with them, and script never reads their bytes.
        var mode = absolute.IsFile ? CorsSettings.NoCors : CorsSettings.Anonymous;
        var fetched = await GuardedFetch.FetchSubresourceAsync(
            () => _sharedHttp ??= _httpFactory(), absolute, _client, mode, "*/*", metadata, RequestCache.Default, ct).ConfigureAwait(false);
        if (fetched.IsErr)
        {
            FontFaceFetcherLog.FontFetchFailed(_log, key, fetched.Error);
            StarlingTelemetry.Counter("engine.fetch.font.failed", 1);
            return null;
        }

        Activity.Current?.SetTag("bytes", fetched.Value.Bytes.Length);
        _byUrl[key] = (fetched.Value.Bytes, fetched.Value.Url);
        return fetched.Value.Bytes;
    }

    private static StarlingUrl? ResolveAbsolute(string href, StarlingUrl? baseUrl)
    {
        var parsed = baseUrl is null
            ? UrlParser.Parse(href)
            : UrlParser.Parse(href, baseUrl);
        return parsed.IsOk ? parsed.Value : null;
    }

    public void Dispose()
    {
        _byUrl.Clear();
        if (_ownsHttp)
        {
            _sharedHttp?.Dispose();
        }

        _sharedHttp = null;
    }
}

internal static partial class FontFaceFetcherLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "@font-face '{FamilyName}' did not resolve to a usable source.")]
    public static partial void FontFaceNoUsableSource(ILogger logger, string familyName);

    [LoggerMessage(Level = LogLevel.Debug, Message = "@font-face '{FamilyName}' not loaded: no local() source is installed and no url() source has a supported format and tech.")]
    public static partial void FontFaceNoSupportedSource(ILogger logger, string familyName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Font decode failed {Url}")]
    public static partial void FontDecodeFailed(ILogger logger, string url);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not resolve @font-face url('{Href}')")]
    public static partial void CannotResolveFontUrl(ILogger logger, string href);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Font fetch failed {Url}: {Error}")]
    public static partial void FontFetchFailed(ILogger logger, string url, string error);
}
