// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.Values;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Spec;
using Starling.Css.PropertiesValues;
using LayoutSize = Starling.Layout.Size;

namespace Starling.Paint.Tests;

/// <summary>
/// CSS Backgrounds 3 §3.8 — pixel and display-list coverage for
/// <c>background-clip: text</c>. The background (gradient or solid color) must
/// be clipped to the element's glyph shapes: the glyphs show the background,
/// the rest of the box stays transparent. This is the angular.dev gradient-text
/// regression (it used to paint a solid bar over the whole box).
/// </summary>
[TestClass]
public sealed class BackgroundClipTextPaintTests
{
    private static DisplayList.DisplayList BuildList(string html, LayoutSize viewport)
    {
        var document = HtmlParser.Parse(html);
        var style = new StyleEngine(new CustomPropertyRegistry());
        var engine = new LayoutEngine(style, DefaultTextMeasurer.Instance);
        var root = engine.LayoutDocument(document, viewport);
        return new DisplayListBuilder().Build(root);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-clip", section: "3.8")]
    public void Text_clip_gradient_emits_clip_item_not_full_box_gradient()
    {
        var dl = BuildList("""
            <body style="margin:0">
              <h1 style="font-size:40px; background-image: linear-gradient(90deg, red, blue);
                         background-clip: text; color: transparent">HELLO</h1>
            </body>
            """, new LayoutSize(800, 200));

        // The gradient layer paints only inside a mask of the element's glyphs.
        var items = dl.Items.ToList();
        var push = items.FindIndex(i => i is PushMask { Source: MaskSource.Glyphs });
        push.Should().BeGreaterThanOrEqualTo(0, "background-clip: text must mask the background by the glyphs");
        ((MaskSource.Glyphs)((PushMask)items[push]).Source).Runs.Should().NotBeEmpty("the mask must carry the element's glyph runs");
        var pop = items.FindIndex(push, i => i is PopMask);
        items.FindIndex(i => i is DrawBackgroundLayer).Should().BeInRange(push + 1, pop - 1,
            "the gradient must not also fill the whole box outside the glyph mask");
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-clip", section: "3.8")]
    public void Solid_color_text_clip_emits_clip_item()
    {
        var dl = BuildList("""
            <body style="margin:0">
              <h1 style="font-size:40px; background-color: #ff00ff;
                         background-clip: text; color: transparent">PINK</h1>
            </body>
            """, new LayoutSize(800, 200));

        var items = dl.Items.ToList();
        var push = items.FindIndex(i => i is PushMask { Source: MaskSource.Glyphs });
        push.Should().BeGreaterThanOrEqualTo(0, "a solid color background-clip: text must be masked by the glyphs");
        items[push + 1].Should().BeOfType<FillRect>().Which.Color.Should().Be(new CssColor(255, 0, 255));
        items[push + 2].Should().BeOfType<PopMask>();
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-clip", section: "3.8")]
    public void Gradient_clipped_text_paints_glyphs_and_leaves_corners_transparent()
    {
        // End-to-end through the real Vello painter: the gradient must show
        // up where the glyphs are, and the box corners must stay white (the
        // page background), proving the gradient did not fill the whole box.
        var painter = new Painter();
        var document = HtmlParser.Parse("""
            <body style="margin:0; background:#ffffff">
              <h1 style="font-size:80px; font-weight:700; margin:0;
                         background-image: linear-gradient(90deg, #ff0000, #0000ff);
                         background-clip: text; color: transparent">WWWWW</h1>
            </body>
            """);
        using var image = painter.RenderDocument(document, new LayoutSize(600, 200));

        // Glyphs cover the upper-left band; require coloured (non-white) pixels.
        BitmapPixels.CountNonWhite(image)
            .Should().BeGreaterThan(200, "the gradient must paint inside the glyph shapes");

        // Red pixels prove the gradient (left = red) shows through the glyphs,
        // not a uniform bar or solid text colour.
        BitmapPixels.Count(image, (r, g, b, a) => a > 200 && r > 150 && g < 100 && b < 100)
            .Should().BeGreaterThan(20, "the left of the red→blue gradient must show inside the glyphs");

        // The bottom-right corner sits well below the single line of text, so it
        // must remain the white page background — the gradient did not fill the
        // box.
        var (cr, cg, cb, _) = image.GetPixel(image.Width - 3, image.Height - 3);
        ((int)cr).Should().BeGreaterThan(245);
        ((int)cg).Should().BeGreaterThan(245);
        ((int)cb).Should().BeGreaterThan(245);
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-clip", section: "3.8")]
    public void Text_clip_layer_keeps_its_size_position_and_repeat()
    {
        var dl = BuildList("""
            <body style="margin:0">
              <div style="width:200px; height:60px; font-size:40px; color:transparent;
                          background: linear-gradient(red, blue) 10px 5px / 30px 20px repeat-x;
                          background-clip: text">AB</div>
            </body>
            """, new LayoutSize(400, 100));

        var items = dl.Items.ToList();
        var push = items.FindIndex(i => i is PushMask { Source: MaskSource.Glyphs });
        push.Should().BeGreaterThanOrEqualTo(0);
        var layer = items[push + 1].Should().BeOfType<DrawBackgroundLayer>().Subject;
        layer.PaintingArea.Width.Should().Be(200, "a text-clipped layer repeats across the border box");
        layer.Tiling.X.Origin.Should().Be(10);
        layer.Tiling.X.Size.Should().Be(30);
        layer.Tiling.X.Repeats.Should().BeTrue();
        layer.Tiling.Y.Origin.Should().Be(5);
        layer.Tiling.Y.Size.Should().Be(20);
        layer.Tiling.Y.Repeats.Should().BeFalse();
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-clip", section: "3.8")]
    public void Only_text_clipped_layers_are_masked_by_the_glyphs()
    {
        var dl = BuildList("""
            <body style="margin:0">
              <div style="width:200px; height:60px; font-size:40px;
                          background: linear-gradient(red, red), linear-gradient(blue, blue);
                          background-clip: text, border-box">AB</div>
            </body>
            """, new LayoutSize(400, 100));

        var items = dl.Items.ToList();
        var push = items.FindIndex(i => i is PushMask { Source: MaskSource.Glyphs });
        var pop = items.FindIndex(push, i => i is PopMask);
        var layers = items.Select((item, index) => (item, index)).Where(p => p.item is DrawBackgroundLayer).Select(p => p.index).ToList();
        layers.Should().HaveCount(2);
        layers[0].Should().BeLessThan(push, "the bottom border-box layer paints unmasked first");
        layers[1].Should().BeInRange(push + 1, pop - 1, "the top layer is clipped to the text");
    }

    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-clip", section: "3.8")]
    public void Inline_box_text_clip_masks_its_background_by_its_glyphs()
    {
        var dl = BuildList("""
            <body style="margin:0; font-size:40px">
              <span style="background: linear-gradient(red, blue); background-clip: text; color: transparent">HI</span>
            </body>
            """, new LayoutSize(400, 100));

        var mask = dl.Items.OfType<PushMask>().Should().ContainSingle(m => m.Source is MaskSource.Glyphs).Subject;
        ((MaskSource.Glyphs)mask.Source).Runs.Should().NotBeEmpty();
        var items = dl.Items.ToList();
        items[items.IndexOf(mask) + 1].Should().BeOfType<DrawBackgroundLayer>();
    }

    /// <summary>
    /// A tiled stripe layer clipped to text shows only where a glyph covers an
    /// opaque stripe: red appears in the left half of some 20px tiles and
    /// never in the transparent right half, on a block and on an inline box.
    /// </summary>
    [TestMethod]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-clip", section: "3.8")]
    [DataRow("div")]
    [DataRow("span")]
    public void Tiled_text_clip_layer_paints_its_tiles_inside_the_glyphs(string tag)
    {
        var document = HtmlParser.Parse($"""
            <body style="margin:0">
              <{tag} style="font-size:80px; line-height:100px; color:transparent;
                          background: linear-gradient(90deg, red 50%, transparent 50%) 0 0 / 20px 100% repeat-x;
                          background-clip: text">MMMMMM</{tag}>
            </body>
            """);
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance).LayoutDocument(document, new LayoutSize(600, 120));
        var list = new DisplayListBuilder().Build(root);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(600, 120));

        var redInStripe = 0;
        var redInGap = 0;
        for (var y = 0; y < 120; y++)
        {
            for (var x = 0; x < 600; x++)
            {
                var (r, g, b, _) = bmp.GetPixel(x, y);
                if (r < 200 || g > 60 || b > 60)
                {
                    continue;
                }

                var local = x % 20;
                if (local is >= 1 and <= 8)
                {
                    redInStripe++;
                }
                else if (local is >= 11 and <= 18)
                {
                    redInGap++;
                }
            }
        }

        redInStripe.Should().BeGreaterThan(100, "the glyphs show the opaque stripes");
        redInGap.Should().Be(0, "the transparent half of each tile paints nothing");
    }
}
