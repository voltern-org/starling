// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A navigation completes once the page's load event has fired, however long the page's own
/// connections and workers stay open. No held route is ever released.</summary>
[TestClass]
public sealed class NavigationSettleTests
{
    // Well under the eight-second settle limit, so a navigation that waits on the open connection fails.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(6);

    [TestMethod]
    [DataRow("fetch('/held').then(function (r) { return r.text(); });", DisplayName = "a fetch whose response never comes")]
    [DataRow("var xhr = new XMLHttpRequest(); xhr.open('GET', '/held'); xhr.send();", DisplayName = "a long-poll XMLHttpRequest")]
    [DataRow("new WebSocket(STREAMS.replace('http:', 'ws:') + '/socket').onmessage = function () {};", DisplayName = "an open WebSocket")]
    [DataRow("new EventSource(STREAMS + '/events').onmessage = function () {};", DisplayName = "an open EventSource")]
    [DataRow("new WebSocket('ws://' + location.host + '/held').onmessage = function () {};", DisplayName = "a WebSocket whose handshake never completes")]
    [DataRow("new EventSource('/held').onmessage = function () {};", DisplayName = "an EventSource whose headers never come")]
    [DataRow("fetch(STREAMS + '/events').then(function (r) { var reader = r.body.getReader(); (function next() { reader.read().then(function (c) { if (!c.done) { next(); } }); })(); });", DisplayName = "a streaming fetch read to its end")]
    [DataRow("var worker = new Worker('/busy.js'); worker.onmessage = function (e) { worker.postMessage(e.data); }; worker.postMessage('ping');", DisplayName = "a worker that never idles")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#the-end", "13.2.7")]
    public async Task A_navigation_completes_after_load_while_the_page_keeps_a_connection_open(string work)
    {
        using var site = await SiteAsync(work);
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Server.Origin + "/page.html").WaitAsync(Bound);

        result.IsOk.Should().BeTrue();
        (await session.QueryAsync("#out")).Single().Text.Should().Be("loaded");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#the-end", "13.2.7")]
    public async Task A_navigation_delivers_a_prompt_fetch_the_page_started_before_load()
    {
        using var site = await SiteAsync("fetch('/held');");
        site.Server.Raw("/fast", static () => ImageRouteServer.Response(200, "text/plain", "fast"u8.ToArray()));
        site.Server.Page("/control.html", """
            <p id=out>waiting</p><p id=fast></p>
            <script>
            fetch('/held');
            fetch('/fast').then(function (r) { return r.text(); }).then(function (t) { document.getElementById('fast').textContent = t; });
            addEventListener('load', function () { document.getElementById('out').textContent = 'loaded'; });
            </script>
            """);
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Server.Origin + "/control.html").WaitAsync(Bound);

        result.IsOk.Should().BeTrue();
        (await session.QueryAsync("#out")).Single().Text.Should().Be("loaded");
        (await session.QueryAsync("#fast")).Single().Text.Should().Be("fast");
    }

    private static async Task<Site> SiteAsync(string work)
    {
        var server = await ImageRouteServer.StartAsync();
        var streams = new OpenStreams();
        server.Hold("/held");
        server.Raw("/busy.js", static () => ImageRouteServer.Response(200, "text/javascript", Encoding.UTF8.GetBytes("""
            setInterval(function () { fetch('/tick'); }, 20);
            onmessage = function (e) { postMessage(e.data); };
            """)));
        server.Raw("/tick", static () => ImageRouteServer.Response(200, "text/plain", "tick"u8.ToArray()));
        server.Page("/page.html", $$"""
            <p id=out>waiting</p>
            <script>
            var STREAMS = '{{streams.Url("")}}';
            {{work}}
            addEventListener('load', function () { document.getElementById('out').textContent = 'loaded'; });
            </script>
            """);
        return new Site(server, streams);
    }

    private sealed record Site(ImageRouteServer Server, OpenStreams Streams) : IDisposable
    {
        public void Dispose()
        {
            Server.Dispose();
            Streams.Dispose();
        }
    }
}
