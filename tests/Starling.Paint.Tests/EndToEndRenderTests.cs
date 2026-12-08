using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Html;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Spec;
using LayoutRect = Starling.Layout.Rect;
using LayoutSize = Starling.Layout.Size;

namespace Starling.Paint.Tests;

[TestClass]
public sealed class EndToEndRenderTests
{
    [TestMethod]
    public void Rendering_a_paragraph_produces_an_image_of_requested_size()
    {
        var painter = new Painter();
        var document = HtmlParser.Parse("<body><p>Hello, world.</p></body>");
        using var image = painter.RenderDocument(document, new LayoutSize(640, 480));

        image.Width.Should().Be(640);
        image.Height.Should().Be(480);
    }

    [TestMethod]
    public void Rendered_paragraph_leaves_visible_pixels()
    {
        var painter = new Painter();
        var document = HtmlParser.Parse("<body><p>visible</p></body>");
        using var image = painter.RenderDocument(document, new LayoutSize(400, 200));

        BitmapPixels.CountNonWhite(image).Should().BeGreaterThan(0);
    }

    [TestMethod]
    public void Background_color_fills_pixels()
    {
        var painter = new Painter();
        var document = HtmlParser.Parse(
            "<body><div style=\"background-color: #008000; height: 50px\"></div></body>");
        using var image = painter.RenderDocument(document, new LayoutSize(200, 100));

        BitmapPixels.CountExact(image, 0, 128, 0).Should().BeGreaterThan(100);
    }

    [TestMethod]
    [Spec("css-variables-1", "https://www.w3.org/TR/css-variables-1/#using-variables", section: "3")]
    [Spec("css-text-decor-3", "https://www.w3.org/TR/css-text-decor-3/#text-shadow-property", section: "4")]
    [DataRow("--o:100px;text-shadow:var(--o) 0 0 #f00", DisplayName = "var() offset")]
    [DataRow("--s:100px 0 0 #f00;text-shadow:var(--s)", DisplayName = "whole value from var()")]
    public void Text_shadow_written_with_var_paints_the_literal_shadow(string style)
    {
        static int RedRightOf100(RenderedBitmap image)
        {
            var count = 0;
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 100; x < image.Width; x++)
                {
                    var (r, g, b, _) = image.GetPixel(x, y);
                    if (r > 200 && g < 80 && b < 80)
                    {
                        count++;
                    }
                }
            }

