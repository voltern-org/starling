// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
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
        while (true)
        {
            var answer = Step(destination, out var target);
            if (answer >= 0)
            {
                return answer;
            }

            var read = await _inner.ReadAsync(target, cancellationToken).ConfigureAwait(false);
            answer = Advance(destination, target, read);
            if (answer >= 0)
            {
                return answer;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var destination = buffer.AsMemory(offset, count);
        while (true)
        {
            var answer = Step(destination, out var target);
            if (answer >= 0)
            {
                return answer;
            }

            var read = _inner.Read(target.Span);
            answer = Advance(destination, target, read);
            if (answer >= 0)
            {
                return answer;
            }
        }
    }

    public override int Read(Span<byte> destination)
    {
        var rented = ArrayPool<byte>.Shared.Rent(destination.Length);
        try
        {
            var read = Read(rented, 0, destination.Length);
            rented.AsSpan(0, read).CopyTo(destination);
            return read;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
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

    // Answers the read from buffered state when it can, with a count of 0 or
    // more. Otherwise returns -1 and the memory the inner stream must fill.
    private int Step(Memory<byte> destination, out Memory<byte> target)
    {
        target = destination;
        switch (Volatile.Read(ref _state))
        {
            case Draining draining:
                return Drain(draining, destination.Span);
            case ReadingHead head when !destination.IsEmpty:
                var answer = Inspect(head, destination.Span);
                if (answer >= 0)
                {
                    return answer;
                }

                if (!head.TryReserve(MaxHeadBytes))
                {
                    return Release(head.Bytes, PassThrough.Instance, destination.Span);
                }

                target = head.Free;
                return -1;
            default:
                return -1;
        }
    }

    // Takes in what the inner stream read into the target. Returns the count
    // for the reader, or -1 when the stream must read again.
    private int Advance(Memory<byte> destination, Memory<byte> target, int read)
    {
        // A zero-byte read only waits for data. Its 0 is not the end of the stream.
        if (target.IsEmpty)
        {
            return read;
        }

        switch (Volatile.Read(ref _state))
        {
            case Idle:
                // Data before any request is not a response this stream can
                // place, unless a request write wins the race for the state.
                if (read == 0 || Interlocked.CompareExchange(ref _state, PassThrough.Instance, Idle.Instance) is not ReadingHead raced)
                {
                    return read;
                }

                raced.Append(destination.Span[..read]);
                return Inspect(raced, destination.Span);
            case ReadingHead head:
                if (read == 0)
                {
                    return Release(head.Bytes, PassThrough.Instance, destination.Span);
                }

                // A read started before the request write filled the reader's memory.
                if (target.Equals(destination))
                {
                    head.Append(destination.Span[..read]);
                }
                else
                {
                    head.Commit(read);
                }

                return Inspect(head, destination.Span);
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

    // Returns the count handed to the reader once a head is complete, or -1
    // while the head is still arriving.
    private int Inspect(ReadingHead head, Span<byte> destination)
    {
        var bytes = head.Bytes;
        var prefixLength = Math.Min(bytes.Length, Http10StatusPrefix.Length);
        if (!bytes[..prefixLength].SequenceEqual(Http10StatusPrefix[..prefixLength]))
        {
            return Release(bytes, PassThrough.Instance, destination);
        }

        var blankLine = BlankLineStart(bytes);
        if (blankLine < 0)
        {
            return -1;
        }

        if (!TryStatusCode(bytes, out var status))
        {
            return Release(bytes, PassThrough.Instance, destination);
        }

        var headEnd = blankLine + (bytes[blankLine] == '\r' ? 2 : 1);

        // The reader gets an interim head at once, since the server may wait
        // for the request body that the client sends after it. The final head decides.
        if (status is >= 100 and < 200 and not 101)
        {
            var final = new ReadingHead(head.IsHeadRequest);
            final.Append(bytes[headEnd..]);
            return Release(bytes[..headEnd], final, destination);
        }

        var fields = bytes[..blankLine];
        var (keepAlive, close) = ConnectionOptions(fields);
        if (close || status == 101)
        {
            return Release(bytes, PassThrough.Instance, destination);
        }

        if (keepAlive)
        {
            return Release(bytes, AfterKeepAlive(fields, status, head.IsHeadRequest, bytes.Length - headEnd), destination);
        }

        var rewritten = new byte[bytes.Length + ConnectionCloseLine.Length];
        bytes[..blankLine].CopyTo(rewritten);
        ConnectionCloseLine.CopyTo(rewritten.AsSpan(blankLine));
        bytes[blankLine..].CopyTo(rewritten.AsSpan(blankLine + ConnectionCloseLine.Length));
        return Release(rewritten, PassThrough.Instance, destination);
    }

    // The state after a persistent response's head: its body, then the next request.
    private static State AfterKeepAlive(ReadOnlySpan<byte> fields, int status, bool isHeadRequest, int buffered)
    {
        long length;
        if (isHeadRequest || status is 204 or 304)
        {
            length = 0;
        }
        else if (!TryContentLength(fields, out length))
        {
            return PassThrough.Instance;
        }

        return (length - buffered) switch
        {
            < 0 => PassThrough.Instance,
            0 => Idle.Instance,
            var remaining => new Body(remaining),
        };
    }

    private int Release(ReadOnlySpan<byte> bytes, State next, Span<byte> destination)
    {
        var draining = new Draining(bytes.ToArray(), next);
        Volatile.Write(ref _state, draining);
        return Drain(draining, destination);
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

    private static (bool KeepAlive, bool Close) ConnectionOptions(ReadOnlySpan<byte> fields)
    {
        var keepAlive = false;
        var close = false;
        foreach (var value in FieldValues(fields, "Connection"u8))
        {
            var options = fields[value];
            foreach (var optionRange in options.Split((byte)','))
            {
                var option = options[optionRange].Trim(" \t"u8);
                keepAlive |= Ascii.EqualsIgnoreCase(option, "keep-alive"u8);
                close |= Ascii.EqualsIgnoreCase(option, "close"u8);
            }
        }

        return (keepAlive, close);
    }

    // A body that .NET frames by length alone: one valid Content-Length and no Transfer-Encoding.
    private static bool TryContentLength(ReadOnlySpan<byte> fields, out long length)
    {
        length = -1;
        if (FieldValues(fields, "Transfer-Encoding"u8).Count > 0)
        {
            return false;
        }

        var values = FieldValues(fields, "Content-Length"u8);
        if (values.Count != 1)
        {
            return false;
        }

        var value = fields[values[0]].Trim(" \t"u8);
        return Utf8Parser.TryParse(value, out length, out var consumed) && consumed == value.Length && length >= 0;
    }

    // The value ranges of every field named name, after the status line.
    private static List<Range> FieldValues(ReadOnlySpan<byte> fields, ReadOnlySpan<byte> name)
    {
        var values = new List<Range>();
        var firstLine = true;
        foreach (var lineRange in fields.Split((byte)'\n'))
        {
            if (firstLine)
            {
                firstLine = false;
                continue;
            }

            var (lineStart, lineLength) = lineRange.GetOffsetAndLength(fields.Length);
            var line = fields.Slice(lineStart, lineLength).TrimEnd((byte)'\r');
            var colon = line.IndexOf((byte)':');
            if (colon >= 0 && Ascii.EqualsIgnoreCase(line[..colon], name))
            {
                values.Add(new Range(lineStart + colon + 1, lineStart + line.Length));
            }
        }

        return values;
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

        public bool IsHeadRequest { get; } = isHeadRequest;

        public ReadOnlySpan<byte> Bytes => _buffer.AsSpan(0, _length);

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

        public void Append(ReadOnlySpan<byte> bytes)
        {
            if (_buffer.Length < _length + bytes.Length)
            {
                Array.Resize(ref _buffer, Math.Max(_length + bytes.Length, 4096));
            }

            bytes.CopyTo(_buffer.AsSpan(_length));
            _length += bytes.Length;
        }
    }

    /// <summary>Handing buffered bytes to the reader, then moving to <see cref="Next"/>.</summary>
    private sealed class Draining(byte[] bytes, State next) : State
    {
        private int _start;

        public State Next { get; } = next;

        public bool IsEmpty => _start == bytes.Length;

        public int Take(Span<byte> destination)
        {
            var count = Math.Min(destination.Length, bytes.Length - _start);
            bytes.AsSpan(_start, count).CopyTo(destination);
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
