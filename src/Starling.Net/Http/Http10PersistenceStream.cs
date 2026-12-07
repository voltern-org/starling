// SPDX-License-Identifier: Apache-2.0
using System.Text;

namespace Starling.Net.Http;

/// <summary>
/// Adds <c>Connection: close</c> to an HTTP/1.0 response head that lacks the
/// <c>keep-alive</c> connection option. RFC 9112 section 9.3 makes such a
/// connection close after the response, but <see cref="SocketsHttpHandler"/>
/// stops reusing a connection only on <c>Connection: close</c>. Without it the
/// pool hands the connection to a waiting request before the server's close
/// arrives, and that request fails.
/// </summary>
internal sealed class Http10PersistenceStream : Stream
{
    private const int MaxHeadBytes = 64 * 1024;

    private readonly Stream _inner;

    // False once no later response on this connection can need the header.
    private bool _inspect = true;

    // True from a request write until its response head is complete. A read
    // started before the write (the pool's read-ahead) checks it on completion.
    private volatile bool _awaitingHead;

    // While awaiting a head: the head bytes so far in [0, _end). Afterwards:
    // bytes not yet returned to the reader in [_start, _end).
    private byte[] _buffer = [];
    private int _start;
    private int _end;

    private Http10PersistenceStream(Stream inner)
    {
        _inner = inner;
    }

    private static ReadOnlySpan<byte> Http10StatusPrefix => "HTTP/1.0 "u8;

    /// <summary>The connection option that marks the added <c>close</c>, so
    /// that response headers can leave both out.</summary>
    internal const string AddedOption = "starling-http10";

    private static readonly byte[] ConnectionCloseLine = Encoding.ASCII.GetBytes("Connection: close, " + AddedOption + "\r\n");

    /// <summary>A <see cref="SocketsHttpHandler.PlaintextStreamFilter"/> that wraps HTTP/1.x connections.</summary>
    public static ValueTask<Stream> Filter(SocketsHttpPlaintextStreamFilterContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(context.NegotiatedHttpVersion.Major == 1
            ? new Http10PersistenceStream(context.PlaintextStream)
            : context.PlaintextStream);

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        if (!_awaitingHead && _start < _end)
        {
            return Drain(destination.Span);
        }

        if (!_inspect)
        {
            return await _inner.ReadAsync(destination, cancellationToken).ConfigureAwait(false);
        }

        if (!_awaitingHead)
        {
            var read = await _inner.ReadAsync(destination, cancellationToken).ConfigureAwait(false);
            if (read == 0 || !_awaitingHead)
            {
                return read;
            }

            Append(destination.Span[..read]);
        }

        while (!TryFinishHead())
        {
            if (!TryReserveHeadSpace())
            {
                StopInspecting();
                break;
            }

            var read = await _inner.ReadAsync(_buffer.AsMemory(_end), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                StopInspecting();
                break;
            }

            _end += read;
        }

        return Drain(destination.Span);
    }

