using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Starling.Spec;
using StarlingUrlParser = global::Starling.Url.UrlParser;

namespace Starling.Net.Tests.Http;

[TestClass]
public class StarlingHttpClientTests
{
    [TestMethod]
    public async Task End_to_end_GET_against_a_local_HTTP_server_returns_200()
    {
        var body = Encoding.UTF8.GetBytes("<!doctype html><html><body>hello starling</body></html>");
        using var server = await StubHttpServer.StartAsync(req =>
        {
            req.Should().StartWith("GET /test?x=1 HTTP/1.1\r\n");
            req.Should().Contain("Host: localhost:");
            // HttpClient's SocketsHttpHandler picks the Accept-Encoding value
            // (AutomaticDecompression is on); we only assert it is advertised.
            req.Should().Contain("Accept-Encoding:");
            return BuildResponse(body, "text/html; charset=utf-8");
        });

        using var client = new StarlingHttpClient();
        var url = StarlingUrlParser.Parse($"http://localhost:{server.Port}/test?x=1").Value;
        var result = await client.GetAsync(url, CancellationToken.None);

        result.IsOk.Should().BeTrue($"got {(result.IsOk ? "Ok" : result.Error.ToString())}");
        var resp = result.Value;
        resp.StatusCode.Should().Be(200);
        resp.Headers.GetFirst("Content-Type").Should().Be("text/html; charset=utf-8");
        Encoding.UTF8.GetString(resp.Body.Span).Should().Be(Encoding.UTF8.GetString(body));
    }

    [TestMethod]
    public async Task Response_timing_orders_the_new_connection_request_and_response()
    {
        var body = Encoding.UTF8.GetBytes("ok");
        using var server = await StubHttpServer.StartAsync(_ =>
        {
            Thread.Sleep(30);
            return BuildResponse(body, "text/plain");
        });

        using var client = new StarlingHttpClient();
        var before = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = await client.GetAsync(StarlingUrlParser.Parse($"http://localhost:{server.Port}/").Value, CancellationToken.None);

        result.IsOk.Should().BeTrue();
        var timing = result.Value.Timing;
        var connection = timing.Connection!;
        connection.SecureConnectionStart.Should().BeNull();
        long[] order = [before, connection.DomainLookupStart, connection.DomainLookupEnd, connection.ConnectStart,
            connection.ConnectEnd, timing.RequestStart, timing.ResponseStart, timing.ResponseEnd];
        order.Should().BeInAscendingOrder();
        System.Diagnostics.Stopwatch.GetElapsedTime(timing.RequestStart, timing.ResponseStart).TotalMilliseconds
            .Should().BeGreaterThanOrEqualTo(25);
    }

    [TestMethod]
    public async Task End_to_end_GET_decodes_gzip_response()
    {
        var payload = Encoding.UTF8.GetBytes("<!doctype html><body>compressed body content</body>");
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(payload);
        }

        var compressed = ms.ToArray();

