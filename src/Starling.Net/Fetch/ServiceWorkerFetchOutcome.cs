// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Net.Http;
using Origin = global::Starling.Url.Origin;

namespace Starling.Net.Fetch;

/// <summary>Service Workers "Handle Fetch" for one request: fires <c>fetch</c> at the
/// service worker that the request goes to, and completes with what its handler decided.
/// Completes with <see cref="ServiceWorkerFetchOutcome.Fallback"/> at once when no
/// service worker handles the request.</summary>
/// <param name="request">The request, with immutable headers.</param>
/// <param name="body">The request body, or null for a request without one.</param>
public delegate Task<ServiceWorkerFetchOutcome> ServiceWorkerFetchHandler(FetchRequest request, ReadOnlyMemory<byte>? body);

/// <summary>What a service worker's <c>fetch</c> handler decided (Service Workers "Handle Fetch").</summary>
public abstract record ServiceWorkerFetchOutcome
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

    /// <summary>Fetch "HTTP fetch" step 5, after a service worker responded: the
    /// response the client gets, or the reason it is a network error.
    /// <paramref name="origin"/> and <paramref name="policy"/> are the client's, for
    /// the cross-origin resource policy check of an opaque response.</summary>
    public static Result<FetchResponse, string> ToClientResponse(FetchRequest request, Respond outcome, Origin origin, EmbedderPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(outcome);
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
            return Fail("the Cross-Origin-Resource-Policy of the service worker's response blocks this client");
        }

        // Fetch "main fetch": a response without URLs takes the request's URL.
        var headers = response.Headers.Clone();
        headers.Guard = HeadersGuard.Immutable;
        return Result<FetchResponse, string>.Ok(new FetchResponse
        {
            Type = response.Type,
            Status = response.Status,
            StatusText = response.StatusText,
            Headers = headers,
            UrlList = response.UrlList.Count == 0 ? [request.ParsedUrl] : response.UrlList,
            Opaque = response.Opaque,
        });
    }

    private static Result<FetchResponse, string> Fail(string message) => Result<FetchResponse, string>.Err(message);
}
