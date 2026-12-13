// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>HTML "stop loading a navigable": <c>window.stop()</c>, and a host stop once a load has shown its first
/// frame, cancel the document's fetches and keep the document. The load events that had not fired never fire.</summary>
[TestClass]
public sealed class PageSessionStopTests
{
    private const string AbortSpec = "https://html.spec.whatwg.org/multipage/document-lifecycle.html#aborting-a-document-load";
    private const string StopSpec = "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-window-stop";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);

    // Each event the page sees joins the title, so the session state carries the page's event order.
    private const string EventLog = """
        <script>
        var log = [];
        function note(text) { log.push(text); document.title = log.join(' '); }
        document.addEventListener('readystatechange', () => note('rs:' + document.readyState));
        document.addEventListener('DOMContentLoaded', () => note('dcl'));
        addEventListener('load', () => note('load'));
        addEventListener('pageshow', () => note('pageshow'));
        </script>
        """;

    [TestMethod]
    [Spec("html", StopSpec, "7.2.2.1")]
    [Spec("html", AbortSpec, "7.5.11")]
    public async Task Window_stop_in_a_deferred_script_cancels_the_page_fetches_and_fires_no_load_events()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", EventLog + """
            <script>fetch('/held.txt').catch(e => note('fetch:' + e.name));</script>
            <img src="/held.svg" onload="note('img-load')" onerror="note('img-error')">
            <script defer src="/stop.js"></script>
            """);
        server.Raw("/stop.js", () => ImageRouteServer.Response(200, "text/javascript", "note('deferred'); window.stop();"u8.ToArray()));
        server.Raw("/held.txt", () => ImageRouteServer.Response(200, "text/plain", "late"u8.ToArray()));
        server.Hold("/held.txt");
        server.Svg("/held.svg", 10, 10, "blue");
        server.Hold("/held.svg");
        // The page stops only once its fetch is in flight at the server.
        server.Hold("/stop.js");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        var navigate = session.NavigateAsync(server.Origin + "/page");
        await server.Requested("/held.txt").WaitAsync(Wait);
        server.Release("/stop.js");
        (await navigate.WaitAsync(Wait)).IsOk.Should().BeTrue();
        var load = Result<PageState, RenderError>.Ok(await session.WhenLoadedAsync().WaitAsync(Wait));
        await server.Aborted("/held.txt").WaitAsync(Wait);

        // Only reads from here. The guard is against a hang only.
        var title = load.Value.Title ?? "";
        for (var guard = System.Diagnostics.Stopwatch.StartNew(); !title.Contains("fetch:", StringComparison.Ordinal) && guard.Elapsed < Wait;)
        {
            await Task.Delay(5);
            title = (await session.GetStateAsync()).Title ?? "";
        }

        load.IsOk.Should().BeTrue();
        title.Should().Be("rs:interactive deferred rs:complete fetch:TypeError", "no img load or error and no load event fire");
        if (server.Requested("/held.svg").IsCompleted)
        {
            await server.Aborted("/held.svg").WaitAsync(Wait);
        }
    }

    [TestMethod]
    [Spec("html", StopSpec, "7.2.2.1")]
    [Spec("html", AbortSpec, "7.5.11")]
    public async Task Window_stop_in_a_parser_blocking_script_runs_no_later_script()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", EventLog + """
            <script>note('first'); window.stop(); note('stopped');</script>
            <script>note('second');</script>
            <script defer src="/deferred.js"></script>
            """);
        server.Raw("/deferred.js", () => ImageRouteServer.Response(200, "text/javascript", "note('deferred');"u8.ToArray()));
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(100, 60), 16));

        var load = await session.NavigateAsync(server.Origin + "/page").WaitAsync(Wait);
        var after = await session.AdvanceAsync(clock, 1000);

        load.IsOk.Should().BeTrue();
        after.Title.Should().Be("first rs:interactive rs:complete stopped");
    }

    [TestMethod]
    [Spec("html", StopSpec, "7.2.2.1")]
    [Spec("html", AbortSpec, "7.5.11")]
    public async Task Window_stop_in_an_image_load_handler_after_DOMContentLoaded_suppresses_load()
    {
        // As WPT html/browsers/browsing-the-web/navigating-across-documents/window-stop-in-image-load-handler.html,
        // with a second image that still delays load when the first one's handler stops the document.
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", EventLog + """
            <img src="/held.svg">
            <script>
            document.addEventListener('DOMContentLoaded', () => {
              const img = document.createElement('img');
              img.onload = () => { note('image-load'); window.stop(); note('stopped'); };
              img.onerror = () => note('image-error');
              img.src = '/green.svg';
              document.body.append(img);
            });
            </script>
            """);
        server.Svg("/green.svg", 10, 10, "green");
        server.Svg("/held.svg", 10, 10, "blue");
        server.Hold("/held.svg");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(100, 60), 16));

        var load = await session.NavigateLoadedAsync(server.Origin + "/page").WaitAsync(Wait);
        await server.Aborted("/held.svg").WaitAsync(Wait);
        var after = await session.AdvanceAsync(clock, 1000);

        load.IsOk.Should().BeTrue();
        after.Title.Should().Be("rs:interactive dcl image-load rs:complete stopped");
    }

    [TestMethod]
    [Spec("html", AbortSpec, "7.5.11")]
    public async Task Window_stop_aborts_a_pending_XMLHttpRequest()
    {
        // As WPT xhr/abort-after-stop.window.js: the request ends as an abort, after stop() returns.
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", EventLog + """
            <script>
            const xhr = new XMLHttpRequest();
            xhr.onabort = () => note('xhr-abort:' + xhr.readyState + ':' + xhr.status);
            xhr.ontimeout = () => note('xhr-timeout');
            xhr.open('GET', '/held.txt');
            xhr.send();
            </script>
            <script defer src="/stop.js"></script>
            """);
        server.Raw("/stop.js", () => ImageRouteServer.Response(200, "text/javascript", "window.stop(); note('stopped');"u8.ToArray()));
        server.Raw("/held.txt", () => ImageRouteServer.Response(200, "text/plain", "late"u8.ToArray()));
        server.Hold("/held.txt");
        // The page stops only once its request is in flight at the server.
        server.Hold("/stop.js");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(100, 60), 16));

        var navigate = session.NavigateAsync(server.Origin + "/page");
        await server.Requested("/held.txt").WaitAsync(Wait);
        server.Release("/stop.js");
        (await navigate.WaitAsync(Wait)).IsOk.Should().BeTrue();
        var load = Result<PageState, RenderError>.Ok(await session.WhenLoadedAsync().WaitAsync(Wait));
        await server.Aborted("/held.txt").WaitAsync(Wait);
        await session.WaitForResourceFetchesAsync().WaitAsync(Wait);
        var after = await session.AdvanceAsync(clock, 100);

        load.IsOk.Should().BeTrue();
        after.Title.Should().Be("rs:interactive rs:complete stopped xhr-abort:4:0");
    }

    [TestMethod]
    [Spec("html", AbortSpec, "7.5.11")]
    public async Task A_host_stop_after_the_first_frame_keeps_the_new_page_stopped()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/old", "<style>body { margin: 0; background: red }</style>");
        server.Page("/new", EventLog + """
            <style>body { margin: 0; background: blue }</style>
            <script defer src="/late.js"></script>
            """);
        server.Raw("/late.js", () => ImageRouteServer.Response(200, "text/javascript", "note('late');"u8.ToArray()));
        server.Hold("/late.js");
        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateAsync(server.Origin + "/old")).IsOk.Should().BeTrue();
        session.LoadFrame = frame =>
        {
            frame.Dispose();
            firstFrame.TrySetResult();
        };

        var load = session.NavigateAsync(server.Origin + "/new");
        await firstFrame.Task.WaitAsync(Wait);
        await server.Requested("/late.js").WaitAsync(Wait);
        session.Stop().Should().BeTrue();
        var result = await load.WaitAsync(Wait);
        await server.Aborted("/late.js").WaitAsync(Wait);
        var after = await session.AdvanceAsync(clock, 1000);
        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        result.IsOk.Should().BeTrue();
        after.Url.Should().Be(server.Origin + "/new");
        after.Title.Should().Be("rs:interactive rs:complete");
        frame.GetPixel(10, 10).Should().Be(Blue);
    }

    [TestMethod]
    [Spec("html", AbortSpec, "7.5.11")]
    public async Task A_host_stop_while_a_style_sheet_delays_load_stops_the_page()
    {
        using var server = await ImageRouteServer.StartAsync();
        // The sheet is requested only after DOMContentLoaded, and load waits for it.
        server.Page("/page", EventLog + """
            <script>
            document.addEventListener('DOMContentLoaded', () => {
              const link = document.createElement('link');
              link.rel = 'stylesheet';
              link.href = '/held.css';
              link.onload = () => note('sheet-load');
              link.onerror = () => note('sheet-error');
              document.head.append(link);
            });
            </script>
            """);
        server.Raw("/held.css", () => ImageRouteServer.Response(200, "text/css", "body { color: red }"u8.ToArray()));
        server.Hold("/held.css");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateAsync(server.Origin + "/page").WaitAsync(Wait)).IsOk.Should().BeTrue();
        var load = session.WhenLoadedAsync();
        await server.Requested("/held.css").WaitAsync(Wait);
        session.Stop().Should().BeTrue();
        var result = Result<PageState, RenderError>.Ok(await load.WaitAsync(Wait));
        await server.Aborted("/held.css").WaitAsync(Wait);
        var after = await session.AdvanceAsync(clock, 1000);

        result.IsOk.Should().BeTrue();
        after.Title.Should().Be("rs:interactive dcl rs:complete");
    }

    [TestMethod]
    public async Task A_host_stop_before_the_first_frame_keeps_the_previous_page()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/old", "<style>body { margin: 0; background: red }</style>");
        server.Page("/new", "<style>body { margin: 0; background: blue }</style>");
        server.Hold("/new");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateAsync(server.Origin + "/old")).IsOk.Should().BeTrue();

        var load = session.NavigateAsync(server.Origin + "/new");
        await server.Requested("/new").WaitAsync(Wait);
        session.Stop().Should().BeTrue();
        Func<Task> stopped = () => load.WaitAsync(Wait);

        await stopped.Should().ThrowAsync<OperationCanceledException>();
        (await session.GetStateAsync()).Url.Should().Be(server.Origin + "/old");
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(10, 10).Should().Be(Red);
    }
}
