using AwesomeAssertions;
using Starling.Spec;
namespace Starling.Engine.Tests;

/// <summary>
/// End-to-end coverage for the animation frame loop: lay a page out once
/// and ask the engine to repaint at multiple timestamps. The compositor
/// inside <see cref="StarlingEngine.RenderFrame"/> seeds and ticks the
/// AnimationEngine + TransitionEngine, so the pixels we get back at
/// different <c>nowMs</c> values must differ while a CSS animation is in
/// flight. This is the structural counterpart to a golden-PNG check —
/// cheaper to maintain than a recorded bitmap but sufficient to prove the
/// rAF → cascade → paint plumbing is wired end-to-end.
/// </summary>
[TestClass]
public class AnimationFrameRenderTests
{
    [TestMethod]
    public async Task RenderFrame_samples_keyframe_animation_at_different_times()
    {
        // A 1s linear opacity fade from 0 → 1 driven by @keyframes. At t=0
        // the div is fully transparent; at t=999 it is fully opaque. The
        // rendered bitmaps for those two frames must differ in the div's
        // pixel area — if they don't, the animation isn't being sampled.
        var fixture = Path.Combine(Path.GetTempPath(), $"starling-anim-{Guid.NewGuid():N}.html");
        try
        {
            File.WriteAllText(fixture,
                "<!doctype html><html><head><style>" +
                "@keyframes fade { 0% { background-color: rgb(255,0,0) } 100% { background-color: rgb(0,0,255) } }" +
                ".target { width: 200px; height: 200px; background-color: red;" +
                "          animation: fade 1000ms linear; }" +
                "</style></head><body><div class=\"target\"></div></body></html>");

            var engine = new StarlingEngine();
            var laid = await engine.LayoutPageAsync(
                "file://" + fixture.Replace('\\', '/'),
                new RenderOptions(new ViewportSize(300, 300), FontSize: 16f),
                CancellationToken.None);

            laid.IsOk.Should().BeTrue(laid.IsErr ? laid.Error.Message : "");
            using var page = laid.Value;

            using var f0 = engine.RenderFrame(page, nowMs: 0);
            using var f500 = engine.RenderFrame(page, nowMs: 500);
            using var f999 = engine.RenderFrame(page, nowMs: 999);

            f0.Width.Should().Be(f500.Width).And.Be(f999.Width);
            f0.Height.Should().Be(f500.Height).And.Be(f999.Height);

            // The three frames must not be byte-identical — the animation is
            // either changing pixels (sampling worked) or it isn't (broken).
            f0.Rgba.SequenceEqual(f500.Rgba).Should().BeFalse(
                "the keyframe animation should change background color between t=0 and t=500ms");
            f500.Rgba.SequenceEqual(f999.Rgba).Should().BeFalse(
                "the keyframe animation should change background color between t=500 and t=999ms");
        }
        finally
        {
            if (File.Exists(fixture))
            {
                File.Delete(fixture);
            }
        }
    }

    [TestMethod]
    public async Task RenderFrame_with_no_animation_is_deterministic()
    {
        // Sanity check the other side: a static page repainted at two
        // timestamps must produce byte-identical output. If this fails the
        // frame loop is non-deterministic for static content — a regression
        // that would silently invalidate any future golden-PNG suite.
        var fixture = Path.Combine(Path.GetTempPath(), $"starling-static-{Guid.NewGuid():N}.html");
        try
        {
            File.WriteAllText(fixture,
                "<!doctype html><html><body><div style=\"width:100px;height:100px;background:blue\"></div></body></html>");

            var engine = new StarlingEngine();
            var laid = await engine.LayoutPageAsync(
                "file://" + fixture.Replace('\\', '/'),
                new RenderOptions(new ViewportSize(200, 200), FontSize: 16f),
                CancellationToken.None);

            laid.IsOk.Should().BeTrue(laid.IsErr ? laid.Error.Message : "");
            using var page = laid.Value;

            using var a = engine.RenderFrame(page, nowMs: 0);
            using var b = engine.RenderFrame(page, nowMs: 5000);

            a.Rgba.SequenceEqual(b.Rgba).Should().BeTrue(
                "a static page must rasterize the same bytes at every frame");
        }
        finally
        {
            if (File.Exists(fixture))
            {
                File.Delete(fixture);
            }
        }
    }

    // An animation the engine registered from the laid-out tree, before any frame sampled the element,
    // ends when the element leaves the document.
    [TestMethod]
    [Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/#animations", "3")]
    public async Task Removing_an_element_cancels_an_animation_no_frame_sampled()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine,
            "<!doctype html><html><head><style>@keyframes grow { from { width: 10px } to { width: 100px } }" +
            "#box { height: 10px; animation: grow 10s }</style></head><body><div id=box></div></body></html>");
        engine.HasActiveAnimations(page).Should().BeTrue();

        var box = page.Document.GetElementById("box")!;
        box.ParentNode!.RemoveChild(box);
        using var frame = engine.RenderFrame(page, nowMs: 100);

