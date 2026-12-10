// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class CrossOriginNavigationTests
{
    private const string Html = "https://html.spec.whatwg.org/multipage/";

    // The frame answers a "ping" with its URL and title, so the parent's title
    // shows whether a javascript: URL ran in the frame.
    private const string Frame = """
        <title>frame</title>
        <script>
        addEventListener('message', function (e) {
            if (e.data === 'ping') { parent.postMessage('frame ' + location.href + ' ' + document.title, '*'); }
        });
        </script>
        """;

    private const string Payload = "javascript:document.title = 'changed'; parent.postMessage('ran', '*')";

    [TestMethod]
    [DataRow("w.location = js;", DisplayName = "assign")]
    [DataRow("w.location.href = js;", DisplayName = "href")]
    [DataRow("w.location.replace(js);", DisplayName = "replace")]
    [DataRow("setTimeout(function () { w.location = js; w.location.href = js; w.location.replace(js); }, 0);", DisplayName = "timer")]
    [DataRow("Promise.resolve().then(function () { w.location = js; w.location.href = js; w.location.replace(js); });", DisplayName = "promise")]
    [DataRow("helper.contentWindow.eval('(function (w, u) { w.location = u; w.location.href = u; w.location.replace(u); })')(w, js);", DisplayName = "borrowed")]
    [DataRow("helper.contentWindow.eval('(function (u) { var t = parent.document.getElementById(\"f\").contentWindow; t.location = u; t.location.href = u; t.location.replace(u); })')(js);", DisplayName = "helper-proxy")]
    [Spec("html", Html + "browsing-the-web.html#navigate-to-a-javascript:-url", "7.4.2.3.3")]
    public async Task A_cross_origin_parent_cannot_run_a_javascript_url_in_a_frame(string attack)
    {
        using var server = RoutedHttpServer.Start();
        server.Page("/frame", Frame);
        var parent = server.Page("/parent", Parent($"http://localhost:{server.Port}/frame", attack));
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);

        var state = await Run(session, clock, parent);

        state.Title.Should().Be($"parent|frame http://localhost:{server.Port}/frame frame");
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#navigate-to-a-javascript:-url", "7.4.2.3.3")]
    public async Task A_same_origin_parent_runs_a_javascript_url_in_a_frame()
    {
        using var server = RoutedHttpServer.Start();
        var frame = server.Page("/frame", Frame);
        var parent = server.Page("/parent", Parent(frame, "w.location = js;"));
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);

        var state = await Run(session, clock, parent);

        state.Title.Should().Be($"parent|ran|frame {frame} changed");
    }

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#dom-location-href", "7.2.4")]
    public async Task A_location_kept_from_a_same_origin_frame_cannot_reach_its_cross_origin_successor()
    {
        using var server = RoutedHttpServer.Start();
        server.Page("/frame", Frame);
        var parent = server.Page("/parent", $$"""
            <title>parent</title>
            <iframe id=f></iframe>
            <script>
            var js = {{Js(Payload)}};
            var f = document.getElementById('f');
            var kept = f.contentWindow.location;
            var keptReplace = kept.replace;
            addEventListener('message', function (e) { document.title += '|' + e.data; });
            var attacked = false;
            f.onload = function () {
                try { f.contentWindow.document; return; } catch (e) { }
                if (attacked) { return; }
                attacked = true;
                try { kept.href = js; } catch (e) { }
                try { kept.replace(js); } catch (e) { }
                try { keptReplace.call(kept, js); } catch (e) { }
                setTimeout(function () { f.contentWindow.postMessage('ping', '*'); }, 100);
            };
            f.src = {{Js($"http://localhost:{server.Port}/frame")}};
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);

        var state = await Run(session, clock, parent);

        state.Title.Should().Be($"parent|frame http://localhost:{server.Port}/frame frame");
    }

    [TestMethod]
    [DataRow("'data:text/html,<script>parent.postMessage(self.origin, \"*\")<\\/script>'", "null", DisplayName = "data")]
    [DataRow("URL.createObjectURL(new Blob(['<script>parent.postMessage(self.origin, \"*\")<\\/script>'], { type: 'text/html' }))", "parent", DisplayName = "blob")]
    [Spec("html", Html + "browsing-the-web.html#navigate", "7.4.2.2")]
    [Spec("html", Html + "document-sequences.html#determining-the-origin", "7.3.1.1")]
    public async Task A_parent_navigates_a_cross_origin_frame_to_a_data_or_blob_url_without_its_origin(string url, string origin)
    {
        using var server = RoutedHttpServer.Start();
        server.Page("/frame", Frame);
        var parent = server.Page("/parent", $$"""
            <title>parent</title>
            <iframe id=f src="http://localhost:{{server.Port}}/frame"></iframe>
            <script>
            var f = document.getElementById('f');
            var navigated = false;
            addEventListener('message', function (e) { document.title += '|' + e.data; });
            f.onload = function () {
                if (navigated) { return; }
                navigated = true;
                f.contentWindow.location = {{url}};
            };
            </script>
            """);
        var parentOrigin = new Uri(parent).GetLeftPart(UriPartial.Authority);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);

        var state = await Run(session, clock, parent);

        state.Title.Should().Be("parent|" + (origin == "parent" ? parentOrigin : origin));
    }

    private static async Task<PageState> Run(PageSession session, ManualPageClock clock, string url)
    {
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        var state = await session.AdvanceAsync();
        for (var i = 0; i < 4; i++)
        {
            state = await session.AdvanceAsync(clock, 250);
        }

        return state;
    }

    // The parent runs the attack once the frame loads, then pings the frame.
    // "helper" is a frame of the parent's own origin.
    private static string Parent(string frame, string attack) => $$"""
        <title>parent</title>
        <iframe id=helper></iframe>
        <iframe id=f src="{{frame}}"></iframe>
        <script>
        var js = {{Js(Payload)}};
        var helper = document.getElementById('helper');
        var f = document.getElementById('f');
        addEventListener('message', function (e) { document.title += '|' + e.data; });
        f.onload = function () {
            var w = f.contentWindow;
            try { {{attack}} } catch (e) { document.title += '|' + e.name; }
            setTimeout(function () { ping(w); }, 100);
        };

        // A same-origin window has no postMessage here, so the parent reads it directly.
        function ping(w) {
            try { w.document; } catch (e) { w.postMessage('ping', '*'); return; }
            document.title += '|frame ' + w.location.href + ' ' + w.document.title;
        }
        </script>
        """;

    private static string Js(string value) => System.Text.Json.JsonSerializer.Serialize(value);
}
