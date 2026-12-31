// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;
using Origin = global::Starling.Url.Origin;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net;

internal static partial class StarlingHttpClientLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Fetch of {Url} blocked: {Reason}")]
    public static partial void RequestBlocked(ILogger logger, string url, string reason);
}

public sealed partial class StarlingHttpClient
{
    private const int MaxRedirects = 20;
    private const int DefaultPreflightMaxAgeSeconds = 5;

    private CorsPreflightCache? _preflightCache;

    private CorsPreflightCache PreflightCache =>
        LazyInitializer.EnsureInitialized(ref _preflightCache, () => new CorsPreflightCache(_options.TimeProvider));

    /// <summary>
    /// Runs the Fetch Standard's fetch for <paramref name="request"/>: mode and
    /// CORS rules, a CORS preflight when one is needed, the credentials mode,
    /// referrer policy, up to 20 redirects with their per-hop rules, and
    /// Subresource Integrity. The response is filtered for its type, and its
    /// body is still arriving unless integrity metadata required reading it.
    /// </summary>
    /// <remarks>Cancelling <paramref name="ct"/> throws
    /// <see cref="OperationCanceledException"/>. Page subresource loads use
    /// <see cref="SendAsync"/>, which applies none of these rules.</remarks>
    public Task<Result<NetworkResponse, FetchFailure>> FetchAsync(NetworkRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new FetchRun(this, request, keepOpaqueBody: false, navigation: false).RunAsync(ct);
    }

    /// <summary>
    /// Runs <see cref="FetchAsync"/> for a subresource that script never reads,
    /// such as an image, and buffers the body. An opaque response keeps the
    /// status and body of its internal response, because the element still
    /// renders it. <see cref="SubresourceResponse.Type"/> says whether the
    /// response was opaque.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="maxBodyBytes">The largest body to buffer. A longer body is a network error.</param>
    /// <param name="ct">Cancels the fetch, which then throws <see cref="OperationCanceledException"/>.</param>
    public async Task<Result<SubresourceResponse, FetchFailure>> FetchSubresourceAsync(
        NetworkRequest request, int maxBodyBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBodyBytes);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var run = new FetchRun(this, request, keepOpaqueBody: true, navigation: false) { IntegrityBodyLimit = maxBodyBytes };
        var fetched = await run.RunAsync(ct).ConfigureAwait(false);
        run = run.Winner;
        if (fetched.IsErr)
        {
            return Result<SubresourceResponse, FetchFailure>.Err(fetched.Error);
        }

