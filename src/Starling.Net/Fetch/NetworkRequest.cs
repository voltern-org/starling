// SPDX-License-Identifier: Apache-2.0
using Starling.Net.Csp;
using Starling.Net.Http;
using Origin = global::Starling.Url.Origin;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net.Fetch;

/// <summary>
/// A request as the Fetch Standard's fetch algorithm takes it (§2.2.5), after
/// the script API has validated it. <see cref="StarlingHttpClient.FetchAsync"/>
/// copies what it changes, so one value can be fetched again.
/// </summary>
public sealed record NetworkRequest
{
    /// <summary>A normalized method that is not forbidden.</summary>
    public required string Method { get; init; }

    public required StarlingUrl Url { get; init; }

    public ResourceTimingTarget Timing { get; init; }

    internal ResourcePreloads? Preloads { get; init; }

    /// <summary>The blob URL entry resolved when the script parsed a
    /// <c>blob:</c> URL, or null to resolve it from the client's store.</summary>
    public required BlobUrlEntry? BlobUrlEntry { get; init; }

    /// <summary>The author's headers. They contain no forbidden request-header.</summary>
    public required HttpHeaders Headers { get; init; }

    /// <summary>The body bytes, or null for a request without a body.</summary>
    public required ReadOnlyMemory<byte>? Body { get; init; }

    /// <summary>The origin of the request's client.</summary>
    public required Origin Origin { get; init; }

    /// <summary>The URL the request names as its referrer, or null for no referrer.</summary>
    public required StarlingUrl? Referrer { get; init; }

    public required ReferrerPolicy ReferrerPolicy { get; init; }

    public required RequestMode Mode { get; init; }

    public EmbedderPolicy EmbedderPolicy { get; init; }

    /// <summary>The only site a navigation may reach, or null for any site. A first URL or redirect
    /// location of another site fails with <see cref="FetchFailureKind.OutsideSite"/> before any request to
    /// it.</summary>
    public Site? TopLevelSite { get; init; }

    /// <summary>What started the request, which the Fetch Metadata headers report.</summary>
    public required RequestTrigger Trigger { get; init; }

    public required RequestCredentials Credentials { get; init; }

    public required RequestRedirect Redirect { get; init; }

    public required RequestCache Cache { get; init; }

    /// <summary>Subresource Integrity metadata; empty for none.</summary>
    public required string Integrity { get; init; }

    /// <summary>The unsafe-request flag: set by <c>fetch()</c> and
    /// <c>XMLHttpRequest</c>, which may need a CORS preflight.</summary>
    public required bool UnsafeRequest { get; init; }

    /// <summary>Require HTTPS on the first request and every redirect.</summary>
    public required bool HttpsOnly { get; init; }

    public required bool Keepalive { get; init; }

    /// <summary>The destination, nonce and parser metadata the Content Security Policy checks read.</summary>
    public required RequestMetadata Metadata { get; init; }

    /// <summary>The CSP list of the request's policy container. Every hop,
    /// redirects included, is checked against it before it reaches the network.</summary>
    public required CspList Csp { get; init; }

    /// <summary>The local file guard of the request's client. A request for a
    /// <c>file:</c> URL reads through it.</summary>
    public required LocalFileGuard LocalFiles { get; init; }

    /// <summary>Asks a service worker for the response before the first HTTP(S) hop
    /// goes to the network, or null when no service worker sees the request.</summary>
    public required ServiceWorkerFetchHandler? ServiceWorker { get; init; }
}

/// <summary>What started a request. Fetch Metadata reports it in
/// <c>Sec-Fetch-Site</c> and, for a navigation, <c>Sec-Fetch-User</c>.</summary>
public enum RequestTrigger
{
    Unset = 0,

    /// <summary>A document or worker, without a user activation.</summary>
    Page,

    /// <summary>A document, during a user activation such as a click on a link.</summary>
    PageUserActivation,

    /// <summary>The user, through the host rather than a page, as by typing an address.</summary>
    Host,

