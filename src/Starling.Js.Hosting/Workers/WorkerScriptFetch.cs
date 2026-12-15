// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using Starling.Common;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Js.Hosting.Workers;

/// <summary>A worker script body after a successful fetch. <see cref="Url"/>
/// is the response URL, after redirects. <see cref="Policies"/> are the
/// policies of the response's CSP headers, empty for a response without
/// headers.</summary>
public sealed record WorkerScript(StarlingUrl Url, string Source, ImmutableArray<ContentSecurityPolicy> Policies)
{
    public EmbedderPolicy EmbedderPolicy { get; init; }
}

/// <summary>Which of the HTML §10.2.x worker fetch algorithms applies.</summary>
public enum WorkerScriptKind
{
    Unknown = 0,

    /// <summary>"Fetch a classic worker script": same-origin, and the MIME
    /// check applies to HTTP(S) responses only.</summary>
    ClassicWorker,

    /// <summary>The top-level script of a module worker: same-origin, and
    /// every response must have a JavaScript MIME type.</summary>
    ModuleWorker,

    /// <summary>"Fetch a classic worker-imported script" for
    /// <c>importScripts()</c>: any origin, and every response must have a
    /// JavaScript MIME type.</summary>
    ImportedScript,

    /// <summary>A module that a module worker imports: CORS, and every
    /// response must have a JavaScript MIME type.</summary>
    ImportedModule,

    /// <summary>A JSON module that a module worker imports: CORS, the
    /// <c>json</c> destination, and every response must have a JSON MIME type.</summary>
    ImportedJsonModule,
}

/// <summary>
/// Fetches worker scripts with the request mode and MIME type rules of HTML
/// §10.2.x. A failure is a network error, described by its message.
/// </summary>
public static class WorkerScriptFetch
{
    private const int MaxRedirects = 20;

    /// <summary>The largest script body, in bytes. A longer body is a network
    /// error.</summary>
    public const int MaxScriptBytes = 64 * 1024 * 1024;

    // MIME Sniffing §4.6: the JavaScript MIME type essences.
    private static readonly FrozenSet<string> JavaScriptEssences = new[]
    {
        "application/ecmascript", "application/javascript", "application/x-ecmascript", "application/x-javascript",
        "text/ecmascript", "text/javascript", "text/javascript1.0", "text/javascript1.1", "text/javascript1.2",
        "text/javascript1.3", "text/javascript1.4", "text/javascript1.5", "text/jscript", "text/livescript",
        "text/x-ecmascript", "text/x-javascript",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>For a <c>blob:</c> URL,
    /// <paramref name="blob"/> is the entry it resolved to when it was
    /// parsed, or null when it resolved to none. <paramref name="cache"/> is the
    /// cache mode of each HTTP(S) request that reaches the network. Cancellation throws
    /// <see cref="OperationCanceledException"/>.</summary>
    public static async Task<Result<WorkerScript, string>> FetchAsync(
        StarlingHttpClient http, StarlingUrl url, BlobUrlEntry? blob, FetchClient client, WorkerScriptKind kind, RequestCache cache,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(client);
        var clientOrigin = client.Origin;
        var csp = client.Csp;
        if (kind == WorkerScriptKind.Unknown)
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        // [CSP] a worker's own script is governed by worker-src, a script it imports by script-src-elem.
        var metadata = RequestMetadata.ScriptApi(kind switch
        {
            WorkerScriptKind.ClassicWorker or WorkerScriptKind.ModuleWorker => RequestDestination.Worker,
            WorkerScriptKind.ImportedJsonModule => RequestDestination.Json,
            _ => RequestDestination.Script,
        });
        if (kind == WorkerScriptKind.ImportedScript && (url.IsHttp || url.IsHttps))
        {
            var imported = await GuardedFetch.FetchSubresourceAsync(() => http, url, client, CorsSettings.NoCors, "*/*", metadata, cache, ct).ConfigureAwait(false);
            return imported.IsErr ? Fail(imported.Error)
                : Checked(imported.Value.Url, imported.Value.ContentType, imported.Value.Bytes, kind, null);
        }

        if (csp.BlocksRequest(metadata, "", url, url, 0))
        {
            return Fail(CspList.BlockedMessage);
        }

        if (url.IsData)
        {
            return DataUrl.TryDecode(url, out var payload)
                ? Checked(url, payload.MediaType, payload.Bytes, kind, null)
                : Fail($"Invalid data URL: {url}");
        }

        if (url.IsBlob)
        {
            return FromBlob(url, blob, clientOrigin, kind);
        }

        // A worker script fetch is same-origin or CORS, and no client origin
        // matches a file: response, so only the guard's directory grant reads one.
        if (url.IsFile)
        {
            var file = await client.LocalFiles.ReadAsync(url, MaxScriptBytes, ct).ConfigureAwait(false);
            return file.IsErr
                ? Fail($"{url} could not be read as a worker script")
                : Checked(url, LocalFileGuard.ContentTypeOf(url), file.Value, kind, null);
        }

        if (!url.IsHttp && !url.IsHttps)
        {
            return Fail($"Unsupported URL scheme: {url.Scheme}");
        }

        var served = await HttpScriptAsync(http, url, client, kind, metadata, cache, ct).ConfigureAwait(false);
        return served.IsErr ? Fail(served.Error) : Checked(served.Value.Url, served.Value.ContentType, served.Value.Bytes, kind, served.Value.Headers);
    }

    private static async Task<Result<ServedScript, string>> NetworkAsync(
        StarlingHttpClient http, StarlingUrl url, FetchClient client, WorkerScriptKind kind, RequestMetadata metadata, RequestCache cache,
        CancellationToken ct)
    {
        static Result<ServedScript, string> Fail(string message) => Result<ServedScript, string>.Err(message);

        var csp = client.Csp;
        var clientOrigin = client.Origin;
        var current = url;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (hop > 0 && csp.BlocksRequest(metadata, "", url, current, hop))
            {
                return Fail(CspList.BlockedMessage);
            }

            if (kind is WorkerScriptKind.ClassicWorker or WorkerScriptKind.ModuleWorker
                && Origin.Of(current) != clientOrigin)
            {
                return Fail($"{current} is not same-origin with {clientOrigin}");
            }

            var headers = new HttpHeaders();
            SetCacheMode(headers, cache);
            var result = await http.SendLimitedAsync(HttpRequest.Get(current, headers), MaxScriptBytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result.IsErr)
            {
                return Fail($"Network error {result.Error} for {current}");
            }

            var response = result.Value;
            if (response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Get("location") is { } location)
            {
                var next = UrlParser.Parse(location, current);
                if (next.IsErr || (!next.Value.IsHttp && !next.Value.IsHttps))
                {
                    return Fail($"Invalid redirect from {current}");
                }

                current = next.Value;
                continue;
            }

            if (response.StatusCode is < 200 or > 299)
            {
                return Fail($"HTTP {response.StatusCode} for {current}");
            }

            if (kind is WorkerScriptKind.ImportedModule or WorkerScriptKind.ImportedJsonModule && !CorsAllows(response.Headers, Origin.Of(current), clientOrigin))
            {
                return Fail($"{current} is cross-origin and its response does not allow {clientOrigin}");
            }

            return Result<ServedScript, string>.Ok(new ServedScript(current, response.Headers.Get("content-type"), response.Body.ToArray(), response.Headers));
        }

        return Fail($"Too many redirects for {url}");
    }

