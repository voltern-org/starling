// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// A session that renders an animation frame by frame paints each frame as a
/// session that loads the page and renders only that time does.
/// </summary>
[TestClass]
[Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/#animations", "3")]
public sealed class AnimationFrameTests
{
    // The times include both ends of a loop, where a rotation is the identity,
    // and the times an opacity reaches 1 and 0.
    private static readonly long[] Times = [16, 100, 250, 500, 750, 1000];

    [SpecFact]
    [DataRow("transform", "@keyframes a { to { transform: rotate(360deg) translateX(10px) } } div { animation: a 1s linear infinite }")]
    [DataRow("opacity", "@keyframes a { 0% { opacity: 1 } 50% { opacity: 0 } 100% { opacity: 1 } } div { animation: a 1s linear infinite }")]
    [DataRow("filter", "@keyframes a { from { filter: blur(0px) } to { filter: blur(4px) } } div { animation: a 1s linear infinite alternate }")]
    [DataRow("colour", "@keyframes a { from { background-color: #ff0000 } to { background-color: #0000ff } } div { animation: a 1s linear infinite }")]
    [DataRow("width", "@keyframes a { from { width: 10px } to { width: 60px } } div { animation: a 1s linear infinite }")]
    [DataRow("custom property", """
        @property --angle { syntax: "<angle>"; inherits: false; initial-value: 0deg; }
        @keyframes a { to { --angle: 360deg } }
        div { animation: a 1s linear infinite; transform: rotate(var(--angle)) }
        """)]
    [DataRow("ending", """
        @keyframes a { from { transform: rotate(30deg); width: 60px; opacity: 0.5 } to { transform: rotate(90deg); width: 80px; opacity: 0.8 } }
        div { animation: a 1s linear infinite }
        div:first-child { animation: a 0.3s linear }
        """)]
    [DataRow("transition", """
        div { transition: transform 1s linear, opacity 1s linear }
        div.moved { transform: translateX(30px) rotate(45deg); opacity: 0.5 }
        """)]
    public async Task Each_frame_paints_as_a_render_from_scratch(string name, string css)
    {
        _ = name;
        using var files = new Pages();
        var transition = name == "transition";
        var script = transition
            ? "<script>document.addEventListener('click', function () { for (const d of document.querySelectorAll('div')) d.className = 'moved'; });</script>"
            : "";
        var url = files.Write("frames.html", $$"""
            <style>
            body { margin: 0 }
            div { width: 30px; height: 20px; margin: 10px; background-color: #208040; border-top: 4px solid #000 }
            span { display: inline-block; width: 50px; height: 10px; background: #c0c000 }
            {{css}}
            </style>
            <div>ab</div><div><span>cd</span></div><span></span>
            {{script}}
            """);
        var liveClock = new ManualPageClock();
        await using var live = await Open(url, liveClock);
        if (transition)
        {
            await live.AdvanceAsync(liveClock, 5);
            await live.ClickAsync(1, 1);
        }

        foreach (var time in Times)
        {
            await live.AdvanceAsync(liveClock, time);
            using var frame = await live.ExportFrameAsync(CancellationToken.None);

            var freshClock = new ManualPageClock();
            await using var fresh = await Open(url, freshClock);
            if (transition)
            {
                await fresh.AdvanceAsync(freshClock, 5);
                await fresh.ClickAsync(1, 1);
            }

            await fresh.AdvanceAsync(freshClock, time);
            using var reference = await fresh.ExportFrameAsync(CancellationToken.None);
            frame.Rgba.SequenceEqual(reference.Rgba).Should().BeTrue($"the frame at {time} ms paints as a render from scratch");
        }
    }

    [SpecFact]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transform-rendering", "6")]
    [DataRow("transform", "@keyframes a { to { transform: translateX(60px) rotate(90deg) } }")]
    [DataRow("opacity", "@keyframes a { 0% { opacity: 1 } 50% { opacity: 0.2 } 100% { opacity: 1 } }")]
    [DataRow("transform with outline and text", "@keyframes a { to { transform: translate(40px, 30px) scale(1.5) } } #a { outline: 3px solid #800080 }")]
    [DataRow("blur", "@keyframes a { 0% { filter: blur(0) } 50% { filter: blur(10px) } 100% { filter: blur(0) } }")]
    [DataRow("brightness and drop shadow", "@keyframes a { 0% { filter: brightness(1) drop-shadow(0 0 0 #000) } 50% { filter: brightness(1.8) drop-shadow(30px 20px 2px #000) } 100% { filter: brightness(1) drop-shadow(0 0 0 #000) } }")]
    [DataRow("clip-path", "@keyframes a { 0% { clip-path: inset(0) } 50% { clip-path: inset(5px 2px round 3px) } 100% { clip-path: inset(0) } }")]
    [DataRow("mask-position", "#a { mask-image: linear-gradient(90deg, #000, transparent); mask-size: 10px 100% } @keyframes a { to { mask-position: 10px 0 } }")]
    [DataRow("opacity beside a blended static page", "p { mix-blend-mode: multiply } @keyframes a { 0% { opacity: 1 } 50% { opacity: 0.3 } 100% { opacity: 1 } }")]
    [DataRow("transform in a body with a drop shadow", "body { filter: drop-shadow(30px 24px 2px #000) } @keyframes a { to { transform: translate(40px, 20px) } }")]
    [DataRow("opacity and transform in a rotated clipping body", "html { overflow: hidden } body { overflow: hidden; height: 50px; transform: rotate(4deg) scale(0.9) } @keyframes a { 0% { opacity: 1; transform: none } 50% { opacity: 0.4; transform: translate(30px, 30px) } 100% { opacity: 1; transform: none } }")]
    [DataRow("width", "@keyframes a { to { width: 70px } }")]
    [DataRow("margin and top", "@keyframes a { to { margin-left: 20px; top: 40px } }")]
    [DataRow("font-size", "@keyframes a { to { font-size: 30px } }")]
    [DataRow("height a pseudo-element inherits", "#a::before { content: ''; display: block; width: 5px; height: inherit; background: #0000ff } @keyframes a { to { height: 40px } }")]
    public async Task Each_frame_of_one_animation_on_a_static_page_paints_as_a_render_from_scratch(string name, string css)
    {
        _ = name;
        using var files = new Pages();
        var url = files.Write("one.html", $$"""
            <style>
            body { margin: 0; font: 12px sans-serif }
            #a { position: absolute; left: 10px; top: 10px; width: 20px; height: 14px; background: #c02020; animation: a 1s linear infinite }
            p { margin: 2px; border-bottom: 1px solid #2040c0 }
            {{css}}
            </style>
            <div id=a>x</div><p>static one</p><p>static two</p><p>static three</p><p>static four</p><p>static five</p>
            """);
        var liveClock = new ManualPageClock();
        await using var live = await Open(url, liveClock);
        for (var time = 16L; time <= 400; time += 48)
        {
            await live.AdvanceAsync(liveClock, time);
            using var frame = await live.ExportFrameAsync(CancellationToken.None);

            var freshClock = new ManualPageClock();
            await using var fresh = await Open(url, freshClock);
            await fresh.AdvanceAsync(freshClock, time);
            using var reference = await fresh.ExportFrameAsync(CancellationToken.None);
            frame.Rgba.SequenceEqual(reference.Rgba).Should().BeTrue($"the frame at {time} ms paints as a render from scratch");
        }
    }

    [SpecFact]
    [DataRow("sibling class under transform", "@keyframes a { to { transform: rotate(360deg) } } div { animation: a 1s linear infinite }",
        "document.querySelector('span').className = 'wide'")]
    [DataRow("sibling class under width", "@keyframes a { from { width: 10px } to { width: 60px } } div { animation: a 1s linear infinite }",
        "document.querySelector('span').className = 'wide'")]
    [DataRow("geometry read", "@keyframes a { to { transform: rotate(360deg) } } div { animation: a 1s linear infinite }",
        "document.title = String(document.querySelector('div').offsetWidth)")]
    [DataRow("animation ends between frames", "@keyframes w { from { width: 80px } to { width: 100px } } div.go { animation: w 50ms linear }",
        "for (const d of document.querySelectorAll('div')) d.className = 'go'")]
    [DataRow("animation cancelled beside a transform", "@keyframes a { to { transform: rotate(360deg) } } @keyframes w { from { width: 80px } to { width: 100px } } div { animation: a 1s linear infinite } span { animation: w 1s linear infinite }",
        "document.querySelector('span').getAnimations()[0].cancel()")]
    [DataRow("transition read by script ends beside a transform", "@keyframes a { to { transform: rotate(360deg) } } span { animation: a 1s linear infinite } div { transition: width 100ms linear } div.go { width: 80px }",
        "for (const d of document.querySelectorAll('div')) d.className = 'go'; (function f() { document.querySelector('div').offsetWidth; requestAnimationFrame(f); })()")]
    [DataRow("class change on an element animating width", "@keyframes w { from { width: 10px } to { width: 60px } } div { animation: w 1s linear infinite } div.red { background-color: #c00000; margin-left: 15px }",
        "document.querySelector('div').className = 'red'")]
    public async Task A_change_between_frames_paints_as_a_render_from_scratch(string name, string css, string onClick)
    {
        _ = name;
        using var files = new Pages();
        var url = files.Write("change.html", $$"""
            <style>
            body { margin: 0 }
            div { width: 30px; height: 20px; margin: 10px; background-color: #208040 }
            span { display: inline-block; width: 20px; height: 10px; background: #c0c000 }
            span.wide { width: 70px }
            {{css}}
            </style>
            <div></div><div></div><span></span>
            <script>document.addEventListener('click', function () { {{onClick}}; });</script>
            """);
        var liveClock = new ManualPageClock();
        await using var live = await Open(url, liveClock);
        await live.AdvanceAsync(liveClock, 100);
        (await live.BitmapOutput.AcquireAsync()).Dispose();

        await live.ClickAsync(1, 1);
        await live.AdvanceAsync(liveClock, 120);
        (await live.BitmapOutput.AcquireAsync()).Dispose();

        await live.AdvanceAsync(liveClock, 250);
        using var frame = await live.ExportFrameAsync(CancellationToken.None);

        var freshClock = new ManualPageClock();
        await using var fresh = await Open(url, freshClock);
        await fresh.AdvanceAsync(freshClock, 100);
        await fresh.ClickAsync(1, 1);
        await fresh.AdvanceAsync(freshClock, 250);
        using var reference = await fresh.ExportFrameAsync(CancellationToken.None);
        frame.Rgba.SequenceEqual(reference.Rgba).Should().BeTrue("the frame after the change paints as a render from scratch");
    }

    [SpecFact]
    [Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/#animation-fill-mode", "3.9")]
    [DataRow("none", "width: 30px")]
    [DataRow("forwards", "width: 100px; background-color: #c02020")]
    public async Task An_animation_that_ends_between_frames_paints_its_fill_and_fires_its_end_event(string fill, string held)
    {
        using var files = new Pages();
        const string Base = "body { margin: 0 } div { width: 30px; height: 20px; margin: 10px; background-color: #208040 }";
        var url = files.Write("end.html", "<style>" + Base
            + " @keyframes w { from { width: 60px } to { width: 100px; background-color: #c02020 } } #a { animation: w 200ms linear " + fill + " }"
            + "</style><div id=a></div><div></div>"
            + "<script>document.getElementById('a').addEventListener('animationend', function (e) { document.title = e.type + ':' + e.animationName; });</script>");
        var still = files.Write("still.html", "<style>" + Base + " #a { " + held + " }</style><div id=a></div><div></div>");
        var liveClock = new ManualPageClock();
        await using var live = await Open(url, liveClock);
        await live.AdvanceAsync(liveClock, 100);
        (await live.BitmapOutput.AcquireAsync()).Dispose();

        await live.AdvanceAsync(liveClock, 250);
        await live.AdvanceAsync(liveClock, 400);
        using var frame = await live.ExportFrameAsync(CancellationToken.None);

        await using var fresh = await Open(still);
        using var reference = await fresh.ExportFrameAsync(CancellationToken.None);
        (await live.GetStateAsync()).Title.Should().Be("animationend:w");
        frame.Rgba.SequenceEqual(reference.Rgba).Should().BeTrue("the frame after the end paints the fill");
    }

    [SpecFact]
    [Spec("css-animations-2", "https://drafts.csswg.org/css-animations-2/#event-dispatch", "4.2")]
    [Spec("web-animations-1", "https://www.w3.org/TR/web-animations-1/#canceling-an-animation-section", "4.4.11")]
    [DataRow("element removed", "a.remove()", "cancel animationcancel:w:0.25")]
    [DataRow("display none", "a.style.display = 'none'", "cancel animationcancel:w:0.25")]
    [DataRow("parent display none", "document.body.style.display = 'none'", "cancel animationcancel:w:0.25")]
    [DataRow("animation-name changed", "a.style.animationName = 'h'", "cancel animationcancel:w:0.25 animationstart:h:0")]
    [DataRow("animation-name removed", "a.style.animation = 'none'", "cancel animationcancel:w:0.25")]
    [DataRow("Animation.cancel()", "a.getAnimations()[0].cancel()", "cancel animationcancel:w:0.25")]
    [DataRow("cancelled in its delay", "a.style.animationDelay = '1s'; a.getAnimations()[0].cancel()", "cancel animationcancel:w:0")]
    public async Task An_animation_that_stops_before_it_finishes_fires_animationcancel(string trigger, string stop, string expected)
    {
        _ = trigger;
        using var files = new Pages();
        var url = files.Write("cancel.html", $$"""
            <style>
            body { margin: 0 } div { width: 30px; height: 20px; background-color: #208040 }
            @keyframes w { to { width: 100px } } @keyframes h { to { height: 40px } }
            #a { animation: w 1s linear }
            </style>
            <div id=a></div>
            <script>
            var log = [];
            var a = document.getElementById('a');
            var record = function (e) { log.push(e.type + ':' + e.animationName + ':' + Math.round(e.elapsedTime * 1000) / 1000); document.title = log.join(' '); };
            a.addEventListener('animationcancel', record);
            a.addEventListener('animationend', record);
            document.addEventListener('click', function () {
              log = [];
              var animation = a.getAnimations()[0];
              animation.addEventListener('cancel', function () { log.push('cancel'); document.title = log.join(' '); });
              a.addEventListener('animationstart', record);
              {{stop}};
            });
            </script>
            """);
        var liveClock = new ManualPageClock();
        await using var live = await Open(url, liveClock);
        await live.AdvanceAsync(liveClock, 100);
        await live.AdvanceAsync(liveClock, 250);
        (await live.BitmapOutput.AcquireAsync()).Dispose();

        await live.ClickAsync(1, 1);
        await live.AdvanceAsync(liveClock, 300);
        await live.AdvanceAsync(liveClock, 350);
        (await live.BitmapOutput.AcquireAsync()).Dispose();

        (await live.GetStateAsync()).Title.Should().Be(expected);
    }

    [SpecFact]
    [Spec("cssom-view-1", "https://www.w3.org/TR/cssom-view-1/#dom-element-scrolltop", "7")]
    public async Task A_scroll_between_frames_paints_as_a_render_from_scratch()
    {
        using var files = new Pages();
        var url = files.Write("scroll.html", """
            <style>
            body { margin: 0 }
            #s { width: 100px; height: 60px; overflow: auto }
            #s div { width: 30px; height: 20px; margin: 10px; background-color: #208040 }
            @keyframes a { to { transform: rotate(360deg) } }
            #s div { animation: a 1s linear infinite }
            </style>
            <div id="s"><div></div><div></div><div></div><div></div></div>
            <script>document.addEventListener('click', function () { document.getElementById('s').scrollTop = 30; });</script>
            """);
        var liveClock = new ManualPageClock();
        await using var live = await Open(url, liveClock);
        await live.AdvanceAsync(liveClock, 100);
        (await live.BitmapOutput.AcquireAsync()).Dispose();

        await live.ClickAsync(5, 5);
        await live.AdvanceAsync(liveClock, 250);
        using var frame = await live.ExportFrameAsync(CancellationToken.None);

        var freshClock = new ManualPageClock();
        await using var fresh = await Open(url, freshClock);
        await fresh.AdvanceAsync(freshClock, 100);
        await fresh.ClickAsync(5, 5);
        await fresh.AdvanceAsync(freshClock, 250);
        using var reference = await fresh.ExportFrameAsync(CancellationToken.None);
        frame.Rgba.SequenceEqual(reference.Rgba).Should().BeTrue("the frame after the scroll paints as a render from scratch");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#scrollable", "2.2")]
    [DataRow("the document", "")]
    [DataRow("a scroll container", "section { display: block; height: 100px; overflow: auto }")]
    public async Task A_transform_animation_that_moves_a_box_down_extends_the_scroll_of(string _, string scroller)
    {
        using var files = new Pages();
        var style = "body { margin: 0 } div { width: 40px; height: 40px; background-color: #208040 } " + scroller;
        var url = files.Write("moving.html", "<style>" + style + """
            @keyframes a { 0% { transform: none } 1% { transform: translateY(300px) } 100% { transform: translateY(300px) } }
            div { animation: a 10s linear }
            </style><section><div></div></section>
            """);
        var still = files.Write("still.html", "<style>" + style + "div { transform: translateY(300px) }</style><section><div></div></section>");
        var liveClock = new ManualPageClock();
        await using var live = await Open(url, liveClock);
        await live.AdvanceAsync(liveClock, 50);
        (await live.BitmapOutput.AcquireAsync()).Dispose();

        await live.AdvanceAsync(liveClock, 400);
        (await live.BitmapOutput.AcquireAsync()).Dispose();

        await live.ScrollAsync(5, 5, 0, 250);
        using var frame = await live.ExportFrameAsync(CancellationToken.None);

        await using var fresh = await Open(still);
        await fresh.ScrollAsync(5, 5, 0, 250);
        using var reference = await fresh.ExportFrameAsync(CancellationToken.None);
        frame.Rgba.SequenceEqual(reference.Rgba).Should().BeTrue("the scroll reaches the box the animation moved");
    }

    private static async Task<PageSession> Open(string url, ManualPageClock? clock = null)
    {
        var options = new RenderOptions(new ViewportSize(160, 120), 16);
        var session = clock is null ? new PageSession(options) : new PageSession(clock, options);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        return session;
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-animation-frames-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
