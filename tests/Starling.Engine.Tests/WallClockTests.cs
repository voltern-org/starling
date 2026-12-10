// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Globalization;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// A session on the wall clock: the page clock is the real time since the document's time origin at every step,
/// timers are tasks that the session's page loop runs, and <see cref="PageSession.WhenLoadedAsync"/> settles a
/// document the same way whoever ran its load. After a trigger the tests only read the page until the outcome shows.
/// They bracket page times with their own stopwatch and assert no speed.
/// </summary>
[TestClass]
public sealed class WallClockTests
{
    private const string ProcessingModel = "https://html.spec.whatwg.org/multipage/webappapis.html#event-loop-processing-model";
    private const string RunStepsAfterATimeout = "https://html.spec.whatwg.org/multipage/timers-and-user-prompts.html#run-steps-after-a-timeout";
    private const string CurrentHighResolutionTime = "https://w3c.github.io/hr-time/#dfn-current-high-resolution-time";

    // Guards against a hang only.
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    [SpecFact]
    [Spec("hr-time", CurrentHighResolutionTime, "4")]
    public async Task A_held_fetch_measured_across_task_steps_takes_at_least_the_hold_and_no_more_than_the_test_saw()
    {
        using var server = await StartAsync();
        server.Page("/page", "<title>start</title><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () { var t = performance.now(), d = Date.now();"
            + " fetch('/data').then(function (r) { return r.text(); }).then(function () {"
            + " document.title = (performance.now() - t) + ' ' + (Date.now() - d); }); };</script>");
        await using var session = await OpenAsync(server, "/page");

        var outer = Stopwatch.StartNew();
        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/data");
        var held = Stopwatch.StartNew();
        await Task.Delay(300);
        held.Stop();
        server.Release("/data");
        var state = await WaitForAsync(session, static state => state.Title != "start");
        outer.Stop();

        var parts = state.Title!.Split(' ');
        var measured = double.Parse(parts[0], CultureInfo.InvariantCulture);
        var dateMeasured = double.Parse(parts[1], CultureInfo.InvariantCulture);
        measured.Should().BeGreaterThanOrEqualTo(held.Elapsed.TotalMilliseconds, "the page clock does not stand still between task steps");
        measured.Should().BeLessThanOrEqualTo(outer.Elapsed.TotalMilliseconds, "the page clock never leads real time");
        // Date.now() counts whole milliseconds.
        dateMeasured.Should().BeGreaterThanOrEqualTo(Math.Floor(held.Elapsed.TotalMilliseconds) - 1);
        dateMeasured.Should().BeLessThanOrEqualTo(Math.Ceiling(outer.Elapsed.TotalMilliseconds) + 1);
    }

    [SpecFact]
    [Spec("html", RunStepsAfterATimeout, "8.7")]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task A_zero_timeout_set_by_a_fetch_completion_runs_without_animation_frames()
    {
        using var server = await StartAsync();
        server.Page("/page", "<title>0</title><p id=out>start</p><button id=go>go</button><script>"
            + "var n = 0; function tick() { n++; document.title = String(n); requestAnimationFrame(tick); } requestAnimationFrame(tick);"
            + "document.getElementById('go').onclick = function () { fetch('/data').then(function (r) { return r.text(); })"
            + ".then(function () { setTimeout(function () { document.getElementById('out').textContent = 'timer'; }, 0); }); };</script>");
        await using var session = await OpenAsync(server, "/page");
        var before = await session.AdvanceAsync();

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        server.Release("/data");
        var after = await WaitForAsync(session, async () => (await session.QueryAsync("#out"))[0].Text == "timer");

        (await session.QueryAsync("#out"))[0].Text.Should().Be("timer");
        after.Title.Should().Be(before.Title, "the page loop runs no animation frame callbacks");
    }

