// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Net.Http;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net;

public sealed partial class StarlingHttpClient
{
    private readonly ConcurrentDictionary<WebSocketConnection, byte> _webSockets = new();

    /// <summary>
    /// Opens a WebSocket connection with the browser policy of
    /// <see cref="SendAsync"/>: the platform validates server certificates, the jar
    /// supplies and stores cookies, and the request carries this client's
    /// User-Agent and the given <c>Origin</c>. Redirects fail the handshake.
    /// Disposing this client aborts every connection it opened.
    /// </summary>
    /// <remarks><paramref name="url"/> is a <c>ws</c> or <c>wss</c> URL.
    /// <paramref name="origin"/> is the ASCII serialization of the document's
    /// origin, which is <c>null</c> for an opaque origin. <paramref name="csp"/>
    /// is the document's CSP list, which connect-src of decides.</remarks>
    public async Task<Result<WebSocketConnection, NetworkError>> ConnectWebSocketAsync(
        StarlingUrl url, IReadOnlyList<string> protocols, string origin, Csp.CspList csp, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(protocols);
        ArgumentNullException.ThrowIfNull(origin);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var secure = url.Scheme == "wss";
        if (!secure && url.Scheme != "ws")
        {
            return Result<WebSocketConnection, NetworkError>.Err(NetworkError.UnsupportedScheme);
        }

        if (string.IsNullOrEmpty(url.Host))
        {
            return Result<WebSocketConnection, NetworkError>.Err(NetworkError.BadUrl);
        }

        // A WebSocket opens its own connection, which an injected transport cannot answer.
        if (_options.Transport is not null)
        {
            RecordError(NetworkError.ConnectFailed);
            return Result<WebSocketConnection, NetworkError>.Err(NetworkError.ConnectFailed);
        }

        // Cookies and their scope are those of the equivalent HTTP request.
        var httpUrl = url with { Scheme = secure ? "https" : "http" };

        // [Fetch] "establish a WebSocket connection" fetches the http(s) form of the URL, so CSP sees that.
        if (csp.BlocksRequest(Csp.RequestMetadata.ScriptApi(Csp.RequestDestination.Empty), "", httpUrl, httpUrl, 0))
        {
            return Result<WebSocketConnection, NetworkError>.Err(NetworkError.BlockedByContentSecurityPolicy);
        }
        var host = url.Host;
        var socket = new ClientWebSocket();
        var options = socket.Options;
        options.CollectHttpResponseDetails = true;
        options.SetRequestHeader("User-Agent", _options.UserAgent);
        options.SetRequestHeader("Origin", origin);
        if (_options.CookieJar is { } jar && jar.BuildCookieHeader(httpUrl) is { Length: > 0 } cookie)
        {
            options.SetRequestHeader("Cookie", cookie);
        }

        foreach (var protocol in protocols)
        {
            options.AddSubProtocol(protocol);
        }

        if (secure)
        {
            options.RemoteCertificateValidationCallback = (_, cert, _, errors) => SecureConnector.Verify(host, cert, errors);
        }

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(_options.RequestTimeout);
        var connection = new WebSocketConnection(socket, this);
        _webSockets.TryAdd(connection, 0);
        try
        {
            await socket.ConnectAsync(new Uri(url.ToString()), connectCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or HttpRequestException)
        {
            StoreHandshakeCookies(socket, httpUrl);
            connection.Dispose();
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }

            // Disposal aborts the sockets that are connecting. That is not a failure.
            if (_disposed)
            {
                return Result<WebSocketConnection, NetworkError>.Err(NetworkError.Canceled);
            }

            var error = ex switch
            {
                OperationCanceledException => NetworkError.RequestTimeout,
                { InnerException: HttpRequestException inner } => MapException(inner),
                HttpRequestException direct => MapException(direct),
                _ => NetworkError.ProtocolError,
            };
            RecordError(error);
            return Result<WebSocketConnection, NetworkError>.Err(error);
        }

        StoreHandshakeCookies(socket, httpUrl);
        if (_disposed)
        {
            connection.Dispose();
            throw new ObjectDisposedException(nameof(StarlingHttpClient));
        }

        return Result<WebSocketConnection, NetworkError>.Ok(connection);
    }

