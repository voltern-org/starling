using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Starling.Common.Diagnostics;
using Starling.Common.Encoding;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

/// <summary>
/// Prepares the parser-inserted <c>&lt;script&gt;</c> elements of a <see cref="Document"/> in document order
/// (HTML §4.12.1.1 "prepare the script element") and starts each fetch as its script arrives. Each entry's kind and
/// <see cref="ScriptDisposition"/> come from its attributes alone, so the engine can run each phase as soon as
/// that phase's own fetches finish. A failed fetch yields a <see cref="LoadedScriptKind.Failed"/> script that
/// keeps its place in the order.
/// </summary>
internal sealed class ScriptFetcher : IDisposable
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly Func<StarlingHttpClient> _httpFactory;
    // Concurrent because external fetches run in parallel; their cache writes
    // (on the network continuation) can race.
    private readonly ConcurrentDictionary<string, (ScriptSource Source, StarlingUrl ResponseUrl)> _byUrl = new(StringComparer.Ordinal);
    // A second request for a URL joins the fetch in flight, so the server
    // sees one request. Lazy: GetOrAdd can build a value it then discards.
    private readonly ConcurrentDictionary<string, Lazy<Task<(ScriptSource? Source, bool PolicyBlocked)>>> _inFlight = new(StringComparer.Ordinal);
    private readonly List<ParserScript> _scripts = new();
    private readonly HashSet<Element> _preparedElements = new(ReferenceEqualityComparer.Instance);
    private StarlingHttpClient? _sharedHttp;
    private readonly bool _ownsHttp;

    private readonly FetchClient _client;
    private readonly IScriptEngineFactory _scripting;
    private readonly CancellationToken _lifetime;

    /// <summary>A fetcher that owns its HTTP client.</summary>
    /// <param name="loggerFactory">Logs fetch failures.</param>
    /// <param name="httpFactory">Creates the client that fetches, which this fetcher owns.</param>
    /// <param name="client">The document's fetch settings.</param>
    /// <param name="scripting">Starts the compile of each classic script when its text arrives.</param>
    /// <param name="lifetime">Ends with the document's load. Compiles that have not started stop.</param>
    public ScriptFetcher(ILoggerFactory loggerFactory, Func<StarlingHttpClient> httpFactory, FetchClient client,
        IScriptEngineFactory scripting, CancellationToken lifetime)
    {
        _client = client;
        _scripting = scripting;
        _lifetime = lifetime;
        _loggerFactory = loggerFactory;
        _log = _loggerFactory.CreateLogger<ScriptFetcher>();
        _httpFactory = httpFactory;
        _ownsHttp = true;
    }

    /// <summary>
    /// Use a caller-owned <see cref="StarlingHttpClient"/> so resource fetches
    /// share one connection pool — same-origin requests reuse the keep-alive
    /// transport instead of paying a fresh DNS+TCP+TLS handshake each time. The
    /// shared client is owned by the caller and is not disposed by this fetcher.
    /// </summary>
    public ScriptFetcher(ILoggerFactory loggerFactory, StarlingHttpClient sharedHttp, FetchClient client,
        IScriptEngineFactory scripting, CancellationToken lifetime)
    {
        _client = client;
        _scripting = scripting;
        _lifetime = lifetime;
        _loggerFactory = loggerFactory;
        _log = _loggerFactory.CreateLogger<ScriptFetcher>();
        _sharedHttp = sharedHttp;
        _httpFactory = () => sharedHttp;
        _ownsHttp = false;
    }

    // Parser scripts and the realm share the document's pool. The realm owns its outstanding requests.
    internal StarlingHttpClient? CreateRequestScope(StarlingHttpClientOptions options) => _sharedHttp?.CreateRequestScope(options);

    /// <summary>The prepared scripts in document order.</summary>
    public IReadOnlyList<ParserScript> Scripts => _scripts;

    internal Dictionary<Element, Task<ScriptSource?>>? ParserModules { get; set; }

    /// <summary>The document the scripts are fetched for.</summary>
    public FetchClient Client => _client;

    public static bool HasRunnableScripts(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);

        foreach (var node in document.ShadowIncludingDescendants())
        {
            if (node is Element { LocalName: "script" } script
                && ScriptElementType.KindOf(script) is ScriptElementKind.Classic or ScriptElementKind.Module)
            {
                return true;
            }
        }

        return false;
    }

    // The initial tree ends at the first parser-blocking script. Later end
    // tags go straight to PrepareScript, never through another DOM walk.
    public void PrepareScripts(Document document, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        // The parser can also pause inside a declarative shadow root.
        foreach (var node in document.ShadowIncludingDescendants())
        {
            if (node is Element { LocalName: "script" } script)
            {
                PrepareScript(script, ct);
            }
        }
    }

    public Task FetchBlockingAsync(Document document, CancellationToken ct)
    {
        PrepareScripts(document, ct);
        var loads = new List<Task>();
        foreach (var script in _scripts)
        {
            if (script.Disposition == ScriptDisposition.None)
            {
                loads.Add(script.Loaded);
            }
        }

        return Task.WhenAll(loads);
    }

    internal void PrepareScript(Element script, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (script.ScriptAlreadyStarted || !_preparedElements.Add(script))
        {
            return;
        }

        // An empty script is not started, so setting its src later runs it.
        if (ScriptElementType.SourceAttribute(script) is null && script.TextContent.Length == 0)
        {
            return;
        }

        var kind = ScriptElementType.KindOf(script);
        if (kind == ScriptElementKind.None)
        {
            return;
        }

        var baseUrl = script.OwnerDocument!.BaseUrl;
        if (kind == ScriptElementKind.ImportMap)
        {
            var importMap = new LoadedScript(
                script, script.TextContent, baseUrl, IsInline: ScriptElementType.SourceAttribute(script) is null, ScriptDisposition.None)
            {
                Kind = LoadedScriptKind.ImportMap,
            };
            _scripts.Add(new ParserScript(script, kind, ScriptDisposition.None, Task.FromResult<LoadedScript?>(importMap)));
            return;
        }

        if (ScriptElementType.StopsAfterStart(script, kind))
        {
            _scripts.Add(new ParserScript(script, kind, ScriptDisposition.None, Task.FromResult<LoadedScript?>(null)));
            return;
        }

        var disposition = kind == ScriptElementKind.Module
            ? (script.HasAttribute("async") ? ScriptDisposition.Async : ScriptDisposition.Defer)
            : ClassifyDisposition(script);
        var load = LoadEntryAsync(script, kind, disposition, baseUrl, ct);
        _scripts.Add(new ParserScript(script, kind, disposition, load));

        // Overlap network waits, but prepare and compile only the real element
        // once the parser reaches it. A write may change the input or base URL.
        if (disposition == ScriptDisposition.None && !load.IsCompleted && _client.Csp.IsEmpty
            && Html.DynamicMarkupInsertion.For(script.OwnerDocument!).NextSpeculativeScript() is { } candidate
            && ScriptElementType.SourceAttribute(candidate) is { Length: > 0 } src
            && ScriptElementType.KindOf(candidate) == ScriptElementKind.Classic
            && !ScriptElementType.StopsAfterStart(candidate, ScriptElementKind.Classic)
            && ResolveAbsolute(src, baseUrl) is { Scheme: "http" or "https" } url)
        {
            _ = PreloadAsync(candidate, url, ct);
        }
    }

    private async Task PreloadAsync(Element script, StarlingUrl url, CancellationToken ct)
    {
        Task fetch = FetchAsync(url, SubresourceFetch.ModeOf(script), ParserInserted(script), CspFor(script),
            DocumentReferrers.ForElement(script), _client.LocalFiles, ct);
        await fetch.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // A fault other than cancellation becomes a failed script, so it neither
    // escapes a later await nor stops the scripts after it.
    private async Task<LoadedScript?> LoadEntryAsync(
        Element script, ScriptElementKind kind, ScriptDisposition disposition, StarlingUrl? baseUrl, CancellationToken ct)
    {
        try
        {
            return kind == ScriptElementKind.Module
                ? await LoadModuleAsync(script, disposition, baseUrl, ct).ConfigureAwait(false)
                : await LoadAsync(script, baseUrl, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ScriptFetcherLog.ScriptLoadFailed(_log, ex);
            return Failed(script, disposition);
        }
    }

    /// <summary>
    /// Resolve and (for an external <c>src</c>) fetch a single classic
    /// <c>&lt;script&gt;</c> into a <see cref="LoadedScript"/>, or return
    /// <c>null</c> if it never runs (non-classic type or empty inline). A
    /// failed fetch returns a <see cref="LoadedScriptKind.Failed"/> script.
    /// </summary>
    private async Task<LoadedScript?> LoadAsync(Element script, StarlingUrl? baseUrl, CancellationToken ct)
    {
        var src = ScriptElementType.SourceAttribute(script);
        if (src is null)
        {
            var inline = script.TextContent;
            if (inline.Length == 0)
            {
                return null;
            }
            // Inline scripts have no fetch, so async/defer never delay them.
            return new LoadedScript(script, inline, baseUrl, IsInline: true, ScriptDisposition.None)
            {
                Kind = LoadedScriptKind.Classic,
                Compile = _scripting.PrepareClassicScript(inline, LoadedScript.InlineLabel, _lifetime),
            };
        }

        var disposition = ClassifyDisposition(script);
        var absolute = src.Length == 0 ? null : ResolveAbsolute(src, baseUrl);
        if (absolute is null)
        {
            ScriptFetcherLog.CannotResolveScriptSrc(_log, src);
            return Failed(script, disposition);
        }

        var source = await FetchAsync(absolute, SubresourceFetch.ModeOf(script), ParserInserted(script), CspFor(script), DocumentReferrers.ForElement(script), _client.LocalFiles, ct).ConfigureAwait(false);
        if (source is null)
        {
            return Failed(script, disposition);
        }

        ScriptFetcherLog.ExternalScriptLoaded(_log, disposition.ToString(), source.Text.Length);
        return new LoadedScript(script, source.Text, absolute, IsInline: false, disposition)
        {
            Kind = LoadedScriptKind.Classic,
            MutedErrors = source.MutedErrors,
            Compile = _scripting.PrepareClassicScript(source.Text, absolute.ToString(), _lifetime),
        };
    }

    /// <summary>HTML §4.12.1.1: for an external classic script <c>async</c> takes precedence over <c>defer</c>.
    /// Both are ignored for inline classic scripts, which run at once.</summary>
    private static ScriptDisposition ClassifyDisposition(Element script)
    {
        if (ScriptElementType.SourceAttribute(script) is null)
        {
            return ScriptDisposition.None;
        }

        if (script.HasAttribute("async"))
        {
            return ScriptDisposition.Async;
        }

        if (script.HasAttribute("defer"))
        {
            return ScriptDisposition.Defer;
        }

        return ScriptDisposition.None;
    }

    /// <summary>Collect a <c>&lt;script type="module"&gt;</c>. Inline modules
    /// keep their source and the document base URL; external modules record
    /// their resolved <c>src</c> URL so the loader can fetch + parse the import
    /// graph rooted there.</summary>
    private async Task<LoadedScript?> LoadModuleAsync(Element script, ScriptDisposition disposition, StarlingUrl? baseUrl, CancellationToken ct)
    {
        var src = ScriptElementType.SourceAttribute(script);
        if (src is null)
        {
            var inline = script.TextContent;
            if (inline.Length == 0)
            {
                return null;
            }

            _scripting.PrepareModuleScript(inline, _lifetime);
            return new LoadedScript(script, inline, baseUrl, IsInline: true, disposition)
            {
                Kind = LoadedScriptKind.Module,
            };
        }

        var absolute = src.Length == 0 ? null : ResolveAbsolute(src, baseUrl);
        if (absolute is null)
        {
            ScriptFetcherLog.CannotResolveModuleScriptSrc(_log, src);
            return Failed(script, disposition);
        }

        // Pre-warm the fetch cache so the loader's host can reuse the body. We
        // still record the URL (not the body) so the loader treats it as the
        // entry module and resolves its imports relative to it.
        var source = await FetchAsync(absolute, ModuleMode(script), ParserInserted(script), CspFor(script), DocumentReferrers.ForElement(script), _client.LocalFiles, ct).ConfigureAwait(false);
        if (source is not { HasJavaScriptMimeType: true })
        {
            return Failed(script, disposition);
        }

        _scripting.PrepareModuleScript(source.Text, _lifetime);
        return new LoadedScript(script, source.Text, absolute, IsInline: false, disposition)
        {
            Kind = LoadedScriptKind.Module,
        };
    }

    /// <summary>HTML §4.12.1.1: a script whose <c>src</c> does not parse or
    /// whose fetch fails keeps its place in the run order, where the element
    /// gets an <c>error</c> event instead of running.</summary>
    private static LoadedScript Failed(Element script, ScriptDisposition disposition)
        => new(script, string.Empty, null, IsInline: false, disposition) { Kind = LoadedScriptKind.Failed };

    /// <summary>Fetch a module's source through the engine's shared script-fetch
    /// path (file:// + http), reusing the URL cache. Exposed for the engine's
    /// <c>ModuleLoader</c> host so the whole import graph flows through one
    /// mechanism.</summary>
    public async Task<string?> FetchModuleSourceAsync(StarlingUrl url, CancellationToken ct) =>
        (await FetchAsync(url, CorsSettings.Anonymous, new RequestMetadata(RequestDestination.Script, "", ParserMetadata.NotParserInserted), _client.Csp, _client.ReferrerPolicy.Value, _client.LocalFiles, ct).ConfigureAwait(false))?.Text;

    // HTML "prepare the script element": the parser's request carries the element's nonce and parser metadata.
    private static RequestMetadata ParserInserted(Element script) =>
        new(RequestDestination.Script, ReflectedAttributes.GetNonce(script), ParserMetadata.ParserInserted);

    private CspList CspFor(Element script) => DocumentCsp.ForElement(script) ?? _client.Csp;

    // HTML §4.12.1: a module script is fetched in cors mode even without crossorigin.
    private static CorsSettings ModuleMode(Element script)
        => SubresourceFetch.ModeOf(script) is CorsSettings.UseCredentials ? CorsSettings.UseCredentials : CorsSettings.Anonymous;

    /// <summary>Fetch a script's source for the dynamic (src-set-from-JS) path.
    /// Shares the same scheme handling, decode, and per-URL cache as the static
    /// parser-batch path so a bundle requested both ways is only fetched once.
    /// Exposed for <c>DynamicScriptRunner</c>.</summary>
    public Task<ScriptSource?> FetchSourceAsync(
        StarlingUrl url, CorsSettings cors, RequestMetadata metadata, CspList csp, ReferrerPolicy referrerPolicy, LocalFileGuard localFiles,
        CancellationToken ct)
        => FetchAsync(url, cors, metadata, csp, referrerPolicy, localFiles, ct);

    // The cache is shared by documents with different policies, so every
    // request runs the CSP check: a cached body only skips the network.
    // Documents differ in what local files they may read, so a file: URL
    // skips the cache and asks its own document's guard every time. The
    // response does not depend on the referrer, so the cache ignores it.
    private async Task<ScriptSource?> FetchAsync(
        StarlingUrl url, CorsSettings cors, RequestMetadata metadata, CspList csp, ReferrerPolicy referrerPolicy, LocalFileGuard localFiles,
        CancellationToken ct)
    {
        var client = _client with
        {
            Csp = csp,
            LocalFiles = localFiles,
            ReferrerPolicy = referrerPolicy == _client.ReferrerPolicy.Value ? _client.ReferrerPolicy : new LiveReferrerPolicy(referrerPolicy),
        };
        if (url.IsFile)
        {
            return (await FetchUncachedAsync(url, key: null, cors, metadata, client, ct).ConfigureAwait(false)).Source;
        }

        var key = cors == CorsSettings.NoCors ? url.ToString() : $"{cors}|{url}";
        while (true)
        {
            if (_byUrl.TryGetValue(key, out var cached))
            {
                return SubresourceFetch.BlockedForCachedResponse(_client with { Csp = csp }, metadata, url, cached.ResponseUrl) ? null : cached.Source;
            }

            var started = new Lazy<Task<(ScriptSource? Source, bool PolicyBlocked)>>(() => FetchOnceAsync(url, key, cors, metadata, client, ct));
            var fetch = _inFlight.GetOrAdd(key, started);
            try
            {
                var (source, policyBlocked) = await fetch.Value.WaitAsync(ct).ConfigureAwait(false);
                if (ReferenceEquals(fetch, started))
                {
                    return source;
                }

                if (source is null)
                {
                    if (policyBlocked)
                    {
                        // The starter's policy blocked it; this request has its own policy.
                        continue;
                    }

                    return null;
                }

                // Another request started this fetch, under its own policy check.
                return _byUrl.TryGetValue(key, out var shared)
                    && !SubresourceFetch.BlockedForCachedResponse(_client with { Csp = csp }, metadata, url, shared.ResponseUrl)
                    ? source
                    : null;
            }
            catch (OperationCanceledException) when (!ReferenceEquals(fetch, started) && !ct.IsCancellationRequested)
            {
                // The request that started the fetch was cancelled; this
                // one was not, so it fetches again.
            }
        }
    }

    private async Task<(ScriptSource? Source, bool PolicyBlocked)> FetchOnceAsync(
        StarlingUrl url, string key, CorsSettings cors, RequestMetadata metadata, FetchClient client, CancellationToken ct)
    {
        try
        {
            return await FetchUncachedAsync(url, key, cors, metadata, client, ct).ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    // Caches the body under key, or not at all when key is null.
    private async Task<(ScriptSource? Source, bool PolicyBlocked)> FetchUncachedAsync(
        StarlingUrl url, string? key, CorsSettings cors, RequestMetadata metadata, FetchClient client, CancellationToken ct)
    {
        using var _ = StarlingTelemetry.Span("engine", "fetch_script");
        Activity.Current?.SetTag("url", key ?? url.ToString());

        var fetched = await GuardedFetch.FetchSubresourceAsync(
            () => _sharedHttp ??= _httpFactory(), url, client, cors, "*/*", metadata, RequestCache.Default, ct).ConfigureAwait(false);
        if (fetched.IsErr)
        {
            ScriptFetcherLog.ScriptFetchFailed(_log, url.ToString(), fetched.Error);
            StarlingTelemetry.Counter("engine.fetch.script.failed", 1);
            return (null, fetched.Error == SubresourceFetch.CspBlocked);
        }

        Activity.Current?.SetTag("bytes", fetched.Value.Bytes.Length);
        // A file: response has no header, so its extension names its type.
        var contentType = fetched.Value.ContentType ?? (fetched.Value.Url.IsFile ? LocalFileGuard.ContentTypeOf(fetched.Value.Url) : null);
        var source = new ScriptSource(Decode(fetched.Value.ContentType, fetched.Value.Bytes), !fetched.Value.CorsSameOrigin,
            contentType is null ? null : FetchHeaderRules.MimeEssence(contentType));
        if (key is not null)
        {
            _byUrl[key] = (source, fetched.Value.Url);
        }

        StarlingTelemetry.Counter("engine.fetch.script", 1);
        return (source, false);
    }

    private static string Decode(string? contentType, byte[] bytes)
    {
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
        _scripts.Clear();
        _preparedElements.Clear();
        if (_ownsHttp)
        {
            _sharedHttp?.Dispose();
        }

        _sharedHttp = null;
    }
}

/// <summary>A prepared parser-inserted script. <see cref="Loaded"/> completes with its source, a failed script,
/// or null when it never runs (empty inline, <c>nomodule</c>, or a non-matching <c>event</c>/<c>for</c>). It
/// faults only on cancellation.</summary>
internal sealed record ParserScript(Element Element, ScriptElementKind Kind, ScriptDisposition Disposition, Task<LoadedScript?> Loaded);

/// <summary>One <c>&lt;script&gt;</c>'s source text plus the URL syntax errors
/// should be reported against, and how its execution is ordered relative to
/// document parsing (<see cref="ScriptDisposition"/>).</summary>
internal sealed record LoadedScript(
    Element Element, string Source, StarlingUrl? BaseUrl, bool IsInline, ScriptDisposition Disposition)
{
    public required LoadedScriptKind Kind { get; init; }

    /// <summary>True for a classic script whose response was not CORS-same-origin.</summary>
    public bool MutedErrors { get; init; }

    /// <summary>The compile of a classic script, started when its text arrived. Null for every other kind.</summary>
    public PreparedClassicScript? Compile { get; init; }

    /// <summary>The label of an inline classic script in errors.</summary>
    public const string InlineLabel = "<inline>";
}

/// <summary>How the engine runs a collected <c>&lt;script&gt;</c>.</summary>
internal enum LoadedScriptKind
{
    Unknown = 0,
    Classic,
    Module,

    /// <summary><c>type="importmap"</c>: the session merges it into the
    /// document's import map instead of running it.</summary>
    ImportMap,

    /// <summary>The <c>src</c> did not parse or the fetch failed. The engine
    /// fires <c>error</c> at the element where it would have run.</summary>
    Failed,
}

/// <summary>Where HTML "prepare the script element" puts a parser-inserted script.</summary>
internal enum ScriptDisposition
{
    /// <summary>Inline classic scripts, import maps, and external classic scripts with neither <c>async</c> nor
    /// <c>defer</c>: they run in document order while the parser is blocked.</summary>
    None,

    /// <summary>External classic or module scripts with <c>async</c>, and inline modules with <c>async</c>: they
    /// run as soon as they are ready, before <c>load</c>.</summary>
    Async,

    /// <summary>External classic scripts with <c>defer</c> and modules without <c>async</c>: the list of scripts
    /// that run in document order once parsing finishes, before <c>DOMContentLoaded</c>.</summary>
    Defer,
}

internal static partial class ScriptFetcherLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not resolve <script src='{Src}'>")]
    public static partial void CannotResolveScriptSrc(ILogger logger, string src);

    [LoggerMessage(Level = LogLevel.Information, Message = "external script disposition={Disposition} bytes={Bytes}")]
    public static partial void ExternalScriptLoaded(ILogger logger, string disposition, int bytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not resolve <script type=module src='{Src}'>")]
    public static partial void CannotResolveModuleScriptSrc(ILogger logger, string src);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Script fetch failed {Url}: {Error}")]
    public static partial void ScriptFetchFailed(ILogger logger, string url, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Script load failed")]
    public static partial void ScriptLoadFailed(ILogger logger, Exception exception);
}
