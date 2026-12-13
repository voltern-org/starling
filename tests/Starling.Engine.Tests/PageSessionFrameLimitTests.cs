// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A page cannot make frames without bound, frames it removes release
/// what they held, and frame loads finish as tasks on the page's event loop.</summary>
[TestClass]
[TestCategory("MemoryIntensive")]
[DoNotParallelize] // The memory limits use the process-wide managed heap size.
public sealed class PageSessionFrameLimitTests
{
    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#process-the-iframe-attributes", "4.8.5")]
    public async Task A_script_that_appends_ten_thousand_frames_returns_and_the_first_hundred_load()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", "<p>child</p>");
        var parent = origins.OnA("/parent.html", """
            <body data-loaded="0">
            <script>
            var loaded = 0;
            for (var i = 0; i < 10000; i++) {
              var frame = document.createElement('iframe');
              frame.width = 4;
              frame.height = 4;
              frame.onload = function () { document.body.setAttribute('data-loaded', ++loaded); };
              frame.src = '/child.html?' + i;
              document.body.appendChild(frame);
            }
            </script>
            """);
        var pageClock = new ManualPageClock();
        await using var session = new PageSession(pageClock, new RenderOptions(new ViewportSize(200, 200), 16));
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var clock = Stopwatch.StartNew();

        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync(pageClock, 16);
        (await session.BitmapOutput.AcquireAsync()).Dispose();
        clock.Stop();
        var after = GC.GetTotalMemory(forceFullCollection: true);

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60));
        (await Attribute(session, "data-loaded")).Should().Be("100");
        (await session.CountFramesAsync()).Windows.Should().Be(100);
        (after - before).Should().BeLessThan(1L << 30);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#destroy-a-child-navigable", "7.3.4")]
    public async Task Adding_and_removing_five_thousand_frames_releases_every_frame()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", "<body style='background: red'><p>child</p></body>");
        var parent = origins.OnA("/parent.html", """
            <body style="margin: 0">
            <button style="display: block; width: 50px; height: 20px" onclick="cycle(50)">add</button>
            <button id="clear" style="display: block; width: 50px; height: 20px" onclick="cycle(0)">clear</button>
            <script>
            var next = 0;
            function cycle(count) {
              for (var old of Array.from(document.querySelectorAll('iframe'))) old.remove();
              for (var i = 0; i < count; i++) {
                var frame = document.createElement('iframe');
                frame.width = 4;
                frame.height = 4;
                frame.src = '/child.html?' + (next++);
                document.body.appendChild(frame);
              }
            }
            </script>
            """);
        var pageClock = new ManualPageClock();
        await using var session = new PageSession(pageClock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();
        long time = 0;
        var peak = (Windows: 0, Painted: 0);
        long settled = 0;

        for (var round = 0; round < 100; round++)
        {
            await session.ClickAsync("button");
            await session.WaitForResourceFetchesAsync();
            // Each advance runs the frame load tasks that fit its task budget.
            (int Windows, int Painted) counts;
            var advances = 0;
            do
            {
                await session.AdvanceAsync(pageClock, time += 16);
                (await session.BitmapOutput.AcquireAsync()).Dispose();
                counts = await session.CountFramesAsync();
            }
            while (counts != (50, 50) && ++advances < 100);

            peak = (Math.Max(peak.Windows, counts.Windows), Math.Max(peak.Painted, counts.Painted));
            if (round == 9)
            {
                settled = GC.GetTotalMemory(forceFullCollection: true);
            }
        }

        await session.ClickAsync("#clear");
        await session.AdvanceAsync(pageClock, time += 16);
        (await session.BitmapOutput.AcquireAsync()).Dispose();
        var final = await session.CountFramesAsync();
        var end = GC.GetTotalMemory(forceFullCollection: true);

        peak.Should().Be((50, 50), "each round shows 50 loaded, painted frames");
        final.Should().Be((0, 0));
        (end - settled).Should().BeLessThan(64L << 20, "frames removed in later rounds release their windows and surfaces");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#iframe-load-event-steps", "4.8.5")]
    public async Task A_frame_load_held_by_the_server_fires_load_after_the_response_and_one_advance()
    {
        using var release = new ManualResetEventSlim();
        using var server = await StubHttpServer.StartAsync(request =>
        {
            var path = request.Split("\r\n")[0].Split(' ')[1];
            if (path == "/held.html")
            {
                release.Wait(TimeSpan.FromSeconds(30));
                return Page("<p>held</p>");
            }

            return Page("""
                <button onclick="document.querySelector('iframe').src = '/held.html'">go</button>
                <iframe onload="if (this.src) document.body.setAttribute('data-loaded', 'yes')"></iframe>
                """);
        });
        var pageClock = new ManualPageClock();
        await using var session = new PageSession(pageClock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync($"http://127.0.0.1:{server.Port}/")).IsOk.Should().BeTrue();

        await session.ClickAsync("button");
        await session.AdvanceAsync(pageClock, 16);
        var whileHeld = await Attribute(session, "data-loaded");
        release.Set();
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync(pageClock, 32);

        whileHeld.Should().BeNull();
        (await Attribute(session, "data-loaded")).Should().Be("yes");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#the-x-frame-options-header", "7.1.7")]
    public async Task A_refused_load_leaves_no_readable_previous_document()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/old.html", "<p id='old'>old</p>");
        origins.OnB("/deny.html", "<p>denied</p>", "X-Frame-Options: DENY\r\n");
        var parent = origins.OnA("/parent.html", $$"""
            <button id="deny" onclick="go('{{origins.B}}/deny.html')">deny</button>
            <button id="self" onclick="go(location.href)">self</button>
            <iframe id="frame" src="/old.html"></iframe>
            <script>
            function go(url) {
              var frame = document.getElementById('frame');
              frame.onload = report;
              frame.src = url;
              report();
            }
            function report() {
              var doc = document.getElementById('frame').contentDocument;
              document.body.setAttribute('data-doc', doc === null ? 'null' : doc.getElementById('old') ? 'old' : 'empty');
            }
            </script>
            """);
        var pageClock = new ManualPageClock();
        await using var session = new PageSession(pageClock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();

        await session.ClickAsync("#self");
        var afterSelf = await Attribute(session, "data-doc");
        await session.NavigateLoadedAsync(parent);
        await session.ClickAsync("#deny");
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync(pageClock, 16);
        var afterDeny = await Attribute(session, "data-doc");

        afterSelf.Should().Be("null", "a self-framing load shows an opaque error document");
        afterDeny.Should().Be("null", "a load that X-Frame-Options refuses shows an opaque error document");
    }

    private static byte[] Page(string html)
    {
        var body = Encoding.UTF8.GetBytes(html);
        return [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), .. body];
    }

    private static async Task<string?> Attribute(PageSession session, string name)
    {
        var html = (await session.QueryAsync("body"))[0].Html;
        var marker = name + "=\"";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        return start < 0 ? null : html[(start + marker.Length)..].Split('"')[0];
    }
}