    /// <summary>
    /// Sends <paramref name="request"/> and returns once the response headers
    /// arrive, with the body left on the wire for the caller to read. The
    /// request timeout covers only the wait for headers. Redirects are returned,
    /// not followed. The caller disposes the response.
    /// </summary>
    /// <remarks>When <paramref name="includeCredentials"/> is false the jar
    /// neither supplies cookies nor stores the response's cookies.</remarks>
    public Task<Result<HttpStreamResponse, NetworkError>> OpenStreamAsync(HttpRequest request, bool includeCredentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        PrepareHeaders(request, includeCredentials);
        return SendStreamAsync(request, null, includeCredentials, ct);
    }

    private void PrepareHeaders(HttpRequest request, bool includeCredentials)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AddUserAgentHeaders(request);
        if (includeCredentials && (request.Url.IsHttp || request.Url.IsHttps))
        {
            ApplyRequestCookies(request, request.Url);
        }
    }

    private async Task<Result<HttpStreamResponse, NetworkError>> SendStreamAsync(HttpRequest request, Site? partition, bool includeCredentials, CancellationToken ct)
    {
        var url = request.Url;
        if (!url.IsHttp && !url.IsHttps)
        {
            return Result<HttpStreamResponse, NetworkError>.Err(NetworkError.UnsupportedScheme);
        }

        if (string.IsNullOrEmpty(url.Host))
        {
            return Result<HttpStreamResponse, NetworkError>.Err(NetworkError.BadUrl);
        }

        var port = url.Port ?? url.DefaultPort ?? (url.IsHttps ? 443 : 80);
        using var httpSpan = StarlingTelemetry.Span("net", "http");
        Activity.Current?.SetTag("http.method", request.Method);
        Activity.Current?.SetTag("http.url", url.ToString());
        Activity.Current?.SetTag("server.address", url.Host);
        Activity.Current?.SetTag("server.port", port);
        StarlingTelemetry.Counter("net.http.requests", 1);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(_options.RequestTimeout);
        var message = BuildRequestMessage(request);
        HttpResponseMessage? response = null;
        try
        {
            var connector = _connector;
            if (_handler is PageConnections connections && partition is not null && url.IsHttps && request.Method == "GET"
                && !request.Headers.Contains("Cookie") && !request.Headers.Contains("Authorization")
                && string.IsNullOrEmpty(url.Username) && string.IsNullOrEmpty(url.Password))
            {
                connector = connections.Select(message, new(partition, url.Host, port, includeCredentials)) ?? connector;
            }

            var sendStart = Stopwatch.GetTimestamp();
            response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, lifetime.Token).ConfigureAwait(false);
            var responseStart = Stopwatch.GetTimestamp();
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
            var body = await response.Content.ReadAsStreamAsync(lifetime.Token).ConfigureAwait(false);
            var headers = ReadHeaders(response);
            if (includeCredentials)
            {
                StoreResponseCookies(headers, url);
            }

            // The pool may serve this request on a freed connection while the
            // connection it caused is still opening; that one did not carry it.
            if (message.Options.TryGetValue(SecureConnector.TimingKey, out var connection) && connection.ConnectEnd > responseStart)
            {
                connection = null;
            }

            var protocol = VersionString(response.Version);
            var result = new HttpStreamResponse((int)response.StatusCode, response.ReasonPhrase ?? "", headers, body, response, message, lifetime, _scopeLifetime)
            {
                // A new connection opens after the send began; the request starts once it is open.
                RequestStart = Math.Max(sendStart, connection?.ConnectEnd ?? sendStart),
                ResponseStart = responseStart,
                Connection = connection,
                Security = new ConnectionSecurity(protocol, url.IsHttps, url.IsHttps ? connector?.CertificateFor(url.Host!, port) : null),
            };
            Activity.Current?.SetTag("http.status_code", result.StatusCode);
            Activity.Current?.SetTag("network.protocol.version", response.Version.ToString());
            if (result.StatusCode >= 500)
            {
                Activity.Current?.SetStatus(ActivityStatusCode.Error, $"HTTP {result.StatusCode}");
            }

            return Result<HttpStreamResponse, NetworkError>.Ok(result);
        }
        catch (OperationCanceledException ex)
        {
            Release();

            // The caller's token, not the linked timeout's, so the caller can tell its own cancellation apart.
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ex.Message, ex, ct);
            }

            // Disposal cancels the requests in flight. That is not a failure.
            if (_disposed)
            {
                return Result<HttpStreamResponse, NetworkError>.Err(NetworkError.Canceled);
            }

            RecordError(NetworkError.RequestTimeout);
            Activity.Current?.SetStatus(ActivityStatusCode.Error, nameof(NetworkError.RequestTimeout));
            return Result<HttpStreamResponse, NetworkError>.Err(NetworkError.RequestTimeout);
        }
        catch (HttpRequestException ex)
        {
            Release();
            var error = MapException(ex);
            RecordError(error);
            Activity.Current?.SetStatus(ActivityStatusCode.Error, error.ToString());
            return Result<HttpStreamResponse, NetworkError>.Err(error);
        }
        catch
        {
            Release();
            throw;
        }

        void Release()
        {
            response?.Dispose();
            message.Dispose();
            lifetime.Dispose();
        }
    }

    internal void Forget(WebSocketConnection connection) => _webSockets.TryRemove(connection, out _);

    private void AbortWebSockets()
    {
        foreach (var connection in _webSockets.Keys)
        {
            connection.Dispose();
        }
    }

    private void StoreHandshakeCookies(ClientWebSocket socket, StarlingUrl httpUrl)
    {
        if (_options.CookieJar is not { } jar || socket.HttpResponseHeaders is not { } headers)
        {
            return;
        }

        foreach (var (name, values) in headers)
        {
            if (name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                jar.StoreFromHeaders(httpUrl, [.. values]);
            }
        }
    }
}