        using var server = await StubHttpServer.StartAsync(_ =>
        {
            var head = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/html\r\n" +
                "Content-Encoding: gzip\r\n" +
                $"Content-Length: {compressed.Length}\r\n" +
                "Connection: close\r\n\r\n");
            var combined = new byte[head.Length + compressed.Length];
            Buffer.BlockCopy(head, 0, combined, 0, head.Length);
            Buffer.BlockCopy(compressed, 0, combined, head.Length, compressed.Length);
            return combined;
        });

        using var client = new StarlingHttpClient();
        var result = await client.GetAsync(
            $"http://localhost:{server.Port}/", CancellationToken.None);

        result.IsOk.Should().BeTrue();
        result.Value.Body.ToArray().Should().Equal(payload);
    }

    [TestMethod]
    public async Task End_to_end_GET_decodes_chunked_response()
    {
        using var server = await StubHttpServer.StartAsync(_ =>
        {
            var raw =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/plain\r\n" +
                "Transfer-Encoding: chunked\r\n" +
                "Connection: close\r\n\r\n" +
                "5\r\nhello\r\n" +
                "6\r\n world\r\n" +
                "1\r\n!\r\n" +
                "0\r\n\r\n";
            return Encoding.ASCII.GetBytes(raw);
        });

        using var client = new StarlingHttpClient();
        var result = await client.GetAsync(
            $"http://localhost:{server.Port}/", CancellationToken.None);
        result.IsOk.Should().BeTrue();
        Encoding.UTF8.GetString(result.Value.Body.Span).Should().Be("hello world!");
    }

    [TestMethod]
    public async Task Duplicate_Set_Cookie_response_headers_are_preserved()
    {
        using var server = await StubHttpServer.StartAsync(_ =>
        {
            var head =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/plain\r\n" +
                "Set-Cookie: a=1\r\n" +
                "Set-Cookie: b=2; Path=/\r\n" +
                "Content-Length: 0\r\n" +
                "Connection: close\r\n\r\n";
            return Encoding.ASCII.GetBytes(head);
        });

        using var client = new StarlingHttpClient();
        var result = await client.GetAsync(
            $"http://localhost:{server.Port}/", CancellationToken.None);

        result.IsOk.Should().BeTrue();
        var setCookies = result.Value.Headers.GetAll("Set-Cookie");
        setCookies.Should().HaveCount(2);
        setCookies.Should().Contain("a=1").And.Contain("b=2; Path=/");
    }

    [TestMethod]
    [Spec("RFC9112", "https://www.rfc-editor.org/rfc/rfc9112#section-9.3", "9.3 Persistence")]
    public async Task Consecutive_GETs_to_an_HTTP_1_0_server_that_closes_each_connection_both_succeed()
    {
        using var server = Http10Server.Start();
        using var client = new StarlingHttpClient();

        var first = await client.GetAsync($"http://127.0.0.1:{server.Port}/a", CancellationToken.None);
        var second = await client.GetAsync($"http://127.0.0.1:{server.Port}/b", CancellationToken.None);

        first.IsOk.Should().BeTrue($"got {(first.IsOk ? "Ok" : first.Error.ToString())}");
        second.IsOk.Should().BeTrue($"got {(second.IsOk ? "Ok" : second.Error.ToString())}");
        Encoding.ASCII.GetString(first.Value.Body.Span).Should().Be("/a");
        Encoding.ASCII.GetString(second.Value.Body.Span).Should().Be("/b");
        second.Value.Headers.GetAll("Connection").Should().BeEmpty();
    }

    [TestMethod]
    [Spec("RFC9112", "https://www.rfc-editor.org/rfc/rfc9112#section-9.3", "9.3 Persistence")]
    public async Task Concurrent_GETs_to_an_HTTP_1_0_server_that_closes_each_connection_all_succeed()
    {
        using var server = Http10Server.Start();
        using var client = new StarlingHttpClient();

        for (var round = 0; round < 5; round++)
        {
            var paths = Enumerable.Range(0, 40).Select(i => $"/{round}-{i}").ToArray();
            var results = await Task.WhenAll(paths.Select(path => client.GetAsync($"http://127.0.0.1:{server.Port}{path}", CancellationToken.None)));

            results.Select(r => r.IsOk ? Encoding.ASCII.GetString(r.Value.Body.Span) : r.Error.ToString()).Should().Equal(paths);
        }
    }

    [TestMethod]
    [Spec("RFC9112", "https://www.rfc-editor.org/rfc/rfc9112#section-9.3", "9.3 Persistence")]
    public async Task Consecutive_GETs_share_an_HTTP_1_0_keep_alive_connection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync();
            listener.Stop();
            var buffer = new byte[8192];
            int received;
            while ((received = await socket.ReceiveAsync(buffer)) > 0)
            {
                var path = Encoding.ASCII.GetString(buffer, 0, received).Split(' ')[1];
                await socket.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.0 200 OK\r\nConnection: keep-alive\r\n"));
                await Task.Delay(20);
                await socket.SendAsync(Encoding.ASCII.GetBytes($"Content-Length: {path.Length}\r\n\r\n{path}"));
            }
        });

        using (var client = new StarlingHttpClient())
        {
            var first = await client.GetAsync($"http://127.0.0.1:{port}/a", CancellationToken.None);
            var second = await client.GetAsync($"http://127.0.0.1:{port}/b", CancellationToken.None);

            first.IsOk.Should().BeTrue($"got {(first.IsOk ? "Ok" : first.Error.ToString())}");
            second.IsOk.Should().BeTrue($"got {(second.IsOk ? "Ok" : second.Error.ToString())}");
            Encoding.ASCII.GetString(first.Value.Body.Span).Should().Be("/a");
            Encoding.ASCII.GetString(second.Value.Body.Span).Should().Be("/b");
            second.Value.Headers.GetAll("Connection").Should().Equal("keep-alive");
        }

        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task Returns_UnsupportedScheme_for_file_url()
    {
        using var client = new StarlingHttpClient();
        var url = StarlingUrlParser.Parse("file:///tmp/foo.html").Value;
        var result = await client.GetAsync(url, CancellationToken.None);
        result.IsErr.Should().BeTrue();
        result.Error.Should().Be(NetworkError.UnsupportedScheme);
    }

    private static byte[] BuildResponse(byte[] body, string contentType)
    {
        var head = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n");
        var combined = new byte[head.Length + body.Length];
        Buffer.BlockCopy(head, 0, combined, 0, head.Length);
        Buffer.BlockCopy(body, 0, combined, head.Length, body.Length);
        return combined;
    }
}