    // [Fetch] HTTP-network-or-cache fetch: Starling has no HTTP cache, so a cache mode reaches the network only as headers.
    internal static void SetCacheMode(HttpHeaders headers, RequestCache cache)
    {
        if (cache == RequestCache.NoCache)
        {
            headers.Set("Cache-Control", "max-age=0");
        }
        else if (cache != RequestCache.Default)
        {
            throw new ArgumentOutOfRangeException(nameof(cache), cache, "A worker script fetch uses default or no-cache.");
        }
    }

    private sealed record ServedScript(StarlingUrl Url, string? ContentType, byte[] Bytes, HttpHeaders Headers);

    private static async Task<Result<ServedScript, string>> HttpScriptAsync(
        StarlingHttpClient http, StarlingUrl url, FetchClient client, WorkerScriptKind kind, RequestMetadata metadata, RequestCache cache,
        CancellationToken ct)
    {
        if (client.ServiceWorker is not { } serviceWorker)
        {
            return await NetworkAsync(http, url, client, kind, metadata, cache, ct).ConfigureAwait(false);
        }

        var headers = new HttpHeaders();
        headers.Set("Accept", "*/*");
        headers.Guard = HeadersGuard.Immutable;
        var request = new FetchRequest
        {
            Method = "GET",
            ParsedUrl = url,
            Headers = headers,
            ReferrerValue = client.Url is { IsHttp: true } or { IsHttps: true } ? new RequestReferrer.Url(client.Url) : new RequestReferrer.NoReferrer(),
            ReferrerPolicy = client.ReferrerPolicy.Value,
            Mode = kind is WorkerScriptKind.ClassicWorker or WorkerScriptKind.ModuleWorker ? RequestMode.SameOrigin : RequestMode.Cors,
            Destination = metadata.Destination,
            Credentials = RequestCredentials.SameOrigin,
            Cache = RequestCache.Default,
            Redirect = RequestRedirect.Follow,
            Integrity = "",
            Keepalive = false,
        };
        var outcome = await ServiceWorkerFetchOutcome.ReceiveAsync(serviceWorker(request, null), ct).ConfigureAwait(false);
        if (outcome is ServiceWorkerFetchOutcome.Race race)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var network = NetworkAsync(http, url, client, kind, metadata, cache, stop.Token);
            try
            {
                outcome = await race.SelectAsync(network, static result => result.IsOk, ct).ConfigureAwait(false);
                if (outcome is ServiceWorkerFetchOutcome.Fallback)
                {
                    return await network.ConfigureAwait(false);
                }
            }
            finally
            {
                stop.Cancel();
            }
        }

