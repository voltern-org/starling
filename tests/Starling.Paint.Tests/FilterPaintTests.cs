// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Spec;
using Starling.Css.PropertiesValues;
using StyleEngine = Starling.Css.Cascade.StyleEngine;
using LayoutRect = Starling.Layout.Rect;
using LayoutSize = Starling.Layout.Size;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.Tests;

/// <summary>
/// Filter Effects 1 §10 — `filter` / `backdrop-filter` painting (Tier 4 item
/// 18). Pixel probes drive hand-built display lists through
/// <see cref="VelloBackend"/>; builder tests check that the CSS property
/// resolves to the typed chain and the right bracket / item shape.
/// </summary>
[TestClass]
public sealed class FilterPaintTests
{
    private static readonly CssColor Red = new(255, 0, 0);

    private static RenderedBitmap Render(PaintList list, int w, int h)
    {
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        return backend.Render(list, new LayoutSize(w, h));
    }

    private static PaintList FilteredRect(LayoutRect rect, CssColor color, params FilterFunction[] filters)
    {
        var list = new PaintList();
        list.Add(new PushFilter(rect, filters));
        list.Add(new FillRect(rect, color, FillRectPixelAlignment.Preserve));
        list.Add(PopFilter.Instance);
        return list;
    }

    // ---- §10.1 blur() -------------------------------------------------------

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#funcdef-filter-blur", section: "10.1")]
    public void Blur_spreads_a_hard_edge_in_both_directions()
    {
        // Red box (60,60)-(140,140), blur(8px) → σ = 8 (Filter Effects 1
        // defines the parameter as the standard deviation). The former hard
        // edge at x=140 must now ramp: red bleeds out past it, white bleeds
        // in before it.
        var list = FilteredRect(new LayoutRect(60, 60, 80, 80), Red,
            new FilterFunction(FilterFunctionKind.Blur, 8));

        using var bmp = Render(list, 200, 200);

        var centre = bmp.GetPixel(100, 100);
        centre.R.Should().BeGreaterThan(200, "the box centre stays red");
        centre.G.Should().BeLessThan(60);

        var inside = bmp.GetPixel(136, 100); // 1σ inside the former edge
        inside.G.Should().BeGreaterThan(12, "white must bleed inward across the former edge");

        var outside = bmp.GetPixel(144, 100); // 1σ outside the former edge
        outside.R.Should().BeGreaterThan(240);
        outside.G.Should().BeLessThan(240, "red must bleed outward past the former edge");

        var far = bmp.GetPixel(178, 100); // ≈ 9.5σ out — untouched canvas
        far.G.Should().BeGreaterThan(250);
        far.R.Should().BeGreaterThan(250);
    }

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#funcdef-filter-blur", section: "10.1")]
    [DataRow(4.0, 1f)]
    [DataRow(16.0, 1f)]
    [DataRow(16.0, 2f)]
    [DataRow(40.0, 1f)]
    public void Blur_edge_follows_the_gaussian_profile(double sigma, float scale)
    {
        // A red box much taller than the blur, so across the middle row the
        // white that bleeds in follows the normal distribution of each edge.
        const double left = 150, right = 450;
        var list = FilteredRect(new LayoutRect(left, 20, right - left, 360), Red,
            new FilterFunction(FilterFunctionKind.Blur, sigma));

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(600, 400), scale);