/// <summary>
/// Single-shot HTTP/1.1 server. Accepts one connection, reads the request
/// header block, hands the request text to <c>handler</c>, writes the
/// returned bytes back, then closes.
/// </summary>
internal sealed class StubHttpServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _accept;

    public int Port { get; }

    private StubHttpServer(TcpListener listener, Func<string, byte[]> handler)
    {
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _accept = Task.Run(() => AcceptLoop(handler));
    }

    public static Task<StubHttpServer> StartAsync(Func<string, byte[]> handler)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return Task.FromResult(new StubHttpServer(listener, handler));
    }

    private async Task AcceptLoop(Func<string, byte[]> handler)
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                using var stream = client.GetStream();

                var buffer = new byte[8192];
                var pos = 0;
                while (pos < buffer.Length)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(pos), _cts.Token);
                    if (n == 0)
                    {
                        break;
                    }

                    pos += n;
                    var slice = buffer.AsSpan(0, pos);
                    if (ContainsCrLfCrLf(slice))
                    {
                        break;
                    }
                }

                var req = Encoding.ASCII.GetString(buffer, 0, pos);
                var response = handler(req);
                await stream.WriteAsync(response, _cts.Token);
                await stream.FlushAsync(_cts.Token);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (ObjectDisposedException) { /* listener closed */ }
        catch (IOException) { /* peer disconnected */ }
    }

    private static bool ContainsCrLfCrLf(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == 0x0D && data[i + 1] == 0x0A && data[i + 2] == 0x0D && data[i + 3] == 0x0A)
            {
                return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try { _accept.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}

/// <summary>
/// Answers one request per connection with an HTTP/1.0 response that has no
/// <c>Connection</c> header, so the connection is not persistent. The socket
/// stays open, and a second request on it gets a reset with no response.
/// </summary>
internal sealed class Http10Server : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _accept;

    public int Port { get; }

    private Http10Server(TcpListener listener)
    {
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _accept = Task.Run(AcceptLoop);
    }

    public static Http10Server Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new Http10Server(listener);
    }

    private async Task AcceptLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var socket = await _listener.AcceptSocketAsync(_cts.Token);
                _ = Task.Run(() => ServeAsync(socket));
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (ObjectDisposedException) { /* listener closed */ }
        catch (SocketException) { /* listener closed */ }
    }

    private async Task ServeAsync(Socket socket)
    {
        using (socket)
        {
            try
            {
                var buffer = new byte[8192];
                var received = await socket.ReceiveAsync(buffer, _cts.Token);
                var requestLine = Encoding.ASCII.GetString(buffer, 0, received);
                var path = requestLine.Split(' ')[1];
                var response = $"HTTP/1.0 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {path.Length}\r\n\r\n{path}";
                await socket.SendAsync(Encoding.ASCII.GetBytes(response), _cts.Token);

                if (await socket.ReceiveAsync(buffer, _cts.Token) > 0)
                {
                    socket.LingerState = new LingerOption(true, 0);
                }
            }
            catch (OperationCanceledException) { /* shutting down */ }
            catch (SocketException) { /* peer disconnected */ }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try { _accept.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}
