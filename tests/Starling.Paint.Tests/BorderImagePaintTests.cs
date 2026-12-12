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
using LayoutSize = Starling.Layout.Size;

namespace Starling.Paint.Tests;

/// <summary>
/// <see href="https://www.w3.org/TR/css-backgrounds-3/#border-images">CSS Backgrounds 3 §6</see>:
/// border images sliced into nine regions, scaled and tiled into the border
/// image area, asserted on painted pixels.
/// </summary>
[TestClass]
public sealed class BorderImagePaintTests
{
    private static readonly (byte, byte, byte, byte) White = (255, 255, 255, 255);
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Green = (0, 255, 0, 255);

    // The nine 10px cells of the 30x30 test image.
    private static readonly (byte, byte, byte, byte) TopLeft = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) TopA = (0, 255, 0, 255);
    private static readonly (byte, byte, byte, byte) TopB = (255, 128, 0, 255);
    private static readonly (byte, byte, byte, byte) TopRight = (0, 0, 255, 255);
    private static readonly (byte, byte, byte, byte) Left = (255, 255, 0, 255);
    private static readonly (byte, byte, byte, byte) Middle = (255, 0, 255, 255);
    private static readonly (byte, byte, byte, byte) Right = (0, 255, 255, 255);
    private static readonly (byte, byte, byte, byte) BottomLeft = (128, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Bottom = (0, 128, 0, 255);
    private static readonly (byte, byte, byte, byte) BottomRight = (0, 0, 128, 255);

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#border-image-process", section: "6.6")]
    public void Raster_slices_scale_into_the_nine_regions_and_replace_the_border()
    {
        using var grid = Grid();
        using var bmp = Render("""<div style="width:60px; height:60px; border:20px solid #808080; border-image:url(grid.png) 10"></div>""", 100, 100, grid);

        bmp.GetPixel(5, 5).Should().Be(TopLeft);
        bmp.GetPixel(95, 5).Should().Be(TopRight);
        bmp.GetPixel(5, 50).Should().Be(Left);
        bmp.GetPixel(95, 50).Should().Be(Right);
        bmp.GetPixel(5, 95).Should().Be(BottomLeft);
        bmp.GetPixel(50, 95).Should().Be(Bottom);
        bmp.GetPixel(95, 95).Should().Be(BottomRight);
        bmp.GetPixel(50, 50).Should().Be(White, "the middle slice paints only with fill");
        BitmapPixels.CountExact(bmp, 0x80, 0x80, 0x80).Should().Be(0, "a loaded border image replaces the border");
    }

    /// <summary>
    /// A 3 x 3 SVG whose top middle cell splits into two colours at x 1.5. A
    /// raster of it at its natural size has no pixel for the split, so the
    /// stretched edge shows it only when the slice draws from the vector.
    /// </summary>
    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#border-image-process", section: "6.6")]
    public void Svg_slices_draw_at_the_size_of_their_region()
    {
        var svg = SvgImage.ParseText("""
            <svg xmlns="http://www.w3.org/2000/svg" width="3" height="3" viewBox="0 0 6 6" shape-rendering="crispEdges">
              <rect width="6" height="6" fill="#ffff00"/>
              <rect x="2" width="1" height="2" fill="#00ff00"/>
              <rect x="3" width="1" height="2" fill="#ff8000"/>
            </svg>
            """, currentColor: null, budget: null);
        using var bmp = Render("""<div style="width:60px; height:60px; border:20px solid; border-image:url(grid.png) 1 stretch"></div>""", 100, 100, svg);

        bmp.GetPixel(48, 10).Should().Be(TopA);
        bmp.GetPixel(52, 10).Should().Be(TopB);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#border-image-source", section: "6.2")]
    public void Border_paints_while_the_image_is_not_available()
    {
        using var grid = Grid();
        using var bmp = Render("""<div style="width:60px; height:60px; border:20px solid #808080; border-image:url(missing.png) 10"></div>""", 100, 100, grid);

        bmp.GetPixel(5, 50).Should().Be(((byte)0x80, (byte)0x80, (byte)0x80, (byte)255));
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#border-image-slice", section: "6.3")]
    public void Fill_paints_the_middle_slice()
    {
        using var grid = Grid();
        using var bmp = Render("""<div style="width:60px; height:60px; border:20px solid; border-image:url(grid.png) 10 fill"></div>""", 100, 100, grid);

        bmp.GetPixel(50, 50).Should().Be(Middle);
    }

    // The top edge region spans x 20 to 90. Its slice scales to a 20px tile
    // whose left half is TopA and right half TopB. Stretch draws one 70px
    // tile; repeat centres 20px tiles on x 55; round fits four 17.5px tiles;
    // space places three tiles with 2.5px gaps.
    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#border-image-repeat", section: "6.5")]
    [DataRow("stretch", 22, "A", 32, "A", 80, "B")]
    [DataRow("repeat", 22, "B", 32, "A", 60, "B")]
    [DataRow("round", 22, "A", 32, "B", 60, "A")]
    [DataRow("space", 21, "-", 27, "A", 44, "-")]
    public void Edge_slices_tile_by_the_repeat_mode(string repeat, int x1, string c1, int x2, string c2, int x3, string c3)
    {
        using var grid = Grid();
        using var bmp = Render($"""<div style="width:70px; height:60px; border:20px solid; border-image:url(grid.png) 10 {repeat}"></div>""", 120, 100, grid);

        bmp.GetPixel(x1, 10).Should().Be(Expected(c1), $"{repeat} at x={x1}");
        bmp.GetPixel(x2, 10).Should().Be(Expected(c2), $"{repeat} at x={x2}");
        bmp.GetPixel(x3, 10).Should().Be(Expected(c3), $"{repeat} at x={x3}");
        bmp.GetPixel(5, 5).Should().Be(TopLeft, "corners never tile");

        static (byte, byte, byte, byte) Expected(string code) => code switch
        {
            "A" => TopA,
            "B" => TopB,
            _ => White,
        };
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#border-image-repeat", section: "6.5")]
    public void Space_centres_whole_tiles_with_equal_gaps()
    {
        // Two 20px tiles in 54px leave three gaps of 4.67px: tiles at 24.7 and 49.3.
        using var grid = Grid();
        using var bmp = Render("""<div style="width:54px; height:60px; border:20px solid; border-image:url(grid.png) 10 space"></div>""", 100, 100, grid);

        bmp.GetPixel(40, 10).Should().Be(TopB);
        bmp.GetPixel(55, 10).Should().Be(TopA);
        bmp.GetPixel(65, 10).Should().Be(TopB);
        bmp.GetPixel(72, 10).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#border-image", section: "6.7")]
    public void Gradient_border_image_paints_only_the_border_region()
    {
        using var bmp = Render("""<div style="width:60px; height:40px; border:4px solid; background:#00ff00; border-image:linear-gradient(90deg, red, blue) 1"></div>""", 100, 60);

        var left = bmp.GetPixel(1, 24);
        left.Item1.Should().BeGreaterThan(240);
        left.Item3.Should().BeLessThan(15);
        var right = bmp.GetPixel(66, 24);
        right.Item1.Should().BeLessThan(15);
        right.Item3.Should().BeGreaterThan(240);
        var top = bmp.GetPixel(34, 1);
        top.Item1.Should().BeInRange(110, 145);
        top.Item2.Should().Be(0);
        top.Item3.Should().BeInRange(110, 145);
        bmp.GetPixel(34, 24).Should().Be(Green, "the gradient does not fill the box");
        bmp.GetPixel(80, 24).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#border-image-width", section: "6.4")]
    public void Border_style_none_leaves_no_border_image()
    {
        using var bmp = Render("""<div style="width:60px; height:40px; border:4px none; background:#00ff00; border-image:linear-gradient(red, red) 1"></div>""", 100, 60);

        BitmapPixels.CountExact(bmp, 255, 0, 0).Should().Be(0);
        bmp.GetPixel(1, 1).Should().Be(Green, "with no border the box starts at the origin");
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#border-image-outset", section: "6.4")]
    public void Outset_extends_the_image_beyond_the_border_box_and_radius_does_not_clip_it()
    {
        // Border box 20 to 80; a 10px outset moves the image area to 10 to 90.
        using var bmp = Render("""<div style="margin:20px; width:40px; height:40px; border:10px solid; border-radius:20px; border-image:linear-gradient(red, red) 1 / 1 / 10px"></div>""", 100, 100);

        bmp.GetPixel(12, 50).Should().Be(Red);
        bmp.GetPixel(87, 50).Should().Be(Red);
        bmp.GetPixel(50, 12).Should().Be(Red);
        bmp.GetPixel(11, 11).Should().Be(Red, "border-radius does not clip a border image");
        bmp.GetPixel(5, 50).Should().Be(White);
        bmp.GetPixel(50, 50).Should().Be(White);
    }

    [TestMethod]
    [Spec("css-break-3", "https://www.w3.org/TR/css-break-3/#break-decoration", section: "5.4")]
    public void Inline_box_border_image_slices_across_its_line_fragments()
    {
        // Two fragments: the first has the start edge, the second the end edge.
        using var bmp = Render("""
            <div style="width:60px; padding:10px; font:16px/30px sans-serif; color:transparent">
            <span style="border:4px solid #808080; border-image:linear-gradient(90deg, red, blue) 1">aaaa bbbb</span>
            </div>
            """, 100, 100);

        BitmapPixels.CountExact(bmp, 0x80, 0x80, 0x80).Should().Be(0, "the border image replaces the border");
        var firstLeft = FirstStrongColumn(bmp, 10 + 15, maxX: 20);
        firstLeft.Should().BeInRange(9, 11, "the first fragment draws the start edge at the content edge");
        var secondLeft = FirstStrongColumn(bmp, 10 + 30 + 15, maxX: 20);
        secondLeft.Should().Be(-1, "the second fragment has no start edge");
        var top = bmp.GetPixel(12, 10 + 30 + 7 - 4 + 1);
        top.Item3.Should().BeGreaterThan(top.Item1, "the second fragment shows the right part of the joined gradient");
    }

    // The first column before maxX in row y whose pixel is strongly colored, or -1.
    private static int FirstStrongColumn(RenderedBitmap bmp, int y, int maxX)
    {
        for (var x = 0; x < maxX; x++)
        {
            var p = bmp.GetPixel(x, y);
            if (p.Item1 + p.Item3 > 200 && p.Item2 < 60)
            {
                return x;
            }
        }

        return -1;
    }

    private static DecodedImage Grid()
    {
        (byte, byte, byte, byte)[,] cells =
        {
            { TopLeft, TopA, TopRight },
            { Left, Middle, Right },
            { BottomLeft, Bottom, BottomRight },
        };
        return DecodedImage.CreatePooled(30, 30, span =>
        {
            for (var y = 0; y < 30; y++)
            {
                for (var x = 0; x < 30; x++)
                {
                    var color = cells[y / 10, x / 10];
                    if (y < 10 && x is >= 15 and < 20)
                    {
                        color = TopB;
                    }

                    var i = ((y * 30) + x) * 4;
                    span[i] = color.Item1;
                    span[i + 1] = color.Item2;
                    span[i + 2] = color.Item3;
                    span[i + 3] = color.Item4;
                }
            }
        });
    }

    private static RenderedBitmap Render(string body, int width, int height, ImageSource? grid = null)
    {
        var document = HtmlParser.Parse($"""<body style="margin:0">{body}</body>""");
        IImageResolver? images = grid is null ? null : new Resolver(grid);
        var engine = images is null
            ? new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance)
            : new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance, images);
        var root = engine.LayoutDocument(document, new LayoutSize(width, height));
        var list = new DisplayListBuilder().Build(root, styleOverride: null, images: images);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        return backend.Render(list, new LayoutSize(width, height));
    }

    private sealed class Resolver(ImageSource grid) : IImageResolver
    {
        public bool TryResolve(Element element, out ResolvedImage image)
        {
            image = default;
            return false;
        }

        public bool TryResolveUrl(string url, out ImageSource image)
        {
            image = url == "grid.png" ? grid : null!;
            return image is not null;
        }
    }
}
