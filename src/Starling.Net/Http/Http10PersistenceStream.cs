// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Text;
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

    // Marks the added close so that response headers can leave both out.
    private const string AddedOption = "starling-http10";

    private static readonly byte[] ConnectionCloseLine = Encoding.ASCII.GetBytes("Connection: close, " + AddedOption + "\r\n");

    private readonly Stream _inner;

    // The pool may start a read-ahead on an idle connection and then write the
    // next request while that read is pending. So a write may move the state
    // from Idle to ReadingHead at any time, and the reader must see that change
    // when its read completes. The reader makes every other change. The pool
    // never runs two reads or two writes at once.
    private State _state = Idle.Instance;

    internal Http10PersistenceStream(Stream inner)
    {
        _inner = inner;
    }

    private static ReadOnlySpan<byte> Http10StatusPrefix => "HTTP/1.0 "u8;

    /// <summary>Wraps HTTP/1.x connections and returns HTTP/2 connections unwrapped.</summary>
    public static ValueTask<Stream> Filter(SocketsHttpPlaintextStreamFilterContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(context.NegotiatedHttpVersion.Major == 1
            ? new Http10PersistenceStream(context.PlaintextStream)
            : context.PlaintextStream);

    /// <summary>The <c>Connection</c> header values the server sent: <paramref name="values"/>
    /// without the option this stream adds and the <c>close</c> added with it. A value may
    /// hold one option or a comma-separated list.</summary>
    public static IEnumerable<string> ServerConnectionOptions(IEnumerable<string> values)
    {
        var options = values
            .SelectMany(static value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToList();
        if (!options.Contains(AddedOption, StringComparer.OrdinalIgnoreCase))
        {
            return values;
        }

        // The stream adds its close only when the server sent none.
        return options.Where(static option =>
            !option.Equals(AddedOption, StringComparison.OrdinalIgnoreCase) &&
            !option.Equals("close", StringComparison.OrdinalIgnoreCase));
    }

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        Volatile.Read(ref _state) is PassThrough
            ? _inner.ReadAsync(destination, cancellationToken)
            : ReadInspectingAsync(destination, cancellationToken);

    private async ValueTask<int> ReadInspectingAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        destination = destination[..Math.Min(destination.Length, MaxHeadBytes)];
        while (true)
        {
            var answer = Step(destination.Span, out var target);
            if (answer >= 0)
            {
                return answer;
            }

            var read = await _inner.ReadAsync(target.IsEmpty ? destination : target, cancellationToken).ConfigureAwait(false);
            answer = Advance(destination.Span, !target.IsEmpty, read);
            if (answer >= 0)
            {
                return answer;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> destination)
    {
        if (Volatile.Read(ref _state) is PassThrough)
        {
            return _inner.Read(destination);
        }

        destination = destination[..Math.Min(destination.Length, MaxHeadBytes)];
        while (true)
        {
            var answer = Step(destination, out var target);
            if (answer >= 0)
            {
                return answer;
            }

            var read = _inner.Read(target.IsEmpty ? destination : target.Span);
            answer = Advance(destination, !target.IsEmpty, read);
            if (answer >= 0)
            {
                return answer;
            }
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
    {
        StartRequest(source.Span);
        return _inner.WriteAsync(source, cancellationToken);
    }

    public override void Write(ReadOnlySpan<byte> source)
    {
        StartRequest(source);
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

    // Only a write between responses starts a request. A write while a response
    // arrives is the body of the current request, as with Expect: 100-continue.
    private void StartRequest(ReadOnlySpan<byte> source)
    {
        if (Volatile.Read(ref _state) is Idle)
        {
            Interlocked.CompareExchange(ref _state, new ReadingHead(source.StartsWith("HEAD "u8)), Idle.Instance);
        }
    }

    // A missing target means the inner stream can fill the caller's buffer.
    private int Step(Span<byte> destination, out Memory<byte> target)
    {
        target = default;
        switch (Volatile.Read(ref _state))
        {
            case Draining draining:
                return Drain(draining, destination);
            case ReadingHead head when !destination.IsEmpty && !head.Bytes.IsEmpty:
                var answer = Inspect(head, destination);
                if (answer >= 0)
                {
                    return answer;
                }

                if (!head.TryReserve(MaxHeadBytes))
                {
                    return Release(head.Bytes, PassThrough.Instance, destination);
                }

                target = head.Free;
                return -1;
            default:
                return -1;
        }
    }

    private int Advance(Span<byte> destination, bool buffered, int read)
    {
        // A zero-byte read only waits for data. Its 0 is not the end of the stream.
        if (destination.IsEmpty)
        {
            return read;
        }

        switch (Volatile.Read(ref _state))
        {
            case Idle:
                // The pool can start a read before the request write.
                if (read == 0 || Interlocked.CompareExchange(ref _state, PassThrough.Instance, Idle.Instance) is not ReadingHead raced)
                {
                    return read;
                }

                return StartHead(raced, destination[..read]);
            case ReadingHead head:
                if (read == 0)
                {
                    return Release(head.Bytes, PassThrough.Instance, destination);
                }

                if (!buffered)
                {
                    return StartHead(head, destination[..read]);
                }

                head.Commit(read);
                return -1;
            case Body body:
                body.Remaining -= read;
                if (read == 0 || body.Remaining < 0)
                {
                    Volatile.Write(ref _state, PassThrough.Instance);
                }
                else if (body.Remaining == 0)
                {
                    Volatile.Write(ref _state, Idle.Instance);
                }

                return read;
            default:
                return read;
        }
    }

    private int StartHead(ReadingHead head, ReadOnlySpan<byte> bytes)
    {
        // HTTP/1.1 can pass straight through on the first read.
        if (!MatchesPrefix(bytes))
        {
            Volatile.Write(ref _state, PassThrough.Instance);
            return bytes.Length;
        }

        head.Append(bytes);
        return -1;
    }

    private static bool MatchesPrefix(ReadOnlySpan<byte> bytes)
    {
        var length = Math.Min(bytes.Length, Http10StatusPrefix.Length);
        return bytes[..length].SequenceEqual(Http10StatusPrefix[..length]);
    }

    // Returns the count handed to the reader once a head is complete, or -1
    // while the head is still arriving.
    private int Inspect(ReadingHead head, Span<byte> destination)
    {
        var bytes = head.Bytes.Span;
        if (!MatchesPrefix(bytes))
        {
            return Release(head.Bytes, PassThrough.Instance, destination);
        }

        var blankLine = head.FindBlankLine();
        if (blankLine < 0)
        {
            return -1;
        }

        if (!TryStatusCode(bytes, out var status))
        {
            return Release(head.Bytes, PassThrough.Instance, destination);
        }

        var headEnd = blankLine + (bytes[blankLine] == '\r' ? 2 : 1);

        // The reader gets an interim head at once, since the server may wait
        // for the request body that the client sends after it. The final head decides.
        if (status is >= 100 and < 200 and not 101)
        {
            var final = new ReadingHead(head.IsHeadRequest);
            final.Append(bytes[headEnd..]);
            return Release(head.Bytes[..headEnd], final, destination);
        }

        var (keepAlive, close, length) = InspectFields(bytes[..blankLine]);
        if (close || status == 101)
        {
            return Release(head.Bytes, PassThrough.Instance, destination);
        }

        if (keepAlive)
        {
            var next = AfterKeepAlive(length, status, head.IsHeadRequest, bytes.Length - headEnd);
            return Release(head.Bytes, next, destination);
        }

        head.Insert(blankLine, ConnectionCloseLine);
        return Release(head.Bytes, PassThrough.Instance, destination);
    }

    // The state after a persistent response's head: its body, then the next request.
    private static State AfterKeepAlive(long length, int status, bool isHeadRequest, int buffered)
    {
        if (isHeadRequest || status is 204 or 304)
        {
            length = 0;
        }

        return (length - buffered) switch
        {
            < 0 => PassThrough.Instance,
            0 => Idle.Instance,
            var remaining => new Body(remaining),
        };
    }

    private int Release(ReadOnlyMemory<byte> bytes, State next, Span<byte> destination)
    {
        var count = Math.Min(bytes.Length, destination.Length);
        bytes.Span[..count].CopyTo(destination);
        Volatile.Write(ref _state, count == bytes.Length ? next : new Draining(bytes[count..], next));
        return count;
    }

    private int Drain(Draining draining, Span<byte> destination)
    {
        var count = draining.Take(destination);
        if (draining.IsEmpty)
        {
            Volatile.Write(ref _state, draining.Next);
        }

        return count;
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

    private static bool TryStatusCode(ReadOnlySpan<byte> head, out int status) =>
        Utf8Parser.TryParse(head[Http10StatusPrefix.Length..], out status, out var consumed) && consumed == 3;

    private static (bool KeepAlive, bool Close, long Length) InspectFields(ReadOnlySpan<byte> fields)
    {
        var keepAlive = false;
        var close = false;
        var length = -1L;
        var sawLength = false;
        var transferEncoded = false;
        fields = fields[(fields.IndexOf((byte)'\n') + 1)..];
        foreach (var lineRange in fields.Split((byte)'\n'))
        {
            var line = fields[lineRange].TrimEnd((byte)'\r');
            var colon = line.IndexOf((byte)':');
            if (colon < 0)
            {
                continue;
            }

            var name = line[..colon];
            var value = line[(colon + 1)..];
            if (Ascii.EqualsIgnoreCase(name, "Connection"u8))
            {
                foreach (var optionRange in value.Split((byte)','))
                {
                    var option = value[optionRange].Trim(" \t"u8);
                    keepAlive |= Ascii.EqualsIgnoreCase(option, "keep-alive"u8);
                    close |= Ascii.EqualsIgnoreCase(option, "close"u8);
                }
            }
            else if (Ascii.EqualsIgnoreCase(name, "Transfer-Encoding"u8))
            {
                transferEncoded = true;
            }
            else if (Ascii.EqualsIgnoreCase(name, "Content-Length"u8))
            {
                value = value.Trim(" \t"u8);
                if (sawLength || !Utf8Parser.TryParse(value, out length, out var consumed) || consumed != value.Length || length < 0)
                {
                    length = -1;
                }

                sawLength = true;
            }
        }

        // Only a single valid Content-Length without Transfer-Encoding frames the body.
        return (keepAlive, close, transferEncoded ? -1 : length);
    }

    private abstract class State;

    /// <summary>Between responses: the next write starts a request.</summary>
    private sealed class Idle : State
    {
        public static readonly Idle Instance = new();
    }

    /// <summary>Nothing more to inspect on this connection.</summary>
    private sealed class PassThrough : State
    {
        public static readonly PassThrough Instance = new();
    }

    /// <summary>Collecting a response head of the current request.</summary>
    private sealed class ReadingHead(bool isHeadRequest) : State
    {
        private byte[] _buffer = [];
        private int _length;
        private int _examined;

        public bool IsHeadRequest { get; } = isHeadRequest;

        public ReadOnlyMemory<byte> Bytes => _buffer.AsMemory(0, _length);

        public int FindBlankLine()
        {
            // A CRLF split across reads can complete a blank line after a previous LF.
            var start = Math.Max(0, _examined - 2);
            var index = BlankLineStart(Bytes.Span[start..]);
            _examined = _length;
            return index < 0 ? -1 : start + index;
        }

        public Memory<byte> Free => _buffer.AsMemory(_length);

        public bool TryReserve(int limit)
        {
            if (_length < _buffer.Length)
            {
                return true;
            }

            if (_buffer.Length >= limit)
            {
                return false;
            }

            Array.Resize(ref _buffer, Math.Clamp(_buffer.Length * 2, 4096, limit));
            return true;
        }

        public void Commit(int count) => _length += count;

        public void Append(ReadOnlySpan<byte> bytes) => Insert(_length, bytes);

        public void Insert(int index, ReadOnlySpan<byte> bytes)
        {
            if (_buffer.Length < _length + bytes.Length)
            {
                Array.Resize(ref _buffer, Math.Max(_length + bytes.Length, 4096));
            }

            _buffer.AsSpan(index, _length - index).CopyTo(_buffer.AsSpan(index + bytes.Length));
            bytes.CopyTo(_buffer.AsSpan(index));
            _length += bytes.Length;
        }
    }

    /// <summary>Handing buffered bytes to the reader, then moving to <see cref="Next"/>.</summary>
    private sealed class Draining(ReadOnlyMemory<byte> bytes, State next) : State
    {
        private int _start;

        public State Next { get; } = next;

        public bool IsEmpty => _start == bytes.Length;

        public int Take(Span<byte> destination)
        {
            var count = Math.Min(destination.Length, bytes.Length - _start);
            bytes.Span.Slice(_start, count).CopyTo(destination);
            _start += count;
            return count;
        }
    }

    /// <summary>Passing a persistent response's body through until it ends.</summary>
    private sealed class Body(long remaining) : State
    {
        public long Remaining { get; set; } = remaining;
    }
}
