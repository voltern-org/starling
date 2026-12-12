using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Layout.Tree;
using Starling.Paint.DisplayList;
using Starling.Spec;
using Starling.Css.PropertiesValues;

namespace Starling.Paint.Tests;

/// <summary>
/// CSS Backgrounds 3 §3 — paint-side wiring of <c>background-image</c>,
/// <c>background-position</c> and <c>background-size</c>. The McMaster-style
/// sprite-sheet pattern <c>background-image: url(sprite.png);
/// background-position: -60px</c> on a 60×60 box must paint the right slice
/// of the sprite.
/// </summary>
[TestClass]
public sealed class BackgroundImagePaintTests
{
    /// <summary>1320×60 stub: each of 22 sprite slots is 60×60.</summary>
    private static DecodedImage MakeSprite(int width = 1320, int height = 60)
        => DecodedImage.CreatePooled(width, height, span =>
        {
            // Distinct red channel value per 60px column so a wrong slice
            // would be visually distinguishable in golden tests.
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var i = (y * width + x) * 4;
                    span[i] = (byte)((x / 60) * 11 % 256);
                    span[i + 1] = 0;
                    span[i + 2] = 0;
                    span[i + 3] = 255;
                }
            }
        });

    private sealed class StubResolver : IImageResolver
    {
        public string? Url { get; init; }
        public DecodedImage? Image { get; init; }

        public bool TryResolve(Starling.Dom.Element element, out ResolvedImage image)
        {
            image = default;
            return false;
        }

        public bool TryResolveUrl(string url, out ImageSource image)
        {
            if (url == Url && Image is not null)
            {
                image = Image;
                return true;
            }
            image = null!;
            return false;
        }
    }

    private static (Starling.Layout.Box.BlockBox Root, Starling.Paint.DisplayList.DisplayList List, DecodedImage Sprite) Build(string html, IImageResolver resolver, Size viewport)
    {
        var document = HtmlParser.Parse(html);
        var style = new StyleEngine(new CustomPropertyRegistry());
        var engine = new LayoutEngine(style, DefaultTextMeasurer.Instance, resolver);
        var root = engine.LayoutDocument(document, viewport);
        var list = new DisplayListBuilder().Build(root, styleOverride: null, images: resolver);
        return (root, list, (resolver as StubResolver)?.Image!);
    }

    [TestMethod]
    public void Background_image_with_negative_position_paints_the_second_slice()
    {
        using var sprite = MakeSprite();
        var resolver = new StubResolver { Url = "sprite.png", Image = sprite };

        // 60×60 box over a 1320×60 sprite: -60px shows the slot at x=60..120,
        // whose red channel is 11.
        var (_, list, _) = Build("""
            <body style="margin:0">
              <div style="width:60px; height:60px;
                          background-image: url(sprite.png);
                          background-position: -60px 0;
                          background-repeat: no-repeat"></div>
            </body>
            """, resolver, new Size(800, 600));
        using var bmp = Render(list, 100, 80);

        bmp.GetPixel(1, 1).Should().Be(((byte)11, (byte)0, (byte)0, (byte)255));
        bmp.GetPixel(58, 58).Should().Be(((byte)11, (byte)0, (byte)0, (byte)255));
        bmp.GetPixel(62, 30).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "the box clips the sprite");
    }

    [TestMethod]
    public void Background_image_position_zero_paints_top_left_slice()
    {
        using var sprite = MakeSprite();
        var resolver = new StubResolver { Url = "sprite.png", Image = sprite };

        var (_, list, _) = Build("""
            <body style="margin:0">
              <div style="width:60px; height:60px;
                          background-image: url(sprite.png);
                          background-position: 0 0"></div>
            </body>
            """, resolver, new Size(800, 600));
        using var bmp = Render(list, 100, 80);

        bmp.GetPixel(30, 30).Should().Be(((byte)0, (byte)0, (byte)0, (byte)255));
        bmp.GetPixel(62, 30).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "the box clips the sprite");
    }

    [TestMethod]
    public void No_background_image_emits_no_background_layer_for_plain_box()
    {
        using var sprite = MakeSprite();
        var resolver = new StubResolver { Url = "sprite.png", Image = sprite };

        var (_, list, _) = Build("""
            <body style="margin:0">
              <div style="width:60px; height:60px"></div>
            </body>
            """, resolver, new Size(800, 600));

        list.Items.OfType<DrawBackgroundLayer>().Should().BeEmpty();
    }

    [TestMethod]
    public void Unresolved_url_does_not_emit_a_background_layer()
    {
        // Stub returns false for any url — DisplayListBuilder must skip the
        // background-image emission rather than throwing.
        var resolver = new StubResolver { Url = null, Image = null };

        var (_, list, _) = Build("""
            <body style="margin:0">
              <div style="width:60px; height:60px;
                          background-image: url(missing.png)"></div>
            </body>
            """, resolver, new Size(800, 600));

        list.Items.OfType<DrawBackgroundLayer>().Should().BeEmpty();
    }

    private static RenderedBitmap Render(Starling.Paint.DisplayList.DisplayList list, int width, int height)
    {
        using var backend = new Starling.Paint.Backend.VelloBackend(FontResolver.Default, webFonts: null);
        return backend.Render(list, new Size(width, height));
    }

    // ---- background-blend-mode (Compositing and Blending 1 §3.4.3) ----
    //
    // Expected pixels come from the spec's blend functions for a top layer of
    // rgb(200, 100, 50) over rgb(100, 150, 200), rounded to bytes.

    private const string BackgroundBlendModeUrl = "https://www.w3.org/TR/compositing-1/#background-blend-mode";
    private const string TopLayer = "linear-gradient(#c86432,#c86432)";
    private const string BottomLayer = "linear-gradient(#6496c8,#6496c8)";

    private static RenderedBitmap PaintPage(string html)
    {
        var document = HtmlParser.Parse(html);
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance)
            .LayoutDocument(document, new Size(200, 100));
        return new Painter().PaintCpuViewport(root, new Rect(0, 0, 200, 100), 1f);
    }

    private static void PixelShouldBeNear(RenderedBitmap bmp, int x, int y, int r, int g, int b, string because)
    {
        var i = ((y * bmp.Width) + x) * 4;
        ((int)bmp.Rgba[i]).Should().BeInRange(r - 2, r + 2, because);
        ((int)bmp.Rgba[i + 1]).Should().BeInRange(g - 2, g + 2, because);
        ((int)bmp.Rgba[i + 2]).Should().BeInRange(b - 2, b + 2, because);
    }

    [TestMethod]
    [Spec("compositing-1", BackgroundBlendModeUrl, section: "3.4.3")]
    [DataRow("normal", 200, 100, 50)]
    [DataRow("multiply", 78, 59, 39)]
    [DataRow("screen", 222, 191, 211)]
    [DataRow("overlay", 157, 127, 167)]
    [DataRow("darken", 100, 100, 50)]
    [DataRow("lighten", 200, 150, 200)]
    [DataRow("color-dodge", 255, 247, 249)]
    [DataRow("color-burn", 57, 0, 0)]
    [DataRow("hard-light", 188, 118, 78)]
    [DataRow("soft-light", 134, 137, 174)]
    [DataRow("difference", 100, 50, 150)]
    [DataRow("exclusion", 143, 132, 172)]
    [DataRow("hue", 191, 124, 91)]
    [DataRow("saturation", 80, 155, 230)]
    [DataRow("color", 216, 116, 66)]
    [DataRow("luminosity", 84, 134, 184)]
    public void Background_blend_mode_blends_a_layer_with_the_layer_below(string mode, int r, int g, int b)
    {
        using var bmp = PaintPage(
            $"<body style='margin:0'><div style='width:40px;height:20px;background:{TopLayer},{BottomLayer};background-blend-mode:{mode}'></div></body>");

        PixelShouldBeNear(bmp, 20, 10, r, g, b, $"background-blend-mode:{mode} blends the top layer with the bottom layer");
    }

    [TestMethod]
    [Spec("compositing-1", BackgroundBlendModeUrl, section: "3.4.3")]
    [DataRow("multiply", 78, 59, 39)]
    [DataRow("screen", 222, 191, 211)]
    [DataRow("difference", 100, 50, 150)]
    public void Background_blend_mode_blends_the_bottom_layer_with_the_background_color(string mode, int r, int g, int b)
    {
        using var bmp = PaintPage(
            $"<body style='margin:0'><div style='width:40px;height:20px;background-image:{TopLayer};background-color:#6496c8;background-blend-mode:{mode}'></div></body>");

        PixelShouldBeNear(bmp, 20, 10, r, g, b, $"the {mode} layer blends with the background color");
    }

    [TestMethod]
    [Spec("compositing-1", BackgroundBlendModeUrl, section: "3.4.3")]
    public void The_body_background_color_promoted_to_the_canvas_still_blends()
    {
        using var bmp = PaintPage(
            $"<body style='margin:0;height:20px;background:{TopLayer} #6496c8;background-blend-mode:multiply'></body>");

        PixelShouldBeNear(bmp, 20, 10, 78, 59, 39, "the body's layer multiplies with the body's color");
        PixelShouldBeNear(bmp, 20, 50, 78, 59, 39, "the canvas paints the body's whole background, its image tiled below the body");
    }

    [TestMethod]
    [Spec("compositing-1", BackgroundBlendModeUrl, section: "3.4.3")]
    public void Background_blend_mode_from_a_custom_property_paints()
    {
        using var bmp = PaintPage(
            $"<body style='margin:0'><div style='--m:multiply;width:40px;height:20px;background:{TopLayer},{BottomLayer};background-blend-mode:var(--m)'></div></body>");

        PixelShouldBeNear(bmp, 20, 10, 78, 59, 39, "the var() value multiplies the layers");
    }

    [TestMethod]
    [Spec("compositing-1", BackgroundBlendModeUrl, section: "3.4.3")]
    public void Background_layers_do_not_blend_with_content_behind_the_element()
    {
        using var bmp = PaintPage(
            $"<body style='margin:0;background:#6496c8'><div style='width:40px;height:20px;background-image:{TopLayer};background-blend-mode:multiply'></div></body>");

        PixelShouldBeNear(bmp, 20, 10, 200, 100, 50, "the background is an isolated group, so the page does not show through the blend");
    }

    [TestMethod]
    [Spec("compositing-1", BackgroundBlendModeUrl, section: "3.4.3")]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#layering", section: "2.2")]
    public void A_short_blend_mode_list_repeats_across_the_layers()
    {
        // Three layers, two modes: the list repeats, so the bottom layer is
        // normal and the middle white layer takes the difference with it.
        // Clamping to the last mode would also take the bottom layer's
        // difference with the color, giving rgb(155, 205, 105).
        using var bmp = PaintPage(
            "<body style='margin:0'><div style='width:40px;height:20px;"
            + $"background-image:linear-gradient(transparent,transparent),linear-gradient(#fff,#fff),{TopLayer};"
            + "background-color:#6496c8;background-blend-mode:normal,difference'></div></body>");

        PixelShouldBeNear(bmp, 20, 10, 55, 155, 205, "white minus the bottom layer");
    }
}
