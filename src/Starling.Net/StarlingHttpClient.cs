using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Net.Http.Cookies;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net;

internal static partial class StarlingHttpClientLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "HTTP request failed: {Error}")]
    public static partial void RequestFailed(ILogger logger, string error);
}

/// <summary>
/// Top-level HTTP client. A thin browser-policy layer over .NET's
/// <see cref="System.Net.Http.HttpClient"/> (HTTP/1.1 + HTTP/2 over a
/// <see cref="SocketsHttpHandler"/>). We keep the pieces a browser must own and
/// that the default handler would otherwise do automatically:
/// <list type="bullet">
///   <item>Redirects are <b>not</b> auto-followed — callers observe each hop
///   (<see cref="SocketsHttpHandler.AllowAutoRedirect"/> is false).</item>
///   <item>Cookies come from our <see cref="CookieJar"/>, not
///   <see cref="System.Net.CookieContainer"/> (which lacks PSL / prefix rules).</item>
///   <item>Server certificates use platform trust via
///   <see cref="SecureConnector"/>, and the verified leaf is surfaced on the
///   response for the shell lock UI.</item>
/// </list>
/// </summary>
public sealed partial class StarlingHttpClient : IDisposable
{
    private readonly StarlingHttpClientOptions _options;
    private readonly System.Net.Http.HttpClient _http;
    private readonly HttpMessageHandler _handler;
    private readonly SecureConnector? _connector;
    private readonly CancellationTokenSource? _scope;
    private readonly CancellationToken _scopeLifetime;
    private readonly ILogger _log;
    private readonly StarlingHttpClient _cacheOwner;
    private readonly Lock _cacheGate = new();
    private HttpResponseCache? _responses;
    private readonly Site? _documentSite;
    private volatile bool _disposed;

    public StarlingHttpClient() : this(new StarlingHttpClientOptions()) { }

    public StarlingHttpClient(StarlingHttpClientOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _cacheOwner = this;
        AcceptLanguage = AcceptLanguageValue(options.Languages);
        var loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        _log = loggerFactory.CreateLogger<StarlingHttpClient>();
        if (options.Transport is { } transport)
        {
            _handler = transport;
            _http = CreateClient(transport, ownsHandler: false);
            return;
        }

        _connector = new SecureConnector(options.AlpnProtocols);
        var sockets = CreateSockets(options, _connector);
        _handler = options.SharePageConnections ? new PageConnections(sockets) : sockets;
        _http = CreateClient(_handler, ownsHandler: true);
    }

    private static SocketsHttpHandler CreateSockets(StarlingHttpClientOptions options, SecureConnector connector) =>
        new()
        {
            // Browser policy lives above the transport — the engine follows
            // redirects, our jar drives cookies. Let .NET only decompress.
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            // Preserve the UTF-8 bytes that EventSource already put in this header.
            RequestHeaderEncodingSelector = static (name, _) =>
                name.Equals("Last-Event-ID", StringComparison.OrdinalIgnoreCase) ? Encoding.Latin1 : null,
            ConnectTimeout = options.ConnectTimeout,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            EnableMultipleHttp2Connections = true,
            // Chromium's stream receive window. Cloudflare challenges the SETTINGS
            // frame that the handler sends with its default window of 65535.
            InitialHttp2StreamWindowSize = 6 * 1024 * 1024,
            ConnectCallback = connector.ConnectAsync,
            PlaintextStreamFilter = Http10PersistenceStream.Filter,
        };

