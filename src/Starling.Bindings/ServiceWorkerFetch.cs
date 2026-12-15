// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Hosting.Caches;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;

namespace Starling.Bindings;

/// <summary>A controlled window's request on its way to a service worker: a copy
/// of the request with immutable headers, its body, and the window's client id.</summary>
internal sealed record ServiceWorkerFetchRequest(FetchRequest Request, ReadOnlyMemory<byte>? Body, string ClientId);

/// <summary>What a service worker's <c>fetch</c> handler decided (Service Workers "Handle Fetch").</summary>
internal abstract record ServiceWorkerFetchOutcome
{
    private ServiceWorkerFetchOutcome()
    {
    }

    /// <summary>No handler called <c>respondWith()</c>: the request goes to the network.</summary>
    public sealed record Fallback : ServiceWorkerFetchOutcome;

    /// <summary>The handler canceled the event or its response promise failed.</summary>
    public sealed record NetworkError(string Message) : ServiceWorkerFetchOutcome;

    /// <summary>The response the handler gave, with immutable headers and its whole body.</summary>
    public sealed record Respond(FetchResponse Response, ReadOnlyMemory<byte>? Body) : ServiceWorkerFetchOutcome;
}

/// <summary>The window side of fetch interception.</summary>
internal static class ServiceWorkerFetch
{
    private static readonly Task<ServiceWorkerFetchOutcome> NotControlled = Task.FromResult<ServiceWorkerFetchOutcome>(new ServiceWorkerFetchOutcome.Fallback());

    /// <summary>Starts Service Workers "Handle Fetch" for a request of
    /// <paramref name="realm"/>. Falls back at once when no service worker
    /// controls the window or the request does not go to HTTP(S).</summary>
    public static Task<ServiceWorkerFetchOutcome> Intercept(JsRealm realm, FetchRequest request, ReadOnlyMemory<byte>? body)
    {
        if (ServiceWorkerBinding.ContainerFor(realm) is not { Closed: false, ControllerRecord: { } controller } container
            || (!request.ParsedUrl.IsHttp && !request.ParsedUrl.IsHttps))
        {
            return NotControlled;
        }

        var environment = container.Environment;
        var copy = new ServiceWorkerFetchRequest(CacheItem.CopyOf(request), body?.ToArray(), environment.Id);
        var start = environment.Start();
        return Task.Run(() => environment.Jobs.HandleFetchAsync(controller, start, copy));
    }

    /// <summary>Fetch "HTTP fetch" step 5, after a service worker responded: the
    /// response the window's script gets, or the reason it is a network error.
    /// <paramref name="origin"/> and <paramref name="policy"/> are the window's, for
    /// the cross-origin resource policy check of an opaque response.</summary>
    public static Common.Result<FetchResponse, string> ToWindowResponse(FetchRequest request, ServiceWorkerFetchOutcome.Respond outcome,
        Origin origin, EmbedderPolicy policy)
    {
        var response = outcome.Response;
        if (response.Type == ResponseType.Error)
        {
            return Fail("the service worker responded with Response.error()");
        }

        if (request.Mode != RequestMode.NoCors && response.Type == ResponseType.Opaque)
        {
            return Fail($"the service worker responded with an opaque response to a {request.Mode} request");
        }

        if (request.Redirect != RequestRedirect.Manual && response.Type == ResponseType.OpaqueRedirect)
        {
            return Fail("the service worker responded with an opaque redirect to a request that does not use manual redirects");
        }

        if (request.Redirect != RequestRedirect.Follow && response.UrlList.Count > 1)
        {
            return Fail("the service worker responded with a redirected response to a request that does not follow redirects");
        }

        if (response.Opaque is { } opaque && opaque.UrlList.Count > 0
            && !StarlingHttpClient.AllowsResource(origin, opaque.UrlList[^1], opaque.Headers, policy, opaque.RequestIncludesCredentials))
        {
            return Fail("the Cross-Origin-Resource-Policy of the service worker's response blocks this page");
        }

        // Fetch "main fetch": a response without URLs takes the request's URL.
        var headers = response.Headers.Clone();
        headers.Guard = HeadersGuard.Immutable;
        return Common.Result<FetchResponse, string>.Ok(new FetchResponse
        {
            Type = response.Type,
            Status = response.Status,
            StatusText = response.StatusText,
            Headers = headers,
            UrlList = response.UrlList.Count == 0 ? [request.ParsedUrl] : response.UrlList,
            Opaque = response.Opaque,
        });
    }

    private static Common.Result<FetchResponse, string> Fail(string message) => Common.Result<FetchResponse, string>.Err(message);
}
