// SPDX-License-Identifier: Apache-2.0
using Starling.Common;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net.Http;

/// <summary>A body that cannot be read as the requested type.</summary>
public sealed class FetchBodyException : InvalidOperationException
{
    public FetchBodyException() { }
    public FetchBodyException(string message) : base(message) { }
    public FetchBodyException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>A request's referrer: no referrer, the client, or a URL.</summary>
public abstract record RequestReferrer
{
    private RequestReferrer()
    {
    }

    public sealed record NoReferrer : RequestReferrer;

    /// <summary>The document that makes the request.</summary>
    public sealed record Client : RequestReferrer;

    public sealed record Url(StarlingUrl Value) : RequestReferrer;
}

/// <summary>
/// The request of a script <c>Request</c> object (Fetch Standard §5.4) without
/// its body and signal, which belong to the script realm.
/// </summary>
public sealed class FetchRequest
{
    /// <summary>A normalized method that is not forbidden.</summary>
    public required string Method { get; init; }

    public required StarlingUrl ParsedUrl { get; init; }

    /// <summary>The headers, with the guard of the <c>Request</c> object.</summary>
    public required HttpHeaders Headers { get; init; }

    public required RequestReferrer ReferrerValue { get; init; }

    public required ReferrerPolicy ReferrerPolicy { get; init; }

    public required RequestMode Mode { get; init; }

    /// <summary>What the response is for: <see cref="RequestDestination.Empty"/> for
    /// <c>fetch()</c> and XHR, or the element or navigation that asked for it.</summary>
    public required RequestDestination Destination { get; init; }

    public required RequestCredentials Credentials { get; init; }

    public required RequestCache Cache { get; init; }

    public required RequestRedirect Redirect { get; init; }

    /// <summary>Subresource Integrity metadata; empty for none.</summary>
    public required string Integrity { get; init; }

    public required bool Keepalive { get; init; }

    /// <summary>Only the original navigation can start a preload. Script and cache copies omit it.</summary>
    public Func<string, Task<Result<NetworkResponse, FetchFailure>>>? StartNavigationPreload { get; internal init; }

    public string Url => ParsedUrl.ToString();

    /// <summary>The <c>referrer</c> getter: empty for no referrer.</summary>
    public string Referrer => ReferrerValue switch
    {
        RequestReferrer.NoReferrer => "",
        RequestReferrer.Url url => url.Value.ToString(),
        _ => "about:client",
    };

    /// <summary>Script requests are never navigations.</summary>
    public bool IsReloadNavigation => false;

    /// <summary>Script requests are never navigations.</summary>
    public bool IsHistoryNavigation => false;
}

/// <summary>
/// The response of a script <c>Response</c> object (Fetch Standard §5.5)
/// without its body, which belongs to the script realm.
/// </summary>
public sealed class FetchResponse
{
    public required ResponseType Type { get; init; }

    public required int Status { get; init; }

    public required string StatusText { get; init; }

    /// <summary>The headers, with the guard of the <c>Response</c> object.</summary>
    public required HttpHeaders Headers { get; init; }

    /// <summary>Every URL of the response; empty for a constructed response.</summary>
    public required IReadOnlyList<StarlingUrl> UrlList { get; init; }

    /// <summary>The hidden internal response of an opaque response; null for every
    /// other type. Script never reads it.</summary>
    public required OpaqueResponseInternals? Opaque { get; init; }

    /// <summary>The <c>url</c> getter: the last URL without its fragment.</summary>
    public string Url => UrlList.Count == 0 ? "" : (UrlList[^1] with { Fragment = null }).ToString();

    public bool Redirected => UrlList.Count > 1;

    public bool Ok => Status is >= 200 and <= 299;
}
