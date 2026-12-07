// SPDX-License-Identifier: Apache-2.0
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using Starling.Net.Http;
using Starling.Spec;

namespace Starling.Net.Tests.Http;

[TestClass]
[Spec("RFC9112", "https://www.rfc-editor.org/rfc/rfc9112#section-9.3", "9.3 Persistence")]
public sealed class Http10PersistenceStreamTests
{
    private const string AddedLine = "Connection: close, starling-http10\r\n";
    private const string Request = "GET / HTTP/1.1\r\nHost: a\r\n\r\n";

    [TestMethod]
    public async Task Adds_close_to_an_HTTP_1_0_head_split_at_any_offset()
    {
        const string response = "HTTP/1.0 200 OK\r\nContent-Length: 5\r\n\r\nhello";
        const string expected = "HTTP/1.0 200 OK\r\nContent-Length: 5\r\n" + AddedLine + "\r\nhello";

        for (var split = 1; split < response.Length; split++)
        {
            var server = new ScriptedStream();
            await using var stream = new Http10PersistenceStream(server);
            await stream.WriteAsync(Ascii(Request));
            server.Send(response[..split]);
            server.Send(response[split..]);
            server.End();

            (await ReadToEndAsync(stream)).Should().Be(expected, $"the head split at {split}");
        }
    }

    [TestMethod]
    public async Task Adds_close_to_a_head_with_bare_line_feeds()
    {
        var server = new ScriptedStream();
        await using var stream = new Http10PersistenceStream(server);
        await stream.WriteAsync(Ascii(Request));
        server.Send("HTTP/1.0 200 OK\nContent-Length: 2\n\nok");
        server.End();

        (await ReadToEndAsync(stream)).Should().Be("HTTP/1.0 200 OK\nContent-Length: 2\n" + AddedLine + "\nok");
    }

    [TestMethod]
    public async Task Passes_an_interim_head_at_once_and_adds_close_to_the_final_head()
    {
        var server = new ScriptedStream();
        await using var stream = new Http10PersistenceStream(server);
        await stream.WriteAsync(Ascii("POST / HTTP/1.1\r\nExpect: 100-continue\r\nContent-Length: 4\r\n\r\n"));
        server.Send("HTTP/1.0 100 Continue\r\n\r\n");

        (await ReadAsync(stream)).Should().Be("HTTP/1.0 100 Continue\r\n\r\n");

        await stream.WriteAsync(Ascii("data"));
        server.Send("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\nok");
        server.End();

        (await ReadToEndAsync(stream)).Should().Be("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n" + AddedLine + "\r\nok");
    }

    [TestMethod]
    public async Task Adds_close_to_an_interim_and_final_head_that_arrive_together()
    {
        var server = new ScriptedStream();
        await using var stream = new Http10PersistenceStream(server);
        await stream.WriteAsync(Ascii(Request));
        server.Send("HTTP/1.0 100 Continue\r\n\r\nHTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\nok");
        server.End();

        (await ReadToEndAsync(stream)).Should().Be(
            "HTTP/1.0 100 Continue\r\n\r\nHTTP/1.0 200 OK\r\nContent-Length: 2\r\n" + AddedLine + "\r\nok");
    }

    [TestMethod]
    public async Task Adds_close_to_the_first_head_without_keep_alive_on_a_kept_connection()
    {
        const string kept = "HTTP/1.0 200 OK\r\nConnection: keep-alive\r\nContent-Length: 2\r\n\r\nab";
        var server = new ScriptedStream();
        await using var stream = new Http10PersistenceStream(server);

        await stream.WriteAsync(Ascii(Request));
        server.Send(kept);
        (await ReadExactlyAsync(stream, kept.Length)).Should().Be(kept);

        await stream.WriteAsync(Ascii(Request));
        server.Send("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\ncd");
        server.End();

        (await ReadToEndAsync(stream)).Should().Be("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n" + AddedLine + "\r\ncd");
    }

    [TestMethod]
    public async Task Passes_a_body_written_during_a_kept_response_unchanged()
    {
        const string head = "HTTP/1.0 200 OK\r\nConnection: keep-alive\r\nContent-Length: 19\r\n\r\n";
        const string body = "HTTP/1.0 200 OK\r\n\r\n";
        var server = new ScriptedStream();
        await using var stream = new Http10PersistenceStream(server);

        await stream.WriteAsync(Ascii("POST / HTTP/1.1\r\nContent-Length: 8\r\n\r\n"));
        server.Send(head);
        (await ReadExactlyAsync(stream, head.Length)).Should().Be(head);

        await stream.WriteAsync(Ascii("rest of "));
        server.Send(body);
        server.End();

        (await ReadToEndAsync(stream)).Should().Be(body);
    }