    // A realm cancels its requests and sockets on unload. Its document owns the connection pool.
    internal StarlingHttpClient? CreateRequestScope(StarlingHttpClientOptions options)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ReferenceEquals(_options, options) ? new StarlingHttpClient(this, _documentSite) : null;
    }

    // An outgoing document can still fetch while its replacement loads in another partition.
    internal StarlingHttpClient CreateDocumentScope(StarlingUrl url) => new(this, Site.Of(global::Starling.Url.Origin.Of(url)));

    // A shared worker can outlive the document that owns the connection pool.
    internal StarlingHttpClient(StarlingHttpClient creator) : this(creator._options)
    {
        _documentSite = creator._documentSite;
        HttpCachePersistence = creator.HttpCachePersistence;
    }

    private StarlingHttpClient(StarlingHttpClient document, Site? documentSite)
    {
        _documentSite = documentSite;
        _options = document._options;
        _cacheOwner = document._cacheOwner;
        HttpCachePersistence = document.HttpCachePersistence;
        _log = document._log;
        _connector = document._connector;
        _handler = document._handler;
        AcceptLanguage = document.AcceptLanguage;
        _scope = new CancellationTokenSource();
        _scopeLifetime = _scope.Token;
        _http = CreateClient(_handler, ownsHandler: false);
    }

    private static System.Net.Http.HttpClient CreateClient(HttpMessageHandler handler, bool ownsHandler) =>
        new(handler, disposeHandler: ownsHandler) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>The User-Agent presented on the wire. Surfaced so the JS layer
    /// can keep <c>navigator.userAgent</c> in lockstep with what we actually
    /// send (sites compare the two).</summary>
    public string UserAgent => _options.UserAgent;

    /// <summary>The jar this client reads and fills, or null when it sends no cookies.</summary>
    public CookieJar? CookieJar => _options.CookieJar;

    /// <summary>The user's preferred languages, most preferred first. <c>navigator.languages</c>
    /// reports them, and every request names them in <see cref="AcceptLanguage"/>.</summary>
    public IReadOnlyList<string> Languages => _options.Languages;

    /// <summary>The <c>Accept-Language</c> value of every request: <see cref="Languages"/> in
    /// order, each after the first with a quality value 0.1 lower, down to 0.1.</summary>
    public string AcceptLanguage { get; }

    /// <summary>The blob URL store this client resolves <c>blob:</c> URLs from.</summary>
    public BlobUrlStore BlobUrls => _options.BlobUrls;

    /// <summary>The client's clock, which also times its environment's service worker update checks.</summary>
    public TimeProvider TimeProvider => _options.TimeProvider;

    /// <summary>Applies to Fetch requests and their document scopes. Defaults to memory only.</summary>
    public HttpCachePersistence HttpCachePersistence { get; init; } = new HttpCachePersistence.InMemory();

    private HttpResponseCache ResponseCache()
    {
        lock (_cacheOwner._cacheGate)
        {
            ObjectDisposedException.ThrowIf(_cacheOwner._disposed, _cacheOwner);
            return _cacheOwner._responses ??= new HttpResponseCache(TimeProvider, HttpCachePersistence);
        }
    }

    public Task<Result<HttpResponse, NetworkError>> GetAsync(string url, CancellationToken ct = default)
    {
        var parsed = global::Starling.Url.UrlParser.Parse(url);
        if (parsed.IsErr)
        {
            return Task.FromResult(Result<HttpResponse, NetworkError>.Err(NetworkError.BadUrl));
        }

        return SendAsync(HttpRequest.Get(parsed.Value), ct);
    }

    public Task<Result<HttpResponse, NetworkError>> GetAsync(StarlingUrl url, CancellationToken ct = default)
        => SendAsync(HttpRequest.Get(url), ct);

    /// <summary>GETs <paramref name="url"/> and fails with
    /// <see cref="NetworkError.ResponseTooLarge"/> when the body is longer than
    /// <paramref name="maxBodyBytes"/>. The request timeout bounds the body
    /// read too.</summary>
    public Task<Result<HttpResponse, NetworkError>> GetAsync(StarlingUrl url, int maxBodyBytes, CancellationToken ct)
        => SendLimitedAsync(HttpRequest.Get(url), maxBodyBytes, ct);

    public Task<Result<HttpResponse, NetworkError>> SendAsync(
        HttpRequest request, CancellationToken ct = default)
        => SendLimitedAsync(request, Array.MaxLength, ct);

    /// <summary>Sends <paramref name="request"/> and fails with
    /// <see cref="NetworkError.ResponseTooLarge"/> when the body is longer than
    /// <paramref name="maxBodyBytes"/>. The request timeout bounds the body
    /// read too.</summary>
    public async Task<Result<HttpResponse, NetworkError>> SendLimitedAsync(
        HttpRequest request, int maxBodyBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBodyBytes);

        var url = request.Url;

        if (url.IsBlob)
        {
            return BlobResponse(request);
        }

        if (!url.IsHttp && !url.IsHttps)
        {
            return Result<HttpResponse, NetworkError>.Err(NetworkError.UnsupportedScheme);
        }

        if (string.IsNullOrEmpty(url.Host))
        {
            return Result<HttpResponse, NetworkError>.Err(NetworkError.BadUrl);
        }

        var port = url.Port ?? url.DefaultPort ?? (url.IsHttps ? 443 : 80);
        if (port is < 1 or > 65535)
        {
            return Result<HttpResponse, NetworkError>.Err(NetworkError.BadUrl);
        }

        AddUserAgentHeaders(request);
        ApplyRequestCookies(request, url);

        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        requestCts.CancelAfter(_options.RequestTimeout);

        using var httpSpan = StarlingTelemetry.Span("net", "http");
        Activity.Current?.SetTag("http.method", request.Method);
        Activity.Current?.SetTag("http.url", url.ToString());
        Activity.Current?.SetTag("server.address", url.Host);
        Activity.Current?.SetTag("server.port", port);
        StarlingTelemetry.Counter("net.http.requests", 1);

        using var message = BuildRequestMessage(request);
        if (!request.Body.IsEmpty)
        {
            StarlingTelemetry.Counter("net.http.bytes_out", request.Body.Length);
        }

        try
        {
            var sendStart = Stopwatch.GetTimestamp();
            using var response = await _http.SendAsync(
                message, HttpCompletionOption.ResponseHeadersRead, requestCts.Token).ConfigureAwait(false);
            var responseStart = Stopwatch.GetTimestamp();

            using var closeOnUnload = _scopeLifetime.UnsafeRegister(static body => ((HttpResponseMessage)body!).Dispose(), response);
            var body = await ReadBodyAsync(response.Content, maxBodyBytes, requestCts.Token).ConfigureAwait(false);
            if (body is null)
            {
                RecordError(NetworkError.ResponseTooLarge);
                return Result<HttpResponse, NetworkError>.Err(NetworkError.ResponseTooLarge);
            }

            // The pool may serve this request on a freed connection while the
            // connection it caused is still opening; that one did not carry it.
            if (message.Options.TryGetValue(SecureConnector.TimingKey, out var connection) && connection.ConnectEnd > responseStart)
            {
                connection = null;
            }

            // A new connection opens after the send began; the request starts once it is open.
            var timing = new ResponseTiming(Math.Max(sendStart, connection?.ConnectEnd ?? sendStart), responseStart, Stopwatch.GetTimestamp())
            {
                Connection = connection,
            };
            var result = BuildResponse(response, url, port, body, timing);

            StoreResponseCookies(result.Headers, url);
            Activity.Current?.SetTag("http.status_code", result.StatusCode);
            Activity.Current?.SetTag("network.protocol.version", response.Version.ToString());
            Activity.Current?.SetTag("http.response.body.size", body.Length);
            StarlingTelemetry.Counter("net.http.bytes_in", body.Length);
            if (result.StatusCode >= 500)
            {
                Activity.Current?.SetStatus(ActivityStatusCode.Error, $"HTTP {result.StatusCode}");
            }
            return Result<HttpResponse, NetworkError>.Ok(result);
        }
        catch (OperationCanceledException ex)
        {
            // The caller's token, not the linked timeout's, so the caller can tell its own cancellation apart.
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ex.Message, ex, ct);
            }

            // Disposal cancels the requests in flight. That is not a failure.
            if (_disposed)
            {
                return Result<HttpResponse, NetworkError>.Err(NetworkError.Canceled);
            }

            RecordError(NetworkError.RequestTimeout);
            return Result<HttpResponse, NetworkError>.Err(NetworkError.RequestTimeout);
        }
        catch (HttpRequestException ex)
        {
            var error = MapException(ex);
            RecordError(error);
            return Result<HttpResponse, NetworkError>.Err(error);
        }
    }

    /// <summary>Reads the whole body, or returns null as soon as it is longer
    /// than <paramref name="maxBodyBytes"/>.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpContent content, int maxBodyBytes, CancellationToken ct)
    {
        if (maxBodyBytes == Array.MaxLength)
        {
            return await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }

        var length = content.Headers.ContentLength;
        if (length > maxBodyBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await ReadBodyAsync(stream, length, maxBodyBytes, ct).ConfigureAwait(false);
    }

    private static readonly StreamPipeReaderOptions BodyReaderOptions = new(bufferSize: 16 * 1024, leaveOpen: true);

    private static async ValueTask<byte[]?> ReadBodyAsync(Stream stream, long? length, int maxBodyBytes, CancellationToken ct)
    {
        // Do not reserve a large array on the strength of a header alone.
        if (length is not (> 0 and <= 1024 * 1024))
        {
            return await ReadRemainingAsync(stream, maxBodyBytes, ct).ConfigureAwait(false);
        }

        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (count < bytes.Length)
        {
            return bytes.AsSpan(0, count).ToArray();
        }

        // A custom transport can supply more bytes than it declared.
        var probe = ArrayPool<byte>.Shared.Rent(1);
        try
        {
            if (await stream.ReadAsync(probe.AsMemory(0, 1), ct).ConfigureAwait(false) == 0)
            {
                return bytes;
            }

            return count == maxBodyBytes ? null
                : await ReadRemainingAsync(stream, maxBodyBytes, ct, bytes, probe[0]).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(probe);
        }
    }

    internal static async ValueTask<byte[]?> ReadRemainingAsync(Stream stream, int maxBodyBytes, CancellationToken ct,
        byte[]? prefix = null, byte extra = 0)
    {
        var offset = prefix is null ? 0 : prefix.Length + 1;
        var reader = PipeReader.Create(stream, BodyReaderOptions);
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(ct).ConfigureAwait(false);
                var buffer = read.Buffer;
                if (buffer.Length > maxBodyBytes - offset)
                {
                    return null;
                }

                if (read.IsCompleted)
                {
                    if (prefix is null)
                    {
                        return buffer.ToArray();
                    }

                    var result = GC.AllocateUninitializedArray<byte>(offset + (int)buffer.Length);
                    prefix.CopyTo(result, 0);
                    result[offset - 1] = extra;
                    buffer.CopyTo(result.AsSpan(offset));
                    return result;
                }

                // Retain the pooled segments until EOF to copy only once.
                reader.AdvanceTo(buffer.Start, buffer.End);
            }
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    private HttpRequestMessage BuildRequestMessage(HttpRequest request)
    {
        var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Url.ToString())
        {
            // ALPN chooses the wire protocol; fall back to HTTP/1.1 if the peer
            // does not offer HTTP/2.
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (!request.Body.IsEmpty)
        {
            message.Content = new ReadOnlyMemoryContent(request.Body);
        }

        foreach (var header in request.Headers.Fields)
        {
            // Content-* headers belong on the content object; everything else on
            // the request. TryAddWithoutValidation keeps values verbatim.
            if (!message.Headers.TryAddWithoutValidation(header.Key, header.Value))
            {
                message.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return message;
    }

    private HttpResponse BuildResponse(HttpResponseMessage message, StarlingUrl url, int port, byte[] body, ResponseTiming timing)
    {
        var protocol = VersionString(message.Version);
        var response = new HttpResponse(
            protocol,
            (int)message.StatusCode,
            message.ReasonPhrase ?? string.Empty,
            ReadHeaders(message),
            body,
            timing)
        {
            Security = new ConnectionSecurity(
                protocol,
                url.IsHttps,
                url.IsHttps ? _connector?.CertificateFor(url.Host!, port) : null),
        };
        return response;
    }

    // [Fetch] "HTTP-network-or-cache fetch" step 8.17: the user agent adds its
    // default User-Agent and Accept-Language when the request has none.
    private void AddUserAgentHeaders(HttpRequest request)
    {
        if (!request.Headers.Contains("User-Agent"))
        {
            request.Headers.Set("User-Agent", _options.UserAgent);
        }

        if (!request.Headers.Contains("Accept-Language"))
        {
            request.Headers.Set("Accept-Language", AcceptLanguage);
        }
    }

    private static string AcceptLanguageValue(IReadOnlyList<string> languages)
    {
        ArgumentNullException.ThrowIfNull(languages);
        if (languages.Count == 0)
        {
            throw new ArgumentException("At least one language is required.", nameof(languages));
        }

        var value = new System.Text.StringBuilder();
        for (var i = 0; i < languages.Count; i++)
        {
            var tag = languages[i];
            if (string.IsNullOrWhiteSpace(tag) || tag.AsSpan().IndexOfAny(LanguageTagDelimiters) >= 0)
            {
                throw new ArgumentException($"'{tag}' is not a language tag.", nameof(languages));
            }

            if (i > 0)
            {
                value.Append(',');
            }

            value.Append(tag);
            if (i > 0)
            {
                var quality = Math.Max(1, 10 - i);
                value.Append(";q=0.").Append(quality.ToString(CultureInfo.InvariantCulture));
            }
        }

        return value.ToString();
    }

    private static readonly System.Buffers.SearchValues<char> LanguageTagDelimiters = System.Buffers.SearchValues.Create(",; \t\r\n");

    private static HttpHeaders ReadHeaders(HttpResponseMessage message)
    {
        var headers = new HttpHeaders();
        // NonValidated preserves raw values and duplicates (notably repeated
        // Set-Cookie), which the fetch/XHR bindings depend on.
        foreach (var header in message.Headers.NonValidated)
        {
            if (header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var option in Http10PersistenceStream.ServerConnectionOptions(header.Value))
                {
                    headers.Add(header.Key, option);
                }

                continue;
            }

            foreach (var value in header.Value)
            {
                headers.Add(header.Key, value);
            }
        }
        foreach (var header in message.Content.Headers.NonValidated)
        {
            foreach (var value in header.Value)
            {
                headers.Add(header.Key, value);
            }
        }

        return headers;
    }

    private static string VersionString(Version version) => version switch
    {
        { Major: 1, Minor: 0 } => "HTTP/1.0",
        { Major: 1 } => "HTTP/1.1",
        { Major: 2 } => "HTTP/2",
        { Major: 3 } => "HTTP/3",
        _ => $"HTTP/{version.Major}.{version.Minor}",
    };

    private void RecordError(NetworkError error)
    {
        var message = error.ToString();
        StarlingTelemetry.Counter("net.http.failures", 1);
        Activity.Current?.SetStatus(ActivityStatusCode.Error, message);
        StarlingHttpClientLog.RequestFailed(_log, message);
    }

    private static NetworkError MapException(HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => NetworkError.DnsFailure,
        HttpRequestError.ConnectionError => NetworkError.ConnectFailed,
        HttpRequestError.SecureConnectionError =>
            ex.InnerException is System.Security.Authentication.AuthenticationException
                ? NetworkError.TlsCertificateRejected
                : NetworkError.TlsHandshakeFailed,
        HttpRequestError.HttpProtocolError => NetworkError.ProtocolError,
        HttpRequestError.VersionNegotiationError => NetworkError.ProtocolError,
        _ => NetworkError.TransportFailure,
    };

    /// <summary>
    /// Inject the cookie jar's view of the world into the request, but only when
    /// the caller hasn't already supplied a Cookie header.
    /// </summary>
    private void ApplyRequestCookies(HttpRequest request, StarlingUrl url)
    {
        if (_options.CookieJar is { } jar && !request.Headers.Contains("Cookie"))
        {
            var cookieHeader = jar.BuildCookieHeader(url);
            if (cookieHeader.Length > 0)
            {
                request.Headers.Set("Cookie", cookieHeader);
            }
        }
    }

    /// <summary>Persist any Set-Cookie headers from the response into the jar.</summary>
    private void StoreResponseCookies(HttpHeaders headers, StarlingUrl url)
    {
        if (_options.CookieJar is { } jar)
        {
            var setCookies = headers.GetAll("Set-Cookie");
            if (setCookies.Count > 0)
            {
                jar.StoreFromHeaders(url, setCookies);
            }
        }
    }

    // Fetch "scheme fetch" for blob: GET only, from the entry resolved when
    // the request was made or else from the store now.
    private Result<HttpResponse, NetworkError> BlobResponse(HttpRequest request)
    {
        var blob = request.BlobUrlEntry ?? _options.BlobUrls.Resolve(request.Url);
        if (blob is null || request.Method != "GET")
        {
            return Result<HttpResponse, NetworkError>.Err(NetworkError.BlobUnavailable);
        }

        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var headers = new HttpHeaders();
        headers.Set("Content-Length", blob.Blob.Size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        headers.Set("Content-Type", blob.Blob.Type);
        return Result<HttpResponse, NetworkError>.Ok(new HttpResponse("HTTP/1.1", 200, "OK", headers, blob.Blob.Bytes,
            new ResponseTiming(start, start, System.Diagnostics.Stopwatch.GetTimestamp())));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AbortWebSockets();
        _http.Dispose();
        _scope?.Cancel();
        _scope?.Dispose();
        lock (_cacheGate)
        {
            _responses?.Dispose();
            _responses = null;
        }
    }
}

public sealed class StarlingHttpClientOptions
{
    internal bool SharePageConnections { get; init; }

    /// <summary>
    /// Browser-identifying User-Agent presented on every request. Many sites
    /// (notably google.com) sniff this and serve a degraded, JS-free page to any
    /// UA they don't recognise as a modern browser, so we present as a current
    /// Chrome on macOS. Injected by <see cref="StarlingHttpClient.SendAsync"/>
    /// when the request doesn't already carry a User-Agent.
    /// </summary>
    public const string DefaultUserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 "
        + "(KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36";

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public string UserAgent { get; init; } = DefaultUserAgent;
    public IReadOnlyList<string> AlpnProtocols { get; init; } = ["h2", "http/1.1"];
    public CookieJar? CookieJar { get; init; }

    /// <summary>Answers every HTTP request in place of the network, for a replay of recorded responses.
    /// Null sends requests over sockets. The client applies its cookie, redirect and CORS rules to the
    /// answers, so the handler must not follow redirects or keep cookies. With a transport set, a
    /// WebSocket connection fails and makes no network request. The caller owns the handler: no client
    /// disposes it, and several clients call it at once.</summary>
    public HttpMessageHandler? Transport { get; init; }

    /// <summary>The user's preferred languages as BCP 47 tags, most preferred first. At least one.</summary>
    public IReadOnlyList<string> Languages { get; init; } = DefaultLanguages;

    /// <summary>The languages of <see cref="Languages"/> unless a host sets its own.</summary>
    public static IReadOnlyList<string> DefaultLanguages { get; } = ["en-US", "en"];

    /// <summary>The clock of the CORS-preflight cache.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>The session's blob URL store. Share one store among every
    /// client of a session so that loaders see the page's blob URLs.</summary>
    public BlobUrlStore BlobUrls { get; init; } = new();

    /// <summary>
    /// Optional logger factory. When set, the client emits per-request log
    /// messages. Tracing spans and metrics are always emitted via
    /// <see cref="Starling.Common.Diagnostics.StarlingTelemetry"/> regardless.
    /// Defaults to <see cref="NullLoggerFactory.Instance"/>.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }
}

public enum NetworkError
{
    BadUrl,
    UnsupportedScheme,
    DnsFailure,
    ConnectFailed,
    ConnectTimeout,
    RequestTimeout,
    TlsHandshakeFailed,
    TlsCertificateRejected,
    TransportFailure,
    ProtocolError,
    /// <summary>A <c>blob:</c> URL with no entry, or a method other than GET.</summary>
    BlobUnavailable,

    /// <summary>The body is longer than the caller's limit.</summary>
    ResponseTooLarge,

    /// <summary>A Content Security Policy blocked the request.</summary>
    BlockedByContentSecurityPolicy,

    /// <summary>The client was disposed before the response arrived.</summary>
    Canceled,
}
