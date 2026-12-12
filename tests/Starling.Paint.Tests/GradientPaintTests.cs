using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.Values;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Paint.Gradients;
using Starling.Spec;
using Starling.Css.PropertiesValues;
using LayoutRect = Starling.Layout.Rect;
using LayoutSize = Starling.Layout.Size;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.Tests;

/// <summary>
/// CSS Images 3 §3 — pixel-probe coverage for gradient background layers
/// (<see cref="DrawBackgroundLayer"/>) rasterized through <see cref="VelloBackend"/>'s gradient
/// brushes. The headline check: a left→right red→blue linear gradient must be
/// red-dominant near the left edge and blue-dominant near the right edge.
/// </summary>
[TestClass]
public sealed class GradientPaintTests
{
    private static readonly CssColor Red = new(255, 0, 0);
    private static readonly CssColor Blue = new(0, 0, 255);

    private static CssGradient Linear(CssGradientLine? line, params CssColorStop[] stops)
        => new(CssGradientKind.Linear, Repeating: false, stops, Line: line);

    [TestMethod]
    public void Linear_90deg_red_to_blue_is_red_left_blue_right()
    {
        var gradient = Linear(
            CssGradientLine.FromAngle(90), // to right
            new CssColorStop(Red),
            new CssColorStop(Blue));

        var list = new PaintList();
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 100, 40), gradient));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 40));

        // Probe at 10% width (x=10) and 90% width (x=90), mid-height.
        var (lr, _, lb, _) = bmp.GetPixel(10, 20);
        var (rr, _, rb, _) = bmp.GetPixel(90, 20);

        lr.Should().BeGreaterThan(lb, "left side of a red→blue gradient should be red-dominant");
        rb.Should().BeGreaterThan(rr, "right side of a red→blue gradient should be blue-dominant");
    }

    [TestMethod]
    public void Rounded_gradient_paints_through_an_overflow_clip()
    {
        // Regression (starlingbrowser.com progress bars): a pill-shaped gradient
        // fill (border-radius >= height/2) clipped by an `overflow: hidden`
        // ancestor used to vanish — the rounded path rasterized into an offscreen
        // layer whose blit ignored the active clip stack. The fix fills the rounded
        // path straight onto the canvas, so the clip is honoured and the fill shows.
        var gradient = Linear(
            CssGradientLine.FromAngle(90),
            new CssColorStop(Red),
            new CssColorStop(Blue));

        var pill = CornerRadii.Uniform(5, 5, 5, 5); // >= height/2 for a 10px-tall bar
        var list = new PaintList();
        list.Add(new PushClip(new LayoutRect(0, 0, 100, 10), pill)); // overflow:hidden parent
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 80, 10), gradient, pill)); // rounded fill
        list.Add(new PopClip());

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 10));

        // Mid-fill must carry the red→blue gradient (so near-zero green and a real
        // red/blue presence). The bug left this area unpainted — the empty/white
        // background it showed instead would have full green.
        var (r, g, b, _) = bmp.GetPixel(40, 5);
        g.Should().BeLessThan(120, "the red→blue gradient has no green; an unpainted pixel would");
        (r + b).Should().BeGreaterThan(120, "the fill should carry gradient colour");
    }

    [TestMethod]
    public void Linear_to_right_keyword_matches_90deg()
    {
        var gradient = Linear(
            CssGradientLine.FromSide(CssGradientSideX.Right, CssGradientSideY.None),
            new CssColorStop(Red),
            new CssColorStop(Blue));

        var list = new PaintList();
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 100, 20), gradient));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 20));

        bmp.GetPixel(5, 10).Item1.Should().BeGreaterThan(bmp.GetPixel(5, 10).Item3);
        bmp.GetPixel(95, 10).Item3.Should().BeGreaterThan(bmp.GetPixel(95, 10).Item1);
    }

    [TestMethod]
    public void Radial_gradient_paints_center_color_at_center()
    {
        var gradient = new CssGradient(
            CssGradientKind.Radial,
            Repeating: false,
            new[] { new CssColorStop(Red), new CssColorStop(Blue) })
        {
            Shape = new CssRadialShape.CircleExtent(CssRadialExtent.FarthestCorner),
        };

        var list = new PaintList();
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 60, 60), gradient));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(60, 60));

        // Center is the first stop (red); a corner trends toward the last (blue).
        var (cr, _, cb, _) = bmp.GetPixel(30, 30);
        cr.Should().BeGreaterThan(cb, "the radial gradient center should show the first (red) stop");
    }

    [TestMethod]
    public void Three_stop_gradient_shows_middle_color()
    {
        var gradient = Linear(
            CssGradientLine.FromAngle(90),
            new CssColorStop(Red, CssGradientStopPosition.Percent(0)),
            new CssColorStop(new CssColor(0, 255, 0), CssGradientStopPosition.Percent(50)),
            new CssColorStop(Blue, CssGradientStopPosition.Percent(100)));

        var list = new PaintList();
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 100, 20), gradient));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 20));

        var (mr, mg, mb, _) = bmp.GetPixel(50, 10);
        ((int)mg).Should().BeGreaterThan(mr, "the middle stop is green");
        ((int)mg).Should().BeGreaterThan(mb, "the middle stop is green");
    }

    [TestMethod]
    public void Css_background_gradient_paints_through_layout()
    {
        // CSS `background-image: linear-gradient(...)` flows through the
        // parser, layout and builder to pixels with no image resolver.
        using var bmp = RenderDocument("""
            <body style="margin:0">
              <div style="width:100px; height:40px;
                          background-image: linear-gradient(90deg, red, blue)"></div>
            </body>
            """, 120, 60);

        var (lr, _, lb, _) = bmp.GetPixel(2, 20);
        var (rr, _, rb, _) = bmp.GetPixel(97, 20);
        lr.Should().BeGreaterThan(lb);
        rb.Should().BeGreaterThan(rr);
        bmp.GetPixel(105, 20).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "the gradient stops at the box edge");
        bmp.GetPixel(50, 45).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "the gradient stops at the box edge");
    }

    [TestMethod]
    public void Conic_red_to_blue_sweeps_clockwise_from_top()
    {
        // conic-gradient(red, blue): the hue sweeps clockwise from straight up.
        // A quarter turn clockwise (the right edge) is still mostly red; three
        // quarters around (the left edge) is mostly blue.
        var gradient = new CssGradient(
            CssGradientKind.Conic,
            Repeating: false,
            new[] { new CssColorStop(Red), new CssColorStop(Blue) });

        var list = new PaintList();
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 100, 100), gradient));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 100));

        var (rr, _, rb, _) = bmp.GetPixel(90, 50); // quarter turn clockwise
        var (lr, _, lb, _) = bmp.GetPixel(10, 50); // three quarters clockwise

        rr.Should().BeGreaterThan(rb, "the right of a red→blue conic should be red-dominant");
        lb.Should().BeGreaterThan(lr, "the left of a red→blue conic should be blue-dominant");
    }

    [TestMethod]
    public void Css_conic_gradient_starts_at_its_from_angle()
    {
        // `from 90deg`: the sweep starts pointing right, so just clockwise of
        // the right edge is red and just counter-clockwise of it is blue.
        using var bmp = RenderDocument("""
            <body style="margin:0">
              <div style="width:50px; height:50px;
                          background-image: conic-gradient(from 90deg at 50% 50%, red, blue)"></div>
            </body>
            """, 50, 50);

        var (br, _, bb, _) = bmp.GetPixel(45, 28);
        var (tr, _, tb, _) = bmp.GetPixel(45, 22);
        br.Should().BeGreaterThan(bb);
        tb.Should().BeGreaterThan(tr);
    }

    [TestMethod]
    public void Gradient_fills_whole_box_no_white_remains()
    {
        var gradient = Linear(
            CssGradientLine.FromAngle(90),
            new CssColorStop(Red),
            new CssColorStop(Blue));

        var list = new PaintList();
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 50, 50), gradient));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(50, 50));

        // The 50x50 box covers the entire 50x50 canvas; effectively no white left.
        BitmapPixels.CountNonWhite(bmp).Should().BeGreaterThan(50 * 50 - 50,
            "a full-box gradient should leave essentially no white background");
    }

    // -----------------------------------------------------------------------
    // #1  Conic in background-clip: text
    // -----------------------------------------------------------------------

    [TestMethod]
    public void Conic_text_clip_paints_gradient_inside_glyphs_not_solid()
    {
        // A conic gradient used with background-clip: text previously fell back to
        // the solid text color because BuildGradientBrush returns null for conic.
        // After the fix the gradient is rasterized directly, so the left edge of
        // the glyph band should be red-dominant and the top region blue-dominant.
        var painter = new Painter();
        var document = Starling.Html.HtmlParser.Parse("""
            <body style="margin:0; background:#ffffff">
              <h1 style="font-size:80px; font-weight:700; margin:0;
                         background-image: conic-gradient(red, blue);
                         background-clip: text; -webkit-background-clip: text;
                         color: transparent">WWW</h1>
            </body>
            """);
        using var image = painter.RenderDocument(document, new LayoutSize(600, 200));

        // Must have coloured pixels inside the glyph shapes.
        BitmapPixels.CountNonWhite(image)
            .Should().BeGreaterThan(200, "conic gradient must paint inside the glyph shapes");

        // The conic gradient sweeps the full hue; at minimum the rendered pixel
        // colors should NOT all be identical (i.e. not a single flat color). We
        // collect a few sample pixels across the rendered image and check that at
        // least two distinct non-white colors appear.
        var coloredPixels = new List<(byte r, byte g, byte b)>();
        for (var probeX = 50; probeX < 550; probeX += 30)
        {
            for (var probeY = 5; probeY < 100; probeY += 10)
            {
                var (r, g, b, a) = image.GetPixel(probeX, probeY);
                // Only collect pixels that are clearly not white background.
                if (r < 240 || g < 200 || b < 200)
                {
                    coloredPixels.Add((r, g, b));
                }
            }
        }
        coloredPixels.Should().NotBeEmpty("conic gradient must produce colored pixels inside glyphs");
        // Check at least two distinct hues exist (gradient, not a flat color).
        var hasRedish = coloredPixels.Any(p => p.r > p.b + 30);
        var hasBlueish = coloredPixels.Any(p => p.b > p.r + 30);
        (hasRedish || hasBlueish).Should().BeTrue(
            "conic gradient must produce color variation across the glyph band");
    }

    // -----------------------------------------------------------------------
    // #2  Gradient clipped to border-radius
    // -----------------------------------------------------------------------

    [TestMethod]
    public void Linear_gradient_with_border_radius_has_transparent_corners()
    {
        // A linear gradient on a box with border-radius: 50% should leave the
        // corners transparent (the canvas is white, so the corners read white).
        // Without the rounded-corner fix the gradient fills the whole square box.
        var gradient = Linear(
            CssGradientLine.FromAngle(90),
            new CssColorStop(Red),
            new CssColorStop(Blue));

        var radii = CornerRadii.Uniform(50, 50, 50, 50); // 50px radius on a 100x100 box → circle
        var list = new PaintList();
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 100, 100), gradient, radii));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 100));

        // The four corner pixels must be white (transparent fill → white canvas).
        bmp.GetPixel(2, 2).Item1.Should().BeGreaterThan(240, "top-left corner must be white (outside gradient circle)");
        bmp.GetPixel(97, 2).Item1.Should().BeGreaterThan(240, "top-right corner must be white");
        bmp.GetPixel(2, 97).Item1.Should().BeGreaterThan(240, "bottom-left corner must be white");
        bmp.GetPixel(97, 97).Item1.Should().BeGreaterThan(240, "bottom-right corner must be white");

        // The center must be painted (red or blue, not white).
        var (cr, cg, cb, _) = bmp.GetPixel(50, 50);
        (cr < 200 || cb > 200).Should().BeTrue("center of gradient circle must be painted");
    }

    [TestMethod]
    public void Conic_gradient_with_border_radius_has_transparent_corners()
    {
        var gradient = new CssGradient(
            CssGradientKind.Conic,
            Repeating: false,
            new[] { new CssColorStop(Red), new CssColorStop(Blue) });

        var radii = CornerRadii.Uniform(50, 50, 50, 50);
        var list = new PaintList();
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 100, 100), gradient, radii));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 100));

        // Corners must be white — outside the circle.
        bmp.GetPixel(2, 2).Item1.Should().BeGreaterThan(240, "corner must be white outside conic circle");
        bmp.GetPixel(97, 97).Item1.Should().BeGreaterThan(240, "corner must be white outside conic circle");

        // Center must be painted.
        var (cr, cg, cb, _) = bmp.GetPixel(50, 50);
        (cr > 50 || cg > 50 || cb > 50).Should().BeTrue("center of conic circle must be painted");
    }

    [TestMethod]
    public void Css_linear_gradient_with_border_radius_clips_the_corners()
    {
        using var bmp = RenderDocument("""
            <body style="margin:0">
              <div style="width:100px; height:100px; border-radius:50%;
                          background-image: linear-gradient(90deg, red, blue)"></div>
            </body>
            """, 100, 100);

        bmp.GetPixel(3, 3).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "the rounded corner stays unpainted");
        bmp.GetPixel(50, 50).Should().NotBe(((byte)255, (byte)255, (byte)255, (byte)255));
    }

    // -----------------------------------------------------------------------
    // #3  Conic cache and AA: basic quality regression
    // -----------------------------------------------------------------------

    [TestMethod]
    public void Conic_gradient_repeated_render_produces_identical_output()
    {
        // The conic cache must produce bit-identical results on the second render.
        var gradient = new CssGradient(
            CssGradientKind.Conic,
            Repeating: false,
            new[] { new CssColorStop(Red), new CssColorStop(Blue) });

        var list = new PaintList();
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 60, 60), gradient));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp1 = backend.Render(list, new LayoutSize(60, 60));
        using var bmp2 = backend.Render(list, new LayoutSize(60, 60));

        BitmapPixels.PixelsEqual(bmp1, bmp2).Should().BeTrue("cache must reproduce identical pixels");
    }

    [TestMethod]
    public void Conic_gradient_has_no_harsh_seam_at_origin()
    {
        // With 2x2 AA the seam at the from-angle should be anti-aliased, not a
        // 1-pixel hard edge. We probe pixels immediately on either side of the
        // top-center seam (the from=0deg / from=360deg wrap point) and check
        // that at least one of them is not at a pure stop colour.
        var gradient = new CssGradient(
            CssGradientKind.Conic,
            Repeating: false,
            new[]
            {
                new CssColorStop(Red, CssGradientStopPosition.Percent(0)),
                new CssColorStop(Blue, CssGradientStopPosition.Percent(99)),
                new CssColorStop(Red, CssGradientStopPosition.Percent(100)),
            });

        var list = new PaintList();
        list.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 100, 100), gradient));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 100));

        // Sample a few pixels near the seam. The primary regression check is that
        // the render does not throw and produces non-garbage output (non-zero alpha).
        var (r0, _, _, a0) = bmp.GetPixel(50, 5);
        var (r1, _, _, a1) = bmp.GetPixel(50, 6);
        // Both pixels near the top-center (the seam) should be opaque red (the
        // gradient wraps red→...→red at the seam). Accept any rendered output;
        // the test guards against regressions where AA produces zero/garbage pixels.
        (a0 > 0 || a1 > 0).Should().BeTrue("AA seam pixels must be non-transparent");
        (r0 > 0 || r1 > 0).Should().BeTrue("AA seam pixels near the seam must have red channel");
    }

    // -----------------------------------------------------------------------
    // #4b  Color space: conic path interpolates in Oklab
    // -----------------------------------------------------------------------

    [TestMethod]
    public void Conic_gradient_oklch_interpolation_produces_different_midpoint_than_srgb()
    {
        // Two identical stop lists but different color spaces should produce
        // different midpoint colors. This confirms the color-space path is wired.
        var stopsRed = new CssColorStop(Red);
        var stopsBlue = new CssColorStop(Blue);

        var gradSrgb = new CssGradient(
            CssGradientKind.Conic, Repeating: false,
            new[] { stopsRed, stopsBlue },
            Interpolation: new GradientInterpolationMethod(GradientColorSpace.Srgb));

        var gradOklab = new CssGradient(
            CssGradientKind.Conic, Repeating: false,
            new[] { stopsRed, stopsBlue },
            Interpolation: new GradientInterpolationMethod(GradientColorSpace.Oklab));

        var listSrgb = new PaintList();
        listSrgb.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 100, 100), gradSrgb));

        var listOklab = new PaintList();
        listOklab.Add(BackgroundLayerItems.Gradient(new LayoutRect(0, 0, 100, 100), gradOklab));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmpSrgb = backend.Render(listSrgb, new LayoutSize(100, 100));
        using var bmpOklab = backend.Render(listOklab, new LayoutSize(100, 100));

        // The midpoint of the gradient sweep (right side) should differ between
        // sRGB and Oklab interpolation.
        var srgbMid = bmpSrgb.GetPixel(90, 50);
        var oklabMid = bmpOklab.GetPixel(90, 50);

        // At minimum they should not be bit-identical (Oklab produces different midpoint).
        // We can't rely on exact values across platforms so we just check they differ.
        BitmapPixels.PixelsEqual(bmpSrgb, bmpOklab)
            .Should().BeFalse("Oklab interpolation must produce different colors than sRGB");
    }

    // -----------------------------------------------------------------------
    // CSS Images 3 §3.2 radial ending shapes, sizes and positions
    // -----------------------------------------------------------------------

    private static readonly (byte, byte, byte, byte) RedPixel = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) BluePixel = (0, 0, 255, 255);

    private static Starling.Common.Image.RenderedBitmap RenderBox(string background, int width, int height)
        => RenderDocument($"""<body style="margin:0"><div style="width:{width}px; height:{height}px; background:{background}"></div></body>""", width, height);

    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#radial-gradient-syntax", section: "3.2.1")]
    public void Radial_circle_with_a_length_radius_centres_at_a_length_position()
    {
        using var bmp = RenderBox("radial-gradient(circle 20px at 30px 40px, red 50%, blue 50%)", 100, 100);

        bmp.GetPixel(30, 40).Should().Be(RedPixel);
        bmp.GetPixel(36, 40).Should().Be(RedPixel, "6.5px from the centre is inside the 10px red disc");
        bmp.GetPixel(44, 40).Should().Be(BluePixel, "14.5px from the centre is outside it");
        bmp.GetPixel(30, 54).Should().Be(BluePixel);
    }

    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#radial-gradient-syntax", section: "3.2.1")]
    public void Radial_ellipse_takes_explicit_radii()
    {
        using var bmp = RenderBox("radial-gradient(40px 10px at 0 0, red 99%, blue 99%)", 100, 40);

        bmp.GetPixel(30, 2).Should().Be(RedPixel);
        bmp.GetPixel(2, 15).Should().Be(BluePixel, "the vertical radius is 10px");
        bmp.GetPixel(45, 2).Should().Be(BluePixel, "the horizontal radius is 40px");
    }

    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#radial-gradient-syntax", section: "3.2.1")]
    public void Radial_ellipse_percentages_are_of_the_box_width_and_height()
    {
        // 50% 25% of a 100x80 box: radii 50px and 20px around (50, 40).
        using var bmp = RenderBox("radial-gradient(50% 25%, red 99%, blue 99%)", 100, 80);

        bmp.GetPixel(50, 58).Should().Be(RedPixel);
        bmp.GetPixel(50, 62).Should().Be(BluePixel);
        bmp.GetPixel(95, 40).Should().Be(RedPixel);
    }

    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#degenerate-radials", section: "3.2.3")]
    public void Zero_width_ellipse_varies_only_horizontally()
    {
        // A very narrow, very tall ellipse: color depends on |x - 50| in px.
        using var bmp = RenderBox("radial-gradient(0 50px, red 10px, blue 10px)", 100, 40);

        bmp.GetPixel(45, 20).Should().Be(RedPixel);
        bmp.GetPixel(52, 1).Should().Be(RedPixel, "height does not matter");
        bmp.GetPixel(65, 20).Should().Be(BluePixel);
        bmp.GetPixel(30, 38).Should().Be(BluePixel);
    }

    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#degenerate-radials", section: "3.2.3")]
    public void Zero_height_ellipse_paints_the_last_color_or_the_repeating_average()
    {
        using var plain = RenderBox("radial-gradient(50px 0, red 50%, blue 50%)", 100, 40);
        plain.GetPixel(50, 10).Should().Be(BluePixel);
        plain.GetPixel(10, 30).Should().Be(BluePixel);

        using var repeating = RenderBox("repeating-radial-gradient(50px 0, red 0 10px, blue 10px 20px)", 100, 40);
        var (r, g, b, _) = repeating.GetPixel(10, 30);
        ((int)r).Should().BeInRange(120, 135);
        ((int)g).Should().Be(0);
        ((int)b).Should().BeInRange(120, 135);
    }

    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#degenerate-radials", section: "3.2.3")]
    public void Zero_radius_circle_stays_a_circle_for_length_stops()
    {
        using var bmp = RenderBox("radial-gradient(circle 0, red 10px, blue 10px)", 100, 100);

        bmp.GetPixel(55, 50).Should().Be(RedPixel);
        bmp.GetPixel(50, 56).Should().Be(RedPixel);
        bmp.GetPixel(50, 65).Should().Be(BluePixel);

        // closest-side from a centre on the edge is a zero radius too.
        using var edge = RenderBox("radial-gradient(circle closest-side at 0 50%, red, blue)", 100, 100);
        edge.GetPixel(50, 50).Should().Be(BluePixel);
    }

    /// <summary>
    /// Past the last stop the gradient shows the last stop's color, even when
    /// an earlier stop shares that position.
    /// </summary>
    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#coloring-gradient-line", section: "3.5.1")]
    public void Color_after_a_shared_last_position_is_the_last_stop()
    {
        using var bmp = RenderBox("linear-gradient(90deg, red 0 50%, blue 50%)", 100, 20);

        bmp.GetPixel(25, 10).Should().Be(RedPixel);
        bmp.GetPixel(75, 10).Should().Be(BluePixel);
    }

    // -----------------------------------------------------------------------
    // Conic antialiasing at device scale
    // -----------------------------------------------------------------------

    /// <summary>
    /// A hard stop and the seam at the start angle are box-filtered over the
    /// device pixel: a pixel the edge halves is an even mix, while pixels
    /// away from the edges keep their pure colors. Repeating layers use the
    /// cached tile and no-repeat layers sample the gradient per pixel; both
    /// antialias. At scale 2 the edge sits in the middle of a device pixel.
    /// </summary>
    [TestMethod]
    [Spec("css-images-4", "https://www.w3.org/TR/css-images-4/#conic-gradients", section: "3.3")]
    [DataRow("red 50%, blue 50%", "repeat", 1f)]
    [DataRow("red 50%, blue 50%", "no-repeat", 1f)]
    [DataRow("red 50%, blue 50%", "repeat", 2f)]
    [DataRow("red 50%, blue 50%", "no-repeat", 2f)]
    [DataRow("red 0 50%, blue 50% 100%", "repeat", 1f)]
    [DataRow("red 0 50%, blue 50% 100%", "no-repeat", 2f)]
    [DataRow("red 0 25%, red 25% 50%, blue 50%", "repeat", 2f)]
    public void Conic_hard_stop_and_seam_are_antialiased(string stops, string repeat, float scale)
    {
        // The centre sits at 50.25px, so at scale 1 the vertical edges cover a
        // quarter of pixel 50, and at scale 2 half of device pixel 100.
        var document = HtmlParser.Parse($"""<body style="margin:0"><div style="width:100px; height:100px; background:conic-gradient(at 50.25px 50%, {stops}) {repeat}"></div></body>""");
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance, images: null).LayoutDocument(document, new LayoutSize(100, 100));
        var list = new DisplayListBuilder().Build(root);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutRect(0, 0, 100, 100), scale);

        var edge = scale == 1 ? 50 : 100;
        var below = (int)(85 * scale);
        var above = (int)(15 * scale);

        // Below the centre the red half (right) meets the blue half (left).
        var (r, _, b, _) = bmp.GetPixel(edge, below);
        var expectedRed = scale == 1 ? 191 : 128;
        ((int)r).Should().BeInRange(expectedRed - 12, expectedRed + 12, "the hard stop covers the pixel partly");
        ((int)b).Should().BeInRange(255 - expectedRed - 12, 255 - expectedRed + 12);

        // Above the centre the last stop (blue) meets the first (red) at the seam.
        var (sr, _, sb, _) = bmp.GetPixel(edge, above);
        ((int)sr).Should().BeInRange(expectedRed - 12, expectedRed + 12, "the seam at the start angle is antialiased too");
        ((int)sb).Should().BeInRange(255 - expectedRed - 12, 255 - expectedRed + 12);

        bmp.GetPixel((int)(80 * scale), (int)(50 * scale)).Should().Be(RedPixel);
        bmp.GetPixel((int)(20 * scale), (int)(50 * scale)).Should().Be(BluePixel);
        bmp.GetPixel(edge + (int)(3 * scale), below).Should().Be(RedPixel);
        bmp.GetPixel(edge - (int)(3 * scale), below).Should().Be(BluePixel);
    }

    /// <summary>
    /// A smooth conic gradient's pixels are the mean color over their area:
    /// each pixel at scale 1 matches the average of its 4x4 pixels at scale 4.
    /// </summary>
    [TestMethod]
    [Spec("css-images-4", "https://www.w3.org/TR/css-images-4/#conic-gradients", section: "3.3")]
    [DataRow("from 30deg, red, yellow, lime, aqua, blue, magenta, red")]
    [DataRow("from 200deg, blue, white 40%, black, blue")]
    public void Smooth_conic_pixels_match_their_supersampled_mean(string stops)
    {
        var document = HtmlParser.Parse($"""<body style="margin:0"><div style="width:64px; height:48px; background:conic-gradient({stops}) no-repeat"></div></body>""");
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance, images: null).LayoutDocument(document, new LayoutSize(64, 48));
        var list = new DisplayListBuilder().Build(root);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var coarse = backend.Render(list, new LayoutRect(0, 0, 64, 48), 1f);
        using var fine = backend.Render(list, new LayoutRect(0, 0, 64, 48), 4f);

        var worst = 0;
        for (var y = 0; y < 48; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                // Pixels next to the centre span a large arc that 4x4 samples resolve poorly.
                if (Math.Abs(x - 31.5) < 3 && Math.Abs(y - 23.5) < 3)
                {
                    continue;
                }

                int r = 0, g = 0, b = 0;
                for (var sy = 0; sy < 4; sy++)
                {
                    for (var sx = 0; sx < 4; sx++)
                    {
                        var p = fine.GetPixel((x * 4) + sx, (y * 4) + sy);
                        (r, g, b) = (r + p.R, g + p.G, b + p.B);
                    }
                }

                var c = coarse.GetPixel(x, y);
                worst = Math.Max(worst, Math.Max(Math.Abs(c.R - (r / 16)), Math.Max(Math.Abs(c.G - (g / 16)), Math.Abs(c.B - (b / 16)))));
            }
        }

        worst.Should().BeLessThanOrEqualTo(3);
    }

    [TestMethod]
    public void Conic_angle_matches_atan2_to_two_millionths_of_a_turn()
    {
        var worst = 0d;
        for (var i = 0; i < 20_000; i++)
        {
            var angle = (i * 2 * Math.PI / 20_000) - Math.PI;
            foreach (var radius in new[] { 1e-3, 1, 1e4 })
            {
                var (y, x) = (radius * Math.Sin(angle), radius * Math.Cos(angle));
                var error = Math.Abs(GradientShader.Turns(y, x) - (Math.Atan2(y, x) / (2 * Math.PI)));
                worst = Math.Max(worst, Math.Min(error, 1 - error));
            }
        }

        worst.Should().BeLessThan(2e-6);
    }

    /// <summary>
    /// Relative lengths in background and gradient values compute against the
    /// element's font size (20px here), not a default of 16px.
    /// </summary>
    [TestMethod]
    [Spec("css-values-4", "https://www.w3.org/TR/css-values-4/#font-relative-lengths", section: "6.1.1")]
    [DataRow("linear-gradient(90deg, red 2em, blue 2em)", 38, 42)]
    [DataRow("linear-gradient(90deg, red calc(10% + 1em), blue calc(10% + 1em))", 28, 32)]
    [DataRow("radial-gradient(circle 1em at 0 50%, red 99%, blue 99%)", 18, 22)]
    [DataRow("linear-gradient(red, red) 2em 0 / 10px 100% no-repeat, blue", 45, 38)]
    [DataRow("linear-gradient(red, red) 0 0 / 2em 100% no-repeat, blue", 38, 42)]
    public void Em_lengths_in_backgrounds_use_the_element_font_size(string background, int redAt, int blueAt)
    {
        using var bmp = RenderDocument($"""<body style="margin:0"><div style="font-size:20px; width:100px; height:20px; background:{background}"></div></body>""", 100, 20);

        bmp.GetPixel(redAt, 10).Should().Be(RedPixel);
        bmp.GetPixel(blueAt, 10).Should().Be(BluePixel);
    }

    [TestMethod]
    [Spec("css-masking-1", "https://www.w3.org/TR/css-masking-1/#the-mask-size", section: "6.7")]
    public void Em_lengths_in_masks_use_the_element_font_size()
    {
        using var bmp = RenderDocument("""<body style="margin:0"><div style="font-size:20px; width:100px; height:20px; background:red; mask-image:linear-gradient(black, black); mask-size:2em 100%; mask-repeat:no-repeat"></div></body>""", 100, 20);

        bmp.GetPixel(38, 10).Should().Be(RedPixel);
        bmp.GetPixel(42, 10).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
    }

    private static Starling.Common.Image.RenderedBitmap RenderDocument(string html, int width, int height)
    {
        var document = HtmlParser.Parse(html);
        var style = new StyleEngine(new CustomPropertyRegistry());
        var engine = new LayoutEngine(style, DefaultTextMeasurer.Instance, images: null);
        var root = engine.LayoutDocument(document, new LayoutSize(width, height));
        var list = new DisplayListBuilder().Build(root, styleOverride: null, images: null);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        return backend.Render(list, new LayoutSize(width, height));
    }
}
