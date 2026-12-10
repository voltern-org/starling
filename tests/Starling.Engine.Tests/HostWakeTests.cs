// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// A host that sleeps between frames learns through <see cref="PageSession.WorkQueued"/> that another thread queued
/// work for the page, and runs it with <see cref="PageSession.RunTasksAsync"/> without a rendering opportunity.
/// </summary>
[TestClass]
public sealed class HostWakeTests
{
    private const string ProcessingModel = "https://html.spec.whatwg.org/multipage/webappapis.html#event-loop-processing-model";

    // Guards against a hang only: the tests assert what the page shows, not how long it took.
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    // Each completion that a response causes is one wake; a body read takes a few.
    private const int MaxWakes = 20;

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task A_response_released_while_the_host_sleeps_wakes_it_and_the_task_call_shows_the_result()
    {
        using var server = await StartAsync();
        server.Page("/page", "<title>start</title><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () { fetch('/data').then(function (r) { return r.text(); })"
            + ".then(function (t) { document.title = t; }); };</script>");
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(server, "/page", clock);
        var wakes = new Wakes();
        session.WorkQueued = wakes.Fire;

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/data");
        server.Release("/data");

        (await RunWokenTasksUntilAsync(session, wakes, static state => state.Title == "arrived")).Should().Be("arrived");
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task A_page_whose_only_work_runs_on_its_own_thread_does_not_wake_the_host()
    {
        using var server = await StartAsync();
        // Each frame queues promise jobs and a task on the page's own thread; the response stays held.
        server.Page("/page", "<title>start</title><button id=go>go</button><script>"
            + "var c = new MessageChannel(); c.port1.onmessage = function () { Promise.resolve().then(function () { document.title = 'x'; }); };"
            + "function tick() { Promise.resolve().then(function () { c.port2.postMessage(0); }); requestAnimationFrame(tick); } requestAnimationFrame(tick);"
            + "document.getElementById('go').onclick = function () { fetch('/data'); };</script>");
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(server, "/page", clock);
        var wakes = new Wakes();
        session.WorkQueued = wakes.Fire;

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/data");
        for (var frame = 1; frame <= 5; frame++)
        {
            await session.AdvanceAsync(clock, 1000 + frame * 33);
            await session.RunTasksAsync();
        }

        wakes.Count.Should().Be(0);
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task Tasks_run_between_frames_add_no_animation_frame_callbacks()
    {
        using var server = await StartAsync();
        server.Page("/page", "<title>0</title><p id=out>start</p><button id=go>go</button><script>"
            + "var n = 0; function tick() { n++; document.title = String(n); requestAnimationFrame(tick); } requestAnimationFrame(tick);"
            + "document.getElementById('go').onclick = function () { fetch('/data').then(function (r) { return r.text(); })"
            + ".then(function (t) { document.getElementById('out').textContent = t; }); };</script>");
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(server, "/page", clock);
        var start = Callbacks(await session.AdvanceAsync(clock, 1000));
        var wakes = new Wakes();
        session.WorkQueued = wakes.Fire;

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/data");
        await session.AdvanceAsync(clock, 1033);
        server.Release("/data");
        var taskCalls = 0;
        while ((await session.QueryAsync("#out"))[0].Text != "arrived" && taskCalls < MaxWakes)
        {
            (await wakes.WaitAsync()).Should().BeTrue("the response's completion is queued from another thread");
            await session.RunTasksAsync();
            taskCalls++;
        }

        var end = Callbacks(await session.AdvanceAsync(clock, 1066));

        (await session.QueryAsync("#out"))[0].Text.Should().Be("arrived");
        taskCalls.Should().BePositive();
        (end - start).Should().Be(2, "two host frames ran, whatever number of task calls ran between them");
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task A_response_to_a_child_frame_wakes_the_host()
    {
        using var server = await StartAsync();
        server.Page("/frame", "<script>window.go = function () { fetch('/data').then(function (r) { return r.text(); })"
            + ".then(function (t) { parent.document.title = t; }); };</script>");
        server.Page("/page", "<title>start</title><iframe src=/frame></iframe><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () { document.querySelector('iframe').contentWindow.go(); };</script>");
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(server, "/page", clock);
        var wakes = new Wakes();
        session.WorkQueued = wakes.Fire;

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        await server.Requested("/data");
        server.Release("/data");

        (await RunWokenTasksUntilAsync(session, wakes, static state => state.Title == "arrived")).Should().Be("arrived");
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task A_message_from_a_worker_wakes_the_host()
    {
        using var server = await StartAsync();
        server.Raw("/worker.js", () => ImageRouteServer.Response(200, "text/javascript",
            Encoding.UTF8.GetBytes("onmessage = function (e) { postMessage(e.data + ' back'); };")));
        server.Page("/page", "<title>start</title><button id=go>go</button><script>"
            + "var w = new Worker('/worker.js'); w.onmessage = function (e) { document.title = e.data; };"
            + "document.getElementById('go').onclick = function () { w.postMessage('there and'); };</script>");
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(server, "/page", clock);
        var wakes = new Wakes();
        session.WorkQueued = wakes.Fire;

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();

        (await RunWokenTasksUntilAsync(session, wakes, static state => state.Title == "there and back")).Should().Be("there and back");
    }

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    public async Task A_finished_WebAssembly_compile_wakes_the_host()
    {
        using var server = await StartAsync();
        server.Page("/page", "<title>start</title><button id=go>go</button><script>"
            + "document.getElementById('go').onclick = function () {"
            + " WebAssembly.compile(new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0])).then(function () { document.title = 'compiled'; }); };</script>");
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(server, "/page", clock);
        var wakes = new Wakes();
        session.WorkQueued = wakes.Fire;

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();

        (await RunWokenTasksUntilAsync(session, wakes, static state => state.Title == "compiled")).Should().Be("compiled");
    }

    private static async Task<ImageRouteServer> StartAsync()
    {
        var server = await ImageRouteServer.StartAsync();
        server.Hold("/data");
        server.Raw("/data", static () => ImageRouteServer.Response(200, "text/plain", "arrived"u8.ToArray()));
        return server;
    }

    private static async Task<PageSession> OpenAsync(ImageRouteServer server, string path, ManualPageClock clock)
    {
        var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(server.Origin + path)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 500);
        return session;
    }

    // The host loop between frames: sleep until woken, then run the queued tasks. No frame runs.
    private static async Task<string?> RunWokenTasksUntilAsync(PageSession session, Wakes wakes, Func<PageState, bool> done)
    {
        var state = await session.GetStateAsync();
        for (var count = 0; !done(state) && count < MaxWakes; count++)
        {
            (await wakes.WaitAsync()).Should().BeTrue("the work is queued from another thread while the host sleeps");
            state = await session.RunTasksAsync();
        }

        return state.Title;
    }

    private static int Callbacks(PageState state) => int.Parse(state.Title!, CultureInfo.InvariantCulture);

    private sealed class Wakes
    {
        private readonly SemaphoreSlim _pending = new(0);
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Fire()
        {
            Interlocked.Increment(ref _count);
            _pending.Release();
        }

        public Task<bool> WaitAsync() => _pending.WaitAsync(HangGuard);
    }
}