    /// <summary>A navigation the user first made through the host, repeated without a user activation, as when
    /// a page reloads itself after the user typed its address. It has no initiator, like <see cref="Host"/>,
    /// but sends no <c>Sec-Fetch-User</c>.</summary>
    HostWithoutActivation,
}

/// <summary>Why a fetch returned a network error.</summary>
public enum FetchFailureKind
{
    /// <summary>The transport failed: DNS, connection, TLS, protocol or timeout.</summary>
    Transport,

    /// <summary>A fetch rule refused the request or response: mode, CORS,
    /// redirect or integrity. Trying again gives the same result.</summary>
    Blocked,

    /// <summary>A <c>file:</c> URL could not be read. The local file guard has
    /// already logged a refusal, and the reason is not repeated, because a
    /// read error names the file's real path. Trying again gives the same result.</summary>
    LocalFile,

    /// <summary>The URL or a redirect location is outside the request's
    /// <see cref="NetworkRequest.TopLevelSite"/>.</summary>
    OutsideSite,
}

/// <summary>A network error and the reason a user agent would log for it.</summary>
public sealed record FetchFailure(FetchFailureKind Kind, string Message)
{
    /// <summary>For <see cref="FetchFailureKind.OutsideSite"/> at an HTTP(S) URL, the navigation that another
    /// process bound to that URL's site could make instead. Null otherwise.</summary>
    public CrossSiteNavigation? Handoff { get; init; }
}

/// <summary>A top-level navigation refused at another site, for the host to start elsewhere. Apart from
/// <see cref="Form"/>, it carries nothing of the page or frame that started it beyond the URL it chose.</summary>
/// <param name="Url">The HTTP(S) URL the navigation reached: its first URL or a redirect location.</param>
/// <param name="Method">The method at that URL, <c>GET</c> or <c>POST</c>. Loading the URL of a POST with GET would be
/// another request.</param>
public sealed record CrossSiteNavigation(string Url, string Method)
{
    /// <summary>For a POST that a page started and the session refused before any request, the request to send
    /// instead. Null for a GET, for a POST refused at a redirect, whose body the session does not keep, and for a
    /// submitter with an opaque origin, which another session cannot name.</summary>
    public CrossSiteForm? Form { get; init; }
}

/// <summary>A form POST to send in a session bound to its URL's site. It holds what the destination would receive from
/// the page that submitted it: the body, the initiator's origin and the referrer its policy allows there.</summary>
public sealed record CrossSiteForm
{
    public required ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>The body's <c>Content-Type</c>, including any multipart boundary.</summary>
    public required string ContentType { get; init; }

    /// <summary>The serialized tuple origin of the document that submitted the form, as the <c>Origin</c> header.</summary>
    public required string Origin { get; init; }

    /// <summary>The referrer that the submitter's policy allows at the form's URL, or null for none. A redirect at the
    /// destination applies <see cref="ReferrerPolicy"/> to it again.</summary>
    public required string? Referrer { get; init; }

    public required ReferrerPolicy ReferrerPolicy { get; init; }

    /// <summary>True when the user started the submission, which the Fetch Metadata headers report.</summary>
    public required bool UserActivation { get; init; }
}

/// <summary>The internal body of an opaque response, which script never reads.</summary>
public abstract record OpaqueBody
{
    private OpaqueBody()
    {
    }

    /// <summary>The internal response has a null body, as for <c>HEAD</c> or a null body status.</summary>
    public sealed record None : OpaqueBody;

    /// <summary>The whole internal body.</summary>
    public sealed record Buffered(ReadOnlyMemory<byte> Bytes) : OpaqueBody;

    /// <summary>The fetch did not keep the body: it was larger than the limit, did not
    /// arrive in time, failed or was aborted, or the caller read it as a stream.</summary>
    public sealed record NotKept : OpaqueBody;
}

/// <summary>What an opaque filtered response hides from script but Fetch and the
/// Cache API still use: the internal response's status, header list, URL list,
/// "request-includes-credentials" and body. <see cref="Body"/> completes once the
/// fetch has read the whole internal body or dropped it; it never faults.</summary>
public sealed record OpaqueResponseInternals(int Status, HttpHeaders Headers, IReadOnlyList<StarlingUrl> UrlList, bool RequestIncludesCredentials,
    Task<OpaqueBody> Body);

