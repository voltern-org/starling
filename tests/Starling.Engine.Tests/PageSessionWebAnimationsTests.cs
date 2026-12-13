// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// Web Animations on a live page: script animations change computed style at
/// the document clock's time, and script control of CSS animations and
/// transitions changes what paints.
/// </summary>
[TestClass]
[Spec("web-animations-1", "https://www.w3.org/TR/web-animations-1/", "5")]
public sealed class PageSessionWebAnimationsTests
{
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);

    // Each click runs the next step and writes its result to the title.
    private const string Steps = """
        <script>
        var step = 0;
        document.addEventListener('click', function () {
          var result = steps[step++]();
          if (result !== undefined) { document.title = String(result); }
        });
        </script>
        """;

    [Spec("web-animations-1", "https://www.w3.org/TR/web-animations-1/#the-effect-value-of-a-keyframe-animation-effect", "5.3")]
    [SpecFact]
    public async Task Script_animation_sets_computed_style_at_the_document_time()
    {
        using var files = new Pages();
        var url = files.Write("computed.html", Steps + """
            <div id=box style="width:20px;height:20px;opacity:0.5"></div>
            <script>
            var box = document.getElementById('box'), a;
            var steps = [
              () => { a = box.animate({ opacity: [0, 1] }, { duration: 1000, delay: 100 }); },
              () => document.timeline.currentTime + ':' + a.currentTime + ':' + getComputedStyle(box).opacity,
              () => { a.pause(); a.currentTime = 900; return getComputedStyle(box).opacity; },
              () => { a.cancel(); return getComputedStyle(box).opacity; },
            ];
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 40), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 100);
        await session.ClickAsync(5, 5);
        await session.AdvanceAsync(clock, 200);
        await session.AdvanceAsync(clock, 600);

        await session.ClickAsync(5, 5);
        var running = (await session.GetStateAsync()).Title;
        await session.ClickAsync(5, 5);
        var paused = (await session.GetStateAsync()).Title;
        await session.ClickAsync(5, 5);
        var canceled = (await session.GetStateAsync()).Title;

        running.Should().Be("600:500:0.4", "the play task ran at the 100 ms frame after the click and the 100 ms delay has passed");
        paused.Should().Be("0.8");
        canceled.Should().Be("0.5", "a canceled animation no longer applies");
    }

    [Spec("css-animations-2", "https://drafts.csswg.org/css-animations-2/#the-CSSAnimation-interface", "4.1")]
    [SpecFact]
    public async Task Pausing_and_canceling_a_CSSAnimation_changes_the_painted_frame()
    {
        using var files = new Pages();
        var url = files.Write("css-animation.html", Steps + """
            <style>
            body{margin:0}
            @keyframes hold{from{background-color:rgb(255,0,0)}to{background-color:rgb(255,0,0)}}
            div{width:20px;height:20px;background-color:rgb(0,0,255);animation:hold 300ms linear}
            </style>
            <div></div>
            <script>
            var steps = [
              () => { var a = document.getAnimations()[0]; a.pause(); return (a instanceof CSSAnimation) + ':' + a.animationName; },
              () => { document.getAnimations()[0].cancel(); },
            ];
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 40), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 50);
        await session.ClickAsync(5, 5);
        var described = (await session.GetStateAsync()).Title;

        await session.AdvanceAsync(clock, 1_000);
        using (var paused = await session.ExportFrameAsync(CancellationToken.None))
        {
            paused.GetPixel(5, 5).Should().Be(Red, "the paused animation still applies after its 300 ms duration");
        }

        await session.ClickAsync(5, 5);
        await session.AdvanceAsync(clock, 1_050);
        using var canceled = await session.ExportFrameAsync(CancellationToken.None);

        described.Should().Be("true:hold");
        canceled.GetPixel(5, 5).Should().Be(Blue);
    }

    [Spec("css-transitions-2", "https://drafts.csswg.org/css-transitions-2/#the-CSSTransition-interface", "6.1")]
    [SpecFact]
    public async Task Finishing_a_CSSTransition_paints_its_end_value()
    {
        using var files = new Pages();
        var url = files.Write("css-transition.html", Steps + """
            <style>
            body{margin:0}
            div{width:20px;height:20px;background-color:rgb(255,0,0);transition:background-color 10s steps(1, end)}
            div.on{background-color:rgb(0,0,255)}
            </style>
            <div></div>
            <script>
            var div = document.querySelector('div');
            var steps = [
              () => { div.className = 'on'; },
              () => { var t = div.getAnimations()[0]; return (t instanceof CSSTransition) + ':' + t.transitionProperty; },
              () => { div.getAnimations()[0].finish(); },
            ];
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 40), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 50);
        await session.ClickAsync(5, 5);
        await session.AdvanceAsync(clock, 100);
        await session.ClickAsync(5, 5);
        var described = (await session.GetStateAsync()).Title;
        using (var running = await session.ExportFrameAsync(CancellationToken.None))
        {
            running.GetPixel(5, 5).Should().Be(Red, "the stepped transition holds its start value for 10 s");
        }

        await session.ClickAsync(5, 5);
        await session.AdvanceAsync(clock, 150);
        using var finished = await session.ExportFrameAsync(CancellationToken.None);

        described.Should().Be("true:background-color");
        finished.GetPixel(5, 5).Should().Be(Blue);
    }

    [Spec("web-animations-1", "https://www.w3.org/TR/web-animations-1/#updating-the-finished-state", "4.4.14")]
    [SpecFact]
    public async Task Promises_settle_before_playback_events_on_a_live_page()
    {
        using var files = new Pages();
        var url = files.Write("callbacks.html", Steps + """
            <div id=box style="width:20px;height:20px;background:red"></div>
            <script>
            var box = document.getElementById('box'), events = [], a, b;
            function note(text) { events.push(text); document.title = events.join(','); }
            var steps = [
              () => {
                a = box.animate({ opacity: [0, 1] }, 100);
                a.ready.then(() => note('ready'));
                a.finished.then(() => note('finished'));
                a.onfinish = () => note('finish');
                b = box.animate({ opacity: [1, 0] }, 1000);
                b.finished.catch(e => note(e.name));
                b.oncancel = () => note('cancel');
              },
              () => { b.cancel(); },
            ];
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 40), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 50);
        await session.ClickAsync(5, 5);
        await session.AdvanceAsync(clock, 100);
        await session.AdvanceAsync(clock, 300);
        var afterFinish = (await session.GetStateAsync()).Title;
        await session.ClickAsync(5, 5);
        await session.AdvanceAsync(clock, 400);
        var afterCancel = (await session.GetStateAsync()).Title;

        afterFinish.Should().Be("ready,finished,finish");
        afterCancel.Should().Be("ready,finished,finish,AbortError,cancel");
    }

    [Spec("web-animations-1", "https://www.w3.org/TR/web-animations-1/#commit-computed-styles", "6.4")]
    [SpecFact]
    public async Task CommitStyles_writes_the_stack_value_up_to_the_animation_into_inline_style()
    {
        using var files = new Pages();
        var url = files.Write("commit.html", Steps + """
            <div id=box style="width:20px;height:20px;opacity:0.5"></div><div id=hidden style="display:none"></div>
            <script>
            var box = document.getElementById('box'), hidden = document.getElementById('hidden'), a, b;
            function errorName(fn) { try { fn(); return 'none'; } catch (e) { return e.name; } }
            var steps = [
              () => {
                a = box.animate({ opacity: [0.2, 0.2] }, { duration: 1000, fill: 'forwards' });
                b = box.animate({ opacity: [0.1, 0.1] }, { duration: 1000, composite: 'add' });
              },
              () => {
                a.commitStyles();
                var committed = box.style.opacity;
                a.cancel(); b.cancel();
                var pseudo = box.animate({ opacity: [0, 1] }, { duration: 1000, pseudoElement: '::before' });
                var unrendered = hidden.animate({ opacity: [0, 1] }, 1000);
                return [committed, getComputedStyle(box).opacity, errorName(() => pseudo.commitStyles()), errorName(() => unrendered.commitStyles())].join(',');
              },
            ];
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 40), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 50);
        await session.ClickAsync(5, 5);
        await session.AdvanceAsync(clock, 100);
        await session.ClickAsync(5, 5);

        (await session.GetStateAsync()).Title.Should().Be(
            "0.2,0.2,NoModificationAllowedError,InvalidStateError",
            "the commit takes the stack up to the first animation, without the later additive one");
    }

    [Spec("css-transitions-2", "https://drafts.csswg.org/css-transitions-2/#requirements-on-pending-style-changes", "6.2")]
    [SpecFact]
    public async Task GetAnimations_sees_a_style_change_made_in_the_same_task()
    {
        using var files = new Pages();
        var url = files.Write("flush.html", Steps + """
            <style>
            body{margin:0}
            div{width:20px;height:20px;background-color:rgb(255,0,0);transition:background-color 1s linear}
            div.on{background-color:rgb(0,0,255)}
            </style>
            <div id=box></div>
            <script>
            var box = document.getElementById('box');
            var steps = [
              () => {
                box.className = 'on';
                var list = box.getAnimations();
                var started = list.length + ':' + (list[0] instanceof CSSTransition) + ':' + document.getAnimations().length;
                box.className = '';
                return started + ',' + box.getAnimations().length + ':' + document.getAnimations().length + ':' + list[0].playState;
              },
            ];
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 40), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 50);
        await session.ClickAsync(5, 5);

        (await session.GetStateAsync()).Title.Should().Be("1:true:1,0:0:idle", "reverting the class before the transition moves cancels it");
    }

    [Spec("css-animations-2", "https://drafts.csswg.org/css-animations-2/#requirements-on-pending-style-changes", "4.2")]
    [SpecFact]
    public async Task CSSAnimation_state_and_commitStyles_see_a_style_change_made_in_the_same_task()
    {
        using var files = new Pages();
        var url = files.Write("flush-animation.html", Steps + """
            <style>
            body{margin:0}
            @keyframes fade{from{opacity:0}to{opacity:1}}
            div{width:20px;height:20px;background:red}
            </style>
            <div id=box></div>
            <script>
            var box = document.getElementById('box');
            var steps = [
              () => {
                box.style.animation = 'fade 1000ms linear -500ms paused';
                var a = box.getAnimations()[0];
                var first = a.animationName + ':' + a.playState + ':' + a.currentTime;
                box.style.animationPlayState = 'running';
                var running = a.playState;
                box.style.animationPlayState = 'paused';
                box.style.animationDelay = '-250ms';
                a.commitStyles();
                return [first, running, a.playState, box.style.opacity].join(',');
              },
            ];
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 40), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 50);
        await session.ClickAsync(5, 5);

        (await session.GetStateAsync()).Title.Should().Be("fade:paused:0,running,paused,0.25");
    }

    [Spec("web-animations-1", "https://www.w3.org/TR/web-animations-1/#dom-keyframeeffect-pseudoelement", "6.6")]
    [SpecFact]
    public async Task Pseudo_element_effect_changes_the_pseudo_element_style_and_paint()
    {
        using var files = new Pages();
        var url = files.Write("pseudo.html", Steps + """
            <style>
            body{margin:0}
            #box{width:40px;height:20px;background-color:rgb(0,255,0)}
            #box::before{content:'';display:block;width:20px;height:20px;background-color:rgb(0,0,255)}
            </style>
            <div id=box></div><ul><li id=item>x</li></ul>
            <script>
            var box = document.getElementById('box'), item = document.getElementById('item');
            var steps = [
              () => {
                box.animate({ backgroundColor: ['rgb(255, 0, 0)', 'rgb(255, 0, 0)'] }, { duration: 10000, pseudoElement: '::before' });
                item.animate({ color: ['rgb(255, 0, 0)', 'rgb(255, 0, 0)'] }, { duration: 10000, pseudoElement: '::marker' });
              },
              () => {
                return [getComputedStyle(box, '::before').backgroundColor, getComputedStyle(box).backgroundColor,
                        getComputedStyle(item, '::marker').color, getComputedStyle(item).color].join('|');
              },
            ];
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(60, 80), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 50);
        await session.ClickAsync(30, 5);
        await session.AdvanceAsync(clock, 100);
        await session.AdvanceAsync(clock, 150);
        await session.ClickAsync(30, 5);
        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        (await session.GetStateAsync()).Title.Should().Be("rgb(255, 0, 0)|rgb(0, 255, 0)|rgb(255, 0, 0)|rgb(0, 0, 0)");
        frame.GetPixel(5, 5).Should().Be(Red, "the ::before box paints the animated colour");
        frame.GetPixel(30, 5).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255), "the element itself is not animated");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-page-web-animations-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><head><title>t</title></head><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
