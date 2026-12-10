// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;

namespace Starling.Engine.Tests;

/// <summary><see cref="RenderOptions.HttpTransport"/> answers a session's HTTP requests in place of the
/// network.</summary>
[TestClass]
public sealed class PageSessionHttpTransportTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task A_session_loads_a_page_and_its_cross_origin_script_from_the_transport()
    {
        using var transport = new RouteTransport();
        transport.Add("https://page.test/", "text/html",
            """<!doctype html><title>start</title><script src="https://assets.test/app.js"></script>""");
        transport.Add("https://assets.test/app.js", "text/javascript", "document.title = 'scripted';");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16) { HttpTransport = transport });

        var navigate = await session.NavigateAsync("https://page.test/").WaitAsync(Wait);
        var loaded = await session.WhenLoadedAsync().WaitAsync(Wait);

        navigate.IsOk.Should().BeTrue();
        loaded.Url.Should().Be("https://page.test/");
        loaded.Title.Should().Be("scripted");
        transport.Requested.Should().Equal("GET https://page.test/", "GET https://assets.test/app.js");
    }

    [TestMethod]
    public async Task A_WebSocket_fails_and_opens_no_connection_when_a_transport_is_set()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var transport = new RouteTransport();
        transport.Add("http://page.test/", "text/html", $$"""
            <!doctype html><title>start</title>
            <script>
            var socket = new WebSocket('ws://127.0.0.1:{{port}}/');
            socket.onopen = () => document.title = 'open';
            socket.onerror = () => document.title = 'error';
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(100, 60), 16) { HttpTransport = transport });

        (await session.NavigateAsync("http://page.test/").WaitAsync(Wait)).IsOk.Should().BeTrue();
        var state = await session.WhenLoadedAsync().WaitAsync(Wait);
        for (var frame = 1; state.Title == "start" && frame <= 200; frame++)
        {
            await Task.Delay(10);
            state = await session.AdvanceAsync(clock, frame * 16).WaitAsync(Wait);
        }

        state.Title.Should().Be("error");
        listener.Pending().Should().BeFalse();
    }

    private sealed class RouteTransport : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, (string ContentType, byte[] Body)> _routes = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _requested = new();

        public IReadOnlyList<string> Requested => [.. _requested];

        public void Add(string url, string contentType, string body) => _routes[url] = (contentType, Encoding.UTF8.GetBytes(body));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            _requested.Enqueue($"{request.Method} {url}");
            if (!_routes.TryGetValue(url, out var route))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            }

            var content = new ByteArrayContent(route.Body);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(route.ContentType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }
}
