using Starling.Js.Modules;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Bindings.Backend;

/// <summary>
/// <see cref="IModuleHost"/> for the Starling backend, backed by the session's
/// <c>ScriptFetcherDelegate</c>. Resolves specifiers through the document's
/// <see cref="ImportMap"/> and fetches module bodies through the same
/// file/data/http path classic scripts use. Mirrors the engine's previous
/// <c>EngineModuleHost</c>; it lives in the backend now so the engine never
/// references the module loader directly.
/// </summary>
/// <remarks>
/// Inline <c>&lt;script type="module"&gt;</c> bodies have no URL of their own,
/// so they register under a synthetic <c>about:inline-N</c> key whose import
/// base is the script's base URL. The entry module's source is primed (so the
/// loader does not re-fetch it). Inline and primed sources complete at once;
/// every other fetch runs on the session's fetch delegate or HTTP client.
/// </remarks>
internal sealed class StarlingModuleHost : IModuleHost
{
    private readonly Func<StarlingUrl> _documentBaseUrl;
    private readonly Func<StarlingUrl, ModuleType, CancellationToken, Task<string?>> _fetch;
    private readonly StarlingHttpClient _http;
    private readonly Func<FetchClient> _client;

    private readonly Dictionary<string, string> _inlineSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StarlingUrl> _inlineBases = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Url, ModuleType Type), Task<string?>> _primed = [];
    private readonly ImportMap _importMap = new();
    private int _inlineCounter;

    public StarlingModuleHost(
        Func<StarlingUrl> documentBaseUrl,
        Func<StarlingUrl, ModuleType, CancellationToken, Task<string?>> fetch,
        StarlingHttpClient http,
        Func<FetchClient> client)
    {
        _documentBaseUrl = documentBaseUrl;
        _fetch = fetch;
        _http = http;
        _client = client;
    }

    /// <summary>Register an inline module body whose imports resolve against
    /// <paramref name="baseUrl"/>, returning its synthetic key.</summary>
    public string RegisterInlineModule(string source, StarlingUrl baseUrl)
    {
        var key = $"about:inline-{_inlineCounter++}";
        _inlineSources[key] = source;
        _inlineBases[key] = baseUrl;
        return key;
    }

    /// <summary>Prime an already-fetched module body so the loader reuses it
    /// instead of re-fetching the entry URL.</summary>
    public void PrimeSource(string resolvedUrl, string source, ModuleType type = ModuleType.JavaScript) =>
        _primed[(resolvedUrl, type)] = Task.FromResult<string?>(source);

    /// <summary>Prime the entry fetch of a module script that is still on the
    /// network, so the loader waits for it instead of fetching the URL again. A
    /// null result means the fetch failed.</summary>
    public void PrimeSource(string resolvedUrl, Task<string?> source) => _primed[(resolvedUrl, ModuleType.JavaScript)] = source;

    /// <summary>Merge the JSON of one <c>&lt;script type="importmap"&gt;</c>
    /// into the document's import map. Throws a <see cref="JsThrow"/> for an
    /// invalid map, which then adds no rules.</summary>
    public void RegisterImportMap(JsRealm realm, string text) => _importMap.Register(realm, text, _documentBaseUrl());

    public string? Resolve(string specifier, string? referrer)
    {
        // A null referrer marks the entry of a module graph: a script's src
        // URL or a synthetic inline key. Neither is a module specifier, so
        // the import map does not apply.
        if (referrer is null)
        {
            if (_inlineSources.ContainsKey(specifier))
            {
                return specifier;
            }

            var entry = UrlParser.Parse(specifier, _documentBaseUrl());
            return entry.IsOk ? entry.Value.ToString() : null;
        }

        StarlingUrl baseUrl;
        if (_inlineBases.TryGetValue(referrer, out var inlineBase))
        {
            baseUrl = inlineBase;
        }
        else
        {
            var parsedReferrer = UrlParser.Parse(referrer);
            baseUrl = parsedReferrer.IsOk ? parsedReferrer.Value : _documentBaseUrl();
        }

        return _importMap.Resolve(specifier, baseUrl)?.ToString();
    }

    public Task<string?> FetchSourceAsync(string resolvedUrl, ModuleType type, CancellationToken cancellationToken)
    {
        if (type == ModuleType.JavaScript && _inlineSources.TryGetValue(resolvedUrl, out var inline))
        {
            return Task.FromResult<string?>(inline);
        }

        if (_primed.TryGetValue((resolvedUrl, type), out var primed))
        {
            return primed;
        }

        var parsed = UrlParser.Parse(resolvedUrl);
        return parsed.IsErr ? Task.FromResult<string?>(null) : _fetch(parsed.Value, type, cancellationToken);
    }

    /// <summary>Reads the module's bytes over the same schemes as
    /// <see cref="FetchSourceAsync"/> without decoding them, because the text
    /// fetch delegate cannot return bytes that are not valid text.</summary>
    public async Task<byte[]?> FetchBytesAsync(string resolvedUrl, CancellationToken cancellationToken)
    {
        var parsed = UrlParser.Parse(resolvedUrl);
        if (parsed.IsErr)
        {
            return null;
        }

        // HTML "fetch a single module script" uses cors mode. A bytes module has
        // no fetch destination of its own, so connect-src governs it. The fetch
        // follows redirects and checks every hop.
        var fetched = await GuardedFetch.FetchSubresourceAsync(() => _http, parsed.Value, _client(), CorsSettings.Anonymous, "*/*",
            RequestMetadata.ScriptApi(RequestDestination.Empty), RequestCache.Default, cancellationToken).ConfigureAwait(false);
        return fetched.IsOk ? fetched.Value.Bytes : null;
    }
}