        foreach (var offset in new[] { -1.5, -0.5, 0, 0.5, 1.5 })
        {
            var px = (int)((left + (offset * sigma)) * scale);
            var x = (px + 0.5) / scale;
            var coverage = NormalCdf((x - left) / sigma) - NormalCdf((x - right) / sigma);
            var expected = 255 * (1 - coverage);
            int g = bmp.GetPixel(px, (int)(200 * scale)).G;
            ((double)g).Should().BeApproximately(expected, 4, $"at {offset}σ from the edge");
        }
    }

    // Abramowitz and Stegun 7.1.26, accurate to 1.5e-7.
    private static double NormalCdf(double z)
    {
        var t = 1 / (1 + (0.3275911 * Math.Abs(z) / Math.Sqrt(2)));
        var erf = 1 - (((((1.061405429 * t) - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t
            * Math.Exp(-z * z / 2);
        return 0.5 * (1 + (Math.Sign(z) * erf));
    }

    // ---- §10.1 brightness() -------------------------------------------------

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#funcdef-filter-brightness", section: "10.1")]
    public void Brightness_half_halves_a_known_rgb()
    {
        var list = FilteredRect(new LayoutRect(40, 40, 80, 80), new CssColor(200, 100, 50),
            new FilterFunction(FilterFunctionKind.Brightness, 0.5));

        using var bmp = Render(list, 160, 160);

        var px = bmp.GetPixel(80, 80);
        ((int)px.R).Should().BeCloseTo(100, 10);
        ((int)px.G).Should().BeCloseTo(50, 10);
        ((int)px.B).Should().BeCloseTo(25, 10);
    }

    // ---- §10.1 grayscale() --------------------------------------------------

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#funcdef-filter-grayscale", section: "10.1")]
    public void Grayscale_full_equalizes_the_channels()
    {
        var list = FilteredRect(new LayoutRect(40, 40, 80, 80), Red,
            new FilterFunction(FilterFunctionKind.Grayscale, 1));

        using var bmp = Render(list, 160, 160);

        var px = bmp.GetPixel(80, 80);
        // Pure red → its Rec.709 luminance (≈ 54) on every channel.
        Math.Abs(px.R - px.G).Should().BeLessThan(10, "grayscale(1) equalizes R and G");
        Math.Abs(px.G - px.B).Should().BeLessThan(10, "grayscale(1) equalizes G and B");
        ((int)px.R).Should().BeInRange(30, 90, "red's luminance is ≈ 54");
    }

    // ---- §10.1 hue-rotate() -------------------------------------------------

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#funcdef-filter-hue-rotate", section: "10.1")]
    public void Hue_rotate_180_flips_red_toward_cyan()
    {
        var list = FilteredRect(new LayoutRect(40, 40, 80, 80), Red,
            new FilterFunction(FilterFunctionKind.HueRotate, 180));

        using var bmp = Render(list, 160, 160);

        // The standard hue-rotation matrix at 180° maps pure red to ≈ (0, 109, 109).
        var px = bmp.GetPixel(80, 80);
        px.R.Should().BeLessThan(50, "red collapses under a 180° hue rotation");
        ((int)px.G).Should().BeInRange(80, 140);
        ((int)px.B).Should().BeInRange(80, 140);
    }

    // ---- §10.1 drop-shadow() ------------------------------------------------

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#funcdef-filter-drop-shadow", section: "10.1")]
    public void Drop_shadow_offsets_the_silhouette_under_the_source()
    {
        // Red box (60,60)-(100,100); drop-shadow(20px 20px 0 black) paints a
        // sharp black silhouette at (80,80)-(120,120) UNDER the source.
        var list = FilteredRect(new LayoutRect(60, 60, 40, 40), Red,
            new FilterFunction(FilterFunctionKind.DropShadow, 0, 20, 20, CssColor.Black));

        using var bmp = Render(list, 200, 200);

        var source = bmp.GetPixel(70, 70);
        source.R.Should().BeGreaterThan(200, "the source paints over its own shadow");
        source.G.Should().BeLessThan(60);

        var overlap = bmp.GetPixel(90, 90); // source ∩ shadow → source wins
        overlap.R.Should().BeGreaterThan(200);

        var shadow = bmp.GetPixel(110, 110); // shadow-only region
        shadow.R.Should().BeLessThan(60, "the offset silhouette is black");
        shadow.G.Should().BeLessThan(60);
        shadow.B.Should().BeLessThan(60);

        var clear = bmp.GetPixel(130, 130); // past the shadow
        clear.R.Should().BeGreaterThan(240);
        clear.G.Should().BeGreaterThan(240);
    }

    // ---- §10.1 the list applies in order ------------------------------------

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#FilterProperty", section: "10.1")]
    public void Filter_list_applies_in_declaration_order()
    {
        var grey = new CssColor(200, 200, 200);
        var box = new LayoutRect(40, 40, 80, 80);

        // brightness(0.5) then invert(1): 200·0.5 = 100 → 255−100 = 155.
        var a = FilteredRect(box, grey,
            new FilterFunction(FilterFunctionKind.Brightness, 0.5),
            new FilterFunction(FilterFunctionKind.Invert, 1));

        // invert(1) then brightness(0.5): 255−200 = 55 → 55·0.5 ≈ 28.
        var b = FilteredRect(box, grey,
            new FilterFunction(FilterFunctionKind.Invert, 1),
            new FilterFunction(FilterFunctionKind.Brightness, 0.5));

        using var bmpA = Render(a, 160, 160);
        using var bmpB = Render(b, 160, 160);

        ((int)bmpA.GetPixel(80, 80).R).Should().BeCloseTo(155, 12, "brightness→invert");
        ((int)bmpB.GetPixel(80, 80).R).Should().BeCloseTo(28, 12, "invert→brightness");
    }

    // ---- Filter Effects 2 §6 backdrop-filter --------------------------------

    [TestMethod]
    [Spec("css-filter-effects-2", "https://drafts.fxtf.org/filter-effects-2/#BackdropFilterProperty", section: "6")]
    public void Backdrop_filter_blurs_only_the_region_under_the_element_and_own_content_stays_sharp()
    {
        var list = new PaintList();
        // Backdrop: a black stripe crossing under the element.
        list.Add(new FillRect(new LayoutRect(40, 90, 120, 20), CssColor.Black, FillRectPixelAlignment.Preserve));
        // The element (80,60)-(160,140) blurs its backdrop…
        list.Add(new DrawBackdropFilter(
            new LayoutRect(80, 60, 80, 80),
            CornerRadii.None,
            new[] { new FilterFunction(FilterFunctionKind.Blur, 8) }, 0));
        // …then paints its own (sharp) content over the filtered patch.
        list.Add(new FillRect(new LayoutRect(100, 80, 10, 10), new CssColor(0, 200, 0), FillRectPixelAlignment.Preserve));

        using var bmp = Render(list, 200, 200);

        // Outside the element the stripe edge stays hard.
        var sharpAbove = bmp.GetPixel(60, 86); // 4px above the stripe
        sharpAbove.R.Should().BeGreaterThan(240, "outside the element the canvas is untouched");
        var sharpInside = bmp.GetPixel(60, 95);
        sharpInside.R.Should().BeLessThan(30, "outside the element the stripe stays black");

        // Under the element the same edge is blurred: black bleeds upward.
        var blurredAbove = bmp.GetPixel(120, 86);
        blurredAbove.R.Should().BeLessThan(230, "the stripe edge under the element must blur upward");

        // The element's own content paints after the patch and stays sharp green.
        var green = bmp.GetPixel(104, 84);
        green.G.Should().BeGreaterThan(150);
        green.R.Should().BeLessThan(120);
        var besideGreen = bmp.GetPixel(115, 84); // 5px right of the green box
        // The blurred backdrop there is neutral (whitish-gray): a green smear
        // would push G far above R. Sharp content keeps the channels balanced.
        (besideGreen.G - besideGreen.R).Should().BeLessThan(40,
            "the element's own content must not smear into the backdrop");
    }

    [TestMethod]
    [Spec("css-filter-effects-2", "https://drafts.fxtf.org/filter-effects-2/#BackdropFilterProperty", section: "6")]
    public void Backdrop_blur_reads_only_the_backdrop_inside_the_border_box()
    {
        // Chrome: a black box just right of a blurred element does not darken
        // the element's white backdrop, even 2px from the shared edge.
        var list = new PaintList();
        list.Add(new FillRect(new LayoutRect(100, 10, 60, 40), CssColor.Black, FillRectPixelAlignment.Preserve));
        list.Add(new DrawBackdropFilter(
            new LayoutRect(20, 10, 80, 40),
            CornerRadii.None,
            new[] { new FilterFunction(FilterFunctionKind.Blur, 20) }, 0));

        using var bmp = Render(list, 200, 80);

        bmp.GetPixel(98, 30).R.Should().Be(255);
    }

    [TestMethod]
    [Spec("css-filter-effects-2", "https://drafts.fxtf.org/filter-effects-2/#BackdropFilterProperty", section: "6")]
    public void Backdrop_filter_clips_the_patch_to_the_rounded_border_box()
    {
        var list = new PaintList();
        list.Add(new FillRect(new LayoutRect(0, 0, 200, 200), Red, FillRectPixelAlignment.Preserve));
        list.Add(new DrawBackdropFilter(
            new LayoutRect(60, 60, 80, 80),
            CornerRadii.Uniform(40, 40, 40, 40),
            new[] { new FilterFunction(FilterFunctionKind.Grayscale, 1) }, 0));

        using var bmp = Render(list, 200, 200);

        var centre = bmp.GetPixel(100, 100);
        Math.Abs(centre.R - centre.G).Should().BeLessThan(20, "under the element the backdrop is grayscaled");

        var corner = bmp.GetPixel(64, 64); // inside the AABB, outside the rounded shape
        corner.R.Should().BeGreaterThan(200, "the rounded corner is outside the clip — red survives");
        corner.G.Should().BeLessThan(60);

        var outside = bmp.GetPixel(30, 100); // left of the element entirely
        outside.R.Should().BeGreaterThan(200);
        outside.G.Should().BeLessThan(60);
    }

    // ---- Builder: CSS property → display-list shape --------------------------

    private static PaintList Build(string html)
    {
        var document = HtmlParser.Parse(html);
        var style = new StyleEngine(new CustomPropertyRegistry());
        var engine = new LayoutEngine(style, DefaultTextMeasurer.Instance);
        var root = engine.LayoutDocument(document, new LayoutSize(400, 400));
        return new DisplayListBuilder().Build(root);
    }

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#FilterProperty", section: "10.1")]
    public void Builder_wraps_a_filtered_element_in_a_balanced_bracket()
    {
        var dl = Build("<body><div style=\"background-color:#ff0000;width:100px;height:100px;filter:blur(4px)\">x</div></body>");

        var pushes = dl.Items.OfType<PushFilter>().ToList();
        pushes.Should().HaveCount(1);
        dl.Items.OfType<PopFilter>().Should().HaveCount(1);

        var push = pushes[0];
        push.Filters.Should().HaveCount(1);
        push.Filters[0].Kind.Should().Be(FilterFunctionKind.Blur);
        push.Filters[0].Amount.Should().BeApproximately(4, 0.001);

        // The bracket must enclose the element's own background fill.
        var items = dl.Items.ToList();
        var pushIdx = items.FindIndex(i => i is PushFilter);
        var popIdx = items.FindIndex(i => i is PopFilter);
        var fillIdx = items.FindIndex(i => i is FillRect { Color: { R: 255, G: 0, B: 0 } });
        fillIdx.Should().BeGreaterThan(pushIdx);
        fillIdx.Should().BeLessThan(popIdx);
    }

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#typedef-filter-value-list", section: "10.1")]
    public void Builder_keeps_chained_functions_in_order()
    {
        var dl = Build("<body><div style=\"background-color:#ff0000;width:100px;height:100px;filter:brightness(0.5) invert(1)\">x</div></body>");

        var push = dl.Items.OfType<PushFilter>().Single();
        push.Filters.Should().HaveCount(2);
        push.Filters[0].Kind.Should().Be(FilterFunctionKind.Brightness);
        push.Filters[0].Amount.Should().BeApproximately(0.5, 0.001);
        push.Filters[1].Kind.Should().Be(FilterFunctionKind.Invert);
        push.Filters[1].Amount.Should().BeApproximately(1, 0.001);
    }

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#funcdef-filter-drop-shadow", section: "10.1")]
    public void Builder_resolves_drop_shadow_offsets_blur_and_color()
    {
        var dl = Build("<body><div style=\"background-color:#ff0000;width:100px;height:100px;filter:drop-shadow(2px 3px 4px black)\">x</div></body>");

        var push = dl.Items.OfType<PushFilter>().Single();
        var f = push.Filters.Single();
        f.Kind.Should().Be(FilterFunctionKind.DropShadow);
        f.OffsetX.Should().BeApproximately(2, 0.001);
        f.OffsetY.Should().BeApproximately(3, 0.001);
        f.Amount.Should().BeApproximately(4, 0.001);
        f.Color.Should().Be(CssColor.Black);
    }

    [TestMethod]
    public void Builder_emits_no_bracket_without_a_filter()
    {
        var dl = Build("<body><div style=\"background-color:#ff0000;width:100px;height:100px\">x</div></body>");
        dl.Items.OfType<PushFilter>().Should().BeEmpty();
        dl.Items.OfType<PopFilter>().Should().BeEmpty();
        dl.Items.OfType<DrawBackdropFilter>().Should().BeEmpty();
    }

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#FilterProperty", section: "10.1")]
    public void Builder_drops_the_whole_list_when_one_function_is_unknown()
    {
        // §10.1 — one invalid function invalidates the whole chain.
        var dl = Build("<body><div style=\"background-color:#ff0000;width:100px;height:100px;filter:blur(4px) bogus(3)\">x</div></body>");
        dl.Items.OfType<PushFilter>().Should().BeEmpty();
    }

    [TestMethod]
    [Spec("css-filter-effects-2", "https://drafts.fxtf.org/filter-effects-2/#BackdropFilterProperty", section: "6")]
    public void Builder_emits_backdrop_filter_before_the_elements_own_background()
    {
        var dl = Build("<body><div style=\"background-color:#00ff00;width:100px;height:100px;backdrop-filter:blur(10px)\">x</div></body>");

        var items = dl.Items.ToList();
        var backdropIdx = items.FindIndex(i => i is DrawBackdropFilter);
        backdropIdx.Should().BeGreaterThanOrEqualTo(0, "backdrop-filter must emit a DrawBackdropFilter item");

        var backdrop = (DrawBackdropFilter)items[backdropIdx];
        backdrop.Filters.Should().HaveCount(1);
        backdrop.Filters[0].Kind.Should().Be(FilterFunctionKind.Blur);
        backdrop.Filters[0].Amount.Should().BeApproximately(10, 0.001);

        var fillIdx = items.FindIndex(i => i is FillRect { Color: { R: 0, G: 255, B: 0 } });
        fillIdx.Should().BeGreaterThan(backdropIdx, "the element's own background paints over the filtered patch");
    }

    // ---- End to end: CSS → builder → backend --------------------------------

    [TestMethod]
    [Spec("css-filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#funcdef-filter-grayscale", section: "10.1")]
    public void Filtered_element_renders_grayscale_end_to_end()
    {
        var dl = Build("<body style=\"margin:0\"><div style=\"background-color:#ff0000;width:100px;height:100px;filter:grayscale(1)\">x</div></body>");

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(dl, new LayoutSize(400, 400));

        var px = bmp.GetPixel(80, 50);
        Math.Abs(px.R - px.G).Should().BeLessThan(10, "the red box must render grayscaled");
        ((int)px.R).Should().BeInRange(30, 90);
    }

    // ---- Filter Effects 2 §6: the backdrop root -------------------------------

    private const string BackdropRootUrl = "https://drafts.fxtf.org/filter-effects-2/#BackdropRoot";
    private const string BlendedSibling =
        "<div style='position:absolute;left:0;top:96px;width:4px;height:4px;background:#888;mix-blend-mode:multiply'></div>";

    /// <summary>
    /// A black stripe at y 40 to 60 inside a container, under a frosted header
    /// at (50, 10) to (150, 90) that blurs it with σ = 6 px.
    /// </summary>
    private static RenderedBitmap PaintFrostedHeader(string containerStyle, string headerStyle, string extra = "", float scale = 1f)
    {
        var html = "<body style='margin:0;background:#fff'>"
            + $"<div style='position:relative;height:100px;{containerStyle}'>"
            + "<div style='position:absolute;left:0;top:40px;width:200px;height:20px;background:#000'></div>"
            + $"<div style='position:absolute;left:50px;top:10px;width:100px;height:80px;backdrop-filter:blur(6px);{headerStyle}'></div>"
            + extra
            + "</div></body>";
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance)
            .LayoutDocument(HtmlParser.Parse(html), new LayoutSize(200, 100));
        return new Painter().PaintCpuViewport(root, new LayoutRect(0, 0, 200, 100), scale);
    }

    private static void ShouldBlurTheStripeUnderTheHeaderOnly(RenderedBitmap bmp, int scale = 1)
    {
        bmp.GetPixel(20 * scale, 36 * scale).R.Should().BeGreaterThan(245, "beside the header the stripe edge stays hard");
        bmp.GetPixel(100 * scale, 36 * scale).R.Should().BeLessThan(230, "under the header the stripe edge blurs upward");
        bmp.GetPixel(100 * scale, 36 * scale).R.Should().BeGreaterThan(60, "under the header the stripe edge is not hard black");
    }

    [TestMethod]
    [Spec("css-filter-effects-2", BackdropRootUrl, section: "6")]
    [DataRow("opacity:0.99")]
    [DataRow("filter:brightness(1)")]
    [DataRow("mix-blend-mode:multiply")]
    [DataRow("transform:translate(1px,0)")]
    [DataRow("transform:translate(1px,0);opacity:0.99")]
    [DataRow("transform:rotate(180deg)")]
    public void Backdrop_filter_reads_the_content_its_backdrop_root_painted_so_far(string containerStyle)
    {
        using var bmp = PaintFrostedHeader(containerStyle, headerStyle: "");

        ShouldBlurTheStripeUnderTheHeaderOnly(bmp);
    }

    [TestMethod]
    [Spec("css-filter-effects-2", BackdropRootUrl, section: "6")]
    [DataRow("opacity:0.99")]
    [DataRow("filter:brightness(1)")]
    [DataRow("mix-blend-mode:darken")]
    public void Backdrop_filter_of_an_element_with_its_own_group_reads_the_enclosing_backdrop_root(string headerStyle)
    {
        using var bmp = PaintFrostedHeader(containerStyle: "opacity:0.99", headerStyle);

        ShouldBlurTheStripeUnderTheHeaderOnly(bmp);
    }

    [TestMethod]
    [Spec("css-filter-effects-2", BackdropRootUrl, section: "6")]
    public void Backdrop_filter_reads_through_an_isolation_group_that_is_not_a_backdrop_root()
    {
        // The blended sibling makes the z-index:0 container an isolated
        // group, which is not one of the backdrop root triggers.
        using var bmp = PaintFrostedHeader("z-index:0", headerStyle: "", BlendedSibling);

        ShouldBlurTheStripeUnderTheHeaderOnly(bmp);
    }

    [TestMethod]
    [Spec("css-filter-effects-2", BackdropRootUrl, section: "6")]
    public void Backdrop_filter_inside_a_faded_container_blurs_at_device_scale()
    {
        using var bmp = PaintFrostedHeader("opacity:0.99", headerStyle: "", scale: 2f);

        ShouldBlurTheStripeUnderTheHeaderOnly(bmp, scale: 2);
    }

    [TestMethod]
    [Spec("css-filter-effects-2", BackdropRootUrl, section: "6")]
    public void Backdrop_filter_does_not_read_content_behind_its_backdrop_root()
    {
        // The stripe paints outside the faded container, so the container's
        // surface under the header is transparent and stays unblurred.
        var html = "<body style='margin:0;background:#fff'>"
            + "<div style='position:absolute;left:0;top:40px;width:200px;height:20px;background:#000'></div>"
            + "<div style='position:relative;height:100px;opacity:0.99'>"
            + "<div style='position:absolute;left:50px;top:10px;width:100px;height:80px;backdrop-filter:blur(6px)'></div>"
            + "</div></body>";
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance)
            .LayoutDocument(HtmlParser.Parse(html), new LayoutSize(200, 100));
        using var bmp = new Painter().PaintCpuViewport(root, new LayoutRect(0, 0, 200, 100), 1f);

        bmp.GetPixel(100, 36).R.Should().BeGreaterThan(245, "the stripe is behind the backdrop root");
    }
}
