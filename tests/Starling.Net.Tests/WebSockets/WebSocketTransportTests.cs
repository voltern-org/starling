// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using AwesomeAssertions;
using Starling.Net.Csp;
using Starling.Net.Http;
using Starling.Net.Http.Cookies;
using Starling.Url;

namespace Starling.Net.Tests.WebSockets;

/// <summary>Loopback checks of the WebSocket handshake and of streamed
/// responses. The server runs in the test process.</summary>
[TestClass]
public sealed class WebSocketTransportTests
{
    private static readonly CspList NoPolicy = Policy("https://page.test/", "");

    private static CspList Policy(string page, string policy)
    {
        var url = UrlParser.Parse(page).Value;
        return new CspList(CspSelfOrigin.Of(Origin.Of(url), url),
            policy.Length == 0 ? [] : [ContentSecurityPolicy.Parse(policy, CspDisposition.Enforce, CspSource.Header)]);
    }

    [Starling.Spec.SpecFact]
    [Starling.Spec.Spec("csp3", "https://w3c.github.io/webappsec-csp/#should-block-request", "4.1.2 Should request be blocked by Content Security Policy?")]
    public async Task Connect_src_self_allows_the_page_host_over_ws_and_blocks_another_before_the_handshake()
    {
        var handshakes = 0;
        await using var server = LoopbackServer.Start(async ctx =>
        {
            Interlocked.Increment(ref handshakes);
            var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        });
        using var client = new StarlingHttpClient();

        var blocked = await client.ConnectWebSocketAsync(Ws(server.Port), [], "null", Policy("http://127.0.0.1:1/", "connect-src 'self'"), CancellationToken.None);
        var allowed = await client.ConnectWebSocketAsync(Ws(server.Port), [], "null", Policy(Http(server.Port).ToString(), "connect-src 'self'"), CancellationToken.None);

        blocked.IsErr.Should().BeTrue();
        blocked.Error.Should().Be(NetworkError.BlockedByContentSecurityPolicy);
        allowed.IsOk.Should().BeTrue();
        handshakes.Should().Be(1);
        allowed.Value.Dispose();
    }

    [TestMethod]
    public async Task Handshake_sends_origin_cookies_and_user_agent_and_stores_set_cookie()
    {
        var seen = new ConcurrentDictionary<string, string?>();
        await using var server = LoopbackServer.Start(async ctx =>
        {
            foreach (var name in new[] { "Origin", "Cookie", "User-Agent", "Sec-WebSocket-Protocol" })
            {
                seen[name] = ctx.Request.Headers[name];
            }

            ctx.Response.Headers.Add("Set-Cookie", "fromws=1; Path=/");
            var ws = (await ctx.AcceptWebSocketAsync("chat")).WebSocket;
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        });
        var jar = new CookieJar();
        jar.StoreFromHeaders(Http(server.Port), ["sid=abc; Path=/"]);
        using var client = new StarlingHttpClient(new StarlingHttpClientOptions { CookieJar = jar });

        var result = await client.ConnectWebSocketAsync(Ws(server.Port), ["chat", "other"], "https://page.test", NoPolicy, CancellationToken.None);

        result.IsOk.Should().BeTrue();
        using var connection = result.Value;
        connection.Protocol.Should().Be("chat");
        seen["Origin"].Should().Be("https://page.test");
        seen["Cookie"].Should().Be("sid=abc");
        seen["User-Agent"].Should().Be(StarlingHttpClientOptions.DefaultUserAgent);
        seen["Sec-WebSocket-Protocol"].Should().Be("chat, other");
        jar.BuildCookieHeader(Http(server.Port)).Should().Contain("fromws=1");
    }

    [TestMethod]
    public async Task Handshake_rejected_by_the_server_returns_an_error()
    {
        await using var server = LoopbackServer.Start(ctx =>
        {
            ctx.Response.StatusCode = 403;
            return Task.CompletedTask;
        });
        using var client = new StarlingHttpClient();

        var result = await client.ConnectWebSocketAsync(Ws(server.Port), [], "null", NoPolicy, CancellationToken.None);

        result.IsErr.Should().BeTrue();
    }