        await using var response = fetched.Value;
        var body = await BufferBodyAsync(response, run.BufferedBody, maxBodyBytes, ct).ConfigureAwait(false);
        response.CompleteTiming(body.IsOk ? body.Value.LongLength : 0);
        return body.IsErr
            ? Result<SubresourceResponse, FetchFailure>.Err(body.Error)
            : Result<SubresourceResponse, FetchFailure>.Ok(
                new SubresourceResponse(response.Type, response.Status, response.Headers.GetFirst("Content-Type"), body.Value, run.InternalUrl)
                {
                    Headers = response.Headers,
                    PublicImage = request.Metadata.Destination == Csp.RequestDestination.Image && response.Type == ResponseType.Basic
                        && run.InternalUrl.IsHttps && response.Headers.Get("Cache-Control") is { } control
                        && System.Net.Http.Headers.CacheControlHeaderValue.TryParse(control, out var directives)
                        && directives is { Public: true, Private: false, NoStore: false },
                });
    }

    /// <summary>
    /// Runs <see cref="FetchAsync"/> for a subresource that script never reads but the caller reads as it arrives,
    /// such as media. An opaque response keeps the status and body of its internal response, as
    /// <see cref="FetchSubresourceAsync"/> does. The caller disposes the response. A file, blob or data body is
    /// whole when the response returns.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="ct">Cancels the fetch, which then throws <see cref="OperationCanceledException"/>.</param>
    public async Task<Result<NetworkResponse, FetchFailure>> FetchSubresourceStreamAsync(NetworkRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var run = new FetchRun(this, request, keepOpaqueBody: true, navigation: false);
        var fetched = await run.RunAsync(ct).ConfigureAwait(false);
        run = run.Winner;
        if (fetched.IsErr || run.BufferedBody is not { } bytes)
        {
            return fetched;
        }

        var response = fetched.Value;
        await response.DisposeAsync().ConfigureAwait(false);
        return Result<NetworkResponse, FetchFailure>.Ok(new NetworkResponse(response.Type, response.Status, response.StatusText,
            response.Headers, response.UrlList, new MemoryStream(bytes, writable: false), owner: null, response.Opaque));
    }

    /// <summary>
    /// Fetches a document as a navigation request: redirects follow with their
    /// per-hop rules, every hop must be HTTP(S) or <c>blob:</c>, and the
    /// response is basic, so its headers stay readable. The body is buffered.
    /// A response of any status is a result; only a network error fails.
    /// </summary>
    /// <param name="request">A request whose mode is <see cref="RequestMode.Navigate"/>.</param>
    /// <param name="maxBodyBytes">The largest body to buffer. A longer body is a network error.</param>
    /// <param name="ct">Cancels the fetch, which then throws <see cref="OperationCanceledException"/>.</param>
    public async Task<Result<DocumentResponse, FetchFailure>> FetchDocumentAsync(
        NetworkRequest request, int maxBodyBytes, CancellationToken ct)
    {
        var opened = await OpenDocumentAsync(request, maxBodyBytes, ct).ConfigureAwait(false);
        if (opened.IsErr)
        {
            return Result<DocumentResponse, FetchFailure>.Err(opened.Error);
        }

        await using var transfer = opened.Value;
        var body = await transfer.BufferAsync(ct).ConfigureAwait(false);
        return body.IsErr
            ? Result<DocumentResponse, FetchFailure>.Err(body.Error)
            : Result<DocumentResponse, FetchFailure>.Ok(new DocumentResponse(transfer.Response.Status, transfer.Response.Headers, body.Value, transfer.Url)
            {
                Referrer = transfer.Referrer,
                Method = transfer.Method,
                Timing = transfer.Timing(complete: true),
                Security = transfer.Security,
            });
    }

    internal async Task<Result<DocumentTransfer, FetchFailure>> OpenDocumentAsync(
        NetworkRequest request, int maxBodyBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBodyBytes);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.Mode != RequestMode.Navigate)
        {
            throw new ArgumentException("A document fetch is a navigation request.", nameof(request));
        }

        var run = new FetchRun(this, request, keepOpaqueBody: false, navigation: true);
        var fetched = await run.RunAsync(ct).ConfigureAwait(false);
        run = run.Winner;
        if (fetched.IsErr)
        {
            return Result<DocumentTransfer, FetchFailure>.Err(fetched.Error);
        }

        return Result<DocumentTransfer, FetchFailure>.Ok(new DocumentTransfer(this, fetched.Value, run.BufferedBody,
            maxBodyBytes, run.InternalUrl, run.Referrer, run.Method, run.Security, run.Timing(Stopwatch.GetTimestamp())));
    }

    internal sealed class DocumentTransfer(StarlingHttpClient client, NetworkResponse response, byte[]? buffered,
        int limit, StarlingUrl url, string? referrer, string method, ConnectionSecurity? security, DocumentFetchTiming timing) : IAsyncDisposable
    {
        public NetworkResponse Response { get; } = response;
        public StarlingUrl Url { get; } = url;
        public string? Referrer { get; } = referrer;
        public string Method { get; } = method;
        public ConnectionSecurity? Security { get; } = security;
        public TimeSpan Timeout => client._options.RequestTimeout;
        public DocumentFetchTiming Timing(bool complete) => timing with
        {
            Response = timing.Response with { ResponseEnd = complete ? Stopwatch.GetTimestamp() : 0 },
        };

        public async ValueTask<Result<byte[], FetchFailure>> BufferAsync(CancellationToken ct)
        {
            var body = await client.BufferBodyAsync(Response, buffered, limit, ct).ConfigureAwait(false);
            Response.CompleteTiming(body.IsOk ? body.Value.LongLength : 0);
            return body;
        }

        public ValueTask DisposeAsync() => Response.DisposeAsync();
    }

    private ValueTask<Result<byte[], FetchFailure>> BufferBodyAsync(NetworkResponse response, byte[]? buffered,
        int maxBodyBytes, CancellationToken ct) =>
        BufferBodyAsync(response.Body, response.Headers, buffered, maxBodyBytes, ct);

    private async ValueTask<Result<byte[], FetchFailure>> BufferBodyAsync(Stream? source, HttpHeaders headers,
        byte[]? buffered, int maxBodyBytes, CancellationToken ct)
    {
        long? declared = long.TryParse(headers.GetFirst("Content-Length"), NumberStyles.None,
            CultureInfo.InvariantCulture, out var length) ? length : null;
        if (source is not { } stream)
        {
            if (buffered is null)
            {
                return Result<byte[], FetchFailure>.Ok([]);
            }

            ct.ThrowIfCancellationRequested();
            return buffered.Length > maxBodyBytes || declared > maxBodyBytes
                ? TooLarge(maxBodyBytes) : Result<byte[], FetchFailure>.Ok(buffered);
        }

        if (declared > maxBodyBytes)
        {
            return TooLarge(maxBodyBytes);
        }

        // The request timeout also bounds the body, so a server that stalls
        // after its headers cannot hold the fetch open.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_options.RequestTimeout);
        try
        {
            var body = await ReadBodyAsync(stream, declared, maxBodyBytes, deadline.Token).ConfigureAwait(false);
            return body is null ? TooLarge(maxBodyBytes) : Result<byte[], FetchFailure>.Ok(body);
        }
        catch (IOException ex)
        {
            return Result<byte[], FetchFailure>.Err(new FetchFailure(FetchFailureKind.Transport, ex.Message));
        }
        catch (OperationCanceledException ex)
        {
            // The caller's token, not the linked deadline's, so the caller can tell its own cancellation apart.
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ex.Message, ex, ct);
            }

            RecordError(NetworkError.RequestTimeout);
            return Result<byte[], FetchFailure>.Err(
                new FetchFailure(FetchFailureKind.Transport, $"The response body did not arrive within {_options.RequestTimeout}."));
        }

        static Result<byte[], FetchFailure> TooLarge(int maxBytes) => Result<byte[], FetchFailure>.Err(
            new FetchFailure(FetchFailureKind.Blocked, $"The response body is larger than {maxBytes} bytes."));
    }

    private enum SiteCheck
    {
        FetchMetadata,
        ResourcePolicy,
    }

    /// <summary>Fetch "cross-origin resource policy internal check" without its
    /// navigation case: whether <paramref name="initiator"/>, under embedder policy
    /// <paramref name="policy"/>, may use a no-cors response from <paramref name="url"/>
    /// with <paramref name="headers"/>. <paramref name="requestIncludesCredentials"/> is
    /// the response's "request-includes-credentials".</summary>
    public static bool AllowsResource(Origin initiator, StarlingUrl url, HttpHeaders headers, EmbedderPolicy policy,
        bool requestIncludesCredentials)
    {
        ArgumentNullException.ThrowIfNull(initiator);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(headers);
        return headers.GetSingle("Cross-Origin-Resource-Policy") switch
        {
            "same-origin" => initiator == Origin.Of(url),
            "same-site" => SameSite(initiator, url, SiteCheck.ResourcePolicy),
            "cross-origin" => true,
            _ => policy switch
            {
                EmbedderPolicy.RequireCorp => initiator == Origin.Of(url),
                EmbedderPolicy.Credentialless when requestIncludesCredentials => initiator == Origin.Of(url),
                _ => true,
            },
        };
    }

    private static bool SameSite(Origin initiator, StarlingUrl url, SiteCheck check)
    {
        if (initiator.IsOpaque || UrlParser.Parse(initiator.Serialize()) is not { IsOk: true } parsed)
        {
            return false;
        }

        var origin = parsed.Value;
        // Fetch §3.7 uses schemeless sites, but an HTTPS response requires an HTTPS initiator.
        if (origin.Scheme != url.Scheme && (check == SiteCheck.FetchMetadata || url.IsHttps))
        {
            return false;
        }

        if (origin.Host is not { } originHost || url.Host is not { } host)
        {
            return false;
        }

        if (string.Equals(originHost, host, StringComparison.Ordinal))
        {
            return true;
        }

        var psl = Http.Cookies.PublicSuffixList.Default;
        return psl.RegistrableDomain(originHost) is { } domain && string.Equals(domain, psl.RegistrableDomain(host), StringComparison.Ordinal);
    }

    private sealed partial class FetchRun(StarlingHttpClient client, NetworkRequest request, bool keepOpaqueBody, bool navigation)
    {
        private readonly HttpHeaders _headers = request.Headers.Clone();
        private readonly List<StarlingUrl> _urlList = [request.Url];
        private ServiceWorkerFetchHandler? _serviceWorker = request.ServiceWorker;
        private string _method = request.Method;
        private ReadOnlyMemory<byte>? _body = request.Body;
        private ReferrerPolicy _referrerPolicy = request.ReferrerPolicy == ReferrerPolicy.Unset ? Referrers.DefaultPolicy : request.ReferrerPolicy;
        private Tainting _tainting = Tainting.Basic;
        private bool _taintedOrigin;
        private long _firstFetchStart = Stopwatch.GetTimestamp();
        private long _hopStart;
        private long _redirectEnd;
        private bool _crossOriginRedirect;
        private long _requestStart;
        private long _responseStart;
        private ConnectionTiming? _connection;

        // A network win carries its own redirects, timing, connection and buffered body.
        private FetchRun? _networkWinner;
        public FetchRun Winner => _networkWinner ?? this;

        /// <summary>The <c>Referer</c> value of the last request, or null when it sent none.</summary>
        public string? Referrer { get; private set; }

        /// <summary>The method of the last hop, which a redirect may have changed to GET.</summary>
        public string Method => _method;

        /// <summary>The security of the final response's connection; null when no network carried it.</summary>
        public ConnectionSecurity? Security { get; private set; }

        /// <summary>The timing of the fetch, whose response ended at <paramref name="responseEnd"/>.</summary>
        public DocumentFetchTiming Timing(long responseEnd)
        {
            var requestStart = _requestStart == 0 ? _hopStart : _requestStart;
            var responseStart = _responseStart == 0 ? responseEnd : _responseStart;
            var redirects = _urlList.Count - 1;
            return new DocumentFetchTiming(_hopStart, new ResponseTiming(requestStart, responseStart, responseEnd) { Connection = _connection })
            {
                // Navigation Timing 2 §4: redirects through another origin are hidden.
                Redirects = redirects > 0 && !_crossOriginRedirect ? new RedirectTiming(_firstFetchStart, _redirectEnd, redirects) : null,
            };
        }

        private StarlingUrl Current => _urlList[^1];

        // The internal response's URL. An opaque response hides its URL list,
        // but the element still resolves the body's relative URLs against it.
        public StarlingUrl InternalUrl => _servedUrl ?? Current;

        // The URL of a subresource response a service worker gave, when it differs from the request's.
        private StarlingUrl? _servedUrl;

        // Only FetchAsync exposes a stream. The other entry points take ownership
        // of the array directly for file, blob, data and integrity-checked responses.
        public byte[]? BufferedBody { get; private set; }

        // SRI consumes the stream before the caller sees it. Honor the
        // same byte limit and body deadline as the ordinary buffered path.
        internal int IntegrityBodyLimit { get; init; } = Array.MaxLength;

        private MemoryStream? OpenBufferedBody(byte[] bytes)
        {
            if (keepOpaqueBody || navigation)
            {
                BufferedBody = bytes;
                return null;
            }

            return new MemoryStream(bytes, writable: false);
        }

        // [Fetch] "serializing a request origin": the Origin header and the CORS
        // check use it, so `Access-Control-Allow-Origin: null` admits any opaque origin.
        private string SerializedOrigin => _taintedOrigin ? "null" : request.Origin.Serialize();

        // The preflight cache keeps entries only for an untainted tuple origin.
        private TupleOrigin? CacheOrigin => _taintedOrigin ? null : TupleOrigin.From(request.Origin);

        private bool CredentialsIncluded =>
            (request.Credentials == RequestCredentials.Include
                && !(request.EmbedderPolicy == EmbedderPolicy.Credentialless && _tainting == Tainting.Opaque))
            || (request.Credentials == RequestCredentials.SameOrigin && _tainting == Tainting.Basic);

        public Task<Result<NetworkResponse, FetchFailure>> RunAsync(CancellationToken ct)
            => request.Timing.Report is not null && (request.Url.IsHttp || request.Url.IsHttps)
                ? RunTimedAsync(ct) : RunCoreAsync(ct);

        private async Task<Result<NetworkResponse, FetchFailure>> RunCoreAsync(CancellationToken ct)
        {
            if (!_headers.Contains("Accept"))
            {
                _headers.Set("Accept", "*/*");
            }

            while (true)
            {
                _hopStart = Stopwatch.GetTimestamp();

                if (request.TopLevelSite is { } site && !site.Contains(Current))
                {
                    return Result<NetworkResponse, FetchFailure>.Err(client.Fail(Current,
                        new FetchFailure(FetchFailureKind.OutsideSite, $"'{Current}' is outside the site {site}.")
                        {
                            Handoff = Current.IsHttp || Current.IsHttps ? new CrossSiteNavigation(Current.ToString(), _method) : null,
                        }));
                }

                // [Fetch] main fetch step 7 runs the CSP request check for the first URL and after each redirect.
                if (request.Csp.BlocksRequest(request, Current, _urlList.Count - 1))
                {
                    return Blocked(Csp.CspList.BlockedMessage);
                }

                if (request.HttpsOnly && !Current.IsHttps)
                {
                    return Blocked($"The request allows only https: URLs, not '{Current.Scheme}:'.");
                }

                // Only the first URL can be a file: a redirect to one is refused.
                if (Current.IsFile && request.Mode != RequestMode.Navigate)
                {
                    return await FileResponseAsync(ct).ConfigureAwait(false);
                }

                if (MainFetchRefusal() is { } refusal)
                {
                    return Blocked(refusal);
                }

                if (_urlList.Count == 1 && request.Preloads?.Take(request) is { } candidate)
                {
                    return await ConsumePreloadAsync(candidate.Fetch, ct).ConfigureAwait(false);
                }

                if (Current.IsData || Current.IsBlob)
                {
                    // [Fetch] main fetch determines the request's referrer whatever the scheme.
                    Referrer = Referrers.Determine(_referrerPolicy, request.Referrer, Current);
                    return Current.IsData ? DataResponse() : BlobResponse();
                }

                if (_serviceWorker is { } serviceWorker)
                {
                    if (await ServiceWorkerResponseAsync(serviceWorker, ct).ConfigureAwait(false) is { } served)
                    {
                        return served;
                    }

                    // Fetch §4.4: only a fallback to the network disables further interception.
                    if (_serviceWorker is not null)
                    {
                        continue;
                    }
                }

                if (_tainting == Tainting.Cors && NeedsPreflight(out var unsafeNames)
                    && await PreflightAsync(unsafeNames, ct).ConfigureAwait(false) is { } preflightFailure)
                {
                    return Result<NetworkResponse, FetchFailure>.Err(preflightFailure);
                }

                ct.ThrowIfCancellationRequested();
                var hop = new HttpRequest(_method, Current, HopHeaders(), _body ?? default);
                client.PrepareHeaders(hop, CredentialsIncluded);
                var cache = client.ResponseCache();
                var partition = client._documentSite ?? request.TopLevelSite ?? Site.Of(navigation ? Origin.Of(Current) : request.Origin);
                var lookup = cache.Lookup(hop, partition, request.Cache);
                var response = lookup.Hit;
                _timingStarted = true;
                _cacheHit = response is not null;
                _revalidated = false;
                if (response is null)
                {
                    if (request.Cache == RequestCache.OnlyIfCached)
                    {
                        return Blocked("No matching HTTP cache entry.");
                    }

                    var sent = await client.SendStreamAsync(hop, partition, CredentialsIncluded, ct).ConfigureAwait(false);
                    if (sent.IsOk && lookup.ConflictsWith(sent.Value))
                    {
                        // A different entity tag cannot identify the stored body (RFC 9111 §4.3.4).
                        await sent.Value.DisposeAsync().ConfigureAwait(false);
                        hop.Headers.RemoveAll("If-None-Match");
                        hop.Headers.RemoveAll("If-Modified-Since");
                        lookup = lookup with { Validator = null };
                        sent = await client.SendStreamAsync(hop, partition, CredentialsIncluded, ct).ConfigureAwait(false);
                    }

                    if (sent.IsErr)
                    {
                        return Transport(sent.Error);
                    }

                    _revalidated = sent.Value.StatusCode == 304;
                    response = await cache.ReceiveAsync(lookup, hop, sent.Value).ConfigureAwait(false);
                }

                if (request.Timing.Report is not null && !TimingAllowed(response.Headers))
                {
                    _timingFailed = true;
                }
                if (_tainting == Tainting.Cors && !CorsCheck.Passes(response.Headers, SerializedOrigin, CredentialsIncluded))
                {
                    await response.DisposeAsync().ConfigureAwait(false);
                    return Blocked($"The response has no Access-Control-Allow-Origin header that allows origin '{SerializedOrigin}'.");
                }

                // Fetch §4.4 checks opaque responses before following a redirect.
                if (_tainting == Tainting.Opaque && !AllowsResource(request.Origin, Current, response.Headers, request.EmbedderPolicy, CredentialsIncluded))
                {
                    await response.DisposeAsync().ConfigureAwait(false);
                    return Blocked("Cross-Origin-Resource-Policy blocked the response.");
                }

                if (!IsRedirect(response.StatusCode, response.Headers))
                {
                    // A child navigation uses its container's origin even when another window initiated it.
                    if (navigation && request.EmbedderPolicy != EmbedderPolicy.UnsafeNone
                        && !AllowsResource(request.Csp.SelfOrigin.Origin, Current, response.Headers, EmbedderPolicy.RequireCorp, CredentialsIncluded))
                    {
                        await response.DisposeAsync().ConfigureAwait(false);
                        return Blocked("Cross-Origin-Resource-Policy blocked the frame.");
                    }

                    return await FinalAsync(response, ResponseTypeFor(_tainting), ct).ConfigureAwait(false);
                }

                if (request.Redirect == RequestRedirect.Manual)
                {
                    return await FinalAsync(response, ResponseType.OpaqueRedirect, ct).ConfigureAwait(false);
                }

                var redirectRefusal = Redirect(response.StatusCode, Current, response.Headers);
                await response.DisposeAsync().ConfigureAwait(false);
                if (redirectRefusal is not null)
                {
                    return Blocked(redirectRefusal);
                }
            }
        }

        /// <summary>The checks of "main fetch" that pick the response tainting
        /// for the current URL. Returns why the request is refused, or null.</summary>
        private string? MainFetchRefusal()
        {
            if (request.Mode == RequestMode.Navigate)
            {
                // A navigation keeps basic tainting: the document takes the origin of its own URL. A data: URL
                // gives the document an opaque origin. Only the host puts one in the top-level document; a page
                // may show one in a frame.
                return !navigation ? "A script cannot make a navigation request."
                    : Current.IsHttp || Current.IsHttps || Current.IsBlob ? null
                    : Current.IsData && (request.Trigger is RequestTrigger.Host or RequestTrigger.HostWithoutActivation
                        || request.Metadata.Destination is Csp.RequestDestination.IFrame or Csp.RequestDestination.Frame
                            or Csp.RequestDestination.Object or Csp.RequestDestination.Embed) ? null
                    : $"The scheme '{Current.Scheme}' cannot be navigated to.";
            }

            if (Current.IsData)
            {
                return null;
            }

            // [URL] A blob URL's origin is its entry's environment's origin.
            var sameOrigin = Current.IsBlob
                ? (request.BlobUrlEntry ?? client.BlobUrls.Resolve(Current)) is { } entry && entry.Origin == request.Origin
                : Origin.Of(Current) == request.Origin;
            if (_tainting == Tainting.Basic && sameOrigin)
            {
                return Current.IsHttp || Current.IsHttps || Current.IsBlob ? null : $"The scheme '{Current.Scheme}' is not supported.";
            }

            switch (request.Mode)
            {
                case RequestMode.SameOrigin:
                    return $"The request's mode is 'same-origin' and '{Current}' is cross-origin.";
                case RequestMode.NoCors:
                    if (request.Redirect != RequestRedirect.Follow)
                    {
                        return "A 'no-cors' request must follow redirects.";
                    }

                    _tainting = Tainting.Opaque;
                    break;
                default:
                    _tainting = Tainting.Cors;
                    break;
            }

            return Current.IsHttp || Current.IsHttps ? null : $"The scheme '{Current.Scheme}' is not supported for a cross-origin request.";
        }

        /// <summary>The headers of one hop: the author's headers plus
        /// <c>Referer</c>, <c>Origin</c> and the cache mode's headers.</summary>
        private HttpHeaders HopHeaders()
        {
            var headers = _headers.Clone();
            Referrer = Referrers.Determine(_referrerPolicy, request.Referrer, Current);
            if (Referrer is { } referer)
            {
                headers.Set("Referer", referer);
            }

            // [Fetch Metadata] §5.1: the headers go only to a potentially trustworthy URL.
            if (Current.IsPotentiallyTrustworthy)
            {
                headers.Set("Sec-Fetch-Dest", DestinationKeyword(request.Metadata.Destination));
                headers.Set("Sec-Fetch-Mode", FetchKeywords.Of(request.Mode));
                headers.Set("Sec-Fetch-Site", FetchSite());
                if (request.Mode == RequestMode.Navigate && request.Trigger is RequestTrigger.PageUserActivation or RequestTrigger.Host)
                {
                    headers.Set("Sec-Fetch-User", "?1");
                }
            }

            // [Upgrade Insecure Requests] §3.2.1: a navigation states the preference for secure content.
            if (request.Mode == RequestMode.Navigate)
            {
                headers.Set("Upgrade-Insecure-Requests", "1");
            }

            if (OriginHeader() is { } origin)
            {
                headers.Set("Origin", origin);
            }

            if (request.Cache == RequestCache.NoCache && !headers.Contains("Cache-Control"))
            {
                headers.Set("Cache-Control", "max-age=0");
            }

            if (request.Cache is RequestCache.NoStore or RequestCache.Reload)
            {
                if (!headers.Contains("Pragma"))
                {
                    headers.Set("Pragma", "no-cache");
                }

                if (!headers.Contains("Cache-Control"))
                {
                    headers.Set("Cache-Control", "no-cache");
                }
            }

            return headers;
        }

        /// <summary>[Fetch Metadata] §5.4 "set Sec-Fetch-Site": how the request's
        /// origin relates to every URL the request has visited.</summary>
        private string FetchSite()
        {
            if (request.Trigger is RequestTrigger.Host or RequestTrigger.HostWithoutActivation)
            {
                return "none";
            }

            var site = "same-origin";
            foreach (var url in _urlList)
            {
                if (Origin.Of(url) == request.Origin)
                {
                    continue;
                }

                if (!SameSite(request.Origin, url, SiteCheck.FetchMetadata))
                {
                    return "cross-site";
                }

                site = "same-site";
            }

            return site;
        }

        private static string DestinationKeyword(Csp.RequestDestination destination) => destination switch
        {
            Csp.RequestDestination.Empty => "empty",
            Csp.RequestDestination.IFrame => "iframe",
            Csp.RequestDestination.SharedWorker => "sharedworker",
            _ => destination.ToString().ToLowerInvariant(),
        };

        /// <summary>"Append a request Origin header": the value, or null for none.</summary>
        private string? OriginHeader()
        {
            if (_tainting == Tainting.Cors)
            {
                return SerializedOrigin;
            }

            if (_method is "GET" or "HEAD")
            {
                return null;
            }

            if (request.Mode == RequestMode.Cors)
            {
                return SerializedOrigin;
            }

            var originIsHttps = request.Origin.Serialize().StartsWith("https:", StringComparison.Ordinal);
            return _referrerPolicy switch
            {
                ReferrerPolicy.NoReferrer => "null",
                ReferrerPolicy.NoReferrerWhenDowngrade or ReferrerPolicy.StrictOrigin or ReferrerPolicy.StrictOriginWhenCrossOrigin
                    when originIsHttps && !Current.IsHttps => "null",
                ReferrerPolicy.SameOrigin when request.Origin != Origin.Of(Current) => "null",
                _ => SerializedOrigin,
            };
        }

        private bool NeedsPreflight(out IReadOnlyList<string> unsafeNames)
        {
            if (!request.UnsafeRequest)
            {
                unsafeNames = [];
                return false;
            }

            unsafeNames = FetchHeaderRules.CorsUnsafeRequestHeaderNames(_headers);
            if (FetchHeaderRules.IsCorsSafelistedMethod(_method) && unsafeNames.Count == 0)
            {
                return false;
            }

            if (CacheOrigin is not { } origin)
            {
                return true;
            }

            var cache = client.PreflightCache;
            var url = Current.ToString();
            var credentials = request.Credentials == RequestCredentials.Include;
            if (!FetchHeaderRules.IsCorsSafelistedMethod(_method) && !cache.MatchesMethod(origin, url, credentials, _method))
            {
                return true;
            }

            foreach (var name in unsafeNames)
            {
                if (!cache.MatchesHeader(origin, url, credentials, name))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>"CORS-preflight fetch" (§4.9). Returns the network error, or
        /// null when the actual request may go ahead.</summary>
        private async Task<FetchFailure?> PreflightAsync(IReadOnlyList<string> unsafeNames, CancellationToken ct)
        {
            var headers = new HttpHeaders();
            headers.Set("Accept", "*/*");
            headers.Set("Access-Control-Request-Method", _method);
            if (unsafeNames.Count > 0)
            {
                headers.Set("Access-Control-Request-Headers", string.Join(',', unsafeNames));
            }

            headers.Set("Origin", SerializedOrigin);
            if (Referrers.Determine(_referrerPolicy, request.Referrer, Current) is { } referer)
            {
                headers.Set("Referer", referer);
            }

            var sent = await client.OpenStreamAsync(new HttpRequest("OPTIONS", Current, headers), includeCredentials: false, ct).ConfigureAwait(false);
            if (sent.IsErr)
            {
                return client.Fail(Current, new FetchFailure(FetchFailureKind.Transport, $"The CORS preflight failed: {sent.Error}."));
            }

            await using var response = sent.Value;
            var credentials = request.Credentials == RequestCredentials.Include;
            if (!CorsCheck.Passes(response.Headers, SerializedOrigin, credentials))
            {
                return BlockedFailure("The CORS preflight response does not allow this origin.");
            }

            if (response.StatusCode is < 200 or > 299)
            {
                return BlockedFailure($"The CORS preflight response has status {response.StatusCode}.");
            }

            var methods = FetchHeaderRules.ExtractListValues(response.Headers, "Access-Control-Allow-Methods");
            var headerNames = FetchHeaderRules.ExtractListValues(response.Headers, "Access-Control-Allow-Headers");
            if (!methods.TrueForAll(FetchHeaderRules.IsMethod) || !headerNames.TrueForAll(FetchHeaderRules.IsMethod))
            {
                return BlockedFailure("The CORS preflight response has an invalid allow list.");
            }

            if (!methods.Contains(_method) && !FetchHeaderRules.IsCorsSafelistedMethod(_method) && (credentials || !methods.Contains("*")))
            {
                return BlockedFailure($"Method {_method} is not allowed by Access-Control-Allow-Methods.");
            }

            if (_headers.Contains("Authorization") && !headerNames.Exists(n => n.Equals("authorization", StringComparison.OrdinalIgnoreCase)))
            {
                return BlockedFailure("Request header 'authorization' is not allowed by Access-Control-Allow-Headers.");
            }

            foreach (var name in unsafeNames)
            {
                if (!headerNames.Contains(name, StringComparer.OrdinalIgnoreCase) && (credentials || !headerNames.Contains("*")))
                {
                    return BlockedFailure($"Request header '{name}' is not allowed by Access-Control-Allow-Headers.");
                }
            }

            var maxAge = response.Headers.GetSingle("Access-Control-Max-Age") is { } value
                && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                ? seconds
                : DefaultPreflightMaxAgeSeconds;
            if (CacheOrigin is not { } origin)
            {
                return null;
            }

            var cache = client.PreflightCache;
            var url = Current.ToString();
            foreach (var method in methods)
            {
                cache.AddMethod(origin, url, credentials, method, maxAge);
            }

            foreach (var name in headerNames)
            {
                cache.AddHeader(origin, url, credentials, name, maxAge);
            }

            return null;
        }

        private bool IsRedirect(int status, HttpHeaders headers) => FetchHeaderRules.IsRedirectStatus(status)
            && (request.Redirect != RequestRedirect.Follow || headers.Contains("Location"));

        /// <summary>"HTTP-redirect fetch" steps that change the request before
        /// the next hop. Returns why the redirect is refused, or null.</summary>
        private string? Redirect(int status, StarlingUrl? responseUrl, HttpHeaders responseHeaders)
        {
            if (request.Redirect == RequestRedirect.Error)
            {
                return "The request's redirect mode is 'error' and the response redirects.";
            }

            if (responseHeaders.GetSingle("Location") is not { } value || UrlParser.Parse(value, responseUrl) is not { IsOk: true } parsed)
            {
                return "The redirect response has no single valid Location URL.";
            }

            var location = parsed.Value.Fragment is null ? parsed.Value with { Fragment = Current.Fragment } : parsed.Value;
            if (!location.IsHttp && !location.IsHttps)
            {
                return $"The redirect to '{location.Scheme}:' is not an HTTP(S) URL.";
            }

            if (_urlList.Count - 1 >= MaxRedirects)
            {
                return "The request was redirected too many times.";
            }

            var locationOrigin = Origin.Of(location);
            var hasCredentials = !string.IsNullOrEmpty(location.Username) || !string.IsNullOrEmpty(location.Password);
            if (hasCredentials && request.Mode == RequestMode.Cors && request.Origin != locationOrigin)
            {
                return "A cross-origin redirect URL includes credentials.";
            }

            if (hasCredentials && _tainting == Tainting.Cors)
            {
                return "A CORS redirect URL includes credentials.";
            }

            var currentOrigin = Origin.Of(Current);
            if (locationOrigin != currentOrigin && request.Origin != currentOrigin)
            {
                _taintedOrigin = true;
            }

            _crossOriginRedirect |= locationOrigin != currentOrigin;

            if ((status is 301 or 302 && _method == "POST") || (status == 303 && _method is not ("GET" or "HEAD")))
            {
                _method = "GET";
                _body = null;
                foreach (var name in FetchHeaderRules.RequestBodyHeaderNames)
                {
                    _headers.RemoveAll(name);
                }
            }

            if (currentOrigin != locationOrigin)
            {
                _headers.RemoveAll("Authorization");
            }

            _urlList.Add(location);
            _redirectEnd = Stopwatch.GetTimestamp();
            if (Referrers.ParseHeader(responseHeaders) is not ReferrerPolicy.Unset and var policy)
            {
                _referrerPolicy = policy;
            }

            return null;
        }

        private async Task<Result<NetworkResponse, FetchFailure>> FinalAsync(HttpStreamResponse response, ResponseType type, CancellationToken ct)
        {
            Security = response.Security;
            _requestStart = response.RequestStart;
            _responseStart = response.ResponseStart;
            _connection = response.Connection;
            var opaque = type is ResponseType.Opaque or ResponseType.OpaqueRedirect;
            if (request.Integrity.Length > 0 && opaque)
            {
                await response.DisposeAsync().ConfigureAwait(false);
                return Blocked("An opaque response cannot be checked against the request's integrity metadata.");
            }

            if (MimeTypeBlocks(response.Headers) is { } mimeBlocked)
            {
                await response.DisposeAsync().ConfigureAwait(false);
                return Blocked(mimeBlocked);
            }

            var keepsInternalBody = keepOpaqueBody && type == ResponseType.Opaque;
            if (type == ResponseType.Opaque && !keepsInternalBody)
            {
                return Result<NetworkResponse, FetchFailure>.Ok(await OpaqueAsync(response, ct).ConfigureAwait(false));
            }

            var nullBody = (opaque && !keepsInternalBody) || _method == "HEAD" || FetchHeaderRules.IsNullBodyStatus(response.StatusCode);
            Stream? body = nullBody ? null : response.Body;
            IAsyncDisposable? owner = response;
            if (nullBody || request.Integrity.Length > 0)
            {
                owner = null;
                byte[] bytes = [];
                await using (response.ConfigureAwait(false))
                {
                    if (body is not null)
                    {
                        var read = await client.BufferBodyAsync(body, response.Headers, null, IntegrityBodyLimit, ct).ConfigureAwait(false);
                        if (read.IsErr)
                        {
                            return Result<NetworkResponse, FetchFailure>.Err(read.Error);
                        }
                        bytes = read.Value;
                        body = OpenBufferedBody(bytes);
                    }
                }

                if (request.Integrity.Length > 0 && !Integrity.Matches(bytes, request.Integrity))
                {
                    return Blocked("The response does not match the request's integrity metadata.");
                }
            }

            var result = type switch
            {
                // Internal consumers need Content-Type for MIME checks. FetchAsync never takes this branch.
                ResponseType.Opaque => new NetworkResponse(type, response.StatusCode, "", response.Headers, [], body, owner,
                    Internals(response, Task.FromResult<OpaqueBody>(new OpaqueBody.NotKept()))),
                ResponseType.OpaqueRedirect => new NetworkResponse(type, 0, "", new HttpHeaders(), [.. _urlList], null, null, opaque: null),
                ResponseType.Cors => new NetworkResponse(type, response.StatusCode, response.ReasonPhrase, CorsHeaders(response.Headers),
                    [.. _urlList], body, owner, opaque: null),
                _ => new NetworkResponse(type, response.StatusCode, response.ReasonPhrase, BasicHeaders(response.Headers),
                    [.. _urlList], body, owner, opaque: null),
            };
            return Result<NetworkResponse, FetchFailure>.Ok(result);
        }

        // Navigation preload and a network race start at this hop, including any worker redirects.
        private FetchRun NetworkRun(RequestRedirect redirect, bool keepBody)
        {
            var clone = request with { ServiceWorker = null, Headers = _headers, Method = _method, Body = _body, Redirect = redirect };
            var run = new FetchRun(client, clone, keepBody, navigation)
            {
                IntegrityBodyLimit = IntegrityBodyLimit,
                _referrerPolicy = _referrerPolicy,
                _tainting = _tainting,
                _taintedOrigin = _taintedOrigin,
                _timingFailed = _timingFailed,
                _crossOriginRedirect = _crossOriginRedirect,
                _firstFetchStart = _firstFetchStart,
                _redirectEnd = _redirectEnd,
            };

            for (var i = 1; i < _urlList.Count; i++)
            {
                run._urlList.Add(_urlList[i]);
            }

            return run;
        }

        // Null continues HTTP fetch at the redirect target or, on fallback, at the network.
        private async Task<Result<NetworkResponse, FetchFailure>?> ServiceWorkerResponseAsync(ServiceWorkerFetchHandler serviceWorker, CancellationToken ct)
        {
            Task<Result<NetworkResponse, FetchFailure>> Preload(string value)
            {
                var preload = NetworkRun(RequestRedirect.Manual, keepBody: false);
                preload._headers.Set("Service-Worker-Navigation-Preload", value);
                return preload.RunCoreAsync(ct);
            }

            var headers = _headers.Clone();
            headers.Guard = HeadersGuard.Immutable;
            var sent = new FetchRequest
            {
                Method = _method,
                ParsedUrl = Current,
                Headers = headers,
                ReferrerValue = request.Referrer is { } referrer ? new RequestReferrer.Url(referrer) : new RequestReferrer.NoReferrer(),
                ReferrerPolicy = _urlList.Count == 1 ? request.ReferrerPolicy : _referrerPolicy,
                Mode = request.Mode,
                Destination = request.Metadata.Destination,
                Credentials = request.Credentials,
                Cache = request.Cache,
                Redirect = request.Redirect,
                Integrity = request.Integrity,
                Keepalive = request.Keepalive,
                StartNavigationPreload = navigation && _method == "GET" ? Preload : null,
            };
            var outcome = await ServiceWorkerFetchOutcome.ReceiveAsync(serviceWorker(sent, _body), ct).ConfigureAwait(false);
            if (outcome is ServiceWorkerFetchOutcome.Race race)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var run = NetworkRun(request.Redirect, keepOpaqueBody);
                var network = run.RunCoreAsync(stop.Token);
                try
                {
                    outcome = await race.SelectAsync(network, static result => result.IsOk
                        && (result.Value.Opaque?.Status ?? result.Value.Status) is >= 200 and <= 299, ct).ConfigureAwait(false);
                    if (outcome is ServiceWorkerFetchOutcome.Fallback)
                    {
                        var fallback = await network.ConfigureAwait(false);
                        _networkWinner = run;
                        return fallback;
                    }
                }
                finally
                {
                    if (_networkWinner is null)
                    {
                        stop.Cancel();
                        _ = ReleaseRaceResponseAsync(network);
                    }
                }
            }

            if (outcome is ServiceWorkerFetchOutcome.Fallback)
            {
                _serviceWorker = null;
                return null;
            }

            if (outcome is ServiceWorkerFetchOutcome.NetworkError error)
            {
                return Blocked($"The service worker failed the request: {error.Message}.");
            }

            var respond = (ServiceWorkerFetchOutcome.Respond)outcome;
            var served = ServiceWorkerFetchOutcome.ToClientResponse(sent, respond, request.Origin, request.EmbedderPolicy);
            if (served.IsErr)
            {
                respond.Body?.Dispose();
                return Blocked($"Fetch cannot use the service worker's response: {served.Error}.");
            }

            var response = served.Value;
            var status = response.Opaque?.Status ?? response.Status;
            var internalHeaders = response.Opaque?.Headers ?? response.Headers;
            var originalUrls = response.Opaque?.UrlList ?? respond.Response.UrlList;
            var urls = originalUrls.Count > 0 ? originalUrls : response.UrlList;
            if (IsRedirect(status, internalHeaders))
            {
                respond.Body?.Dispose();
                if (request.Redirect == RequestRedirect.Manual)
                {
                    if (request.Integrity.Length > 0)
                    {
                        return Blocked("An opaque response cannot be checked against the request's integrity metadata.");
                    }

                    return Result<NetworkResponse, FetchFailure>.Ok(new NetworkResponse(ResponseType.OpaqueRedirect,
                        0, "", new HttpHeaders(), urls, null, null, opaque: null));
                }

                // Fetch §2.2.6: a constructed response has no base URL for a relative Location.
                var refusal = Redirect(status, originalUrls.Count == 0 ? null : originalUrls[^1], internalHeaders);
                return refusal is null ? null : Blocked(refusal);
            }

            if (response.Type != ResponseType.Opaque && MimeTypeBlocks(response.Headers) is { } mimeBlocked)
            {
                respond.Body?.Dispose();
                return Blocked(mimeBlocked);
            }

            var body = respond.Body;
            if (_method == "HEAD" || FetchHeaderRules.IsNullBodyStatus(response.Status))
            {
                body?.Dispose();
                body = null;
            }

            if (request.Integrity.Length > 0)
            {
                await using var source = body;
                try
                {
                    var bytes = source is null ? [] : await respond.ReadBodyAsync(IntegrityBodyLimit, ct).ConfigureAwait(false);
                    if (response.Type == ResponseType.Opaque || bytes is null || !Integrity.Matches(bytes, request.Integrity))
                    {
                        return Blocked("The response does not match the request's integrity metadata.");
                    }

                    body = source is null ? null : OpenBufferedBody(bytes);
                }
                catch (IOException ex)
                {
                    return Result<NetworkResponse, FetchFailure>.Err(new FetchFailure(FetchFailureKind.Transport, ex.Message));
                }
            }

            // The document or element resolves relative URLs against the response's URL.
            _servedUrl = urls[^1];
            Referrer = Referrers.Determine(_referrerPolicy, request.Referrer, Current);

            if (keepOpaqueBody && response.Opaque is { } opaque && _method != "HEAD"
                && await opaque.Body.WaitAsync(ct).ConfigureAwait(false) is OpaqueBody.Buffered buffered)
            {
                body = OpenBufferedBody(buffered.Bytes.ToArray());
            }

            if (originalUrls.Count == 0 && _urlList.Count > 1)
            {
                urls = [.. _urlList];
            }

            return Result<NetworkResponse, FetchFailure>.Ok(
                new NetworkResponse(response.Type, keepOpaqueBody ? status : response.Status, response.StatusText, response.Headers,
                    response.Type == ResponseType.Opaque ? [] : urls, body, owner: null, response.Opaque));
        }

        private static async Task ReleaseRaceResponseAsync(Task<Result<NetworkResponse, FetchFailure>> network)
        {
            try
            {
                if (await network.ConfigureAwait(false) is { IsOk: true } unused)
                {
                    await unused.Value.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // The handler won before the network sent its headers.
            }
        }

        private OpaqueResponseInternals Internals(HttpStreamResponse response, Task<OpaqueBody> body) =>
            new(response.StatusCode, response.Headers.Clone(), [.. _urlList], CredentialsIncluded, body);

        // The response settles at its headers, as for every other type. The Cache API
        // and a service worker can still use the internal body, so it keeps arriving
        // in the background until it is whole, past the subresource limit, too slow,
        // broken or aborted; only the last four drop it.
        private async Task<NetworkResponse> OpaqueAsync(HttpStreamResponse response, CancellationToken ct)
        {
            Task<OpaqueBody> body;
            if (_method == "HEAD" || FetchHeaderRules.IsNullBodyStatus(response.StatusCode))
            {
                await response.DisposeAsync().ConfigureAwait(false);
                body = Task.FromResult<OpaqueBody>(new OpaqueBody.None());
            }
            else
            {
                body = ReadOpaqueBodyAsync(response, ct);
            }

            return new NetworkResponse(ResponseType.Opaque, 0, "", new HttpHeaders(), [], null, null, Internals(response, body));
        }

        private async Task<OpaqueBody> ReadOpaqueBodyAsync(HttpStreamResponse response, CancellationToken ct)
        {
            await using (response.ConfigureAwait(false))
            {
                var reading = new NetworkResponse(ResponseType.Opaque, response.StatusCode, "", response.Headers, [], response.Body,
                    owner: null, opaque: null);
                try
                {
                    var bytes = await client.BufferBodyAsync(reading, buffered: null, GuardedFetch.MaxResponseBytes, ct).ConfigureAwait(false);
                    return bytes.IsOk ? new OpaqueBody.Buffered(bytes.Value) : new OpaqueBody.NotKept();
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
                {
                    return new OpaqueBody.NotKept();
                }
            }
        }

        private Result<NetworkResponse, FetchFailure> DataResponse()
        {
            if (!DataUrl.TryDecode(Current, out var payload))
            {
                return Blocked("The data: URL is invalid.");
            }

            var headers = new HttpHeaders();
            headers.Set("Content-Type", payload.MediaType);
            if (MimeTypeBlocks(headers) is { } mimeBlocked)
            {
                return Blocked(mimeBlocked);
            }

            Stream? body = _method == "HEAD" ? null : OpenBufferedBody(payload.Bytes);
            if (request.Integrity.Length > 0 && !Integrity.Matches(payload.Bytes, request.Integrity))
            {
                return Blocked("The response does not match the request's integrity metadata.");
            }

            return Result<NetworkResponse, FetchFailure>.Ok(
                new NetworkResponse(ResponseType.Basic, 200, "OK", headers, [.. _urlList], body, owner: null, opaque: null));
        }

        // [Fetch] scheme fetch leaves file: to the implementation. A read the guard
        // allows is a basic response.
        private async Task<Result<NetworkResponse, FetchFailure>> FileResponseAsync(CancellationToken ct)
        {
            var file = await request.LocalFiles.ReadAsync(Current, GuardedFetch.MaxResponseBytes, ct).ConfigureAwait(false);
            if (file.IsErr)
            {
                return Result<NetworkResponse, FetchFailure>.Err(new FetchFailure(FetchFailureKind.LocalFile, "The local file could not be read."));
            }

            if (request.Integrity.Length > 0 && !Integrity.Matches(file.Value, request.Integrity))
            {
                return Blocked("The response does not match the request's integrity metadata.");
            }

            var headers = new HttpHeaders();
            if (LocalFileGuard.ContentTypeOf(Current) is { } contentType)
            {
                headers.Set("Content-Type", contentType);
            }

            Stream? body = _method == "HEAD" ? null : OpenBufferedBody(file.Value);
            return Result<NetworkResponse, FetchFailure>.Ok(
                new NetworkResponse(ResponseType.Basic, 200, "OK", headers, [.. _urlList], body, owner: null, opaque: null));
        }

        // Fetch "scheme fetch" for a same-origin blob: URL. Only GET reads a blob.
        private Result<NetworkResponse, FetchFailure> BlobResponse()
        {
            var entry = request.BlobUrlEntry ?? client.BlobUrls.Resolve(Current);
            if (entry is null || _method != "GET")
            {
                return Blocked("The blob: URL names no blob, or the method is not GET.");
            }

            var bytes = entry.Blob.Bytes.ToArray();
            if (request.Integrity.Length > 0 && !Integrity.Matches(bytes, request.Integrity))
            {
                return Blocked("The response does not match the request's integrity metadata.");
            }

            var headers = new HttpHeaders();
            headers.Set("Content-Length", bytes.Length.ToString(CultureInfo.InvariantCulture));
            headers.Set("Content-Type", entry.Blob.Type);
            return Result<NetworkResponse, FetchFailure>.Ok(
                new NetworkResponse(ResponseType.Basic, 200, "OK", headers, [.. _urlList], OpenBufferedBody(bytes), owner: null, opaque: null));
        }

        private static HttpHeaders BasicHeaders(HttpHeaders headers)
        {
            var filtered = new HttpHeaders();
            foreach (var (name, value) in headers.Fields)
            {
                if (!FetchHeaderRules.IsForbiddenResponseHeaderName(name))
                {
                    filtered.Add(name, value);
                }
            }

            return filtered;
        }

        private HttpHeaders CorsHeaders(HttpHeaders headers)
        {
            var exposed = FetchHeaderRules.ExtractListValues(headers, "Access-Control-Expose-Headers");
            var exposeAll = request.Credentials != RequestCredentials.Include && exposed.Contains("*");
            var filtered = new HttpHeaders();
            foreach (var (name, value) in headers.Fields)
            {
                if (FetchHeaderRules.IsForbiddenResponseHeaderName(name))
                {
                    continue;
                }

                if (exposeAll || FetchHeaderRules.IsCorsSafelistedResponseHeaderName(name, exposed))
                {
                    filtered.Add(name, value);
                }
            }

            return filtered;
        }

        private static ResponseType ResponseTypeFor(Tainting tainting) => tainting switch
        {
            Tainting.Cors => ResponseType.Cors,
            Tainting.Opaque => ResponseType.Opaque,
            _ => ResponseType.Basic,
        };

        // [Fetch] main fetch: "should response to request be blocked due to its
        // MIME type" and "... due to nosniff", on the internal response's headers.
        private string? MimeTypeBlocks(HttpHeaders headers)
        {
            var destination = request.Metadata.Destination;
            var scriptLike = destination is Csp.RequestDestination.Script or Csp.RequestDestination.Worker or Csp.RequestDestination.SharedWorker;
            if (!scriptLike && destination != Csp.RequestDestination.Style)
            {
                return null;
            }

            var type = headers.GetFirst("Content-Type") is { } contentType ? MimeTypeRecord.Parse(contentType) : null;
            if (scriptLike && type is not null
                && (type.Type is "audio" or "image" or "video" || type.Essence == "text/csv"))
            {
                return $"A script cannot have the MIME type '{type.Essence}'.";
            }

            if (!FetchHeaderRules.HasNoSniff(headers))
            {
                return null;
            }

            if (scriptLike && (type is null || !MimeSniffing.IsJavaScript(type)))
            {
                return $"X-Content-Type-Options: nosniff blocks a script whose MIME type '{type?.Essence}' is not JavaScript.";
            }

            return destination == Csp.RequestDestination.Style && type?.Essence != "text/css"
                ? $"X-Content-Type-Options: nosniff blocks a style sheet whose MIME type '{type?.Essence}' is not text/css."
                : null;
        }

        private Result<NetworkResponse, FetchFailure> Blocked(string reason) =>
            Result<NetworkResponse, FetchFailure>.Err(BlockedFailure(reason));

        private FetchFailure BlockedFailure(string reason) =>
            client.Fail(Current, new FetchFailure(FetchFailureKind.Blocked, reason));

        private Result<NetworkResponse, FetchFailure> Transport(NetworkError error) =>
            Result<NetworkResponse, FetchFailure>.Err(new FetchFailure(FetchFailureKind.Transport, $"The request failed: {error}."));
    }

    private FetchFailure Fail(StarlingUrl url, FetchFailure failure)
    {
        if (failure.Kind is FetchFailureKind.Blocked or FetchFailureKind.OutsideSite)
        {
            StarlingTelemetry.Counter("net.fetch.blocked", 1);
            StarlingHttpClientLog.RequestBlocked(_log, url.ToString(), failure.Message);
        }

        return failure;
    }

    /// <summary>A request's response tainting.</summary>
    private enum Tainting
    {
        Basic,
        Cors,
        Opaque,
    }
}
