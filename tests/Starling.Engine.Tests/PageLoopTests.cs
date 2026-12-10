// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// A wall-clock session runs its page between host calls: work that other threads queue, timers that come due, the
/// rest of a load and the navigations the page starts all run with no host call. After each trigger these tests only
/// read the page until the outcome shows; the hang guard is not a timing assertion.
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

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    [DataRow("fetch", "fetch('/held').then(function (r) { return r.text(); }).then(function (t) { document.title = t; });", "text/plain", "arrived", "arrived", DisplayName = "fetch")]
    [DataRow("image", "var i = new Image(); i.onload = function () { document.title = 'image'; }; i.src = '/held'; document.body.appendChild(i);",
        "image/svg+xml", "<svg xmlns='http://www.w3.org/2000/svg' width='4' height='4'/>", "image", DisplayName = "an image")]
    [DataRow("font", "new FontFace('held', 'url(/held)').load().then(function () { document.title = 'font'; }, function () { document.title = 'font'; });",
        "font/woff2", "not a font", "font", DisplayName = "a font")]
    [DataRow("stylesheet", "var l = document.createElement('link'); l.rel = 'stylesheet'; l.href = '/held'; l.onload = function () { document.title = 'sheet'; }; document.head.appendChild(l);",
        "text/css", "p { color: red }", "sheet", DisplayName = "a style sheet")]
    [DataRow("script", "var s = document.createElement('script'); s.src = '/held'; document.body.appendChild(s);",
        "text/javascript", "document.title = 'script';", "script", DisplayName = "an inserted script")]
    [DataRow("worker", "var w = new Worker('/held'); w.onmessage = function (e) { document.title = e.data; };",
        "text/javascript", "postMessage('worker');", "worker", DisplayName = "a worker message")]
    [DataRow("frame", "var f = document.createElement('iframe'); f.onload = function () { document.title = 'framed'; }; f.src = '/held'; document.body.appendChild(f);",
        "text/html", "<p>child</p>", "framed", DisplayName = "a frame document")]
    public async Task A_held_response_released_with_no_host_call_shows_its_result(string source, string start, string type, string body, string expected)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Hold("/held");
        server.Raw("/held", () => ImageRouteServer.Response(200, type, System.Text.Encoding.UTF8.GetBytes(body)));
        server.Page("/page", "<title>start</title><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () { " + start + " };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/held").WaitAsync(HangGuard);
        server.Release("/held");
        var state = await WaitForAsync(session, state => state.Title == expected);

        state.Title.Should().Be(expected, $"the {source} completion runs with no host call");
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    [DataRow("indexedDB.open('loop').onsuccess = function () { document.title = 'done'; };", DisplayName = "an IndexedDB request")]
    [DataRow("WebAssembly.compile(new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0])).then(function () { document.title = 'done'; });", DisplayName = "WebAssembly.compile")]
    public async Task Work_queued_by_a_click_runs_after_the_click_with_no_host_call(string start)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", "<title>start</title><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () { " + start + " };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        var state = await WaitForAsync(session, static state => state.Title == "done");

        state.Title.Should().Be("done");
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task A_WebSocket_message_runs_with_no_host_call()
    {
        using var streams = new OpenStreams();
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", "<title>start</title><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () { new WebSocket('" + streams.WebSocketUrl("/socket")
            + "').onmessage = function () { document.title = 'message'; }; };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        var state = await WaitForAsync(session, static state => state.Title == "message");

        state.Title.Should().Be("message");
    }

    [SpecFact]
    [Spec("html", RunStepsAfterATimeout, "8.7")]
    public async Task A_timer_runs_once_its_delay_has_passed_with_no_host_call()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", "<title>start</title><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () { setTimeout(function () { document.title = 'timer'; }, 300); };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        var state = await WaitForAsync(session, static state => state.Title == "timer");

        state.Title.Should().Be("timer");
    }

    [SpecFact]
    [Spec("html", RunStepsAfterATimeout, "8.7")]
    public async Task A_timer_in_a_child_frame_runs_once_its_delay_has_passed_with_no_host_call()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/frame", "<script>window.go = function () { setTimeout(function () { parent.document.title = 'frame timer'; }, 300); };</script>");
        server.Page("/page", "<title>start</title><iframe src=/frame></iframe><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () { document.querySelector('iframe').contentWindow.go(); };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        var state = await WaitForAsync(session, static state => state.Title == "frame timer");

        state.Title.Should().Be("frame timer");
    }

    [SpecFact]
    [Spec("html", TheEnd, "13.2.7")]
    public async Task A_load_whose_last_image_is_released_fires_load_and_settles_with_no_host_call()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Hold("/held.svg");
        server.Svg("/held.svg", 4, 4, "red");
        server.Page("/page", "<title>start</title><img src=/held.svg><script>"
            + "addEventListener('load', function () { document.title = 'loaded'; });</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await server.Requested("/held.svg").WaitAsync(HangGuard);
        server.Release("/held.svg");
        var state = await WaitForAsync(session, static state => state.Title == "loaded" && !state.Loading);

        state.Title.Should().Be("loaded");
        state.Loading.Should().BeFalse();
        (await session.WhenLoadedAsync().WaitAsync(HangGuard)).Title.Should().Be("loaded");
    }

    [SpecFact]
    [Spec("html", Navigate, "7.4.2.2")]
    public async Task A_page_that_navigates_itself_after_a_timer_shows_the_new_document_with_no_host_call()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/next", "<title>next</title>");
        server.Page("/page", "<title>start</title><script>setTimeout(function () { location.href = '/next'; }, 200);</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        var state = await WaitForAsync(session, static state => state.Title == "next");

        state.Title.Should().Be("next");
        state.Url.Should().Be(server.Origin + "/next");
    }

    [SpecFact]
    [Spec("html", Navigate, "7.4.2.2")]
    [DataRow("/nocontent", DisplayName = "a 204 response")]
    [DataRow("/download", DisplayName = "an attachment")]
    public async Task A_self_navigation_that_shows_no_document_is_reported_once_by_the_next_state(string path)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/nocontent", static () => ImageRouteServer.Response(204, "text/plain", []));
        server.Raw("/download", static () => ImageRouteServer.Response(200, "application/octet-stream", "bytes"u8.ToArray(),
            "Content-Disposition: attachment; filename=a.bin\r\n"));
        server.Page("/page", "<title>start</title><script>setTimeout(function () { location.href = '" + path + "'; }, 100);</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        // A read that takes the session after the loop has handled the response, without reading the state.
        var guard = Stopwatch.StartNew();
        while (!(await session.GetNetworkAsync()).Any(entry => entry.Url.EndsWith(path, StringComparison.Ordinal)) && guard.Elapsed < HangGuard)
        {
            await Task.Delay(5);
        }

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
        using var server = await ImageRouteServer.StartAsync();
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
        using var server = await ImageRouteServer.StartAsync();
        server.Hold("/held");
        server.Raw("/held", static () => ImageRouteServer.Response(200, "text/plain", "arrived"u8.ToArray()));
        server.Page("/after", "after");
        // The page starts its fetch from a timer, so the request shows that the page runs between calls.
        server.Page("/page", "<title>start</title><script>setTimeout(function () {"
            + "fetch('/held').then(function (r) { return r.text(); }).then(function () { return fetch('/after'); }); }, 50);</script>");
        var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await server.Requested("/held").WaitAsync(HangGuard);

        await session.DisposeAsync();
        server.Release("/held");
        await Task.Delay(300);

        server.Hits("/after").Should().Be(0);
    }

    private static async Task<PageSession> OpenAsync(ImageRouteServer server, string path)
    {
        var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(server.Origin + path)).IsOk.Should().BeTrue();
        return session;
    }

    // A host that only reads the page until it shows the outcome or the guard runs out.
    private static async Task<PageState> WaitForAsync(PageSession session, Func<PageState, bool> done)
    {
        var guard = Stopwatch.StartNew();
        var state = await session.GetStateAsync();
        while (!done(state) && guard.Elapsed < HangGuard)
        {
            await Task.Delay(5);
            state = await session.GetStateAsync();
        }

        return state;
    }
}
