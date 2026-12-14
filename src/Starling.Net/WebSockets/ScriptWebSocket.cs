// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Starling.Url;

namespace Starling.Net.WebSockets;

// The WebSockets Standard has no unknown binary type. A new socket uses blob.
public enum BinaryType
{
    Blob = 0,
    Arraybuffer = 1,
}

/// <summary>The <c>readyState</c> values of <c>WebSocket</c>.</summary>
public enum WebSocketReadyState : ushort
{
    Connecting = 0,
    Open = 1,
    Closing = 2,
    Closed = 3,
}

/// <summary>Why <c>close(code, reason)</c> rejected its arguments.</summary>
public enum WebSocketCloseRejection
{
    None = 0,

    /// <summary>The code is neither 1000 nor in 3000–4999. Script sees <c>InvalidAccessError</c>.</summary>
    InvalidCode = 1,

    /// <summary>The reason is longer than 123 UTF-8 bytes. Script sees <c>SyntaxError</c>.</summary>
    ReasonTooLong = 2,
}

/// <summary>An event that <c>WebSocket</c> fires, in a task of its own.</summary>
public abstract record WebSocketEvent
{
    private WebSocketEvent()
    {
    }

    public sealed record Opened : WebSocketEvent;

    public sealed record TextMessage(string Data) : WebSocketEvent;

    public sealed record BinaryMessage(byte[] Data) : WebSocketEvent;

    /// <summary>The connection failed: fire <c>error</c>, then an unclean
    /// <c>close</c> with code 1006.</summary>
    public sealed record Failed : WebSocketEvent;

    /// <summary>The connection closed without failing: fire <c>close</c>.</summary>
    public sealed record Closed(bool WasClean, ushort Code, string Reason) : WebSocketEvent;
}

/// <summary>
/// The state and connection of one script <c>WebSocket</c> (WebSockets
/// Standard). Public members run on the page's script thread. The network
/// loop changes state only through tasks it posts to that thread.
/// </summary>
public sealed class ScriptWebSocket
{
    private const ushort AbnormalClosure = 1006;
    private const ushort NoStatusReceived = 1005;
    private const int MaxReasonBytes = 123;
    private static readonly TimeSpan CloseHandshakeTimeout = TimeSpan.FromSeconds(10);

