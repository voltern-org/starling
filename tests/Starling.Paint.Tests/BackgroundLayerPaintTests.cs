// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Dom;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Layout.Tree;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;
using Starling.Spec;
using Starling.Css.PropertiesValues;
using LayoutRect = Starling.Layout.Rect;
using LayoutSize = Starling.Layout.Size;

namespace Starling.Paint.Tests;

/// <summary>
/// <see href="https://www.w3.org/TR/css-backgrounds-3/#backgrounds">CSS Backgrounds 3 §3</see>:
/// the size, position, tiling, attachment and stacking of background image
/// layers, asserted on painted pixels.
/// </summary>
[TestClass]
public sealed class BackgroundLayerPaintTests
{
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);
    private static readonly (byte, byte, byte, byte) White = (255, 255, 255, 255);

    // A gradient whose left half is red and right half is blue.
    private const string Halves = "linear-gradient(90deg, red 50%, blue 50%)";
    private const string Solid = "linear-gradient(red, red)";

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-repeat", section: "3.5")]
    public void Sized_gradient_repeats_from_the_positioned_tile()
    {
        using var bmp = Render($"""<div style="width:100px; height:40px; background:{Halves} 0 0 / 20px 20px"></div>""", 120, 60);

        bmp.GetPixel(5, 5).Should().Be(Red);
        bmp.GetPixel(15, 5).Should().Be(Blue);
        bmp.GetPixel(25, 25).Should().Be(Red);
        bmp.GetPixel(95, 35).Should().Be(Blue);
        bmp.GetPixel(105, 5).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-repeat", section: "3.5")]
    public void Repeat_x_tiles_one_row()
    {
        using var bmp = Render($"""<div style="width:100px; height:40px; background:{Halves} 0 0 / 20px 20px repeat-x"></div>""", 100, 40);

        bmp.GetPixel(65, 5).Should().Be(Red);
        bmp.GetPixel(75, 15).Should().Be(Blue);
        bmp.GetPixel(65, 25).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-repeat", section: "3.5")]
    public void Space_spreads_whole_tiles_to_the_edges()
    {
        // Three 30px tiles fit in 100px, so the two gaps are 5px: tiles at 0, 35 and 70.
        using var bmp = Render($"""<div style="width:100px; height:30px; background:{Solid} 50% 0 / 30px 30px space no-repeat"></div>""", 100, 30);

        bmp.GetPixel(1, 10).Should().Be(Red);
        bmp.GetPixel(32, 10).Should().Be(White);
        bmp.GetPixel(37, 10).Should().Be(Red);
        bmp.GetPixel(67, 10).Should().Be(White);
        bmp.GetPixel(98, 10).Should().Be(Red);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-repeat", section: "3.5")]
    public void Round_scales_the_tile_to_fit_a_whole_number()
    {
        // 100 / 30 rounds to 3 tiles of 33.33px: red 0–16.7, blue 16.7–33.3.
        using var bmp = Render($"""<div style="width:100px; height:20px; background:{Halves} 0 0 / 30px 20px round no-repeat"></div>""", 100, 20);

        bmp.GetPixel(15, 10).Should().Be(Red);
        bmp.GetPixel(32, 10).Should().Be(Blue);
        bmp.GetPixel(98, 10).Should().Be(Blue);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-position", section: "3.6")]
    public void Four_value_position_offsets_from_the_named_edges()
    {
        // 100x50 box, 20px tile: right 10px puts it at x 70–90, bottom 5px at y 25–45.
        using var bmp = Render($"""<div style="width:100px; height:50px; background:{Solid} right 10px bottom 5px / 20px 20px no-repeat"></div>""", 100, 50);

        bmp.GetPixel(71, 26).Should().Be(Red);
        bmp.GetPixel(88, 43).Should().Be(Red);
        bmp.GetPixel(92, 35).Should().Be(White);
        bmp.GetPixel(80, 47).Should().Be(White);
        bmp.GetPixel(68, 35).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-position", section: "3.6")]
    public void Single_position_value_centers_the_other_axis()
    {
        // `50%` is `50% center`: a 20x20 tile in 100x100 sits at 40–60 on both axes.
        using var bmp = Render($"""<div style="width:100px; height:100px; background:{Solid} 50% / 20px 20px no-repeat"></div>""", 100, 100);

        bmp.GetPixel(50, 50).Should().Be(Red);
        bmp.GetPixel(50, 10).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-size", section: "3.9")]
    public void Contain_scales_the_image_into_the_area_and_cover_fills_it()
    {
        using var image = Fill(20, 10, 255, 0, 0);
        var resolver = new Resolver(("wide.png", image));

        using var contain = Render("""<div style="width:100px; height:100px; background:url(wide.png) center / contain no-repeat"></div>""", 100, 100, resolver);
        contain.GetPixel(50, 20).Should().Be(White, "a 2:1 image contained in a square leaves bands above and below");
        contain.GetPixel(50, 30).Should().Be(Red);
        contain.GetPixel(2, 50).Should().Be(Red);

        using var cover = Render("""<div style="width:100px; height:100px; background:url(wide.png) center / cover no-repeat"></div>""", 100, 100, resolver);
        cover.GetPixel(50, 2).Should().Be(Red);
        cover.GetPixel(50, 97).Should().Be(Red);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#layering", section: "3.1")]
    public void First_layer_paints_on_top_and_the_color_under_the_last()
    {
        using var bmp = Render($"""
            <div style="width:100px; height:60px;
                        background:{Solid} 0 0 / 50px 50px no-repeat, linear-gradient(blue, blue) 0 0 / 100px 30px no-repeat, #00ff00"></div>
            """, 100, 60);

        bmp.GetPixel(10, 10).Should().Be(Red);
        bmp.GetPixel(70, 10).Should().Be(Blue);
        bmp.GetPixel(70, 45).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255));
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#layering", section: "3.1")]
    public void Short_position_list_repeats_for_extra_image_layers()
    {
        // Three images, two positions: the third layer takes the first
        // position again, not the last.
        using var bmp = Render($"""
            <div style="width:100px; height:40px; background-repeat:no-repeat;
                        background-image:{Solid}, linear-gradient(blue, blue), linear-gradient(lime, lime);
                        background-size:10px 10px, 10px 10px, 30px 30px;
                        background-position:0 0, 100% 0"></div>
            """, 100, 40);

        bmp.GetPixel(5, 5).Should().Be(Red);
        bmp.GetPixel(95, 5).Should().Be(Blue);
        bmp.GetPixel(20, 20).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255));
        bmp.GetPixel(80, 25).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-images-4", "https://www.w3.org/TR/css-images-4/#image-set-notation", section: "2.4")]
    public void Image_set_paints_the_resolvers_option_at_its_resolution()
    {
        // A 2x display picks the 2x option, and its 20px bitmap covers 10 CSS px.
        using var image = Fill(20, 20, 255, 0, 0);
        var resolver = new Resolver(("two.png", image)) { DeviceScale = 2 };

        using var bmp = Render("""
            <div style="width:40px; height:40px; background:image-set(url(one.png) 1x, url(two.png) 2x) no-repeat"></div>
            """, 40, 40, resolver);

        bmp.GetPixel(5, 5).Should().Be(Red);
        bmp.GetPixel(15, 5).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-images-4", "https://www.w3.org/TR/css-images-4/#image-set-notation", section: "2.4")]
    public void Image_set_skips_options_of_unsupported_type()
    {
        using var image = Fill(10, 10, 255, 0, 0);
        var resolver = new Resolver(("one.png", image)) { DeviceScale = 2 };

        using var bmp = Render("""
            <div style="width:40px; height:40px; background:image-set(url(one.png) 1x, url(two.jxl) type('image/x-unsupported') 2x) no-repeat"></div>
            """, 40, 40, resolver);

        bmp.GetPixel(5, 5).Should().Be(Red);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#corner-clipping", section: "4.3")]
    public void Rounded_corners_clip_a_tiled_image_layer()
    {
        using var image = Fill(10, 10, 255, 0, 0);
        var resolver = new Resolver(("dot.png", image));

        using var bmp = Render("""<div style="width:100px; height:100px; border-radius:50px; background:url(dot.png)"></div>""", 100, 100, resolver);

        bmp.GetPixel(3, 3).Should().Be(White);
        bmp.GetPixel(96, 96).Should().Be(White);
        bmp.GetPixel(50, 50).Should().Be(Red);
        bmp.GetPixel(50, 1).Should().Be(Red);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-attachment", section: "3.3")]
    public void Fixed_layer_positions_against_the_viewport()
    {
        // The page is scrolled to y=200; the fixed tile stays at the top-left of the viewport.
        var viewport = new LayoutRect(0, 200, 100, 100);
        using var bmp = RenderViewport($"""<div style="height:1000px; background:{Solid} 0 0 / 20px 20px no-repeat fixed"></div>""", viewport);

        bmp.GetPixel(5, 5).Should().Be(Red);
        bmp.GetPixel(50, 50).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-attachment", section: "3.3")]
    public void Local_layer_scrolls_with_the_content()
    {
        var document = HtmlParser.Parse($"""
            <body style="margin:0">
              <div id="s" style="width:100px; height:100px; overflow:auto;
                                 background:{Solid} 0 0 / 20px 20px no-repeat local">
                <div style="height:300px"></div>
              </div>
            </body>
            """);
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance).LayoutDocument(document, new LayoutSize(100, 100));
        var scroller = document.GetElementById("s");
        var list = new DisplayListBuilder().Build(root, viewport: null, scrollOffsets: e => ReferenceEquals(e, scroller) ? (0, 50) : (0, 0));
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 100));

        bmp.GetPixel(5, 5).Should().Be(White, "the tile scrolled up out of view with the content");

        using var unscrolled = new VelloBackend(FontResolver.Default, webFonts: null)
            .Render(new DisplayListBuilder().Build(root, viewport: null, scrollOffsets: _ => (0, 0)), new LayoutSize(100, 100));
        unscrolled.GetPixel(5, 5).Should().Be(Red);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#body-background", section: "3.11.2")]
    public void Body_image_layers_propagate_to_the_canvas()
    {
        var document = HtmlParser.Parse($"""
            <html><body style="margin:8px; background:{Solid} 0 0 / 10px 10px"></body></html>
            """);
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance).LayoutDocument(document, new LayoutSize(100, 100));
        var canvas = new LayoutRect(0, 0, 100, 100);
        var list = new DisplayListBuilder().Build(root, viewport: null, canvasRect: canvas);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 100));

        bmp.GetPixel(2, 2).Should().Be(Red, "the canvas paints the body's image outside the body's margin");
        bmp.GetPixel(95, 95).Should().Be(Red);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#body-background", section: "3.11.2")]
    public void Blended_body_background_paints_once_on_the_canvas_grid()
    {
        // The body's tiles start at the canvas origin, not again at the body's
        // 8px margin, so x=9 is in the blue half of the tile from 0 to 10.
        using var bmp = RenderCanvas($"""
            <html><body style="margin:8px; height:50px; background:{Halves} 0 0 / 10px 10px, #ffffff; background-blend-mode:multiply"></body></html>
            """, 100, 100);

        bmp.GetPixel(9, 20).Should().Be(Blue);
        bmp.GetPixel(2, 20).Should().Be(Red);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#body-background", section: "3.11.2")]
    public void Fixed_body_background_stays_at_the_viewport_on_the_canvas()
    {
        var viewport = new LayoutRect(0, 300, 100, 100);
        var document = HtmlParser.Parse($"""
            <html><body style="margin:0; height:2000px; background:{Solid} 0 0 / 20px 20px no-repeat fixed"></body></html>
            """);
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance).LayoutDocument(document, new LayoutSize(100, 100));
        var list = new DisplayListBuilder().Build(root, viewport, canvasRect: viewport);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, viewport);

        bmp.GetPixel(5, 5).Should().Be(Red);
        bmp.GetPixel(50, 50).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-color", section: "3.2")]
    public void Color_clips_to_the_bottom_layer_clip_box()
    {
        // Three image layers and two clips: the bottom layer repeats the
        // first clip, content-box, so the padding stays unpainted.
        using var bmp = Render("""
            <div style="width:40px; height:40px; padding:10px; background-color:red;
                        background-image:none, none, none; background-clip:content-box, border-box"></div>
            """, 60, 60);

        bmp.GetPixel(5, 5).Should().Be(White);
        bmp.GetPixel(15, 15).Should().Be(Red);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-repeat", section: "3.5")]
    public void Tiles_land_on_device_pixels_at_scale_two()
    {
        var document = HtmlParser.Parse($"""<body style="margin:0"><div style="width:40px; height:10px; background:{Halves} 0 0 / 10px 10px"></div></body>""");
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance).LayoutDocument(document, new LayoutSize(40, 10));
        var list = new DisplayListBuilder().Build(root, styleOverride: null, images: null);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(40, 10), scale: 2);

        // A 10px tile is 20 device pixels: red 0-9, blue 10-19, red again from 20.
        bmp.GetPixel(9, 5).Should().Be(Red);
        bmp.GetPixel(10, 5).Should().Be(Blue);
        bmp.GetPixel(19, 5).Should().Be(Blue);
        bmp.GetPixel(20, 5).Should().Be(Red);
        bmp.GetPixel(79, 5).Should().Be(Blue);
    }

    [TestMethod]
    [Spec("css-break-3", "https://www.w3.org/TR/css-break-3/#break-decoration", section: "5.4")]
    public void Inline_gradient_spans_its_fragments_as_one_slice()
    {
        // The span wraps onto two lines. Sliced, the red-to-blue gradient runs
        // across both fragments: red where the first starts, blue where the last ends.
        var html = """
            <div style="width:70px; font-size:16px; line-height:20px">
              <span style="background:linear-gradient(90deg, red, blue)">aaaa bbbb cccc dddd</span>
            </div>
            """;
        using var bmp = Render(html, 100, 100);

        var firstLine = PaintedRow(bmp, 10);
        var lastY = 10;
        for (var y = 30; y < 100; y += 20)
        {
            if (PaintedRow(bmp, y) is not null)
            {
                lastY = y;
            }
        }

        var lastLine = PaintedRow(bmp, lastY);
        firstLine.Should().NotBeNull("the first fragment paints the gradient");
        lastY.Should().BeGreaterThan(10, "the span wraps");

        var (startR, _, startB, _) = bmp.GetPixel(firstLine!.Value.Left, 10);
        var (endR, _, endB, _) = bmp.GetPixel(lastLine!.Value.Right, lastY);
        var (firstEndR, _, firstEndB, _) = bmp.GetPixel(firstLine.Value.Right, 10);
        startR.Should().BeGreaterThan(startB);
        endB.Should().BeGreaterThan(endR);
        firstEndR.Should().BeGreaterThan(firstEndB, "the first fragment holds only the start of the slice");
    }

    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#repeating-gradients", section: "3.4")]
    public void Repeating_gradient_repeats_its_stop_span()
    {
        using var bmp = Render("""<div style="width:100px; height:10px; background:repeating-linear-gradient(90deg, red 0 10px, blue 10px 20px)"></div>""", 100, 10);

        bmp.GetPixel(5, 5).Should().Be(Red);
        bmp.GetPixel(15, 5).Should().Be(Blue);
        bmp.GetPixel(25, 5).Should().Be(Red);
        bmp.GetPixel(95, 5).Should().Be(Blue);
    }

    [TestMethod]
    [Spec("css-images-4", "https://www.w3.org/TR/css-images-4/#coloring-gradient-line", section: "3.5.1")]
    public void Gradient_interpolates_in_premultiplied_space()
    {
        // Halfway from transparent to red is red at half alpha, not a darker red.
        using var bmp = Render("""<div style="width:101px; height:10px; background:linear-gradient(90deg, transparent, red)"></div>""", 101, 10);

        var (r, g, b, _) = bmp.GetPixel(50, 5);
        r.Should().BeGreaterThan(250);
        g.Should().BeInRange(118, 138);
        b.Should().BeInRange(118, 138);
    }

    [TestMethod]
    [Spec("css-images-4", "https://www.w3.org/TR/css-images-4/#color-transition-hint", section: "3.5.3")]
    public void Transition_hint_moves_the_color_midpoint()
    {
        // With the hint at 20%, the colors are half mixed at x=20 and mostly blue at x=50.
        using var bmp = Render("""<div style="width:100px; height:10px; background:linear-gradient(90deg, red, 20%, blue)"></div>""", 100, 10);

        var (r, _, b, _) = bmp.GetPixel(50, 5);
        b.Should().BeGreaterThan((byte)(r + 60));
        var (mr, _, mb, _) = bmp.GetPixel(20, 5);
        Math.Abs(mr - mb).Should().BeLessThan(30);
    }

    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#linear-gradient-syntax", section: "3.1.1")]
    public void Corner_direction_makes_the_midline_join_the_other_corners()
    {
        // `to top right` on a 200x50 box: the 50% line runs from the top-left
        // to the bottom-right corner, so points just either side of that
        // diagonal sit on either side of the color change.
        using var bmp = Render("""<div style="width:200px; height:50px; background:linear-gradient(to top right, red 50%, blue 50%)"></div>""", 200, 50);

        bmp.GetPixel(100, 30).Should().Be(Red);
        bmp.GetPixel(100, 20).Should().Be(Blue);
    }

    private static (int Left, int Right)? PaintedRow(RenderedBitmap bmp, int y)
    {
        int? left = null;
        var right = -1;
        for (var x = 0; x < bmp.Width; x++)
        {
            var (r, g, b, _) = bmp.GetPixel(x, y);
            if (g < 100 && (r > 150 || b > 150))
            {
                left ??= x;
                right = x;
            }
        }

        return left is { } l ? (l, right) : null;
    }

    /// <summary>
    /// An SVG with only a viewBox has a natural ratio but no natural size, so
    /// background-size: auto contains it in the positioning area.
    /// </summary>
    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#default-sizing", section: "5.3")]
    public void Svg_with_only_a_viewbox_is_contained_in_the_area()
    {
        var image = SvgImage.ParseText("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 20"><rect width="10" height="20" fill="red"/></svg>""", currentColor: null, budget: null);
        var resolver = new Resolver(("tall.svg", image));

        using var bmp = Render("""<div style="width:100px; height:100px; background:url(tall.svg) no-repeat"></div>""", 100, 100, resolver);

        bmp.GetPixel(40, 90).Should().Be(Red, "the 1:2 image is 50px by 100px");
        bmp.GetPixel(60, 50).Should().Be(White);
    }

    /// <summary>
    /// An SVG with a width and a height keeps that natural size.
    /// </summary>
    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#default-sizing", section: "5.3")]
    public void Svg_with_a_width_and_height_keeps_its_natural_size()
    {
        var image = SvgImage.ParseText("""<svg xmlns="http://www.w3.org/2000/svg" width="30" height="20" viewBox="0 0 10 20"><rect width="10" height="20" fill="red"/></svg>""", currentColor: null, budget: null);
        var resolver = new Resolver(("sized.svg", image));

        using var bmp = Render("""<div style="width:100px; height:100px; background:url(sized.svg) no-repeat"></div>""", 100, 100, resolver);

        bmp.GetPixel(15, 10).Should().Be(Red);
        bmp.GetPixel(15, 25).Should().Be(White);
        bmp.GetPixel(35, 10).Should().Be(White);
    }

    /// <summary>
    /// An SVG background rasterizes at the tile's device size, so a 2-unit
    /// image drawn at 100px keeps a sharp edge rather than a scaled blur.
    /// </summary>
    [TestMethod]
    [Spec("css-images-3", "https://www.w3.org/TR/css-images-3/#sizing-terms", section: "5.1")]
    public void Svg_background_rasterizes_at_the_tile_size()
    {
        var image = SvgImage.ParseText("""<svg xmlns="http://www.w3.org/2000/svg" width="2" height="2" viewBox="0 0 2 2"><rect width="1" height="2" fill="red"/></svg>""", currentColor: null, budget: null);
        var resolver = new Resolver(("half.svg", image));

        using var bmp = Render("""<div style="width:100px; height:100px; background:url(half.svg) 0 0 / 100px 100px no-repeat"></div>""", 100, 100, resolver);

        bmp.GetPixel(45, 50).Should().Be(Red);
        bmp.GetPixel(55, 50).Should().Be(White);
    }

    /// <summary>
    /// CSS Break 3 §5.4: a cloned inline box paints its start padding and
    /// border on every line, so the second line's fragment begins with the
    /// left border; a sliced box paints them on the first line only.
    /// </summary>
    [TestMethod]
    [Spec("css-break-3", "https://www.w3.org/TR/css-break-3/#break-decoration", section: "5.4")]
    [DataRow("clone", true)]
    [DataRow("slice", false)]
    public void Cloned_inline_box_paints_its_start_edge_on_every_line(string decoration, bool secondLineHasEdge)
    {
        using var bmp = Render($"""<p style="margin:0; width:80px; font-size:16px; line-height:40px"><span style="background:red; padding:0 10px; border-left:5px solid blue; box-decoration-break:{decoration}">aa bb cc dd ee ff</span></p>""", 100, 120);

        bmp.GetPixel(2, 20).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255), "the first line starts with the left border");
        var secondLine = bmp.GetPixel(2, 60);
        if (secondLineHasEdge)
        {
            secondLine.Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
        }
        else
        {
            secondLine.Should().NotBe(((byte)0, (byte)0, (byte)255, (byte)255));
        }
    }

    private static RenderedBitmap Render(string body, int width, int height, IImageResolver? images = null)
    {
        var document = HtmlParser.Parse($"""<body style="margin:0">{body}</body>""");
        var engine = images is null
            ? new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance)
            : new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance, images);
        var root = engine.LayoutDocument(document, new LayoutSize(width, height));
        var list = new DisplayListBuilder().Build(root, styleOverride: null, images: images);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        return backend.Render(list, new LayoutSize(width, height));
    }

    private static RenderedBitmap RenderCanvas(string html, int width, int height)
    {
        var document = HtmlParser.Parse(html);
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance).LayoutDocument(document, new LayoutSize(width, height));
        var list = new DisplayListBuilder().Build(root, viewport: null, canvasRect: new LayoutRect(0, 0, width, height));
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        return backend.Render(list, new LayoutSize(width, height));
    }

    private static RenderedBitmap RenderViewport(string body, LayoutRect viewport)
    {
        var document = HtmlParser.Parse($"""<body style="margin:0">{body}</body>""");
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance).LayoutDocument(document, new LayoutSize(viewport.Width, viewport.Height));
        var list = new DisplayListBuilder().Build(root, viewport, canvasRect: viewport);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        return backend.Render(list, viewport);
    }

    private static DecodedImage Fill(int width, int height, byte r, byte g, byte b)
        => DecodedImage.CreatePooled(width, height, span =>
        {
            for (var i = 0; i < span.Length; i += 4)
            {
                span[i] = r;
                span[i + 1] = g;
                span[i + 2] = b;
                span[i + 3] = 255;
            }
        });

    private sealed class Resolver((string Url, ImageSource Image) entry) : IImageResolver
    {
        public double DeviceScale { get; init; } = 1;

        public Starling.Css.Values.BackgroundImage? SelectImageSetOption(IReadOnlyList<Starling.Css.Values.ImageSetOption> options)
            => Starling.Css.Values.CssBackground.SelectImageSetOption(options, DeviceScale, type => type.StartsWith("image/png", StringComparison.Ordinal));

        public bool TryResolve(Element element, out ResolvedImage image)
        {
            image = default;
            return false;
        }

        public bool TryResolveUrl(string url, out ImageSource image)
        {
            image = url == entry.Url ? entry.Image : null!;
            return image is not null;
        }
    }
}