    public override int Read(Span<byte> destination)
    {
        if (!_awaitingHead && _start < _end)
        {
            return Drain(destination);
        }

        if (!_inspect)
        {
            return _inner.Read(destination);
        }

        if (!_awaitingHead)
        {
            var read = _inner.Read(destination);
            if (read == 0 || !_awaitingHead)
            {
                return read;
            }

            Append(destination[..read]);
        }

        while (!TryFinishHead())
        {
            if (!TryReserveHeadSpace())
            {
                StopInspecting();
                break;
            }

            var read = _inner.Read(_buffer.AsSpan(_end));
            if (read == 0)
            {
                StopInspecting();
                break;
            }

            _end += read;
        }

        return Drain(destination);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
    {
        ExpectHead();
        return _inner.WriteAsync(source, cancellationToken);
    }

    public override void Write(ReadOnlySpan<byte> source)
    {
        ExpectHead();
        _inner.Write(source);
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync() => _inner.DisposeAsync();

    // A write starts a request. Unread bytes mean the current response is still
    // arriving, so this write belongs to the same request.
    private void ExpectHead()
    {
        if (_inspect && !_awaitingHead && _start == _end)
        {
            _start = 0;
            _end = 0;
            _awaitingHead = true;
        }
    }

    private bool TryFinishHead()
    {
        var head = _buffer.AsSpan(0, _end);
        var prefixLength = Math.Min(head.Length, Http10StatusPrefix.Length);
        if (!head[..prefixLength].SequenceEqual(Http10StatusPrefix[..prefixLength]))
        {
            StopInspecting();
            return true;
        }

        var blankLine = BlankLineStart(head);
        if (blankLine < 0)
        {
            return false;
        }

        var (keepAlive, close) = ConnectionOptions(head[..blankLine]);
        if (!keepAlive || close)
        {
            _inspect = false;
        }

        if (!keepAlive && !close)
        {
            var rewritten = new byte[_end + ConnectionCloseLine.Length];
            head[..blankLine].CopyTo(rewritten);
            ConnectionCloseLine.CopyTo(rewritten.AsSpan(blankLine));
            head[blankLine..].CopyTo(rewritten.AsSpan(blankLine + ConnectionCloseLine.Length));
            _buffer = rewritten;
            _end = rewritten.Length;
        }

        _start = 0;
        _awaitingHead = false;
        return true;
    }

    // The offset of the empty line that ends the head, or -1 before it arrives.
    // A bare LF ends a line too, as RFC 9112 section 2.2 lets recipients accept.
    private static int BlankLineStart(ReadOnlySpan<byte> head)
    {
        for (var i = head.IndexOf((byte)'\n'); i >= 0 && i + 1 < head.Length; i = NextLineFeed(head, i))
        {
            var next = head[i + 1];
            if (next == '\n' || (next == '\r' && i + 2 < head.Length && head[i + 2] == '\n'))
            {
                return i + 1;
            }
        }

        return -1;
    }

    private static int NextLineFeed(ReadOnlySpan<byte> head, int after)
    {
        var offset = head[(after + 1)..].IndexOf((byte)'\n');
        return offset < 0 ? -1 : after + 1 + offset;
    }

    private static (bool KeepAlive, bool Close) ConnectionOptions(ReadOnlySpan<byte> fields)
    {
        var keepAlive = false;
        var close = false;
        var firstLine = true;
        foreach (var lineRange in fields.Split((byte)'\n'))
        {
            if (firstLine)
            {
                firstLine = false;
                continue;
            }

            var line = fields[lineRange];
            var colon = line.IndexOf((byte)':');
            if (colon < 0 || !Ascii.EqualsIgnoreCase(line[..colon], "Connection"u8))
            {
                continue;
            }

            var value = line[(colon + 1)..];
            foreach (var optionRange in value.Split((byte)','))
            {
                var option = value[optionRange].Trim(" \t\r"u8);
                keepAlive |= Ascii.EqualsIgnoreCase(option, "keep-alive"u8);
                close |= Ascii.EqualsIgnoreCase(option, "close"u8);
            }
        }

        return (keepAlive, close);
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        if (_buffer.Length < _end + bytes.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_end + bytes.Length, 4096));
        }

        bytes.CopyTo(_buffer.AsSpan(_end));
        _end += bytes.Length;
    }

    private bool TryReserveHeadSpace()
    {
        if (_end < _buffer.Length)
        {
            return true;
        }

        if (_buffer.Length >= MaxHeadBytes)
        {
            return false;
        }

        Array.Resize(ref _buffer, Math.Clamp(_buffer.Length * 2, 4096, MaxHeadBytes));
        return true;
    }

    // Hands the buffered bytes to the reader unchanged from here on.
    private void StopInspecting()
    {
        _inspect = false;
        _start = 0;
        _awaitingHead = false;
    }

    private int Drain(Span<byte> destination)
    {
        var count = Math.Min(destination.Length, _end - _start);
        _buffer.AsSpan(_start, count).CopyTo(destination);
        _start += count;
        if (_start == _end)
        {
            _start = 0;
            _end = 0;
        }

        return count;
    }
}
