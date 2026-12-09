using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using Starling.Spec;
using Starling.Css.PropertiesValues;
using LayoutSize = Starling.Layout.Size;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.Tests;

/// <summary>
/// Tier 4 item 17 — form-control chrome. Pixel probes drive real HTML through
/// the full <see cref="Painter"/> pipeline (UA stylesheet included), so the
/// probes cover the UA sizing rules, the display-list emission, and the
/// ImageSharp <c>StrokeSegments</c>/<c>FillRoundedRect</c> rasterization
/// together. Glyphs are stroked in the element's <c>color</c>, so each test
/// tints the control red and probes for strongly red pixels — the UA border
/// gray (#767676) and white background can never satisfy the predicate.
/// </summary>
[TestClass]
public sealed class FormControlChromeTests
{
    private static RenderedBitmap Render(string html, int w = 400, int h = 120)
    {
        var painter = new Painter();
        var document = HtmlParser.Parse(html);
        return painter.RenderDocument(document, new LayoutSize(w, h));
    }

    private static bool IsRed(byte r, byte g, byte b) => r > 150 && g < 90 && b < 90;

    private static int CountRed(RenderedBitmap bmp)
        => BitmapPixels.Count(bmp, (r, g, b, _) => IsRed(r, g, b));

    /// <summary>Bounding box of all strongly-red pixels, or null when none.</summary>
    private static (int MinX, int MinY, int MaxX, int MaxY)? RedExtent(RenderedBitmap bmp)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        var rgba = bmp.Rgba;
        for (var yPos = 0; yPos < bmp.Height; yPos++)
        {
            for (var xPos = 0; xPos < bmp.Width; xPos++)
            {
                var i = (yPos * bmp.Width + xPos) * 4;
                if (!IsRed(rgba[i], rgba[i + 1], rgba[i + 2]))
                {
                    continue;
                }

                if (xPos < minX)
                {
                    minX = xPos;
                }

                if (yPos < minY)
                {
                    minY = yPos;
                }

                if (xPos > maxX)
                {
                    maxX = xPos;
                }

                if (yPos > maxY)
                {
                    maxY = yPos;
                }
            }
        }
        return maxX < 0 ? null : (minX, minY, maxX, maxY);
    }

    // ----- checkbox ----------------------------------------------------------

    [TestMethod]
    public void Checked_checkbox_paints_check_glyph_pixels()
    {
        using var bmp = Render(
            "<body><input type=\"checkbox\" checked style=\"position:absolute;left:20px;top:20px;color:#ff0000\"></body>");
        CountRed(bmp).Should().BeGreaterThan(3, "the check mark strokes in currentColor");
    }

    [TestMethod]
    public void Unchecked_checkbox_paints_no_glyph_pixels()
    {
        using var bmp = Render(
            "<body><input type=\"checkbox\" style=\"position:absolute;left:20px;top:20px;color:#ff0000\"></body>");
        CountRed(bmp).Should().Be(0, "an unchecked box is an empty bordered square");
    }

    // ----- radio -------------------------------------------------------------

    [TestMethod]
    public void Checked_radio_paints_a_centered_dot()
    {
        // UA sheet: 13px content box + 1px border each side = 15px border box
        // at (20,20), so the control's centre is (27.5, 27.5).
        using var bmp = Render(
            "<body><input type=\"radio\" checked style=\"position:absolute;left:20px;top:20px;margin:0;color:#ff0000\"></body>");

        var extent = RedExtent(bmp);
        extent.Should().NotBeNull("the checked radio paints a currentColor dot");
        var (minX, minY, maxX, maxY) = extent!.Value;
        var cx = (minX + maxX) / 2d;
        var cy = (minY + maxY) / 2d;
        cx.Should().BeApproximately(27.5, 2.5, "the dot is horizontally centred");
        cy.Should().BeApproximately(27.5, 2.5, "the dot is vertically centred");
        (maxX - minX).Should().BeLessThan(13, "the dot is smaller than the control");
    }

    [TestMethod]
    public void Unchecked_radio_paints_no_dot()
    {
        using var bmp = Render(
            "<body><input type=\"radio\" style=\"position:absolute;left:20px;top:20px;color:#ff0000\"></body>");
        CountRed(bmp).Should().Be(0);
    }

    // ----- select ------------------------------------------------------------

    [TestMethod]
    public void Select_paints_chevron_right_of_center()
    {
        // A select sizes its border box (box-sizing: border-box), so it spans
        // x=10..130 and its horizontal midpoint is x=70. The chevron is
        // right-aligned (5px in from the right border edge).
        using var bmp = Render(
            "<body><select style=\"position:absolute;left:10px;top:10px;width:120px;height:24px;color:#ff0000\"></select></body>");

        var extent = RedExtent(bmp);
        extent.Should().NotBeNull("the select paints a currentColor chevron");
        var (minX, _, maxX, _) = extent!.Value;
        minX.Should().BeGreaterThan(70, "the chevron sits right of the control's centre");
        maxX.Should().BeInRange(118, 130, "the chevron hugs the right edge");
    }

    // ----- placeholder -------------------------------------------------------

    [TestMethod]
    public void Placeholder_paints_muted_gray_text_when_value_is_empty()
    {
        // border:none leaves the placeholder glyphs as the only ink, so every
        // non-white pixel must be the muted gray (and antialiased blends of it
        // toward white) — never the element's near-black color.
        using var bmp = Render(
            "<body><input type=\"text\" placeholder=\"Search here\"" +
            " style=\"position:absolute;left:10px;top:10px;width:200px;border:none\"></body>");

        BitmapPixels.CountNonWhite(bmp).Should().BeGreaterThan(0, "the placeholder text paints");
        BitmapPixels.Count(bmp, static (r, g, b, _) => r < 80 && g < 80 && b < 80)
            .Should().Be(0, "muted placeholder text has no near-black pixels");
        BitmapPixels.Count(bmp, static (r, g, b, _) =>
                Math.Abs(r - g) <= 8 && Math.Abs(g - b) <= 8 && r >= 90 && r <= 200)
            .Should().BeGreaterThan(0, "the glyph cores land on the placeholder gray");
    }

    [TestMethod]
    public void Placeholder_paints_nothing_when_a_value_is_present()
    {
        const string withPlaceholder =
            "<body><input type=\"text\" value=\"Filled\" placeholder=\"Search here\"" +
            " style=\"position:absolute;left:10px;top:10px;width:200px;border:none\"></body>";
        const string withoutPlaceholder =
            "<body><input type=\"text\" value=\"Filled\"" +
            " style=\"position:absolute;left:10px;top:10px;width:200px;border:none\"></body>";

        using var a = Render(withPlaceholder);
        using var b = Render(withoutPlaceholder);

        BitmapPixels.Count(a, static (r, g, b2, _) => r < 80 && g < 80 && b2 < 80)
            .Should().BeGreaterThan(0, "the value text paints in the element's (black) color");
        BitmapPixels.PixelsEqual(a, b).Should().BeTrue(
            "a non-empty value hides the placeholder entirely");
    }

    [TestMethod]
    [Spec("css-pseudo-4", "https://drafts.csswg.org/css-pseudo-4/#placeholder-pseudo", section: "4.3")]
    public void Placeholder_pseudo_element_opacity_zero_hides_the_placeholder()
    {
        using var bmp = Render(
            "<style>input::placeholder{opacity:0}</style>" +
            "<body><input type=\"text\" placeholder=\"Search here\"" +
            " style=\"position:absolute;left:10px;top:10px;width:200px;border:none\"></body>");

        BitmapPixels.CountNonWhite(bmp).Should().Be(0, "::placeholder { opacity: 0 } hides the placeholder text");
    }

    [TestMethod]
    [Spec("css-pseudo-4", "https://drafts.csswg.org/css-pseudo-4/#placeholder-pseudo", section: "4.3")]
    public void Placeholder_pseudo_element_color_paints_the_placeholder()
    {
        using var bmp = Render(
            "<style>input::placeholder{color:#ff0000}</style>" +
            "<body><input type=\"text\" placeholder=\"Search here\"" +
            " style=\"position:absolute;left:10px;top:10px;width:200px;border:none\"></body>");

        CountRed(bmp).Should().BeGreaterThan(0, "::placeholder { color } colours the placeholder text");
    }

    // ----- range ---------------------------------------------------------------

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-range-control", section: "15.5.13")]
    [Spec("css-ui-4", "https://drafts.csswg.org/css-ui-4/#widget-accent", section: "6.1")]
    [DataRow("ltr", 10, 11, 52, 56)]
    [DataRow("rtl", 93, 97, 136, 139)]
    public void Range_paints_its_value_from_the_low_end_in_the_accent_color(string direction, int minXFrom, int minXTo, int maxXFrom, int maxXTo)
    {
        // A 129px track at x 10; the 16px thumb's centre travels 113px, so the value 25 puts it 28.25px
        // from the low end. The track up to the thumb and the thumb take the accent color.
        using var bmp = Render(
            "<body><input type=range value=25" +
            $" style=\"position:absolute;left:10px;top:10px;margin:0;direction:{direction};accent-color:#ff0000\"></body>");

        var extent = RedExtent(bmp);
        extent.Should().NotBeNull();
        extent!.Value.MinX.Should().BeInRange(minXFrom, minXTo);
        extent.Value.MaxX.Should().BeInRange(maxXFrom, maxXTo);
        (extent.Value.MinY, extent.Value.MaxY).Should().Be((10, 25), "the thumb fills the 16px box height");
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-range-control", section: "15.5.13")]
    public void Range_without_an_accent_color_paints_a_blue_thumb_and_a_gray_track()
    {
        using var bmp = Render("<body><input type=range style=\"position:absolute;left:10px;top:10px;margin:0\"></body>");

        BitmapPixels.Count(bmp, static (r, g, b, _) => r < 40 && g is > 90 and < 140 && b > 220)
            .Should().BeGreaterThan(100, "the thumb and the low part of the track are blue");
        BitmapPixels.Count(bmp, static (r, g, b, _) => r is > 180 and < 245 && Math.Abs(r - g) <= 4 && Math.Abs(g - b) <= 4)
            .Should().BeGreaterThan(20, "the high part of the track is gray");
    }

    // ----- appearance: none --------------------------------------------------

    [TestMethod]
    public void Appearance_none_suppresses_the_checkbox_glyph()
    {
        using var bmp = Render(
            "<body><input type=\"checkbox\" checked" +
            " style=\"position:absolute;left:20px;top:20px;color:#ff0000;appearance:none\"></body>");
        CountRed(bmp).Should().Be(0, "appearance:none strips the widget chrome");
    }

    [TestMethod]
    public void Appearance_none_suppresses_the_radio_dot()
    {
        using var bmp = Render(
            "<body><input type=\"radio\" checked" +
            " style=\"position:absolute;left:20px;top:20px;color:#ff0000;appearance:none\"></body>");
        CountRed(bmp).Should().Be(0);
    }

    [TestMethod]
    public void Appearance_none_suppresses_the_select_chevron()
    {
        using var bmp = Render(
            "<body><select style=\"position:absolute;left:10px;top:10px;width:120px;height:24px;" +
            "color:#ff0000;appearance:none\"></select></body>");
        CountRed(bmp).Should().Be(0);
    }

    [TestMethod]
    [Spec("css-ui-4", "https://drafts.csswg.org/css-ui-4/#appearance-switching", section: "7.1")]
    [DataRow("<input", "", (byte)118, (byte)255)]
    [DataRow("<button", "Go</button>", (byte)118, (byte)239)]
    [DataRow("<input", "", (byte)0, (byte)0, "appearance:none; border-color:#000")]
    public void Native_text_field_and_button_paint_a_thin_frame_in_their_2px_border(string open, string close, byte outer, byte inner, string style = "")
    {
        // Chrome: an unstyled field or button paints a 1px #767676 line on
        // the outer pixel of its 2px border and its background on the inner
        // one. Without native appearance the whole 2px border paints.
        using var bmp = Render($"""<body style="margin:0">{open} style="position:absolute; left:10px; top:10px; {style}">{close}</body>""");

        (bmp.GetPixel(10, 20).R, bmp.GetPixel(11, 20).R).Should().Be((outer, inner));
    }

    // ----- display-list emission ----------------------------------------------

    private static PaintList BuildList(string html, LayoutSize viewport)
    {
        var document = HtmlParser.Parse(html);
        var style = new StyleEngine(new CustomPropertyRegistry());
        var engine = new LayoutEngine(style, DefaultTextMeasurer.Instance);
        var root = engine.LayoutDocument(document, viewport);
        return new DisplayListBuilder().Build(root);
    }

    [TestMethod]
    public void Checked_checkbox_emits_a_StrokeSegments_item_in_the_element_color()
    {
        var list = BuildList(
            "<body><input type=\"checkbox\" checked style=\"color:#008000\"></body>",
            new LayoutSize(200, 100));

        var glyph = list.Items.OfType<StrokeSegments>().ToList();
        glyph.Should().HaveCount(1);
        glyph[0].Color.Should().Be(new Starling.Css.Values.CssColor(0, 128, 0, 255),
            "the glyph stroke follows currentColor");
        glyph[0].Width.Should().BeGreaterThanOrEqualTo(1.5);
    }

    [TestMethod]
    public void Unchecked_checkbox_emits_no_StrokeSegments_item()
    {
        var list = BuildList(
            "<body><input type=\"checkbox\"></body>", new LayoutSize(200, 100));
        list.Items.OfType<StrokeSegments>().Should().BeEmpty();
    }
}
