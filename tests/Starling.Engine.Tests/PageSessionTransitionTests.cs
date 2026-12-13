// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

[TestClass]
[Spec("css-transitions-1", "https://www.w3.org/TR/css-transitions-1/", "3")]
public sealed class PageSessionTransitionTests
{
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);

    private const string Box = "body{margin:0;background:#0000ff}div{width:20px;height:20px;background:#ff0000;transform:translateX(0);";

    [SpecFact]
    [DataRow("transition:transform 200ms linear")]
    [DataRow("transition:all 200ms linear")]
    [DataRow("transition:200ms linear")]
    public async Task Script_change_during_the_first_advance_animates_from_the_loaded_value(string transition)
    {
        using var files = new Pages();
        var url = files.Write("scroll.html", $$"""
            <style>{{Box}}{{transition}}}.moved{transform:translateX(40px)}</style>
            <div></div><p style="height:400px"></p>
            <script>window.addEventListener('scroll', function(){ document.querySelector('div').className = 'moved'; });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await ShouldBeAtAsync(session, 0);
        await session.ScrollToAsync(0, 10);

        await session.AdvanceAsync(clock, 50);

        await ShouldSlideAsync(session, clock, startMs: 50);
    }

    [SpecFact]
    [DataRow("transition:transform 200ms linear")]
    [DataRow("transition:all 200ms linear")]
    public async Task Click_change_before_any_advance_animates_from_the_loaded_value(string transition)
    {
        using var files = new Pages();
        var url = files.Write("click.html", $$"""
            <style>{{Box}}{{transition}}}.moved{transform:translateX(40px)}</style>
            <div></div>
            <script>document.addEventListener('click', function(){ document.querySelector('div').className = 'moved'; });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.ClickAsync(5, 5)).IsOk.Should().BeTrue();

        await ShouldSlideAsync(session, clock, startMs: 0);
    }

    [SpecFact]
    [DataRow("translate:0", "translate:40px", "transition:translate 200ms linear")]
    [DataRow("translate:none", "translate:40px 0", "transition:all 200ms linear")]
    [DataRow("transform:translateX(0) translateZ(0)", "transform:translateX(40px) translateZ(0)", "transition:transform 200ms linear")]
    [DataRow("transform:none", "transform:matrix3d(1,0,0,0, 0,1,0,0, 0,0,1,0, 40,0,0,1)", "transition:transform 200ms linear")]
    public async Task Individual_and_3D_transforms_transition(string from, string to, string transition)
    {
        using var files = new Pages();
        var url = files.Write("individual.html", $$"""
            <style>body{margin:0;background:#0000ff}div{width:20px;height:20px;background:#ff0000;{{from}};{{transition}}}.moved{{{to}}}</style>
            <div></div>
            <script>document.addEventListener('click', function(){ document.querySelector('div').className = 'moved'; });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.ClickAsync(5, 5)).IsOk.Should().BeTrue();

        await ShouldSlideAsync(session, clock, startMs: 0);
    }

    [SpecFact]
    [DataRow("transition:transform 200ms linear")]
    [DataRow("transition:all 200ms linear")]
    public async Task First_pointer_move_animates_a_hover_change_from_the_loaded_value(string transition)
    {
        using var files = new Pages();
        // The rule hovers the body, which stays under the pointer while the box slides out from under it.
        var url = files.Write("hover.html", $$"""
            <style>{{Box}}{{transition}}}body:hover div{transform:translateX(40px)}</style>
            <div></div>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MoveAsync(5, 5);

        await ShouldSlideAsync(session, clock, startMs: 0);
    }

    [TestMethod]
    public async Task Page_at_rest_under_transition_all_stays_clean_from_the_first_advance()
    {
        using var files = new Pages();
        var url = files.Write("rest.html", """
            <style>*{transition:all 200ms}body{margin:0;background:linear-gradient(#ff0000,#0000ff)}
            p{color:#123456;box-shadow:0 0 4px #000;text-shadow:1px 1px 2px #00f;transform:rotate(3deg)}</style>
            <p>text <b>bold</b></p>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        using var loaded = await session.ExportFrameAsync(CancellationToken.None);

        foreach (var time in new long[] { 0, 100, 300 })
        {
            await session.AdvanceAsync(clock, time);
            (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse($"nothing changed by {time} ms");
        }

        using var later = await session.ExportFrameAsync(CancellationToken.None);
        later.Rgba.AsSpan().SequenceEqual(loaded.Rgba).Should().BeTrue();
    }

    [TestMethod]
    public async Task First_advance_applies_focus_styles_and_samples_animations()
    {
        using var files = new Pages();
        var url = files.Write("first.html", """
            <style>body{margin:0;background:#0000ff}
            input{display:block;width:40px;height:20px;border:0;outline:0;background:#00ff00}input:focus{background:#ff0000}
            @keyframes held{from{transform:translateX(40px)}to{transform:translateX(40px)}}
            div{width:20px;height:20px;background:#ff0000;animation:held 1s linear}</style>
            <input id=field><div></div><script>document.getElementById('field').focus();</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.AdvanceAsync(clock, 0);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(5, 5).Should().Be(Red, "the input has focus");
        frame.GetPixel(45, 25).Should().Be(Red, "the animation holds the box 40px to the right");
    }

    // The box slides 40px over 200 ms from startMs: stale and halfway at the midpoint, stale for
    // the last frame, then clean.
    private static async Task ShouldSlideAsync(PageSession session, ManualPageClock clock, long startMs)
    {
        await ShouldBeAtAsync(session, 0);

        await session.AdvanceAsync(clock, startMs + 100);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("the box is halfway");
        await ShouldBeAtAsync(session, 20);

        await session.AdvanceAsync(clock, startMs + 200);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("the last frame differs from the one mid-transition");
        await ShouldBeAtAsync(session, 40);

        foreach (var time in new long[] { startMs + 250, startMs + 1_000 })
        {
            await session.AdvanceAsync(clock, time);
            (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse($"the transition ended before {time} ms");
        }
    }

    private static async Task ShouldBeAtAsync(PageSession session, int left)
    {
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeFalse("a render was just returned");
        if (left > 0)
        {
            frame.GetPixel(left - 2, 5).Should().Be(Blue, $"the box starts at {left}px");
        }
        frame.GetPixel(left + 2, 5).Should().Be(Red, $"the box starts at {left}px");
        frame.GetPixel(left + 17, 5).Should().Be(Red, $"the box ends at {left + 20}px");
        frame.GetPixel(left + 22, 5).Should().Be(Blue, $"the box ends at {left + 20}px");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-page-transitions-" + Guid.NewGuid());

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