/// <summary>An open WebSocket that a <see cref="StarlingHttpClient"/> tracks
/// until it is disposed.</summary>
public sealed class WebSocketConnection : IDisposable
{
    private readonly StarlingHttpClient _owner;
    private int _disposed;

    internal WebSocketConnection(ClientWebSocket socket, StarlingHttpClient owner)
    {
        Socket = socket;
        _owner = owner;
    }

    /// <summary>The connected socket. Only one send and one receive may run at a time.</summary>
    public ClientWebSocket Socket { get; }

    /// <summary>The subprotocol the server selected, or the empty string.</summary>
    public string Protocol => Socket.SubProtocol ?? "";

    /// <summary>Aborts the socket if it is still open and stops tracking it.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _owner.Forget(this);
        Socket.Abort();
        Socket.Dispose();
    }
}

/// <summary>A response whose body is still being received.</summary>
public sealed class HttpStreamResponse : IAsyncDisposable
{
    private readonly HttpResponseMessage? _response;
    private readonly CancellationTokenRegistration _closeOnUnload;
    private readonly HttpRequestMessage? _request;
    private readonly CancellationTokenSource? _lifetime;

    internal HttpStreamResponse(int statusCode, string reasonPhrase, HttpHeaders headers, Stream body, HttpResponseMessage response, HttpRequestMessage request, CancellationTokenSource lifetime, CancellationToken scopeLifetime = default)
        : this(statusCode, reasonPhrase, headers, body)
    {
        _response = response;
        _closeOnUnload = scopeLifetime.UnsafeRegister(static body => ((HttpResponseMessage)body!).Dispose(), response);
        _request = request;
        _lifetime = lifetime;
    }

    internal HttpStreamResponse(int statusCode, string reasonPhrase, HttpHeaders headers, Stream body)
    {
        StatusCode = statusCode;
        ReasonPhrase = reasonPhrase;
        Headers = headers;
        Body = body;
    }

    public int StatusCode { get; }

    /// <summary>The status message, empty when the response had none (as in HTTP/2).</summary>
    public string ReasonPhrase { get; }

    public HttpHeaders Headers { get; }

    /// <summary>The body as it arrives. Reads end at the end of the response.</summary>
    public Stream Body { get; internal set; }

    /// <summary>When the request went out on its connection, as a <see cref="Stopwatch.GetTimestamp"/> value.</summary>
    public required long RequestStart { get; init; }

    /// <summary>When the response headers arrived, as a <see cref="Stopwatch.GetTimestamp"/> value.</summary>
    public required long ResponseStart { get; init; }

    /// <summary>The connection that this request opened. Null when the request reused a pooled connection.</summary>
    public required ConnectionTiming? Connection { get; init; }

    public required ConnectionSecurity Security { get; init; }

    public async ValueTask DisposeAsync()
    {
        _closeOnUnload.Dispose();
        if (_lifetime is not null)
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }
        await Body.DisposeAsync().ConfigureAwait(false);
        _response?.Dispose();
        _request?.Dispose();
        _lifetime?.Dispose();
    }
}