    [TestMethod]
    public async Task Inspects_a_head_that_a_read_started_before_the_request_receives()
    {
        var server = new ScriptedStream();
        await using var stream = new Http10PersistenceStream(server);
        var buffer = new byte[4096];

        var readAhead = stream.ReadAsync(buffer).AsTask();
        await stream.WriteAsync(Ascii(Request));
        server.Send("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\nok");
        server.End();

        var first = Encoding.ASCII.GetString(buffer, 0, await readAhead);
        (first + await ReadToEndAsync(stream)).Should().Be("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n" + AddedLine + "\r\nok");
    }

    [TestMethod]
    public async Task Passes_HTTP_1_1_responses_unchanged()
    {
        const string first = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nab";
        const string second = "HTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\ncd";
        var server = new ScriptedStream();
        await using var stream = new Http10PersistenceStream(server);

        await stream.WriteAsync(Ascii(Request));
        server.Send(first);
        (await ReadExactlyAsync(stream, first.Length)).Should().Be(first);

        await stream.WriteAsync(Ascii(Request));
        server.Send(second);
        server.End();

        (await ReadToEndAsync(stream)).Should().Be(second);
    }

    [TestMethod]
    public async Task Passes_a_head_over_the_size_limit_unchanged()
    {
        var response = "HTTP/1.0 200 OK\r\nX-Large: " + new string('a', 70_000) + "\r\nContent-Length: 2\r\n\r\nok";
        var server = new ScriptedStream();
        await using var stream = new Http10PersistenceStream(server);
        await stream.WriteAsync(Ascii(Request));
        server.Send(response);
        server.End();

        (await ReadToEndAsync(stream)).Should().Be(response);
    }

    [TestMethod]
    public async Task A_zero_byte_read_returns_without_consuming_the_head()
    {
        var server = new ScriptedStream();
        await using var stream = new Http10PersistenceStream(server);
        await stream.WriteAsync(Ascii(Request));
        server.Send("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\nok");
        server.End();

        (await stream.ReadAsync(Memory<byte>.Empty)).Should().Be(0);
        (await ReadToEndAsync(stream)).Should().Be("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n" + AddedLine + "\r\nok");
    }

    [TestMethod]
    public void Server_connection_options_leave_out_only_the_added_close()
    {
        Http10PersistenceStream.ServerConnectionOptions(["close", "starling-http10"]).Should().BeEmpty();
        Http10PersistenceStream.ServerConnectionOptions(["close, starling-http10"]).Should().BeEmpty();
        Http10PersistenceStream.ServerConnectionOptions(["x-trace, close, starling-http10"]).Should().Equal("x-trace");
        Http10PersistenceStream.ServerConnectionOptions(["close"]).Should().Equal("close");
        Http10PersistenceStream.ServerConnectionOptions(["keep-alive"]).Should().Equal("keep-alive");
    }

    private static ReadOnlyMemory<byte> Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private static async Task<string> ReadAsync(Stream stream)
    {
        var buffer = new byte[4096];
        var read = await stream.ReadAsync(buffer);
        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    private static async Task<string> ReadExactlyAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer);
        return Encoding.ASCII.GetString(buffer);
    }

    // Reads in small pieces, so that buffered output is drained across reads.
    private static async Task<string> ReadToEndAsync(Stream stream)
    {
        var text = new StringBuilder();
        var buffer = new byte[7];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        return text.ToString();
    }

    /// <summary>A connection whose reads return what the test sends, in order,
    /// and wait while there is nothing to read.</summary>
    private sealed class ScriptedStream : Stream
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private byte[] _current = [];
        private int _offset;

        public void Send(string text) => _incoming.Writer.TryWrite(Encoding.ASCII.GetBytes(text));

        public void End() => _incoming.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            while (_offset == _current.Length)
            {
                if (!await _incoming.Reader.WaitToReadAsync(cancellationToken))
                {
                    return 0;
                }

                if (destination.IsEmpty)
                {
                    return 0;
                }

                _current = await _incoming.Reader.ReadAsync(cancellationToken);
                _offset = 0;
            }

            var count = Math.Min(destination.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(destination);
            _offset += count;
            return count;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Write(byte[] buffer, int offset, int count)
        {
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
