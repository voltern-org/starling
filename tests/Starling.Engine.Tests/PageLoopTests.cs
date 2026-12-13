// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// A wall-clock session runs its page between host calls: work that other threads queue, timers that come due, the
/// rest of a load and the navigations the page starts all run with no host call. After each trigger the page reports
/// its outcome with a request to the test's server, and the test makes no session call until that request arrives.
/// The hang guard is not a timing assertion.
/// </summary>
[TestClass]
public sealed class PageLoopTests
{
    private const string ProcessingModel = "https://html.spec.whatwg.org/multipage/webappapis.html#event-loop-processing-model";
    private const string RunStepsAfterATimeout = "https://html.spec.whatwg.org/multipage/timers-and-user-prompts.html#run-steps-after-a-timeout";
    private const string TheEnd = "https://html.spec.whatwg.org/multipage/parsing.html#the-end";
    private const string Navigate = "https://html.spec.whatwg.org/multipage/browsing-the-web.html#navigate";

    // Guards against a hang only.
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    // The page reports an outcome with a request, so the test sees it without a session call.
    private const string Seen = "function seen(title) { document.title = title; fetch('/seen'); } ";

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    [DataRow("fetch", "fetch('/held').then(function (r) { return r.text(); }).then(seen);", "text/plain", "arrived", "arrived", DisplayName = "fetch")]
    [DataRow("image", "var i = new Image(); i.onload = function () { seen('image'); }; i.src = '/held'; document.body.appendChild(i);",
        "image/svg+xml", "<svg xmlns='http://www.w3.org/2000/svg' width='4' height='4'/>", "image", DisplayName = "an image")]
    [DataRow("font", "new FontFace('held', 'url(/held)').load().then(function () { seen('font'); }, function () { seen('font'); });",
        "font/woff2", "not a font", "font", DisplayName = "a font")]
    [DataRow("stylesheet", "var l = document.createElement('link'); l.rel = 'stylesheet'; l.href = '/held'; l.onload = function () { seen('sheet'); }; document.head.appendChild(l);",
        "text/css", "p { color: red }", "sheet", DisplayName = "a style sheet")]
    [DataRow("script", "var s = document.createElement('script'); s.src = '/held'; document.body.appendChild(s);",
        "text/javascript", "seen('script');", "script", DisplayName = "an inserted script")]
    [DataRow("worker", "var w = new Worker('/held'); w.onmessage = function (e) { seen(e.data); };",
        "text/javascript", "postMessage('worker');", "worker", DisplayName = "a worker message")]
    [DataRow("frame", "var f = document.createElement('iframe'); f.onload = function () { seen('framed'); }; f.src = '/held'; document.body.appendChild(f);",
        "text/html", "<p>child</p>", "framed", DisplayName = "a frame document")]
    public async Task A_held_response_released_with_no_host_call_shows_its_result(string source, string start, string type, string body, string expected)
    {
        using var server = await StartAsync();
        server.Hold("/held");
        server.Raw("/held", () => ImageRouteServer.Response(200, type, System.Text.Encoding.UTF8.GetBytes(body)));
        server.Page("/page", "<title>start</title><button id=go>go</button><script>" + Seen
            + "document.getElementById('go').onclick = function () { " + start + " };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/held").WaitAsync(HangGuard);
        server.Release("/held");
        await server.Requested("/seen").WaitAsync(HangGuard);

        (await session.GetStateAsync()).Title.Should().Be(expected, $"the {source} completion runs with no host call");
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    [DataRow("indexedDB.open('loop').onsuccess = function () { seen('done'); };", DisplayName = "an IndexedDB request")]
    [DataRow("WebAssembly.compile(new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0])).then(function () { seen('done'); });", DisplayName = "WebAssembly.compile")]
    public async Task Work_that_a_fetch_completion_starts_runs_with_no_host_call(string start)
    {
        using var server = await StartAsync();
        server.Hold("/held");
        server.Raw("/held", static () => ImageRouteServer.Response(200, "text/plain", "arrived"u8.ToArray()));
        server.Page("/page", "<title>start</title><button id=go>go</button><script>" + Seen
            + "document.getElementById('go').onclick = function () { fetch('/held').then(function () { " + start + " }); };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/held").WaitAsync(HangGuard);
        server.Release("/held");
        await server.Requested("/seen").WaitAsync(HangGuard);

        (await session.GetStateAsync()).Title.Should().Be("done");
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task A_WebSocket_message_runs_with_no_host_call()
    {
        using var streams = new OpenStreams();
        using var server = await StartAsync();
        server.Page("/page", "<title>start</title><button id=go>go</button><script>" + Seen
            + "document.getElementById('go').onclick = function () { new WebSocket('" + streams.WebSocketUrl("/socket")
            + "').onmessage = function () { seen('message'); }; };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/seen").WaitAsync(HangGuard);

        (await session.GetStateAsync()).Title.Should().Be("message");
    }

    [SpecFact]
    [Spec("html", RunStepsAfterATimeout, "8.7")]
    public async Task A_timer_runs_once_its_delay_has_passed_with_no_host_call()
    {
        using var server = await StartAsync();
        server.Page("/page", "<title>start</title><button id=go>go</button><script>" + Seen
            + "document.getElementById('go').onclick = function () { setTimeout(function () { seen('timer'); }, 300); };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/seen").WaitAsync(HangGuard);

        (await session.GetStateAsync()).Title.Should().Be("timer");
    }

    [SpecFact]
    [Spec("html", RunStepsAfterATimeout, "8.7")]
    public async Task A_timer_in_a_child_frame_runs_once_its_delay_has_passed_with_no_host_call()
    {
        using var server = await StartAsync();
        server.Page("/frame", "<script>window.go = function () { setTimeout(function () { parent.seen('frame timer'); }, 300); };</script>");
        server.Page("/page", "<title>start</title><iframe src=/frame></iframe><button id=go>go</button><script>" + Seen
            + "document.getElementById('go').onclick = function () { document.querySelector('iframe').contentWindow.go(); };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/seen").WaitAsync(HangGuard);

        (await session.GetStateAsync()).Title.Should().Be("frame timer");
    }

    [SpecFact]
    [Spec("html", TheEnd, "13.2.7")]
    public async Task A_load_whose_last_image_is_released_fires_load_and_settles_with_no_host_call()
    {
        using var server = await StartAsync();
        server.Hold("/held.svg");
        server.Svg("/held.svg", 4, 4, "red");
        server.Page("/page", "<title>start</title><img src=/held.svg><script>" + Seen
            + "addEventListener('load', function () { seen('loaded'); });</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await server.Requested("/held.svg").WaitAsync(HangGuard);
        server.Release("/held.svg");
        await server.Requested("/seen").WaitAsync(HangGuard);
        var state = await session.WhenLoadedAsync().WaitAsync(HangGuard);

        state.Title.Should().Be("loaded");
        state.Loading.Should().BeFalse();
    }

    [SpecFact]
    [Spec("html", Navigate, "7.4.2.2")]
    public async Task A_page_that_navigates_itself_after_a_timer_shows_the_new_document_with_no_host_call()
    {
        using var server = await StartAsync();
        server.Page("/next", "<title>next</title>");
        server.Page("/page", "<title>start</title><script>setTimeout(function () { location.href = '/next'; }, 200);</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        // The loop holds the session until the document it follows to has committed.
        await server.Requested("/next").WaitAsync(HangGuard);
        var state = await session.GetStateAsync();

        state.Title.Should().Be("next");
        state.Url.Should().Be(server.Origin + "/next");
    }

    [SpecFact]
    [Spec("html", Navigate, "7.4.2.2")]
    [DataRow("/nocontent", DisplayName = "a 204 response")]
    [DataRow("/download", DisplayName = "an attachment")]
    public async Task A_self_navigation_that_shows_no_document_is_reported_once_by_the_next_state(string path)
    {
        using var server = await StartAsync();
        server.Raw("/nocontent", static () => ImageRouteServer.Response(204, "text/plain", []));
        server.Raw("/download", static () => ImageRouteServer.Response(200, "application/octet-stream", "bytes"u8.ToArray(),
            "Content-Disposition: attachment; filename=a.bin\r\n"));
        server.Page("/page", "<title>start</title><script>setTimeout(function () { location.href = '" + path + "'; }, 100);</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        // The loop holds the session until it has handled the response.
        await server.Requested(path).WaitAsync(HangGuard);
        var first = await session.GetStateAsync();
        var second = await session.GetStateAsync();

        first.Navigation.Should().BeAssignableTo(path == "/nocontent" ? typeof(NavigationResult.NoContent) : typeof(NavigationResult.Download));
        first.Url.Should().Be(server.Origin + "/page");
        second.Navigation.Should().BeNull("the result is reported once");
    }

    [SpecFact]
    [Spec("html", TheEnd, "13.2.7")]
    public async Task WhenLoadedAsync_lets_other_calls_run_while_it_waits()
    {
        using var server = await StartAsync();
        server.Hold("/held.svg");
        server.Svg("/held.svg", 4, 4, "red");
        server.Page("/page", "<title>start</title><img src=/held.svg><script>setInterval(function () {}, 10);"
            + "addEventListener('load', function () { document.title = 'loaded'; });</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await server.Requested("/held.svg").WaitAsync(HangGuard);

        var loaded = session.WhenLoadedAsync();
        var state = await session.GetStateAsync().WaitAsync(HangGuard);
        var frame = await session.AdvanceAsync().WaitAsync(HangGuard);

        loaded.IsCompleted.Should().BeFalse("the held image delays load");
        state.Loading.Should().BeTrue();
        frame.Loading.Should().BeTrue();
        server.Release("/held.svg");
        (await loaded.WaitAsync(HangGuard)).Title.Should().Be("loaded");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#destroy-a-document", "7.6")]
    public async Task After_DisposeAsync_returns_a_released_response_runs_no_page_script()
    {
        using var server = await StartAsync();
        server.Hold("/held");
        server.Raw("/held", static () => ImageRouteServer.Response(200, "text/plain", "arrived"u8.ToArray()));
        server.Page("/after", "after");
        // The page starts its fetch from a timer, so the request shows that the page runs between calls. The fetch
        // asks for /after whether it succeeds or fails.
        server.Page("/page", "<title>start</title><script>function after() { fetch('/after'); } setTimeout(function () {"
            + "fetch('/held').then(after, after); }, 50);</script>");
        var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await server.Requested("/held").WaitAsync(HangGuard);

        await session.DisposeAsync();
        server.Release("/held");
        await Task.Delay(300);

        server.Hits("/after").Should().Be(0);
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task A_change_the_page_makes_between_host_calls_shows_in_the_next_render()
    {
        using var server = await StartAsync();
        server.Hold("/held");
        server.Raw("/held", static () => ImageRouteServer.Response(200, "text/plain", "arrived"u8.ToArray()));
        server.Page("/page", "<body style='margin:0;background:rgb(255,255,255)'><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () { fetch('/held').then(function () {"
            + "document.body.style.background = 'rgb(0,128,0)'; fetch('/seen'); }); };</script>");
        await using var session = await OpenAsync(server, "/page");
        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/held").WaitAsync(HangGuard);
        using var before = await session.ExportFrameAsync(CancellationToken.None);

        // No session call until the page has made its change.
        server.Release("/held");
        await server.Requested("/seen").WaitAsync(HangGuard);
        var needed = await session.BitmapOutput.NeedsRenderAsync();
        using var after = await session.ExportFrameAsync(CancellationToken.None);

        (before.Rgba[^4], before.Rgba[^3], before.Rgba[^2]).Should().Be(((byte)255, (byte)255, (byte)255));
        needed.Should().BeTrue();
        (after.Rgba[^4], after.Rgba[^3], after.Rgba[^2]).Should().Be(((byte)0, (byte)128, (byte)0));
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#stop-loading", "7.6")]
    [DataRow(false, DisplayName = "Stop")]
    [DataRow(true, DisplayName = "a cancelled wait for the load")]
    public async Task Stopping_a_navigation_the_page_started_keeps_the_page_and_fails_no_later_call(bool cancelWait)
    {
        using var server = await StartAsync();
        server.Hold("/next");
        server.Page("/next", "<title>next</title>");
        server.Page("/page", "<title>start</title><script>setTimeout(function () { location.href = '/next'; }, 100);</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await server.Requested("/next").WaitAsync(HangGuard);

        if (cancelWait)
        {
            using var cancel = new CancellationTokenSource();
            var wait = session.WhenLoadedAsync(cancel.Token);
            await cancel.CancelAsync();
            await FluentActions.Awaiting(() => wait.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            session.Stop();
        }

        var state = await session.GetStateAsync().WaitAsync(HangGuard);
        server.Release("/next");

        state.Url.Should().Be(server.Origin + "/page");
        state.Title.Should().Be("start");
    }

    private static async Task<ImageRouteServer> StartAsync()
    {
        var server = await ImageRouteServer.StartAsync();
        server.Page("/seen", "seen");
        return server;
    }

    private static async Task<PageSession> OpenAsync(ImageRouteServer server, string path)
    {
        var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(server.Origin + path)).IsOk.Should().BeTrue();
        return session;
    }
}