/// <summary>
/// A filtered response (Fetch Standard §2.2.6). Headers are already filtered
/// for <see cref="Type"/>. The caller disposes the response, which closes the
/// body and its connection.
/// </summary>
public sealed class NetworkResponse : IAsyncDisposable
{
    private ResourceTimingTransfer? _timing;
    private readonly IAsyncDisposable? _owner;
    private int _disposed;

    internal NetworkResponse(ResponseType type, int status, string statusText, HttpHeaders headers,
        IReadOnlyList<StarlingUrl> urlList, Stream? body, IAsyncDisposable? owner, OpaqueResponseInternals? opaque)
    {
        Opaque = opaque;
        Type = type;
        Status = status;
        StatusText = statusText;
        Headers = headers;
        UrlList = urlList;
        Body = body;
        _owner = owner;
    }

    public ResponseType Type { get; }

    /// <summary>The hidden internal response of an opaque response; null for every other type.</summary>
    public OpaqueResponseInternals? Opaque { get; }

    public int Status { get; }

    public string StatusText { get; }

    public HttpHeaders Headers { get; }

    /// <summary>Every URL the request visited, in order. Empty for an opaque response.</summary>
    public IReadOnlyList<StarlingUrl> UrlList { get; }

    /// <summary>The body as it arrives, or null for a null body.</summary>
    public Stream? Body { get; }

    /// <summary>The last URL of <see cref="UrlList"/>, or null when it is empty.</summary>
    public StarlingUrl? Url => UrlList.Count == 0 ? null : UrlList[^1];

    public bool Redirected => UrlList.Count > 1;

    internal void Track(ResourceTimingTransfer timing) => _timing = timing;

    /// <summary>Records the last byte of the body. The consumer reports
    /// the decoded byte count once, before exposing completion to script.</summary>
    public void CompleteTiming(long decodedBodySize)
        => Interlocked.Exchange(ref _timing, null)?.Complete(decodedBodySize);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CompleteTiming(0);

        if (Body is not null)
        {
            await Body.DisposeAsync().ConfigureAwait(false);
        }

        if (_owner is not null)
        {
            await _owner.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>A buffered subresource response from
/// <see cref="StarlingHttpClient.FetchSubresourceAsync"/>.</summary>
/// <param name="Type">Opaque for a no-cors response from another origin. The
/// other values mean the response is CORS-same-origin.</param>
/// <param name="Status">The HTTP status, also for an opaque response.</param>
/// <param name="ContentType">The <c>Content-Type</c> value, or null when absent or opaque.</param>
/// <param name="Body">The body bytes.</param>
/// <param name="Url">The last URL after redirects, also for an opaque response.</param>
public sealed record SubresourceResponse(ResponseType Type, int Status, string? ContentType, byte[] Body, StarlingUrl Url)
{
    public required HttpHeaders Headers { get; init; }
    internal bool PublicImage { get; init; }
}

/// <summary>A buffered document response from
/// <see cref="StarlingHttpClient.FetchDocumentAsync"/>.</summary>
/// <param name="Status">The HTTP status. A document displays whatever its status.</param>
/// <param name="Headers">The response headers, without <c>Set-Cookie</c>.</param>
/// <param name="Body">The body bytes.</param>
/// <param name="Url">The last URL after redirects. The document takes its origin from it.</param>
public sealed record DocumentResponse(int Status, HttpHeaders Headers, byte[] Body, StarlingUrl Url)
{
    /// <summary>The <c>Referer</c> value the last request sent, or null when it sent none.
    /// The document reports it as <c>document.referrer</c>.</summary>
    public required string? Referrer { get; init; }

    /// <summary>The method of the request that produced the response, after any redirect changed it.</summary>
    public required string Method { get; init; }

    public required DocumentFetchTiming Timing { get; init; }

    /// <summary>The security of the connection that carried the response. Null for a <c>blob:</c> URL.</summary>
    public required ConnectionSecurity? Security { get; init; }
}
