using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Dom;
using Starling.Css.PropertiesValues;

namespace Starling.Css.Spec.Tests.CssContain3;

/// <summary>
/// Behavioral conformance for <c>@container</c> size-query evaluation
/// (<see href="https://www.w3.org/TR/css-contain-3/">CSS Containment 3</see> §5):
/// rules inside a matching container query apply to descendants; non-matching
/// ones do not. The container's size is supplied via
/// <see cref="StyleEngine.ContainerSizeLookup"/>.
/// </summary>
[TestClass]
[Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/", section: "5")]
public sealed class ContainerQueryEvaluationTests
{
    private static readonly Starling.Css.Values.CssColor Red = new(255, 0, 0);

    private static (StyleEngine Engine, Element Child) Setup(string css, double containerWidth, double containerHeight)
    {
        var doc = new Document();
        var container = doc.CreateElement("div");
        var child = doc.CreateElement("p");
        doc.AppendChild(container);
        container.AppendChild(child);
        var engine = new StyleEngine(new CustomPropertyRegistry())
        {
            ContainerSizeLookup = el => el == container ? new QueryContainer(containerWidth, containerHeight) : null,
        };
        engine.AddStyleSheet(CssParser.ParseStyleSheet(css));
        return (engine, child);
    }

    [Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#container-rule", section: "5.1")]
    [SpecFact]
    public void Container_query_applies_when_min_width_matches()
    {
        var (engine, child) = Setup("@container (min-width: 400px) { p { color: red; } }", 500, 200);
        engine.Compute(child).GetColor(PropertyId.Color).Should().Be(Red);
    }

    [Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#container-rule", section: "5.1")]
    [SpecFact]
    public void Container_query_does_not_apply_when_min_width_below_threshold()
    {
        var (engine, child) = Setup("@container (min-width: 400px) { p { color: red; } }", 300, 200);
        engine.Compute(child).GetColor(PropertyId.Color).Should().NotBe(Red);
    }

    [Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#size-container", section: "5.2")]
    [SpecFact]
    public void Container_query_max_width_and_range_syntax()
    {
        var (e1, c1) = Setup("@container (max-width: 400px) { p { color: red; } }", 300, 200);
        e1.Compute(c1).GetColor(PropertyId.Color).Should().Be(Red, "300px <= 400px");

        var (e2, c2) = Setup("@container (width > 400px) { p { color: red; } }", 500, 200);
        e2.Compute(c2).GetColor(PropertyId.Color).Should().Be(Red, "500px > 400px");

        var (e3, c3) = Setup("@container (width > 400px) { p { color: red; } }", 350, 200);
        e3.Compute(c3).GetColor(PropertyId.Color).Should().NotBe(Red, "350px is not > 400px");
    }

    [Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#container-rule", section: "5.1")]
    [SpecFact]
    public void Named_container_query_only_matches_the_named_container()
    {
        // `@container nonexistent (min-width: 400px)` does not match when no
        // ancestor container has that name.
        var (engine, child) = Setup("@container nonexistent (min-width: 400px) { p { color: red; } }", 500, 200);
        engine.Compute(child).GetColor(PropertyId.Color).Should().NotBe(Red);
    }

    [Spec("css-conditional-5", "https://drafts.csswg.org/css-conditional-5/#container-rule")]
    [SpecFact]
    public void Viewport_only_features_are_unknown_in_container_conditions()
    {
        var (engine, child) = Setup("""
            @container (width > 10px) and (color) { p { --and: yes; } }
            @container (width < 10px) or (color) { p { --or: yes; } }
            @container not ((width < 10px) or (monochrome)) { p { --negated: yes; } }
            @container (width > 10px) or (color) { p { --known: yes; } }
            @container not ((width < 10px) and (color)) { p { --false: yes; } }
            """, 100, 20);

        var style = engine.Compute(child);
        style.GetPropertyValue("--and").Should().BeEmpty();
        style.GetPropertyValue("--or").Should().BeEmpty();
        style.GetPropertyValue("--negated").Should().BeEmpty();
        style.GetPropertyValue("--known").Should().Be("yes");
        style.GetPropertyValue("--false").Should().Be("yes");
    }

    [Spec("css-conditional-5", "https://drafts.csswg.org/css-conditional-5/#aspect-ratio")]
    [SpecFact]
    public void A_zero_width_container_has_a_zero_aspect_ratio()
    {
        var (engine, child) = Setup("""
            @container (aspect-ratio) { p { --ratio: present; } }
            @container (aspect-ratio: 0 / 1) { p { --zero: yes; } }
            @container (aspect-ratio > 0 / 1) { p { --positive: yes; } }
            """, 0, 40);

        var style = engine.Compute(child);
        style.GetPropertyValue("--ratio").Should().Be("present");
        style.GetPropertyValue("--zero").Should().Be("yes");
        style.GetPropertyValue("--positive").Should().BeEmpty();
    }

    [Spec("css-conditional-5", "https://drafts.csswg.org/css-conditional-5/#style-container")]
    [SpecFact]
    public void Style_container_query_evaluates_the_parents_computed_custom_property()
    {
        var (engine, child) = Setup("""
            div { --theme: var(--palette); --palette: Dark; }
            @container style(--theme: Dark) { p { --equal: yes; } }
            @container style(--theme: dark) { p { --case: yes; } }
            @container (style(--theme)) and (not style(--missing)) { p { --present: yes; } }
            """, 0, 0);
        engine.ContainerSizeLookup = null;

        var style = engine.Compute(child);
        style.GetPropertyValue("--equal").Should().Be("yes");
        style.GetPropertyValue("--case").Should().BeEmpty();
        style.GetPropertyValue("--present").Should().Be("yes");
    }

    [Spec("css-conditional-5", "https://drafts.csswg.org/css-conditional-5/#style-container")]
    [SpecFact]
    public void A_named_style_query_uses_the_nearest_matching_ancestor_after_a_change()
    {
        var doc = new Document();
        var outer = doc.CreateElement("main");
        var inner = doc.CreateElement("div");
        var child = doc.CreateElement("p");
        doc.AppendChild(outer);
        outer.AppendChild(inner);
        inner.AppendChild(child);

        var engine = new StyleEngine(new CustomPropertyRegistry());
        engine.AddStyleSheet(CssParser.ParseStyleSheet("""
            main { container-name: card; --theme: Dark; }
            div { container-name: other; --theme: Light; }
            p { @container card (style(--theme: Dark)) { color: red; } }
            """));
        var cache = new CascadeCache();
        engine.Compute(child, null, cache).GetColor(PropertyId.Color).Should().Be(Red);
        inner.SetAttribute("style", "container-name: card;");
        engine.InvalidateStyles(cache, [new InlineStyleChange(inner)]);
        engine.Compute(child, null, cache).GetColor(PropertyId.Color).Should().NotBe(Red);
    }

    [Spec("css-conditional-5", "https://drafts.csswg.org/css-conditional-5/#style-container")]
    [SpecFact]
    public void Registered_style_query_compares_computed_values_on_a_boxless_container()
    {
        var (engine, child) = Setup("""
            @property --gap { syntax: "<length>"; inherits: false; initial-value: 5px; }
            div { display: contents; container-type: inline-size; font-size: 10px; --gap: 20px; }
            @container (width > 0px) or style(--gap: 2em) { p { --equal: yes; } }
            @container style(--gap) { p { --changed: yes; } }
            @container (width > 0px) and style(--gap: 2em) { p { --both: yes; } }
            """, 0, 0);
        engine.ContainerSizeLookup = null;

        var style = engine.Compute(child);
        style.GetPropertyValue("--equal").Should().Be("yes");
        style.GetPropertyValue("--changed").Should().Be("yes");
        style.GetPropertyValue("--both").Should().BeEmpty();
    }

}
