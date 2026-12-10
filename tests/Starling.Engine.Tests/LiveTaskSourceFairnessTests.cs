// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// While a page keeps a rendering, timer or task loop busy, a response that a
/// click started reaches script within a few turns of the event loop once it has
/// arrived: a network task is not starved by a loop that keeps queuing work.
/// </summary>
[TestClass]
public sealed class LiveTaskSourceFairnessTests
{
    private const string ProcessingModel = "https://html.spec.whatwg.org/multipage/webappapis.html#event-loop-processing-model";

    // Each turn is one AdvanceAsync frame. A response that has arrived runs its
    // task, then each further step of its promise chain or body read, in the
    // turns that follow.
    private const int TurnsAfterArrival = 4;

    private static readonly Dictionary<string, string> Loops = new(StringComparer.Ordinal)
    {
        ["none"] = "",
        ["raf-dom"] = "function tick() { document.body.dataset.n = +(document.body.dataset.n || 0) + 1; requestAnimationFrame(tick); } requestAnimationFrame(tick);",
        ["raf"] = "var n = 0; function tick() { n++; requestAnimationFrame(tick); } requestAnimationFrame(tick);",
        ["interval"] = "setInterval(function () { document.body.dataset.n = +(document.body.dataset.n || 0) + 1; }, 0);",
        ["promise-timers"] = "(function hop() { Promise.resolve().then(function () { setTimeout(hop, 0); }); })();",
        ["message-tasks"] = "var c = new MessageChannel(); c.port1.onmessage = function () { c.port2.postMessage(0); }; c.port2.postMessage(0);",
    };

    private static readonly Dictionary<string, string> Starts = new(StringComparer.Ordinal)
    {
        ["fetch"] = "fetch('/data').then(function (r) { return r.text(); }).then(function (t) { document.title = t; });",
        ["xhr"] = "var x = new XMLHttpRequest(); x.open('GET', '/data'); x.onload = function () { document.title = x.responseText; }; x.send();",
        ["image"] = "var i = new Image(); i.onload = function () { document.title = 'arrived'; }; i.src = '/data';",
    };

    [SpecFact]
    [Spec("html", ProcessingModel, "8.1.7.3")]
    [DataRow("raf-dom", "fetch")]
    [DataRow("raf-dom", "xhr")]
    [DataRow("raf-dom", "image")]
    [DataRow("none", "image")]
    [DataRow("raf", "image")]
    [DataRow("interval", "image")]
    [DataRow("raf", "fetch")]
    [DataRow("interval", "fetch")]
    [DataRow("interval", "xhr")]
    [DataRow("promise-timers", "fetch")]
    [DataRow("message-tasks", "fetch")]
    [DataRow("message-tasks", "xhr")]
    [DataRow("message-tasks", "image")]
    public async Task A_busy_page_loop_does_not_starve_a_response_started_by_a_click(string loop, string start)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Hold("/data");
        server.Raw("/data", () => start == "image"
            ? ImageRouteServer.Response(200, "image/svg+xml", Encoding.UTF8.GetBytes(ImageRouteServer.SvgText(4, 4, "red")))
            : ImageRouteServer.Response(200, "text/plain", "arrived"u8.ToArray()));
        server.Page("/page", $"<title>start</title><button id=go>go</button><script>{Loops[loop]} document.getElementById('go').onclick = function () {{ {Starts[start]} }};</script>");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 100), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        // The first turn starts an image's fetch; the others run the page's loop
        // while the response is held.
        var frameTime = await RunTurnsAsync(session, clock, 0, 1);
        await server.Requested("/data");
        frameTime = await RunTurnsAsync(session, clock, frameTime, 3);
        (await session.GetStateAsync()).Title.Should().Be("start");

        server.Release("/data");
        var turns = 0;
        var title = "";
        while (title != "arrived" && turns < TurnsAfterArrival)
        {
            // Each completion the response causes is queued before the turn runs.
            await session.WaitForResourceFetchesAsync();
            frameTime += 16;
            title = (await session.AdvanceAsync(clock, frameTime)).Title ?? "";
            turns++;
        }

        title.Should().Be("arrived");
    }

    private static async Task<long> RunTurnsAsync(PageSession session, ManualPageClock clock, long frameTime, int turns)
    {
        for (var turn = 0; turn < turns; turn++)
        {
            frameTime += 16;
            await session.AdvanceAsync(clock, frameTime);
        }

        return frameTime;
    }
}