        engine.HasActiveAnimations(page).Should().BeFalse();
        page.Style.AnimationEngine.ActiveElements.Should().NotContain(box);
    }

    [TestMethod]
    public async Task RenderFrame_after_a_dom_mutation_paints_the_mutated_document()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine,
            "<!doctype html><html><body style=\"margin:0\">" +
            "<div id=\"box\" style=\"width:100px;height:100px;background:rgb(0,0,255)\"></div></body></html>");

        using var before = engine.RenderFrame(page, nowMs: 0);
        page.Document.GetElementById("box")!.SetAttribute(
            "style", "width:100px;height:40px;background:rgb(255,0,0)");
        using var after = engine.RenderFrame(page, nowMs: 0);

        PixelAt(before, 50, 20).Should().Be((0, 0, 255));
        PixelAt(after, 50, 20).Should().Be((255, 0, 0), "the frame paints the mutated style");
        PixelAt(after, 50, 70).Should().Be((255, 255, 255), "the frame lays the shorter box out again");
    }

    [TestMethod]
    public async Task RenderFrame_after_attaching_a_shadow_root_paints_the_shadow_tree()
    {
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine,
            "<!doctype html><html><body style=\"margin:0\"><div id=\"host\">" +
            "<div style=\"width:100px;height:100px;background:rgb(0,0,255)\"></div></div></body></html>");
        var host = page.Document.GetElementById("host")!;

        using var before = engine.RenderFrame(page, nowMs: 0);
        var root = host.AttachShadow(new Starling.Dom.ShadowRootInit
        {
            Mode = Starling.Dom.ShadowRootMode.Open,
            DelegatesFocus = false,
            SlotAssignment = Starling.Dom.SlotAssignmentMode.Named,
            Clonable = false,
            Serializable = false,
        });
        using var attached = engine.RenderFrame(page, nowMs: 0);
        var inner = page.Document.CreateElement("div");
        inner.SetAttribute("style", "width:100px;height:40px;background:rgb(255,0,0)");
        root.AppendChild(inner);
        using var filled = engine.RenderFrame(page, nowMs: 0);
        host.FirstChild!.RemoveFromParent();
        using var unslotted = engine.RenderFrame(page, nowMs: 0);

        PixelAt(before, 50, 20).Should().Be((0, 0, 255));
        PixelAt(attached, 50, 20).Should().Be((255, 255, 255), "the host stops painting its light child");
        PixelAt(filled, 50, 20).Should().Be((255, 0, 0), "the frame paints the shadow tree");
        PixelAt(filled, 50, 70).Should().Be((255, 255, 255));
        unslotted.Rgba.SequenceEqual(filled.Rgba).Should().BeTrue("the removed child had no box");
    }

    [TestMethod]
    public async Task RenderFrame_runs_a_transition_from_the_style_painted_before_a_mutation()
    {
        // The first frame must record the pre-mutation color, or the later
        // frames have no start value and jump straight to the end color.
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine,
            "<!doctype html><html><head><style>" +
            "body { margin: 0 }" +
            "#box { width: 100px; height: 100px; background-color: rgb(255,0,0);" +
            "       transition: background-color 1000ms linear; }" +
            "#box.on { background-color: rgb(0,0,255); }" +
            "</style></head><body><div id=\"box\"></div></body></html>");

        using var start = engine.RenderFrame(page, nowMs: 0);
        page.Document.GetElementById("box")!.SetAttribute("class", "on");
        using var changed = engine.RenderFrame(page, nowMs: 100);
        using var midway = engine.RenderFrame(page, nowMs: 600);
        using var end = engine.RenderFrame(page, nowMs: 2000);

        PixelAt(start, 50, 50).Should().Be((255, 0, 0));
        var (red, _, blue) = PixelAt(midway, 50, 50);
        red.Should().BeInRange(64, 192, "the transition is halfway from red");
        blue.Should().BeInRange(64, 192, "the transition is halfway to blue");
        PixelAt(end, 50, 50).Should().Be((0, 0, 255));
    }

    [TestMethod]
    public async Task RenderFrame_samples_an_animation_on_an_element_without_a_box()
    {
        // display:contents generates no box, but its animated color still
        // paints through its text.
        var engine = new StarlingEngine();
        using var page = await LayOutAsync(engine,
            "<!doctype html><html><head><style>" +
            "@keyframes ink { 0% { color: rgb(255,0,0) } 100% { color: rgb(0,0,255) } }" +
            "span { display: contents; font-size: 40px; animation: ink 1000ms linear; }" +
            "</style></head><body><span>MMMM</span></body></html>");

        using var f0 = engine.RenderFrame(page, nowMs: 0);
        using var f500 = engine.RenderFrame(page, nowMs: 500);

        f0.Rgba.SequenceEqual(f500.Rgba).Should().BeFalse(
            "the text color changes between t=0 and t=500ms");
    }

    private static async Task<LaidOutPage> LayOutAsync(StarlingEngine engine, string html)
    {
        var fixture = Path.Combine(Path.GetTempPath(), $"starling-frame-{Guid.NewGuid():N}.html");
        try
        {
            File.WriteAllText(fixture, html);
            var laid = await engine.LayoutPageAsync(
                "file://" + fixture.Replace('\\', '/'),
                new RenderOptions(new ViewportSize(300, 300), FontSize: 16f),
                CancellationToken.None);

            laid.IsOk.Should().BeTrue(laid.IsErr ? laid.Error.Message : "");
            return laid.Value;
        }
        finally
        {
            File.Delete(fixture);
        }
    }

    private static (byte Red, byte Green, byte Blue) PixelAt(Starling.Common.Image.RenderedBitmap bitmap, int x, int y)
    {
        var offset = ((y * bitmap.Width) + x) * 4;
        return (bitmap.Rgba[offset], bitmap.Rgba[offset + 1], bitmap.Rgba[offset + 2]);
    }
}