    private readonly WebSocketTarget _target;
    private readonly ScriptTaskHost _host;
    private readonly Action<WebSocketEvent> _dispatch;
    private readonly Channel<Outgoing> _outgoing = Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });

    // Cancelled by close() while connecting, or when the closing handshake times out.
    private readonly CancellationTokenSource _abort = new();
    private volatile bool _failRequested;
    private volatile bool _finished;
    private IDisposable? _closingScope;
    private WebSocketReadyState _state = WebSocketReadyState.Connecting;

    private ScriptWebSocket(WebSocketTarget target, ScriptTaskHost host, Action<WebSocketEvent> dispatch)
    {
        _target = target;
        _host = host;
        _dispatch = dispatch;
    }

    /// <summary>The serialized <c>ws</c> or <c>wss</c> URL.</summary>
    public string Url => _target.Url.ToString();

    /// <summary>The ASCII serialization of the URL's origin, which message events carry.</summary>
    public string Origin => UrlComponents.SerializedOrigin(_target.Url);

    public ushort ReadyState => (ushort)_state;

    /// <summary>Bytes passed to <c>send</c> that the network has not yet sent.
    /// Data sent after the socket started closing stays counted.</summary>
    public ulong BufferedAmount { get; private set; }

    /// <summary>Always empty, because the handshake offers no extensions.</summary>
    public string Extensions => "";

    /// <summary>The subprotocol the server selected, or the empty string.</summary>
    public string Protocol { get; private set; } = "";

    public BinaryType BinaryType { get; set; }

    /// <summary>Creates the socket and starts the opening handshake.
    /// <paramref name="origin"/> is the document's serialized origin and
    /// <paramref name="csp"/> its CSP list. <paramref name="dispatch"/> runs in posted tasks and fires events on the
    /// script object.</summary>
    public static ScriptWebSocket Open(WebSocketTarget target, string origin, Csp.CspList csp, ScriptTaskHost host, Action<WebSocketEvent> dispatch)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(dispatch);
        var socket = new ScriptWebSocket(target, host, dispatch);
        // Count the handshake from the constructor on, so a page that checks
        // for idle right after creating the socket already sees it.
        var handshake = host.TrackPending();
        _ = Task.Run(() => socket.RunAsync(origin, csp, handshake), CancellationToken.None);
        return socket;
    }

    /// <summary><c>send()</c>. Returns false while the socket is connecting,
    /// where script sees <c>InvalidStateError</c>.</summary>
    public bool TrySend(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TrySend(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text);
    }

    /// <inheritdoc cref="TrySend(string)"/>
    public bool TrySend(ReadOnlyMemory<byte> data) => TrySend(data.ToArray(), WebSocketMessageType.Binary);

    /// <summary><c>close(code, reason)</c>. A null <paramref name="code"/> or
    /// <paramref name="reason"/> means the argument was not passed. Changes no
    /// state when it rejects the arguments.</summary>
    public WebSocketCloseRejection Close(int? code, string? reason)
    {
        if (code is { } c && c != 1000 && c is < 3000 or > 4999)
        {
            return WebSocketCloseRejection.InvalidCode;
        }

        reason ??= "";
        if (Encoding.UTF8.GetByteCount(reason) > MaxReasonBytes)
        {
            return WebSocketCloseRejection.ReasonTooLong;
        }

        switch (_state)
        {
            case WebSocketReadyState.Connecting:
                _state = WebSocketReadyState.Closing;
                _failRequested = true;
                _abort.Cancel();
                break;
            case WebSocketReadyState.Open:
                _state = WebSocketReadyState.Closing;
                var status = code is { } given ? (WebSocketCloseStatus)given
                    : reason.Length > 0 ? WebSocketCloseStatus.NormalClosure
                    : WebSocketCloseStatus.Empty;
                Interlocked.Exchange(ref _closingScope, _host.TrackPending())?.Dispose();
                if (_finished)
                {
                    Interlocked.Exchange(ref _closingScope, null)?.Dispose();
                }

                _outgoing.Writer.TryWrite(new Outgoing.CloseFrame(status, reason.Length > 0 ? reason : null));
                _abort.CancelAfter(CloseHandshakeTimeout);
                break;
        }

        return WebSocketCloseRejection.None;
    }

    private bool TrySend(byte[] bytes, WebSocketMessageType type)
    {
        if (_state == WebSocketReadyState.Connecting)
        {
            return false;
        }

        BufferedAmount += (ulong)bytes.Length;
        if (_state == WebSocketReadyState.Open)
        {
            _outgoing.Writer.TryWrite(new Outgoing.Data(bytes, type));
        }

        return true;
    }

    private async Task RunAsync(string origin, Csp.CspList csp, IDisposable handshake)
    {
        var lifetime = _host.Lifetime;
        WebSocketConnection connection;
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime, _abort.Token))
        using (handshake)
        {
            try
            {
                var result = await _host.Client.ConnectWebSocketAsync(_target.Url, _target.Protocols, origin, csp, connectCts.Token).ConfigureAwait(false);
                if (result.IsErr)
                {
                    PostFinal(new WebSocketEvent.Failed());
                    return;
                }

                connection = result.Value;
            }
            catch (Exception) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                // The page disposed its client during teardown.
                return;
            }
            catch (Exception)
            {
                // close() while connecting, or a request the transport rejected
                // before sending, such as a header value it will not encode.
                PostFinal(new WebSocketEvent.Failed());
                return;
            }

            var protocol = connection.Protocol;
            _host.PostTask(() =>
            {
                if (_state != WebSocketReadyState.Connecting)
                {
                    // close() ran first: drop the connection, which reports the failure.
                    connection.Dispose();
                    return;
                }

                _state = WebSocketReadyState.Open;
                Protocol = protocol;
                _dispatch(new WebSocketEvent.Opened());
            });
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, _abort.Token);
        using var abortOnStop = stop.Token.Register(connection.Dispose);
        var writer = Task.Run(() => WriteAsync(connection.Socket), CancellationToken.None);
        var final = await ReceiveAsync(connection.Socket, writer).ConfigureAwait(false);
        connection.Dispose();
        PostFinal(final);
    }

    private async Task<WebSocketEvent> ReceiveAsync(ClientWebSocket socket, Task writer)
    {
        var message = new ArrayBufferWriter<byte>(16 * 1024);
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(message.GetMemory(), CancellationToken.None).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    var status = socket.CloseStatus ?? WebSocketCloseStatus.Empty;
                    var reason = socket.CloseStatusDescription ?? "";

                    // Echo the server's close frame unless ours is already queued.
                    _outgoing.Writer.TryWrite(new Outgoing.CloseFrame(status, null));
                    _outgoing.Writer.TryComplete();
                    await writer.WaitAsync(CloseHandshakeTimeout).ConfigureAwait(false);
                    var code = status == WebSocketCloseStatus.Empty ? NoStatusReceived : (ushort)status;
                    return new WebSocketEvent.Closed(WasClean: true, code, reason);
                }

                message.Advance(result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                WebSocketEvent received = result.MessageType == WebSocketMessageType.Text
                    ? new WebSocketEvent.TextMessage(Encoding.UTF8.GetString(message.WrittenSpan))
                    : new WebSocketEvent.BinaryMessage(message.WrittenSpan.ToArray());
                message.ResetWrittenCount();
                _host.PostTask(() =>
                {
                    if (_state == WebSocketReadyState.Open)
                    {
                        _dispatch(received);
                    }
                });
            }
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely && !_failRequested)
        {
            return new WebSocketEvent.Closed(WasClean: false, AbnormalClosure, "");
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException or TimeoutException)
        {
            // An abort for a closing handshake that timed out is an unclean
            // close. Anything else, including a protocol error, fails.
            return _abort.IsCancellationRequested && !_failRequested
                ? new WebSocketEvent.Closed(WasClean: false, AbnormalClosure, "")
                : new WebSocketEvent.Failed();
        }
    }

    private async Task WriteAsync(ClientWebSocket socket)
    {
        try
        {
            await foreach (var item in _outgoing.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                switch (item)
                {
                    case Outgoing.Data data:
                        await socket.SendAsync(data.Bytes, data.Type, endOfMessage: true, CancellationToken.None).ConfigureAwait(false);
                        var sent = (ulong)data.Bytes.Length;
                        _host.PostTask(() => BufferedAmount -= sent);
                        break;
                    case Outgoing.CloseFrame close:
                        await socket.CloseOutputAsync(close.Status, close.Reason, CancellationToken.None).ConfigureAwait(false);
                        return;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The receive loop reports how the connection ended.
        }
    }

    private void PostFinal(WebSocketEvent final)
    {
        if (!_host.Lifetime.IsCancellationRequested)
        {
            _host.PostTask(() =>
            {
                _state = WebSocketReadyState.Closed;
                _dispatch(final);
            });
        }

        _finished = true;
        Interlocked.Exchange(ref _closingScope, null)?.Dispose();
    }

    private abstract record Outgoing
    {
        private Outgoing()
        {
        }

        public sealed record Data(byte[] Bytes, WebSocketMessageType Type) : Outgoing;

        public sealed record CloseFrame(WebSocketCloseStatus Status, string? Reason) : Outgoing;
    }
}
