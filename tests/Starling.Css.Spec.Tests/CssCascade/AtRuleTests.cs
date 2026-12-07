using AwesomeAssertions;
using Starling.Css.Parser;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Dom;
using Starling.Css.PropertiesValues;

namespace Starling.Css.Spec.Tests.CssCascade;

/// <summary>
/// At-rule conformance for <see href="https://drafts.csswg.org/css-cascade-5/">CSS Cascading and Inheritance Module Level 5</see>.
/// </summary>
[TestClass]
[Spec("css-cascade", "https://drafts.csswg.org/css-cascade-5/")]
public sealed class AtRuleTests
{

    /// <summary>Spec: <see href="https://drafts.csswg.org/css-cascade-5/#at-ruledef-import"/>
    /// <para>At-rule <c>@import</c>.</para>
    /// </summary>
    [Spec("css-cascade", "https://drafts.csswg.org/css-cascade-5/#at-ruledef-import")]
    [SpecFact]
    public void Parses_at_import()
    {
        var sheet = CssParser.ParseStyleSheet("@import url(\"styles.css\");");
        var at = sheet.Rules.OfType<AtRule>().Single();
        ImportRuleParser.TryParse(at, out var imp).Should().BeTrue();
        imp.Url.Should().Be("styles.css");
        imp.LayerName.Should().BeNull();
        imp.SupportsCondition.Should().BeNull();
    }

    /// <summary>Spec: <see href="https://drafts.csswg.org/css-cascade-5/#at-ruledef-layer"/>
    /// <para>At-rule <c>@layer</c>.</para>
    /// </summary>
    [Spec("css-cascade", "https://drafts.csswg.org/css-cascade-5/#at-ruledef-layer")]
    [SpecFact]
    public void Parses_at_layer()
    {
        // CSS Cascade 5 §6: unlayered styles beat layered styles for non-important.
        var doc = new Document();
        var p = doc.CreateElement("p");
        doc.AppendChild(p);
        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet("""
            @layer base { p { color: red; } }
            p { color: blue; }
            """));
        engine.Compute(p).GetColor(PropertyId.Color).Should().Be(new Starling.Css.Values.CssColor(0, 0, 255));
    }

    [Spec("css-cascade", "https://drafts.csswg.org/css-cascade-5/#layering")]
    [SpecFact]
    public void Name_definitions_follow_declared_layer_order_across_sheets()
    {
        var engine = new StyleEngine(new CustomPropertyRegistry());
        var order = CssParser.ParseStyleSheet("@layer base, theme;");
        engine.AddStyleSheet(order);
        engine.AddStyleSheet(CssParser.ParseStyleSheet("""
            @layer theme {
                @keyframes pulse { to { opacity: 0.5; } }
                @property --gap { syntax: "<length>"; inherits: false; initial-value: 15px; }
                @counter-style marker { system: cyclic; symbols: winner; }
            }
            """));
        engine.AddStyleSheet(CssParser.ParseStyleSheet("""
            @layer base {
                @keyframes pulse { to { opacity: 0.1; } }
                @property --gap { syntax: "<length>"; inherits: false; initial-value: 10px; }
                @counter-style marker { system: cyclic; symbols: other; }
            }
            """));

        engine.RegisteredProperties["--gap"].InitialValue.Should().Be("15px");
        engine.AnimationEngine.GetKeyframes("pulse")!.Frames[0].Declarations[0].Value.ToString().Should().Be("0.5");
        engine.CounterStyles.Render("marker", 1).Should().Contain("winner");

        engine.RemoveStyleSheet(order);
        engine.RegisteredProperties["--gap"].InitialValue.Should().Be("10px");
        engine.AnimationEngine.GetKeyframes("pulse")!.Frames[0].Declarations[0].Value.ToString().Should().Be("0.1");
        engine.CounterStyles.Render("marker", 1).Should().Contain("other");
    }

    [Spec("css-conditional-3", "https://drafts.csswg.org/css-conditional-3/#processing")]
    [SpecFact]
    public void Conditional_definitions_follow_the_current_media_and_supports_results()
    {
        var engine = new StyleEngine(new CustomPropertyRegistry());
        var sheet = CssParser.ParseStyleSheet("""
            @media (width > 500px) {
                @supports (display: grid) {
                    @property --gap { syntax: "<length>"; inherits: false; initial-value: 12px; }
                    @keyframes pulse { to { opacity: 0.5; } }
                    @counter-style marker { system: cyclic; symbols: winner; }
                }
                @supports (no-such-property: 1) { @keyframes absent { to { opacity: 1; } } }
            }
            """) with { Media = "screen" };
        engine.AddStyleSheet(sheet);

        engine.RegisteredProperties.Should().ContainKey("--gap");
        engine.AnimationEngine.HasKeyframes("pulse").Should().BeTrue();
        engine.AnimationEngine.HasKeyframes("absent").Should().BeFalse();
        engine.CounterStyles.Render("marker", 1).Should().Contain("winner");
        engine.MediaContext = engine.MediaContext with { ViewportWidthPx = 320 };
        engine.RegisteredProperties.Should().NotContainKey("--gap");
        engine.AnimationEngine.HasKeyframes("pulse").Should().BeFalse();
        engine.CounterStyles.Render("marker", 1).Should().NotContain("winner");
        engine.MediaContext = engine.MediaContext with { ViewportWidthPx = 800, MediaType = "print" };
        engine.AnimationEngine.HasKeyframes("pulse").Should().BeFalse();
        engine.MediaContext = engine.MediaContext with { MediaType = "screen" };
        engine.AnimationEngine.HasKeyframes("pulse").Should().BeTrue();
    }
}
