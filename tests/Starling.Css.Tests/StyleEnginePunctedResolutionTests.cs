using AwesomeAssertions;
using Starling.Common.Text;
using Starling.Css.Cascade;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Spec;
using Starling.Css.PropertiesValues;
namespace Starling.Css.Tests;

[TestClass]
public sealed class StyleEnginePunctedResolutionTests
{
    private static (Element el, StyleEngine engine) Setup(string css)
    {
        var doc = new Document();
        var el = doc.CreateElement("div");
        doc.AppendChild(el);
        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet(css));
        return (el, engine);
    }

    // ---------- A.5 — UsedValue / containing-block percentage resolution ----------

    [TestMethod]
    public void UsedValue_resolves_percentage_against_containing_block()
    {
        var (el, engine) = Setup("div { width: 50%; }");
        var style = engine.Compute(el);
        var used = style.UsedValue(PropertyId.Width, CssResolutionContext.Default with { PercentageBasisPx = 800 });
        used.Should().BeOfType<CssLength>().Which.Value.Should().Be(400);
    }

    [TestMethod]
    public void UsedLengthPx_resolves_percentage_directly_to_pixels()
    {
        var (el, engine) = Setup("div { width: 75%; }");
        var style = engine.Compute(el);
        var px = style.UsedLengthPx(PropertyId.Width, containingBlockPx: 400, CssResolutionContext.Default);
        px.Should().Be(300);
    }

    [TestMethod]
    public void UsedLengthPx_passes_through_absolute_lengths()
    {
        var (el, engine) = Setup("div { margin-left: 24px; }");
        var style = engine.Compute(el);
        var px = style.UsedLengthPx(PropertyId.MarginLeft, containingBlockPx: 1000, CssResolutionContext.Default);
        px.Should().Be(24);
    }

    [TestMethod]
    public void UsedValue_resolves_calc_with_percentage_at_layout_time()
    {
        var (el, engine) = Setup("div { width: calc(50% + 20px); }");
        var style = engine.Compute(el);
        var used = style.UsedValue(PropertyId.Width, CssResolutionContext.Default with { PercentageBasisPx = 600 });
        used.Should().BeOfType<CssLength>().Which.Value.Should().Be(320);
    }

    // ---------- A.6 — Real cq* via ContainerSizeLookup ----------

    [TestMethod]
    public void ContainerSizeLookup_supplies_cqw_size()
    {
        var doc = new Document();
        var container = doc.CreateElement("div");
        var child = doc.CreateElement("p");
        container.AppendChild(child);
        doc.AppendChild(container);

        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet("p { width: 50cqw; }"));
        engine.ContainerSizeLookup = el => el == container ? new QueryContainer(400, 200) : null;

        var style = engine.Compute(child);
        style.GetLength(PropertyId.Width).Value.Should().Be(200);
    }

    [TestMethod]
    public void ContainerSizeLookup_supplies_cqh_size()
    {
        var doc = new Document();
        var container = doc.CreateElement("div");
        var child = doc.CreateElement("p");
        container.AppendChild(child);
        doc.AppendChild(container);

        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet("p { height: 50cqh; }"));
        engine.ContainerSizeLookup = el => el == container ? new QueryContainer(400, 600) : null;

        var style = engine.Compute(child);
        style.GetLength(PropertyId.Height).Value.Should().Be(300);
    }

    [TestMethod]
    public void ContainerSizeLookup_cqmin_uses_smaller_dimension()
    {
        var doc = new Document();
        var container = doc.CreateElement("div");
        var child = doc.CreateElement("p");
        container.AppendChild(child);
        doc.AppendChild(container);

        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet("p { width: 100cqmin; }"));
        engine.ContainerSizeLookup = el => el == container ? new QueryContainer(500, 200) : null;

        var style = engine.Compute(child);
        style.GetLength(PropertyId.Width).Value.Should().Be(200);
    }

    [TestMethod]
    public void ContainerSizeLookup_walks_up_to_nearest_container()
    {
        var doc = new Document();
        var grandparent = doc.CreateElement("section");
        var parent = doc.CreateElement("div");
        var child = doc.CreateElement("p");
        grandparent.AppendChild(parent);
        parent.AppendChild(child);
        doc.AppendChild(grandparent);

        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet("p { width: 50cqw; }"));
        // parent is NOT a container, grandparent IS.
        engine.ContainerSizeLookup = el => el == grandparent ? new QueryContainer(1000, 400) : null;

        var style = engine.Compute(child);
        style.GetLength(PropertyId.Width).Value.Should().Be(500);
    }

    [TestMethod]
    public void Cqw_without_lookup_falls_back_to_small_viewport()
    {
        var (el, engine) = Setup("div { width: 50cqw; }");
        engine.MediaContext = MediaContext.Default with { ViewportWidthPx = 600 };
        // No ContainerSizeLookup set — fallback to viewport.
        var style = engine.Compute(el);
        style.GetLength(PropertyId.Width).Value.Should().Be(300);
    }

    // ---------- A.7 — IFontMetricsProvider for ex/cap/ch/ic ----------

    [TestMethod]
    public void Unused_font_metrics_stay_unmeasured_until_a_descendant_uses_the_root_line_height()
    {
        var (root, engine) = Setup("div { width: 80%; padding: 1em; } span { font-size: 30px; }");
        var child = root.OwnerDocument!.CreateElement("span");
        root.AppendChild(child);
        var metrics = new DeferredMetrics();
        engine.FontMetrics = metrics;

        var style = engine.Compute(root);
        style.GetLength(PropertyId.PaddingTop).Value.Should().Be(16);
        metrics.Measurements.Should().Be(0);

        child.SetAttribute("style", "width: 2rlh");
        engine.Compute(child).GetLength(PropertyId.Width).Value.Should().Be(46);
        metrics.Measurements.Should().Be(1);
    }

    private sealed class DeferredMetrics : IDeferredFontMetricsProvider
    {
        public int Measurements { get; private set; }

        public FontMetrics Resolve(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx)
        {
            Measurements++;
            return new FontMetrics(9, 14, 11, 20, fontSizePx + 7);
        }

        public Lazy<FontMetrics> ResolveDeferred(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx)
            => new(() => Resolve(fontFamily, fontSizePx, selection, opticalSizePx));
    }

    private sealed class FakeFontMetrics : IFontMetricsProvider
    {
        public string? LastFamily;
        public double LastSize;
        public FontSelection LastSelection;

        public FontMetrics Resolve(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx)
        {
            LastFamily = fontFamily;
            LastSize = fontSizePx;
            LastSelection = selection;
            return new FontMetrics(
                XHeightPx: 9,
                CapHeightPx: 14,
                ZeroAdvancePx: 11,
                IcAdvancePx: 20,
                NormalLineHeightPx: 23);
        }
    }

    [TestMethod]
    public void Ex_resolves_against_provider_xheight()
    {
        var (el, engine) = Setup("div { padding-top: 2ex; }");
        engine.FontMetrics = new FakeFontMetrics();
        var style = engine.Compute(el);
        // 2 * 9 = 18
        style.GetLength(PropertyId.PaddingTop).Value.Should().Be(18);
    }

    [TestMethod]
    public void Cap_resolves_against_provider_capheight()
    {
        var (el, engine) = Setup("div { padding-top: 1cap; }");
        engine.FontMetrics = new FakeFontMetrics();
        var style = engine.Compute(el);
        style.GetLength(PropertyId.PaddingTop).Value.Should().Be(14);
    }

    [TestMethod]
    public void Ch_resolves_against_provider_zero_advance()
    {
        var (el, engine) = Setup("div { width: 4ch; }");
        engine.FontMetrics = new FakeFontMetrics();
        var style = engine.Compute(el);
        style.GetLength(PropertyId.Width).Value.Should().Be(44);
    }

    [TestMethod]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#font-optical-sizing-def", section: "7.9")]
    public void Ch_is_measured_at_the_optical_size_the_text_uses()
    {
        var (el, engine) = Setup("div { font-size: 20px; width: 10ch; }");
        engine.FontMetrics = new OpticalSizeMetrics();
        engine.Compute(el).GetLength(PropertyId.Width).Value.Should().Be(80, "opsz 20 narrows the '0' to 8px");

        var (none, noneEngine) = Setup("div { font-size: 20px; width: 10ch; font-optical-sizing: none; }");
        noneEngine.FontMetrics = new OpticalSizeMetrics();
        noneEngine.Compute(none).GetLength(PropertyId.Width).Value.Should().Be(100);
    }

    // A font whose '0' is 10px wide by default and 8px at optical size 20.
    private sealed class OpticalSizeMetrics : IFontMetricsProvider
    {
        public FontMetrics Resolve(string fontFamily, double fontSizePx, FontSelection selection, double? opticalSizePx)
            => new(XHeightPx: 9, CapHeightPx: 14, ZeroAdvancePx: opticalSizePx == 20 ? 8 : 10, IcAdvancePx: 20, NormalLineHeightPx: 23);
    }

    [TestMethod]
    public void Lh_resolves_normal_line_height_from_the_provider()
    {
        var (el, engine) = Setup("div { line-height: normal; padding-top: 2lh; }");
        engine.FontMetrics = new FakeFontMetrics();
        engine.Compute(el).GetLength(PropertyId.PaddingTop).Value.Should().Be(46);
    }

    [TestMethod]
    public void Ic_resolves_against_provider_ic_advance()
    {
        var (el, engine) = Setup("div { width: 3ic; }");
        engine.FontMetrics = new FakeFontMetrics();
        var style = engine.Compute(el);
        style.GetLength(PropertyId.Width).Value.Should().Be(60);
    }

    [TestMethod]
    public void FontMetrics_provider_receives_cascaded_font_spec()
    {
        var (el, engine) = Setup("""
            div { font-family: "Helvetica"; font-size: 18px; font-style: italic; font-weight: 700; font-stretch: condensed; padding: 1ex; }
            """);
        var fake = new FakeFontMetrics();
        engine.FontMetrics = fake;
        engine.Compute(el);
        fake.LastFamily.Should().Be("Helvetica");
        fake.LastSize.Should().Be(18);
        fake.LastSelection.Should().Be(new FontSelection(700f, 75f, FontStyleRequest.Italic));
    }

    [TestMethod]
    public void Heuristic_provider_is_the_default()
    {
        var (el, engine) = Setup("div { padding-top: 2ex; }");
        // Default provider returns font-size * 0.5 for x-height.
        var style = engine.Compute(el);
        // 2 * (16 * 0.5) = 16
        style.GetLength(PropertyId.PaddingTop).Value.Should().Be(16);
    }
}