    [SpecFact]
    [Spec("html", RunStepsAfterATimeout, "8.7")]
    public async Task A_timer_in_a_child_frame_runs_without_a_host_call()
    {
        using var server = await StartAsync();
        server.Page("/frame", "<script>window.go = function () { setTimeout(function () { parent.document.title = 'frame timer'; }, 0); };</script>");
        server.Page("/page", "<title>start</title><iframe src=/frame></iframe><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () { document.querySelector('iframe').contentWindow.go(); };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        var state = await WaitForAsync(session, static state => state.Title == "frame timer");

        state.Title.Should().Be("frame timer");
    }

    [SpecFact]
    [Spec("hr-time", CurrentHighResolutionTime, "4")]
    public async Task The_page_clock_moves_by_at_least_a_real_gap_of_over_a_second_between_two_frames()
    {
        using var server = await StartAsync();
        server.Page("/page", "<title>start</title><script>"
            + "function tick() { document.title = String(performance.now()); requestAnimationFrame(tick); } requestAnimationFrame(tick);</script>");
        await using var session = await OpenAsync(server, "/page");

        var first = await session.AdvanceAsync();
        var gap = Stopwatch.StartNew();
        await Task.Delay(1100);
        gap.Stop();
        var second = await session.AdvanceAsync();

        var moved = double.Parse(second.Title!, CultureInfo.InvariantCulture) - double.Parse(first.Title!, CultureInfo.InvariantCulture);
        moved.Should().BeGreaterThanOrEqualTo(gap.Elapsed.TotalMilliseconds);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#the-end", "13.2.7")]
    public async Task WhenLoadedAsync_running_the_load_settles_the_page()
    {
        using var server = await StartSettlePageAsync();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.WhenLoadedAsync();

        await ShouldBeSettledAsync(session);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#the-end", "13.2.7")]
    public async Task WhenLoadedAsync_after_the_page_loop_fired_load_settles_the_page_the_same_way()
    {
        using var server = await StartSettlePageAsync();
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await WaitForAsync(session, static state => !state.Loading);

        await session.WhenLoadedAsync();

        await ShouldBeSettledAsync(session);
    }

    [SpecFact]
    [Spec("hr-time", CurrentHighResolutionTime, "4")]
    public async Task The_page_clock_never_leads_real_time_during_and_after_a_load()
    {
        using var server = await StartAsync();
        server.Page("/page", "<title>start</title><p id=load></p><p id=timer></p><script>"
            + "setTimeout(function () { document.getElementById('timer').textContent = String(performance.now()); }, 1000);"
            + "addEventListener('load', function () { document.getElementById('load').textContent = String(performance.now()); });</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));

        var outer = Stopwatch.StartNew();
        (await session.NavigateAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await session.WhenLoadedAsync();
        await WaitForAsync(session, async () => (await session.QueryAsync("#timer"))[0].Text.Length > 0);
        var load = double.Parse((await session.QueryAsync("#load"))[0].Text, CultureInfo.InvariantCulture);
        var fired = double.Parse((await session.QueryAsync("#timer"))[0].Text, CultureInfo.InvariantCulture);
        outer.Stop();

        load.Should().BeLessThanOrEqualTo(outer.Elapsed.TotalMilliseconds);
        fired.Should().BeLessThanOrEqualTo(outer.Elapsed.TotalMilliseconds);
        fired.Should().BeGreaterThanOrEqualTo(1000, "the timer ran once its delay had passed");
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task An_inserted_script_that_arrived_before_its_watchdog_timer_came_due_runs_first()
    {
        using var server = await StartAsync();
        server.Raw("/s.js", static () => ImageRouteServer.Response(200, "text/javascript", "loaded();"u8.ToArray()));
        server.Page("/page", "<title>start</title><button id=go>go</button><script>"
            + "var watchdog; window.loaded = function () { clearTimeout(watchdog); document.title = 'script'; };"
            + "document.getElementById('go').onclick = function () { var s = document.createElement('script'); s.src = '/s.js';"
            + " watchdog = setTimeout(function () { document.title = 'timed out'; }, 100); document.body.appendChild(s); };</script>");
        await using var session = await OpenAsync(server, "/page");

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await session.WaitForResourceFetchesAsync();
        await Task.Delay(300);
        var state = await WaitForAsync(session, static state => state.Title != "start");

        state.Title.Should().Be("script");
    }

    // A frame that posts to its parent once it loads, a timer that the load handler sets, and a fetch that does not
    // delay load and answers a little after load.
    private static async Task<ImageRouteServer> StartSettlePageAsync()
    {
        var server = await ImageRouteServer.StartAsync();
        server.Hold("/data");
        server.Raw("/data", static () => ImageRouteServer.Response(200, "text/plain", "fetched"u8.ToArray()));
        server.Page("/frame", "<script>addEventListener('load', function () { parent.postMessage('framed', '*'); });</script>");
        server.Page("/page", "<title>start</title><p id=msg></p><p id=timer></p><p id=data></p>"
            + "<iframe src=/frame></iframe><script>"
            + "addEventListener('message', function (e) { document.getElementById('msg').textContent = e.data; });"
            + "addEventListener('load', function () {"
            + " fetch('/data').then(function (r) { return r.text(); }).then(function (t) { document.getElementById('data').textContent = t; });"
            + " setTimeout(function () { document.getElementById('timer').textContent = 'ran'; }, 50); });</script>");
        _ = ReleaseAfterRequestAsync(server, "/data", TimeSpan.FromMilliseconds(100));
        return server;
    }

    private static async Task ReleaseAfterRequestAsync(ImageRouteServer server, string path, TimeSpan delay)
    {
        await server.Requested(path);
        await Task.Delay(delay);
        server.Release(path);
    }

    private static async Task ShouldBeSettledAsync(PageSession session)
    {
        (await session.QueryAsync("#msg"))[0].Text.Should().Be("framed");
        (await session.QueryAsync("#timer"))[0].Text.Should().Be("ran");
        (await session.QueryAsync("#data"))[0].Text.Should().Be("fetched");
    }

    private static async Task<ImageRouteServer> StartAsync()
    {
        var server = await ImageRouteServer.StartAsync();
        server.Hold("/data");
        server.Raw("/data", static () => ImageRouteServer.Response(200, "text/plain", "arrived"u8.ToArray()));
        return server;
    }

    private static async Task<PageSession> OpenAsync(ImageRouteServer server, string path)
    {
        var session = new PageSession(new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(server.Origin + path)).IsOk.Should().BeTrue();
        return session;
    }

    // A host that only reads the page until it shows the outcome or the guard runs out.
    private static Task<PageState> WaitForAsync(PageSession session, Func<PageState, bool> done)
        => WaitForAsync(session, done, static () => Task.FromResult(false));

    private static async Task<PageState> WaitForAsync(PageSession session, Func<Task<bool>> done)
        => await WaitForAsync(session, static _ => false, done);

    private static async Task<PageState> WaitForAsync(PageSession session, Func<PageState, bool> stateDone, Func<Task<bool>> pageDone)
    {
        var guard = Stopwatch.StartNew();
        var state = await session.GetStateAsync();
        while (!stateDone(state) && !await pageDone() && guard.Elapsed < HangGuard)
        {
            await Task.Delay(5);
            state = await session.GetStateAsync();
        }

        return state;
    }
}
