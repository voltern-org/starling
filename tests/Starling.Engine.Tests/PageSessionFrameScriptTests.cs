// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Frame documents run their scripts as windows of the live page: their own
/// timers, animation frames, events and microtask checkpoints.</summary>
[TestClass]
public sealed class PageSessionFrameScriptTests
{
    // The parent page's log: frames append to it through parent.note().
    private const string ParentLog = """
        <script>
        var notes = [];
        function note(value) { notes.push(value); document.title = notes.join(' '); }
        </script>
        """;

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#iframe-load-event-steps", "4.8.5")]
    public async Task A_frame_document_runs_scripts_fires_its_events_then_the_frame_element_load()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", """
            <script>
            parent.note('script');
            document.addEventListener('DOMContentLoaded', function () { parent.note('dcl'); });
            addEventListener('load', function () { parent.note('load'); });
            setTimeout(function () { parent.note('timeout'); }, 5000);
            requestAnimationFrame(function () { parent.note('frame'); });
            </script>
            """);
        var parent = origins.OnA("/parent.html", ParentLog + """
            <iframe src="/child.html" onload="note('iframe-load')"></iframe>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);
        var advanced = await AdvanceTo(session, clock, 0, 6000);

        loaded.Value.Title.Should().Be("script dcl load iframe-load frame");
        advanced.Title.Should().Be("script dcl load iframe-load frame timeout");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#fetch-a-module-script-tree", "8.1.4.2")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#the-end", "13.2.7")]
    public async Task A_frame_module_waiting_for_an_import_leaves_the_page_event_loop_running()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/dep.js", "export const ready = 'module';");
        origins.OnA("/ping", "");
        origins.OnA("/release", "");
        origins.HoldUntil("/ping", releasedBy: "/dep.js");
        origins.HoldUntil("/dep.js", releasedBy: "/release");
        origins.OnA("/child.html", """
            <script type="module">import { ready } from '/dep.js'; parent.note(ready);</script>
            <script>
            document.addEventListener('DOMContentLoaded', function () { parent.note('dcl'); });
            addEventListener('load', function () { parent.note('load'); });
            </script>
            """);
        var parent = origins.OnA("/parent.html", ParentLog + """
            <script>
            fetch('/ping').then(function () { note('ping'); return fetch('/release'); });
            </script>
            <iframe src="/child.html" onload="note('iframe-load')"></iframe>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));

        await session.NavigateLoadedAsync(parent);
        var advanced = await AdvanceTo(session, clock, 0, 2000);

        advanced.Title.Should().Be("ping module dcl load iframe-load");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#scriptEndTag", "13.2.6.4.8")]
    public async Task A_frame_parser_waiting_for_a_script_leaves_the_page_event_loop_running()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/blocking.js", "parent.note('blocking');");
        origins.OnA("/deferred.js", "parent.note('deferred');");
        origins.OnA("/ping", "");
        origins.OnA("/release", "");
        origins.HoldUntil("/ping", releasedBy: "/blocking.js");
        origins.HoldUntil("/blocking.js", releasedBy: "/release");
        origins.HoldUntil("/deferred.js", releasedBy: "/release");
        origins.OnA("/child.html", """
            <script src="/blocking.js"></script>
            <script defer src="/deferred.js"></script>
            <script>addEventListener('load', function () { parent.note('load'); });</script>
            """);
        var parent = origins.OnA("/parent.html", ParentLog + """
            <script>
            fetch('/ping').then(function () { note('ping'); return fetch('/release'); });
            </script>
            <iframe src="/child.html" onload="note('iframe-load')"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("ping blocking deferred load iframe-load");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#the-end", "13.2.7")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#prepare-the-script-element", "4.12.1.1")]
    public async Task A_frame_document_runs_its_scripts_in_parser_order()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/defer.js", "note('defer');");
        origins.OnA("/blocking.js", "note('blocking');");
        origins.OnA("/async.js", "window.asyncRan = document.readyState !== 'complete';");
        origins.OnA("/module.js", "note('ext-module');");
        origins.OnA("/legacy.js", "note('legacy');");
        origins.OnA("/child.html", """
            <script>
            function note(tag) { parent.note(tag + ':' + document.readyState); }
            document.addEventListener('DOMContentLoaded', function () { note('dcl'); });
            addEventListener('load', function () { note('load' + (window.asyncRan ? '+async' : '')); });
            </script>
            <script defer src="/defer.js"></script>
            <script type="module">note('module');</script>
            <script src="/missing.js" onerror="note('missing-error')"></script>
            <script src="/blocking.js" onload="note('blocking-load')"></script>
            <script async src="/async.js"></script>
            <script nomodule src="/legacy.js"></script>
            <script nomodule>note('nomodule');</script>
            <script type="module" src="/module.js"></script>
            <script>note('inline');</script>
            """);
        var parent = origins.OnA("/parent.html", ParentLog + """<iframe src="/child.html"></iframe>""");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be(
            "missing-error:loading blocking:loading blocking-load:loading inline:loading "
            + "defer:interactive module:interactive ext-module:interactive dcl:interactive load+async:complete");
        origins.Requests.Should().NotContain("/legacy.js");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#perform-a-microtask-checkpoint", "8.1.7.3")]
    public async Task A_promise_job_of_a_frame_realm_runs_at_the_checkpoint_of_the_parent_script()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", "<p>child</p>");
        var parent = origins.OnA("/parent.html", ParentLog + """
            <iframe src="/child.html"></iframe>
            <script>
            addEventListener('load', function () {
              var w = frames[0];
              w.Promise.resolve().then(function () { note('frame-job'); });
              setTimeout(function () { note('task'); }, 0);
              note('sync');
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("sync frame-job task");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#destroy-a-child-navigable", "7.3.4")]
    public async Task Removing_a_frame_stops_its_timers_and_animation_frames()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", """
            <script>
            setTimeout(function () {
              setInterval(function () { parent.note('tick'); }, 1000);
              (function loop() { requestAnimationFrame(function () { parent.document.body.setAttribute('data-frames', ++parent.frameCount); loop(); }); })();
            }, 3000);
            </script>
            """);
        var parent = origins.OnA("/parent.html", ParentLog + """
            <button onclick="document.querySelector('iframe').remove()">remove</button>
            <iframe src="/child.html"></iframe>
            <script>var frameCount = 0;</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();

        var ticking = await AdvanceTo(session, clock, 0, 8000);
        var framesBeforeRemoval = await FrameCount(session);
        await session.ClickAsync("button");
        var removed = await AdvanceTo(session, clock, 8000, 16000);

        ticking.Title.Should().StartWith("tick tick");
        removed.Title.Should().Be(ticking.Title, "the removed frame's interval no longer runs");
        framesBeforeRemoval.Should().BeGreaterThan(0);
        (await FrameCount(session)).Should().Be(framesBeforeRemoval, "the removed frame's animation frames no longer run");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#shared-attribute-processing-steps-for-iframe-and-frame-elements", "4.8.5")]
    public async Task A_page_that_frames_itself_loads_one_nested_copy()
    {
        using var origins = await FrameOrigins.StartAsync();
        var self = origins.OnA("/self.html", """
            <iframe src="/self.html"></iframe>
            <script>top.document.title = String(Number(top.document.title || 0) + 1);</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(self);

        loaded.Value.Title.Should().Be("1", "a frame whose URL is an ancestor's document URL does not load");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#shared-attribute-processing-steps-for-iframe-and-frame-elements", "4.8.5")]
    public async Task Frames_nest_at_most_eight_deep()
    {
        using var origins = await FrameOrigins.StartAsync();
        for (var level = 0; level < 20; level++)
        {
            origins.OnA($"/level{level}.html", $$"""
                <iframe src="/level{{level + 1}}.html"></iframe>
                <script>top.document.title = String(Math.max(Number(top.document.title || 0), {{level}}));</script>
                """);
        }

        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(origins.A + "/level0.html");

        loaded.Value.Title.Should().Be("8", "the top page is level 0 and eight frames nest below it");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#perform-a-microtask-checkpoint", "8.1.7.3")]
    public async Task An_endless_promise_chain_in_a_frame_lets_load_and_advance_return()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", """
            <script>
            var jobs = 0;
            setTimeout(function () {
              (function next() {
                if (++jobs % 1000 === 0) parent.document.body.setAttribute('data-frames', jobs);
                Promise.resolve().then(next);
              })();
            }, 0);
            </script>
            """);
        var parent = origins.OnA("/parent.html", "<iframe src=\"/child.html\"></iframe>");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));

        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();
        var loaded = await FrameCount(session);
        await session.AdvanceAsync(clock, 16);

        loaded.Should().BeGreaterThan(0);
        (await FrameCount(session)).Should().BeGreaterThan(loaded);
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-window-innerwidth", "4")]
    public async Task A_frame_window_reports_its_content_box_as_its_inner_size()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", "<script>parent.note(innerWidth + 'x' + innerHeight);</script>");
        var parent = origins.OnA("/parent.html", ParentLog + """
            <iframe src="/child.html" width="300" height="150" style="width: 120px; height: 70px; padding: 5px; border: 3px solid"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(400, 300), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("120x70");
    }

    private static async Task<int> FrameCount(PageSession session)
    {
        return int.Parse((await session.QueryAsync("body"))[0].Html.Split("data-frames=\"")[1].Split('"')[0], System.Globalization.CultureInfo.InvariantCulture);
    }

    // The live clock moves at most one second per advance, so step through the interval.
    private static async Task<PageState> AdvanceTo(PageSession session, ManualPageClock clock, long from, long to)
    {
        var state = await session.AdvanceAsync(clock, from);
        for (var time = from + 500; time <= to; time += 500)
        {
            state = await session.AdvanceAsync(clock, time);
        }

        return state;
    }
}