            return count;
        }

        const string Page = "<body style=\"margin:0;font:20px/30px 'Open Sans'\"><div style=\"margin-left:10px;width:300px;color:#000;{0}\">IIII</div></body>";
        var painter = new Painter();
        using var literal = painter.RenderDocument(HtmlParser.Parse(string.Format(Page, "text-shadow:100px 0 0 #f00")), new LayoutSize(400, 40));
        using var withVar = painter.RenderDocument(HtmlParser.Parse(string.Format(Page, style)), new LayoutSize(400, 40));

        var expected = RedRightOf100(literal);
        expected.Should().BeGreaterThan(50);
        RedRightOf100(withVar).Should().Be(expected);
    }

    // Bundled Open Sans: hhea ascent 2189 and descent 600 per 2048. At 32px the
    // normal line is round(34.20) + round(9.38) = 43 and the baseline sits
    // 34 + (80 - 43) / 2 = 52.5 below the line top. At 13px: 14 + 4 = 18 and
    // 14 + (30 - 18) / 2 = 20. The glyph H ends on the baseline.
    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#leading", section: "10.8.1")]
    [DataRow("font:32px/80px 'Open Sans';color:#000", 52.5, DisplayName = "text, 32px in an 80px line")]
    [DataRow("font:13px/30px 'Open Sans';color:#000", 20d, DisplayName = "text, 13px in a 30px line")]
    [DataRow("font:32px/80px 'Open Sans';color:transparent;text-shadow:0 0 0 #000", 52.5, DisplayName = "sharp text-shadow")]
    [DataRow("font:32px/80px 'Open Sans';color:transparent;background:#000;background-clip:text", 52.5, DisplayName = "background-clip: text")]
    public void Glyphs_paint_on_the_layout_baseline(string style, double baseline)
    {
        var painter = new Painter();
        var document = HtmlParser.Parse($"<body style=\"margin:0\"><div style=\"{style}\">H</div></body>");
        using var image = painter.RenderDocument(document, new LayoutSize(100, 100));

        var inkBottom = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var i = (y * image.Width + x) * 4;
                if (image.Rgba[i] < 250 || image.Rgba[i + 1] < 250 || image.Rgba[i + 2] < 250)
                {
                    inkBottom = y + 1;
                }
            }
        }

        inkBottom.Should().BeCloseTo((int)Math.Ceiling(baseline), 1, "the glyph's bottom edge is on the baseline");
    }

    [TestMethod]
    public void Different_font_families_produce_different_rasters()
    {
        // monospace and sans-serif have visibly different metrics — a string
        // long enough to wrap or measurably shift glyph widths should produce
        // distinct pixel buffers. If the painter ignored font-family the two
        // renders would be byte-identical.
        var painter = new Painter();
        const string text = "The quick brown fox jumps over the lazy dog";
        var sans = HtmlParser.Parse(
            $"<body><p style=\"font-family: sans-serif\">{text}</p></body>");
        var mono = HtmlParser.Parse(
            $"<body><p style=\"font-family: monospace\">{text}</p></body>");

        using var sansImg = painter.RenderDocument(sans, new LayoutSize(400, 200));
        using var monoImg = painter.RenderDocument(mono, new LayoutSize(400, 200));

        BitmapPixels.PixelsEqual(sansImg, monoImg).Should().BeFalse(
            "rendering the same text with sans-serif and monospace should differ at the pixel level");
    }

    [TestMethod]
    [Spec("css-fonts-4", "https://www.w3.org/TR/css-fonts-4/#font-matching-algorithm", section: "5")]
    [DataRow("日本語", "中文字", DisplayName = "CJK ideographs")]
    [DataRow("هذا", "دون", DisplayName = "Arabic letters")]
    public void Glyphs_missing_from_the_font_fall_back_to_a_system_font(string first, string second)
    {
        // Mac Catalyst has fonts for both scripts even when SixLabors reports no system families.
        if (!OperatingSystem.IsMacCatalyst() && (!HostHasFontCovering(first[0]) || !HostHasFontCovering(second[0])))
        {
            Assert.Inconclusive("no installed font covers this script on this host");
            return;
        }

        var painter = new Painter();
        using var firstImage = painter.RenderDocument(
            HtmlParser.Parse($"<body><p style=\"font-family:'Open Sans'\">{first}</p></body>"), new LayoutSize(200, 60));
        using var secondImage = painter.RenderDocument(
            HtmlParser.Parse($"<body><p style=\"font-family:'Open Sans'\">{second}</p></body>"), new LayoutSize(200, 60));

        BitmapPixels.PixelsEqual(firstImage, secondImage).Should().BeFalse(
            "different words of equal length must paint distinct glyphs");
    }

    [TestMethod]
    [Spec("css-writing-modes-3", "https://www.w3.org/TR/css-writing-modes-3/#bidi-algo", section: "2.4")]
    [DataRow("هذا النطاق دون إذن", "إذن دون النطاق هذا")]
    [DataRow("هذا example domain دون إذن", "إذن دون example domain هذا")]
    [DataRow("هذا النطاق\nدون إذن", "النطاق هذا\nإذن دون")]
    public void Rtl_paragraph_paints_words_in_visual_order(string logical, string visual)
    {
        var document = HtmlParser.Parse($"<p dir='rtl' style='text-align:center;white-space:pre-line'>{logical}</p>");
        var root = new Painter().LayoutDocument(document, new LayoutSize(600, 80));
        var words = new DisplayListBuilder().Build(root).Items.OfType<DrawText>()
            .Where(draw => !string.IsNullOrWhiteSpace(draw.Text)).OrderBy(draw => draw.BaselineY).ThenBy(draw => draw.X).ToArray();

        var lines = words.GroupBy(word => word.BaselineY).Select(line => string.Join(' ', line.Select(word => word.Text)));
        lines.Should().Equal(visual.Split('\n'));
        using var measurer = new ImageSharpTextMeasurer();
        foreach (var word in words)
        {
            var expected = measurer.Shape(word.Text, word.FontSize, word.Font);
            word.Shaped!.Glyphs.Select(g => g.GlyphId).Should().Equal(expected.Glyphs.Select(g => g.GlyphId));
        }
    }

    // Open Sans has no bold face, so a bold run must still ask the fallback
    // for bold and lay down clearly more ink than the regular run.
    [TestMethod]
    [Spec("css-fonts-4", "https://www.w3.org/TR/css-fonts-4/#font-matching-algorithm", section: "5")]
    public void Bold_ideographs_from_a_fallback_font_draw_bold()
    {
        if (!HostHasFontCovering('漢'))
        {
            Assert.Inconclusive("no installed font covers CJK ideographs on this host");
            return;
        }

        var (regularInk, boldInk) = InkAtWeights("'Open Sans'", "漢字中文");

        regularInk.Should().BeGreaterThan(0);
        boldInk.Should().BeGreaterThan((int)(regularInk * 1.15),
            $"bold ideographs need visibly heavier strokes (regular {regularInk}, bold {boldInk} ink pixels)");
    }

    // The bundled Open Sans has only a regular face.
    [TestMethod]
    [Spec("css-fonts-4", "https://www.w3.org/TR/css-fonts-4/#font-synthesis-weight")]
    public void Bold_text_in_a_family_without_a_bold_face_draws_synthesized_bold()
    {
        var (regularInk, boldInk) = InkAtWeights("'Open Sans'", "Hamburg");

        regularInk.Should().BeGreaterThan(0);
        boldInk.Should().BeGreaterThan((int)(regularInk * 1.15),
            $"synthesized bold thickens the regular outlines (regular {regularInk}, bold {boldInk} ink pixels)");
    }

    private static (int Regular, int Bold) InkAtWeights(string family, string text)
    {
        var painter = new Painter();
        using var regular = painter.RenderDocument(
            HtmlParser.Parse($"<body><p style=\"font:400 32px {family};color:#000\">{text}</p></body>"), new LayoutSize(300, 80));
        using var bold = painter.RenderDocument(
            HtmlParser.Parse($"<body><p style=\"font:700 32px {family};color:#000\">{text}</p></body>"), new LayoutSize(300, 80));

        return (CountInk(regular), CountInk(bold));
    }

    private static int CountInk(RenderedBitmap image)
        => BitmapPixels.Count(image, static (r, g, b, _) => r < 128 && g < 128 && b < 128);

    private static bool HostHasFontCovering(char c)
    {
        IEnumerable<SixLabors.Fonts.FontFamily> families;
        try
        {
            families = [.. SixLabors.Fonts.SystemFonts.Families];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }

        foreach (var family in families)
        {
            var styles = family.GetAvailableStyles().Span;
            try
            {
                if (styles.Length > 0 && family.CreateFont(16f, styles[0]).TryGetGlyphId(new SixLabors.Fonts.Unicode.CodePoint(c), out _))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Some installed faces use outline formats SixLabors.Fonts cannot read.
            }
        }

        return false;
    }

    [TestMethod]
    public void Backend_reuses_context_for_two_sequential_renders()
    {
        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);

        using var first = backend.Render(
            SolidFillList(new CssColor(255, 0, 0)), new LayoutSize(32, 32));
        using var second = backend.Render(
            SolidFillList(new CssColor(0, 128, 0)), new LayoutSize(32, 32));

        first.GetPixel(16, 16).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        second.GetPixel(16, 16).Should().Be(((byte)0, (byte)128, (byte)0, (byte)255));
    }

    private static Starling.Paint.DisplayList.DisplayList SolidFillList(CssColor color)
    {
        var list = new Starling.Paint.DisplayList.DisplayList();
        list.Add(new FillRect(new LayoutRect(0, 0, 32, 32), color, FillRectPixelAlignment.Preserve));
        return list;
    }
}