        switch (outcome)
        {
            case ServiceWorkerFetchOutcome.Fallback:
                return await NetworkAsync(http, url, client, kind, metadata, cache, ct).ConfigureAwait(false);
            case ServiceWorkerFetchOutcome.NetworkError error:
                return Result<ServedScript, string>.Err($"The service worker failed the request for {url}: {error.Message}");
        }

        var respond = (ServiceWorkerFetchOutcome.Respond)outcome;
        await using var body = respond.Body;
        var served = ServiceWorkerFetchOutcome.ToClientResponse(request, respond, client.Origin, client.EmbedderPolicy);
        if (served.IsErr)
        {
            return Result<ServedScript, string>.Err($"The service worker's response for {url} cannot be used: {served.Error}");
        }

        var response = served.Value;
        if (response.Status is < 200 or > 299)
        {
            return Result<ServedScript, string>.Err($"HTTP {response.Status} for {url}");
        }

        try
        {
            var bytes = await respond.ReadBodyAsync(MaxScriptBytes, ct).ConfigureAwait(false);
            return bytes is null
                ? Result<ServedScript, string>.Err($"The script at {url} exceeds {MaxScriptBytes} bytes.")
                : Result<ServedScript, string>.Ok(new ServedScript(response.UrlList[^1], response.Headers.GetFirst("Content-Type"), bytes, response.Headers));
        }
        catch (IOException ex)
        {
            return Result<ServedScript, string>.Err(ex.Message);
        }
    }

    /// <summary>MIME Sniffing §4.6: whether the essence of a
    /// <c>Content-Type</c> value is a JavaScript MIME type.</summary>
    public static bool IsJavaScriptMimeType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return false;
        }

        var semicolon = contentType.IndexOf(';', StringComparison.Ordinal);
        var essence = (semicolon < 0 ? contentType : contentType[..semicolon]).Trim(' ', '\t', '\r', '\n');
        return JavaScriptEssences.Contains(essence);
    }

    // Fetch §4.3 "scheme fetch" reads a blob URL from its entry. Only a
    // no-cors request, as importScripts() makes, may read another origin's blob.
    private static Result<WorkerScript, string> FromBlob(StarlingUrl url, BlobUrlEntry? blob, Origin clientOrigin, WorkerScriptKind kind)
    {
        if (blob is null)
        {
            return Fail($"{url} names no blob");
        }

        if (kind != WorkerScriptKind.ImportedScript && blob.Origin != clientOrigin)
        {
            return Fail($"{url} is not same-origin with {clientOrigin}");
        }

        return Checked(url, blob.Blob.Type, blob.Blob.Bytes.ToArray(), kind, null);
    }

    private static Result<WorkerScript, string> Checked(
        StarlingUrl url, string? contentType, byte[] body, WorkerScriptKind kind, HttpHeaders? headers)
    {
        // HTML "fetch a classic worker script" exempts responses of other
        // schemes from the MIME check for web compatibility.
        if (kind == WorkerScriptKind.ImportedJsonModule)
        {
            if (contentType is null || MimeTypeRecord.Parse(contentType) is not { } type || !MimeSniffing.IsJson(type))
            {
                return Fail($"{url} has the MIME type '{contentType}', which is not a JSON MIME type");
            }
        }
        else if ((kind != WorkerScriptKind.ClassicWorker || headers is not null) && !IsJavaScriptMimeType(contentType))
        {
            return Fail($"{url} has the MIME type '{contentType}', which is not a JavaScript MIME type");
        }

        return Result<WorkerScript, string>.Ok(new WorkerScript(url, Utf8Decode(body), headers is null ? [] : CspList.PoliciesOf(headers))
        {
            EmbedderPolicy = headers is null ? EmbedderPolicy.UnsafeNone : EmbedderPolicies.FromResponse(headers),
        });
    }

    // Encoding §6 "UTF-8 decode": a leading byte order mark is dropped.
    internal static string Utf8Decode(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            span = span[3..];
        }

        return Encoding.UTF8.GetString(span);
    }

    // Fetch §4.9 CORS check: the response allows the request origin. The
    // header names the origin by its serialization.
    private static bool CorsAllows(HttpHeaders headers, Origin responseOrigin, Origin clientOrigin) =>
        responseOrigin == clientOrigin
        || headers.Get("access-control-allow-origin") is { } allowed && (allowed == "*" || allowed == clientOrigin.Serialize());

    private static Result<WorkerScript, string> Fail(string message) => Result<WorkerScript, string>.Err(message);
}
