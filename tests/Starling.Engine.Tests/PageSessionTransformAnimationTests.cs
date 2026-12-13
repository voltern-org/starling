// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// Keyframe transforms resolve their lengths against the element and the
/// page, and pointer input meets an animated box where the frame paints it.
/// </summary>
[TestClass]
[Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/")]
public sealed class PageSessionTransformAnimationTests
{
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);

    [SpecFact]
    [Spec("css-values-4", "https://www.w3.org/TR/css-values-4/#relative-lengths")]
    [DataRow("html{font-size:20px}", "translateX(2rem)", 40)]
    [DataRow("div{font-size:10px}", "translateX(3em)", 30)]
    [DataRow("", "translateX(25vw)", 30)]
    [DataRow("div{font-size:10px}", "translate(calc(50% + 2em))", 30)]
    [DataRow("html{font-size:20px}", "translate(2rem)", 40)]
    public async Task Keyframe_transform_lengths_resolve_against_the_element(string extra, string transform, int left)
    {
        using var files = new Pages();
        var url = files.Write("units.html", $$$"""
            <style>body{margin:0;background:#0000ff}{{{extra}}}
            div{width:20px;height:20px;background:#ff0000;animation:k 1s linear infinite}
            @keyframes k{from{transform:{{{transform}}}}to{transform:{{{transform}}}}}</style>
            <div></div>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.AdvanceAsync(clock, 100);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(left - 2, 5).Should().Be(Blue, $"the box starts at {left}px");
        frame.GetPixel(left + 2, 5).Should().Be(Red, $"the box starts at {left}px");
        frame.GetPixel(left + 17, 5).Should().Be(Red, $"the box ends at {left + 20}px");
        frame.GetPixel(left + 22, 5).Should().Be(Blue, $"the box ends at {left + 20}px");
    }

    [SpecFact]
    [Spec("css-values-4", "https://www.w3.org/TR/css-values-4/#font-relative-lengths")]
    [DataRow("section{font-size:10px}", "font-size:2em;width:3em")]
    [DataRow("html{font-size:15px}", "font-size:2rem;width:2em")]
    [DataRow("", "font-size:10vw;width:5em")]
    [DataRow("section{font-size:10px}", "font-size:150%;width:4em")]
    public async Task Keyframe_font_size_resolves_and_em_follows_it_on_the_same_frame(string extra, string keyframe)
    {
        // Every row animates the font size so that the animated width is 60px.
        using var files = new Pages();
        var url = files.Write("font.html", $$$"""
            <style>body{margin:0;background:#0000ff}{{{extra}}}
            div{width:1em;height:20px;background:#ff0000;animation:k 1s linear infinite}
            @keyframes k{from{{{{keyframe}}}}to{{{{keyframe}}}}}</style>
            <section><div></div></section>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.AdvanceAsync(clock, 100);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(57, 5).Should().Be(Red, "the box is 60px wide");
        frame.GetPixel(63, 5).Should().Be(Blue, "the box is 60px wide");
    }

    [SpecFact]
    [Spec("css-values-4", "https://www.w3.org/TR/css-values-4/#font-relative-lengths")]
    [DataRow("div{width:3em;animation:k 1s linear infinite}", "font-size:20px")]
    [DataRow("div{width:2lh;line-height:1;font-size:15px;animation:k 1s linear infinite}", "line-height:30px")]
    [DataRow("section{animation:k 1s linear infinite} div{width:3em}", "font-size:20px")]
    [DataRow("section{animation:k 1s linear infinite} div{width:6em;font-size:50%}", "font-size:20px")]
    [DataRow("section{animation:k 1s linear infinite} div{width:2lh;line-height:2}", "font-size:15px")]
    [DataRow("html{animation:k 1s linear infinite} div{width:3rem;font-size:10px}", "font-size:20px")]
    [DataRow("html{line-height:10px;animation:k 1s linear infinite} div{width:2rlh;line-height:5px}", "line-height:30px")]
    public async Task Static_font_relative_lengths_follow_an_animated_font(string css, string keyframe)
    {
        // Every row animates a font so that the static width resolves to 60px.
        using var files = new Pages();
        var url = files.Write("font.html", $$$"""
            <style>body{margin:0;background:#0000ff}
            div{height:20px;background:#ff0000}{{{css}}}
            @keyframes k{from{{{{keyframe}}}}to{{{{keyframe}}}}}</style>
            <section><div></div></section>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.AdvanceAsync(clock, 100);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(57, 5).Should().Be(Red, "the box is 60px wide");
        frame.GetPixel(63, 5).Should().Be(Blue, "the box is 60px wide");
    }

    [SpecFact]
    [Spec("cssom-1", "https://drafts.csswg.org/cssom/#resolved-values")]
    public async Task Computed_style_under_an_animated_font_matches_the_frame()
    {
        using var files = new Pages();
        var url = files.Write("font.html", """
            <style>body{margin:0}
            section{animation:k 1s linear infinite} div{width:3em;height:20px;padding-left:1rem}
            html{animation:r 1s linear infinite}
            @keyframes k{from{font-size:20px}to{font-size:20px}}
            @keyframes r{from{font-size:8px}to{font-size:8px}}</style>
            <section><div></div></section>
            <script>
            document.addEventListener('click', function(){
              var d = getComputedStyle(document.querySelector('div'));
              document.title = [d.fontSize, d.width, d.paddingLeft].join(' ');
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 100);

        await session.ClickAsync(5, 5);

        (await session.GetStateAsync()).Title.Should().Be("20px 60px 8px");
    }

    [SpecFact]
    [Spec("css-transitions-1", "https://www.w3.org/TR/css-transitions-1/")]
    public async Task Static_em_follows_a_transitioning_font_size()
    {
        using var files = new Pages();
        var url = files.Write("font.html", """
            <style>body{margin:0;background:#0000ff}
            section{font-size:10px;transition:font-size 1s linear}
            section.big{font-size:30px}
            div{width:3em;height:20px;background:#ff0000}</style>
            <section><div></div></section>
            <script>document.addEventListener('click', function(){ document.querySelector('section').className = 'big'; });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        (await session.ClickAsync(5, 5)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 500);

        // Halfway, the font is 20px, so the box is 60px wide.
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(55, 5).Should().Be(Red, "the box is about 60px wide");
        frame.GetPixel(65, 5).Should().Be(Blue, "the box is about 60px wide");
    }

    [SpecFact]
    [Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/")]
    public async Task Animated_box_is_clicked_where_the_frame_paints_it()
    {
        using var files = new Pages();
        var url = files.Write("hit.html", """
            <style>body{margin:0;background:#0000ff}
            div{width:20px;height:20px;background:#ff0000;animation:slide 1s linear forwards}
            @keyframes slide{from{transform:translateX(0)}to{transform:translateX(80px)}}</style>
            <div></div>
            <script>
            document.addEventListener('click', function(e){ document.title = e.target.localName; });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        await session.AdvanceAsync(clock, 500);

        using (var frame = await session.ExportFrameAsync(CancellationToken.None))
        {
            frame.GetPixel(50, 5).Should().Be(Red, "the box is halfway, at 40..60");
            frame.GetPixel(5, 5).Should().Be(Blue, "the box has left its layout position");
        }

        (await session.ClickAsync(50, 5)).IsOk.Should().BeTrue();
        (await session.GetStateAsync()).Title.Should().Be("div", "the click lands on the painted box");

        (await session.ClickAsync(5, 5)).IsOk.Should().BeTrue();
        (await session.GetStateAsync()).Title.Should().Be("body", "the layout position paints the body");
    }

    [SpecFact]
    [Spec("cssom-view-1", "https://www.w3.org/TR/cssom-view-1/#dom-document-elementfrompoint")]
    public async Task ElementFromPoint_finds_an_animated_box_where_the_frame_paints_it()
    {
        using var files = new Pages();
        var url = files.Write("point.html", """
            <style>body{margin:0;background:#0000ff;height:60px}
            div{width:20px;height:20px;background:#ff0000;animation:slide 1s linear forwards}
            @keyframes slide{from{transform:translateX(0)}to{transform:translateX(80px)}}</style>
            <div></div>
            <script>
            document.addEventListener('click', function(){
              var at = function(x){ var e = document.elementFromPoint(x, 5); return e ? e.localName : 'null'; };
              document.title = at(50) + ' ' + at(5);
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        await session.AdvanceAsync(clock, 500);
        using (var frame = await session.ExportFrameAsync(CancellationToken.None))
        {
            frame.GetPixel(50, 5).Should().Be(Red, "the box is halfway, at 40..60");
        }

        (await session.ClickAsync(100, 50)).IsOk.Should().BeTrue();

        (await session.GetStateAsync()).Title.Should().Be("div body");
    }

    [SpecFact]
    [Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/")]
    public async Task Hit_test_meets_the_box_where_RenderFrame_painted_it()
    {
        using var files = new Pages();
        var url = files.Write("frame.html", """
            <style>body{margin:0;background:#0000ff;height:60px}
            div{width:20px;height:20px;background:#ff0000;animation:slide 1s linear forwards}
            @keyframes slide{from{transform:translateX(0)}to{transform:translateX(80px)}}</style>
            <div id="box"></div>
            """);
        var engine = new StarlingEngine();
        var laid = await engine.LayoutPageAsync(url, new RenderOptions(new ViewportSize(120, 60), 16), CancellationToken.None);
        laid.IsOk.Should().BeTrue();
        using var page = laid.Value;
        using (engine.RenderFrame(page, nowMs: 0))
        {
        }

        using (var frame = engine.RenderFrame(page, nowMs: 500))
        {
            frame.GetPixel(50, 5).Should().Be(Red, "the box is halfway, at 40..60");
        }

        var hit = BoxHitTester.HitTest(page.Root, 50, 5, 0, 0,
            page.ScrollOffsetLookup, page.StickyShiftLookup, page.FrameStyleLookup, index: null);
        hit.Box?.Element?.Id.Should().Be("box", "the frame painted the box at 40..60");
        var left = BoxHitTester.HitTest(page.Root, 5, 5, 0, 0,
            page.ScrollOffsetLookup, page.StickyShiftLookup, page.FrameStyleLookup, index: null);
        left.Box?.Element?.Id.Should().NotBe("box", "the frame painted the body at the layout position");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-transform-animations-" + Guid.NewGuid());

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