    [TestMethod]
    public async Task Disposing_the_client_aborts_its_open_sockets()
    {
        var release = new TaskCompletionSource();
        await using var server = LoopbackServer.Start(async ctx =>
        {
            var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
            await release.Task;
            ws.Abort();
        });
        var client = new StarlingHttpClient();
        var connection = (await client.ConnectWebSocketAsync(Ws(server.Port), [], "null", NoPolicy, CancellationToken.None)).Value;

        client.Dispose();

        connection.Socket.State.Should().Be(WebSocketState.Aborted);
        release.SetResult();
    }

    [TestMethod]
    public async Task Closing_a_request_scope_closes_its_stream_and_leaves_the_document_client_usable()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = LoopbackServer.Start(async ctx =>
        {
            if (ctx.Request.RawUrl == "/stream")
            {
                ctx.Response.SendChunked = true;
                await ctx.Response.OutputStream.WriteAsync(new byte[] { 42 });
                await ctx.Response.OutputStream.FlushAsync();
                await finish.Task;
            }
            else
            {
                ctx.Response.StatusCode = 204;
            }
        });

        var options = new StarlingHttpClientOptions();
        using var document = new StarlingHttpClient(options);
        using var realm = document.CreateRequestScope(options)!;
        try
        {
            var url = UrlParser.Parse($"http://127.0.0.1:{server.Port}/stream").Value;
            var result = await realm.OpenStreamAsync(HttpRequest.Get(url), true, CancellationToken.None);
            await using var response = result.Value;
            response.Body.ReadByte().Should().Be(42);

            realm.Dispose();

            response.Body.CanRead.Should().BeFalse();
            (await document.GetAsync(Http(server.Port))).Value.StatusCode.Should().Be(204);
        }
        finally
        {
            finish.TrySetResult();
        }
    }

    [TestMethod]
    public async Task Stream_response_is_readable_before_the_body_ends_and_outlives_the_request_timeout()
    {
        var second = new TaskCompletionSource();
        await using var server = LoopbackServer.Start(async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.SendChunked = true;
            await ctx.Response.OutputStream.WriteAsync("first\n"u8.ToArray());
            await ctx.Response.OutputStream.FlushAsync();
            await second.Task;
            await ctx.Response.OutputStream.WriteAsync("second\n"u8.ToArray());
        });
        using var client = new StarlingHttpClient(new StarlingHttpClientOptions { RequestTimeout = TimeSpan.FromMilliseconds(300) });

        var result = await client.OpenStreamAsync(HttpRequest.Get(Http(server.Port)), includeCredentials: true, CancellationToken.None);
        await using var response = result.Value;
        var buffer = new byte[64];
        var first = await response.Body.ReadAsync(buffer);
        var firstText = Encoding.UTF8.GetString(buffer, 0, first);
        await Task.Delay(600);
        second.SetResult();
        using var reader = new StreamReader(response.Body);
        var rest = await reader.ReadToEndAsync();

        response.StatusCode.Should().Be(200);
        response.Headers.Get("Content-Type").Should().Be("text/event-stream");
        firstText.Should().Be("first\n");
        rest.Should().Be("second\n");
    }

    private static Url.Url Ws(int port) => UrlParser.Parse($"ws://127.0.0.1:{port}/socket").Value;

    private static Url.Url Http(int port) => UrlParser.Parse($"http://127.0.0.1:{port}/socket").Value;
}

/// <summary>An <see cref="HttpListener"/> on a free loopback port that runs
/// <c>handler</c> for each request.</summary>
internal sealed class LoopbackServer : IAsyncDisposable
{
    private readonly HttpListener _listener;
    private readonly Task _loop;

    private LoopbackServer(HttpListener listener, int port, Func<HttpListenerContext, Task> handler)
    {
        _listener = listener;
        Port = port;
        _loop = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await handler(ctx);
                    }
                    catch (Exception ex) when (ex is HttpListenerException or IOException or WebSocketException or ObjectDisposedException or InvalidOperationException)
                    {
                    }
                    finally
                    {
                        try
                        {
                            ctx.Response.Close();
                        }
                        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                        {
                        }
                    }
                });
            }
        });
    }

    public int Port { get; }

    public static LoopbackServer Start(Func<HttpListenerContext, Task> handler)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        return new LoopbackServer(listener, port, handler);
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        _listener.Close();
        await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
    }
}
