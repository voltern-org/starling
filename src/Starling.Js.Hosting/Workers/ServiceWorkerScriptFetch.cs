// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Js.Hosting.Workers;

/// <summary>Which error a failed service worker script fetch rejects the job promise with.</summary>
public enum ServiceWorkerFetchError
{
    Unknown = 0,

    /// <summary>A network error or a response that is not ok: <c>TypeError</c>.</summary>
    Network,

    /// <summary>A bad MIME type or a scope outside the maximum scope: <c>SecurityError</c>.</summary>
    Security,
}

/// <summary>Why a service worker script fetch failed.</summary>
public sealed record ServiceWorkerFetchFailure(ServiceWorkerFetchError Error, string Message);

/// <summary>Fetches the main script of a service worker (Service Workers
/// "Update" steps "perform the fetch hook").</summary>
public static class ServiceWorkerScriptFetch
{
    /// <summary>Fetch <paramref name="scriptUrl"/> for a registration of
    /// <paramref name="scopeUrl"/>. The request carries <c>Service-Worker: script</c>,
    /// and a redirect is a network error. The response must have a JavaScript
    /// MIME type, and the scope must be inside the maximum scope, which
    /// <c>Service-Worker-Allowed</c> can widen. <paramref name="cache"/> is the request's cache mode.</summary>
    public static async Task<Result<WorkerScript, ServiceWorkerFetchFailure>> FetchAsync(
        StarlingHttpClient http, StarlingUrl scriptUrl, StarlingUrl scopeUrl, CspList csp, RequestCache cache, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(scriptUrl);
        ArgumentNullException.ThrowIfNull(scopeUrl);
        ArgumentNullException.ThrowIfNull(csp);

        // [CSP] worker-src governs the serviceworker destination.
        if (csp.BlocksRequest(RequestMetadata.ScriptApi(RequestDestination.Worker), "", scriptUrl, scriptUrl, 0))
        {
            return Fail(ServiceWorkerFetchError.Network, CspList.BlockedMessage);
        }

        var headers = new HttpHeaders();
        headers.Set("Service-Worker", "script");
        WorkerScriptFetch.SetCacheMode(headers, cache);
        var result = await http.SendAsync(HttpRequest.Get(scriptUrl, headers), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (result.IsErr)
        {
            return Fail(ServiceWorkerFetchError.Network, $"Network error {result.Error} for {scriptUrl}");
        }

        var response = result.Value;
        if (response.StatusCode is < 200 or > 299)
        {
            return Fail(ServiceWorkerFetchError.Network, $"HTTP {response.StatusCode} for {scriptUrl}");
        }

        if (response.Body.Length > WorkerScriptFetch.MaxScriptBytes)
        {
            return Fail(ServiceWorkerFetchError.Network, $"{scriptUrl} is longer than {WorkerScriptFetch.MaxScriptBytes} bytes");
        }

        var contentType = response.Headers.Get("content-type");
        if (!WorkerScriptFetch.IsJavaScriptMimeType(contentType))
        {
            return Fail(ServiceWorkerFetchError.Security, $"{scriptUrl} has the MIME type '{contentType}', which is not a JavaScript MIME type");
        }

        // The default maximum scope is the script's directory.
        string? maxScope = null;
        var allowed = response.Headers.Get("service-worker-allowed");
        var parsedMax = UrlParser.Parse(allowed ?? "./", scriptUrl);
        if (parsedMax.IsErr)
        {
            return Fail(ServiceWorkerFetchError.Network, $"Service-Worker-Allowed '{allowed}' is not a URL");
        }

        if (Origin.Of(parsedMax.Value) == Origin.Of(scriptUrl))
        {
            maxScope = parsedMax.Value.Path;
        }

        if (maxScope is null || !scopeUrl.Path.StartsWith(maxScope, StringComparison.Ordinal))
        {
            return Fail(ServiceWorkerFetchError.Security,
                $"The scope {scopeUrl} is not inside the maximum scope '{maxScope}'. Use Service-Worker-Allowed to allow it.");
        }

        return Result<WorkerScript, ServiceWorkerFetchFailure>.Ok(
            new WorkerScript(scriptUrl, WorkerScriptFetch.Utf8Decode(response.Body.ToArray()), CspList.PoliciesOf(response.Headers))
            {
                MutedErrors = false,
            });
    }

    /// <summary>Service Workers "Update": true when a script in <paramref name="worker"/>'s
    /// script resource maps, from <c>importScripts()</c> or a module import, has changed. A
    /// script that no longer loads counts as changed, so the new worker's install reports the failure.
    /// <paramref name="cache"/> is the cache mode of each request.</summary>
    public static async Task<bool> ImportsChangedAsync(StarlingHttpClient http, ServiceWorkerRecord worker, RequestCache cache, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(worker);
        foreach (var (url, stored) in worker.ImportedScripts.Concat(worker.ModuleScripts))
        {
            var parsed = UrlParser.Parse(url);
            if (parsed.IsErr)
            {
                return true;
            }

            var headers = new HttpHeaders();
            WorkerScriptFetch.SetCacheMode(headers, cache);
            var result = await http.SendAsync(HttpRequest.Get(parsed.Value, headers), ct).ConfigureAwait(false);
            if (result.IsErr || result.Value.StatusCode is < 200 or > 299
                || !string.Equals(WorkerScriptFetch.Utf8Decode(result.Value.Body.ToArray()), stored, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static Result<WorkerScript, ServiceWorkerFetchFailure> Fail(ServiceWorkerFetchError error, string message) =>
        Result<WorkerScript, ServiceWorkerFetchFailure>.Err(new ServiceWorkerFetchFailure(error, message));
}
