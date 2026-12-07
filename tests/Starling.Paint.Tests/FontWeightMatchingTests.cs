// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using SixLabors.Fonts;
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Common.Text;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Css.Values;
using Starling.Html;
using Starling.Html.Canvas;
using Starling.Paint.Canvas;
using LayoutSize = Starling.Layout.Size;
using Starling.Spec;

namespace Starling.Paint.Tests;

/// <summary>
/// Web font faces declared at several weights for one family. The fixtures
/// are static instances of Geist at weights 300 to 700; heavier instances
/// have wider advances and thicker stems.
/// </summary>
[TestClass]
public sealed class FontWeightMatchingTests
{
    private static readonly int[] Weights = [300, 400, 500, 600, 700];

    [TestMethod]
    public void Deferred_metrics_keep_the_font_selection_that_computed_the_style()
    {
        var painter = new Painter();
        var doc = HtmlParser.Parse("<body></body>");
        var viewport = new LayoutSize(320, 200);
        using var fonts = new FontFaceRegistry();
        var (_, initial) = painter.LayoutDocumentWithStyle(doc, viewport, webFonts: fonts);
        var provider = (IDeferredFontMetricsProvider)initial.FontMetrics;
        var missing = provider.Resolve("MissingTestFamily", 32, FontSelection.Default, null);
        var pending = provider.ResolveDeferred("Probe", 32, FontSelection.Default, null);

        AddFace(fonts, 400, FontFaceTraits.Default);
        var (_, updated) = painter.LayoutDocumentWithStyle(doc, viewport, webFonts: fonts);
        var loaded = updated.FontMetrics.Resolve("Probe", 32, FontSelection.Default, null);

        pending.IsValueCreated.Should().BeFalse();
        loaded.Should().NotBe(missing);
        pending.Value.Should().Be(missing);
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-style-matching")]
    public void Two_weights_lay_out_with_the_advances_of_their_own_faces()
    {
        using var registry = Register(400, 700);
        var document = HtmlParser.Parse("""
            <body style="margin:0; font-family: Probe; font-size: 100px">
              <span id="regular" style="display: inline-block; font-weight: 400">HHHHHHHHHH</span><br>
              <span id="bold" style="display: inline-block; font-weight: 700">HHHHHHHHHH</span>
            </body>
            """);

        var root = new Painter().LayoutDocument(document, new LayoutSize(2000, 600), webFonts: registry);

        var regular = Find(root, "regular").Frame.Width;
        var bold = Find(root, "bold").Frame.Width;
        regular.Should().BeApproximately(Advance(400, "HHHHHHHHHH", 100), 0.5);
        bold.Should().BeApproximately(Advance(700, "HHHHHHHHHH", 100), 0.5);
        bold.Should().BeGreaterThan(regular + 5);
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-style-matching")]
    public void Five_declared_weights_paint_with_five_faces()
    {
        using var registry = Register(Weights);
        var lines = string.Join("", Weights.Select(w =>
            $"<div style=\"font-weight: {w}; height: 100px\">lllllll</div>"));
        var document = HtmlParser.Parse($"""
            <body style="margin:0; background: #fff; color: #000; font-family: Probe; font-size: 80px; line-height: 100px">{lines}</body>
            """);

        using var image = new Painter().RenderDocument(document, new LayoutSize(600, 500), webFonts: registry);

        var ink = Weights.Select((_, i) => DarkPixels(image, i * 100, 100)).ToArray();
        ink.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems(
            "each weight paints with its own face, and a heavier face has thicker stems");
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-style-matching")]
    public void Weight_between_declared_faces_uses_the_face_the_matcher_picks()
    {
        using var registry = Register(300, 700);

        // 450 is between 400 and 500: no face in that band, so lighter faces
        // are tried descending before heavier ones.
        Width(registry, 450).Should().Be(Width(registry, 300));
        // Above 500, heavier faces come first.
        Width(registry, 550).Should().Be(Width(registry, 700));
    }

    [SpecFact]
    [Spec("css-values-4", "https://drafts.csswg.org/css-values-4/", "#ch")]
    public void Ch_is_the_zero_advance_of_the_face_font_stretch_selects()
    {
        using var registry = new FontFaceRegistry();
        AddFace(registry, file: 300, new FontFaceTraits(FontRange.Single(400), FontRange.Single(50), FontFaceSlope.Upright));
        AddFace(registry, file: 700, new FontFaceTraits(FontRange.Single(400), FontRange.Single(100), FontFaceSlope.Upright));
        var document = HtmlParser.Parse("""
            <body style="margin:0; font-family: Probe; font-size: 100px">
              <div id="condensed" style="font-stretch: 50%; width: 10ch; height: 10px"></div>
              <div id="normal" style="width: 10ch; height: 10px"></div>
            </body>
            """);

        var root = new Painter().LayoutDocument(document, new LayoutSize(4000, 600), webFonts: registry);

        Find(root, "condensed").Frame.Width.Should().BeApproximately(10 * Advance(300, "0", 100), 0.5);
        Find(root, "normal").Frame.Width.Should().BeApproximately(10 * Advance(700, "0", 100), 0.5);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/canvas.html", "#dom-context-2d-font")]
    public void Canvas_text_uses_the_face_its_font_stretch_and_weight_select()
    {
        using var registry = new FontFaceRegistry();
        AddFace(registry, file: 300, new FontFaceTraits(FontRange.Single(400), FontRange.Single(75), FontFaceSlope.Upright));
        AddFace(registry, file: 500, new FontFaceTraits(FontRange.Single(400), FontRange.Single(100), FontFaceSlope.Upright));
        AddFace(registry, file: 700, new FontFaceTraits(FontRange.Single(700), FontRange.Single(100), FontFaceSlope.Upright));
        var rasterizer = new ImageSharpCanvasRasterizer(registry);
        var options = new CanvasTextOptions(RightToLeft: false, LetterSpacing: 0, WordSpacing: 0, Kerning: true);

        double Measure(string font) =>
            rasterizer.MeasureText("0000", CanvasCssSyntax.ParseFont(font, () => CanvasFontBase.Default)!.Font, options).Advance;

        Measure("condensed 100px Probe").Should().BeApproximately(Advance(300, "0000", 100), 0.5);
        Measure("100px Probe").Should().BeApproximately(Advance(500, "0000", 100), 0.5);
        Measure("650 100px Probe").Should().BeApproximately(Advance(700, "0000", 100), 0.5);
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-synthesis-weight")]
    public void Synthetic_bold_widens_each_advance_by_the_stroke_it_adds()
    {
        using var registry = Register(400);
        var document = HtmlParser.Parse("""
            <body style="margin:0; font-family: Probe; font-size: 93px">
              <span id="synthetic" style="display: inline-block; font-weight: 700">HHHHHHHHHH</span><br>
              <span id="none" style="display: inline-block; font-weight: 700; font-synthesis: none">HHHHHHHHHH</span>
            </body>
            """);

        var root = new Painter().LayoutDocument(document, new LayoutSize(3000, 600), webFonts: registry);

        // The emboldening stroke is 1/31 em, so each glyph grows by 3px at 93px.
        Find(root, "synthetic").Frame.Width.Should().BeApproximately(Advance(400, "HHHHHHHHHH", 93) + 30, 0.5);
        Find(root, "none").Frame.Width.Should().BeApproximately(Advance(400, "HHHHHHHHHH", 93), 0.5);
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/", "#font-synthesis")]
    public void Font_synthesis_none_paints_the_face_without_synthetic_bold_or_slant()
    {
        using var registry = Register(400);
        string Page(string style) => $"""
            <body style="margin:0; background: #fff; color: #000; font-family: Probe; font-size: 80px; line-height: 100px">
              <div style="{style}">lllHlll</div>
            </body>
            """;

        using var plain = new Painter().RenderDocument(HtmlParser.Parse(Page("")), new LayoutSize(600, 100), webFonts: registry);
        using var declined = new Painter().RenderDocument(
            HtmlParser.Parse(Page("font-weight: 700; font-style: italic; font-synthesis: none")), new LayoutSize(600, 100), webFonts: registry);
        using var styleOnly = new Painter().RenderDocument(
            HtmlParser.Parse(Page("font-weight: 700; font-style: italic; font-synthesis: style")), new LayoutSize(600, 100), webFonts: registry);
        using var slanted = new Painter().RenderDocument(HtmlParser.Parse(Page("font-style: italic")), new LayoutSize(600, 100), webFonts: registry);

        Differ(declined, plain).Should().BeFalse("font-synthesis: none draws the regular upright face");
        Differ(styleOnly, slanted).Should().BeFalse("font-synthesis: style allows the slant but not the bold");
        Differ(slanted, plain).Should().BeTrue();

        using var emboldened = new Painter().RenderDocument(HtmlParser.Parse(Page("font-weight: 700")), new LayoutSize(600, 100), webFonts: registry);
        DarkPixels(emboldened, 0, 100).Should().BeGreaterThan(DarkPixels(plain, 0, 100) + 100, "synthetic bold thickens the stems");
    }

    private static bool Differ(RenderedBitmap a, RenderedBitmap b)
    {
        for (var y = 0; y < a.Height; y++)
        {
            for (var x = 0; x < a.Width; x++)
            {
                if (a.GetPixel(x, y) != b.GetPixel(x, y))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void AddFace(FontFaceRegistry registry, int file, FontFaceTraits traits) =>
        registry.TryAdd(new WebFontFace("Probe", DeclaredFontFaceTraits.Of(traits), UnicodeRange: null, FontDisplay.Auto), File.ReadAllBytes(FixturePath(file)))
            .Should().BeTrue();

    private static double Width(FontFaceRegistry registry, float weight)
    {
        using var measurer = new ImageSharpTextMeasurer(webFonts: registry);
        return measurer.MeasureWidth("HHHHHHHHHH", 100, ImageSharpFontLookupTests.Spec(["Probe"], weight));
    }

    private static FontFaceRegistry Register(params int[] weights)
    {
        var registry = new FontFaceRegistry();
        foreach (var weight in weights)
        {
            var traits = new FontFaceTraits(FontRange.Single(weight), FontRange.Single(100), FontFaceSlope.Upright);
            registry.TryAdd(new WebFontFace("Probe", DeclaredFontFaceTraits.Of(traits), UnicodeRange: null, FontDisplay.Auto), File.ReadAllBytes(FixturePath(weight)))
                .Should().BeTrue();
        }

        return registry;
    }

    private static string FixturePath(int weight) =>
        Path.Combine(AppContext.BaseDirectory, "testdata", "fonts", "weights", $"StarlingWeightTest-{weight}.ttf");

    private static double Advance(int weight, string text, float size)
    {
        var font = new FontCollection().Add(FixturePath(weight)).CreateFont(size);
        return TextMeasurer.MeasureAdvance(text, new TextOptions(font)).Width;
    }

    private static int DarkPixels(RenderedBitmap image, int top, int height)
    {
        var count = 0;
        for (var y = top; y < top + height && y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var (r, g, b, _) = image.GetPixel(x, y);
                if (r + g + b < 384)
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static Starling.Layout.Box.Box Find(Starling.Layout.Box.Box box, string id) =>
        TryFind(box, id) ?? throw new InvalidOperationException($"no box for #{id}");

    private static Starling.Layout.Box.Box? TryFind(Starling.Layout.Box.Box box, string id)
    {
        if (box.Element?.Id == id)
        {
            return box;
        }

        foreach (var child in box.Children)
        {
            if (TryFind(child, id) is { } hit)
            {
                return hit;
            }
        }

        return null;
    }
}
