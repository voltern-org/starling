// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.PropertiesValues;
using Starling.Dom;

namespace Starling.Css.Spec.Tests.CssScope1;

/// <summary>
/// The computed style that <c>@scope</c> rules give elements, per
/// <see href="https://drafts.csswg.org/css-cascade-6/#scoped-styles">CSS Cascade 6 §2.5</see>
/// and the scope proximity step of §6.3.
/// </summary>
[TestClass]
[Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#scoped-styles", section: "2.5")]
public sealed class ScopedStyleCascadeTests
{
    private static readonly ShadowRootInit Open = new()
    {
        Mode = ShadowRootMode.Open,
        DelegatesFocus = false,
        SlotAssignment = SlotAssignmentMode.Named,
        Clonable = false,
        Serializable = false,
    };

    private static StyleEngine Engine(string css)
    {
        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet(css));
        return engine;
    }

    private static Element Body()
    {
        var doc = new Document();
        var html = doc.CreateElement("html");
        doc.AppendChild(html);
        return (Element)html.AppendChild(doc.CreateElement("body"));
    }

    private static Element Add(Node parent, string tag, string? className = null)
    {
        var element = parent.OwnerDocument!.CreateElement(tag);
        if (className is not null)
        {
            element.SetAttribute("class", className);
        }

        parent.AppendChild(element);
        return element;
    }

    private static double Px(StyleEngine engine, Element element, PropertyId property) => engine.Compute(element).GetLength(property).Value;

    [Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#scope-nesting")]
    [SpecFact]
    public void Name_definitions_inside_a_scope_apply_outside_its_root()
    {
        var element = Add(Body(), "p");
        var engine = Engine("""
            @scope (.missing) {
                @property --gap { syntax: "<length>"; inherits: false; initial-value: 13px; }
                @keyframes pulse { to { opacity: 0.5 } }
                p { --scoped: yes; }
            }
            p { padding-left: var(--gap); }
            """);

        Px(engine, element, PropertyId.PaddingLeft).Should().Be(13);
        engine.Compute(element).GetPropertyValue("--scoped").Should().BeEmpty();
        engine.AnimationEngine.HasKeyframes("pulse").Should().BeTrue();
    }

    [Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#scope-limits", section: "2.5.1")]
    [SpecFact]
    public void Scoped_rules_reach_from_the_root_down_to_but_not_into_a_limit()
    {
        // <div class=card><p/><div class=footer><p/></div></div><p/>
        var body = Body();
        var card = Add(body, "div", "card");
        var inside = Add(card, "p");
        var footer = Add(card, "div", "footer");
        var limited = Add(footer, "p");
        var outside = Add(body, "p");
        var engine = Engine("@scope (.card) to (.footer) { p, div { margin-left: 5px } }");

        Px(engine, inside, PropertyId.MarginLeft).Should().Be(5);
        Px(engine, footer, PropertyId.MarginLeft).Should().Be(0, "the limit itself is outside the scope");
        Px(engine, limited, PropertyId.MarginLeft).Should().Be(0);
        Px(engine, outside, PropertyId.MarginLeft).Should().Be(0);
    }

    [Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#scoped-rules", section: "2.5.2")]
    [SpecFact]
    public void Scope_matches_the_root_and_ampersand_adds_no_specificity()
    {
        var body = Body();
        var card = Add(body, "div", "card");
        var child = Add(card, "p");
        var grandchild = Add(Add(card, "section"), "p");
        var engine = Engine("""
            @scope (.card) {
              :scope { margin-left: 3px; margin-right: 5px; }
              & { margin-top: 5px; }
              > p { padding-left: 2px; }
            }
            .card { margin-right: 1px; margin-top: 1px; }
            """);

        Px(engine, card, PropertyId.MarginLeft).Should().Be(3);
        Px(engine, card, PropertyId.MarginRight).Should().Be(5, ":scope ties .card on specificity and wins on proximity");
        Px(engine, card, PropertyId.MarginTop).Should().Be(1, "& is :where(:scope), which .card outweighs");
        Px(engine, child, PropertyId.PaddingLeft).Should().Be(2);
        Px(engine, grandchild, PropertyId.PaddingLeft).Should().Be(0, "> p is relative to the root");
    }

    [Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#cascade-proximity", section: "6.3")]
    [SpecFact]
    public void The_nearer_scoping_root_wins_before_order_of_appearance()
    {
        // <div class=dark><div class=light><p/></div></div>
        var body = Body();
        var p = Add(Add(Add(body, "div", "dark"), "div", "light"), "p");
        var engine = Engine("""
            @scope (.light) { p { margin-left: 1px; } }
            @scope (.dark) { p { margin-left: 2px; } }
            #none, p.x, p { margin-top: 9px; }
            @scope (.dark) { p { margin-top: 2px; } }
            """);

        Px(engine, p, PropertyId.MarginLeft).Should().Be(1);
        Px(engine, p, PropertyId.MarginTop).Should().Be(2, "a scoped rule beats an unscoped one of equal specificity");
    }

    [Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#scoped-rules", section: "2.5.2")]
    [SpecFact]
    public void Declarations_directly_in_scope_style_the_root()
    {
        var body = Body();
        var card = Add(body, "div", "card");
        var child = Add(card, "div");
        var engine = Engine("@scope (.card) { margin-left: 4px; p { margin-top: 1px; } }");

        Px(engine, card, PropertyId.MarginLeft).Should().Be(4);
        Px(engine, child, PropertyId.MarginLeft).Should().Be(0);
    }

    [Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#scope-atrule", section: "2.5.1")]
    [SpecFact]
    public void Scope_without_a_prelude_is_rooted_at_the_parent_of_its_style_element()
    {
        // <div><style/><p/></div><p/>
        var body = Body();
        var holder = Add(body, "div");
        var style = Add(holder, "style");
        var inside = Add(holder, "p");
        var outside = Add(body, "p");
        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet("@scope { p { margin-left: 4px; } :scope { margin-top: 2px; } }") with { OwnerNode = style });

        Px(engine, inside, PropertyId.MarginLeft).Should().Be(4);
        Px(engine, holder, PropertyId.MarginTop).Should().Be(2);
        Px(engine, outside, PropertyId.MarginLeft).Should().Be(0);
    }

    [Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#scope-atrule", section: "2.5.1")]
    [SpecFact]
    public void Scope_without_a_prelude_in_a_shadow_tree_is_rooted_at_the_host()
    {
        var body = Body();
        var host = Add(body, "div");
        var root = host.AttachShadow(Open);
        var style = Add(root, "style");
        var p = Add(root, "p");
        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet("@scope { > p { margin-left: 4px; } }") with { OwnerNode = style }, root);

        Px(engine, p, PropertyId.MarginLeft).Should().Be(4);
    }

    [Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#scope-atrule", section: "2.5.1")]
    [SpecFact]
    public void A_nested_scope_finds_its_roots_inside_the_outer_scope()
    {
        // <div class=outer><div class=inner><p/></div><section><div class=inner><p/></div></section></div><div class=inner><p/></div>
        var body = Body();
        var outer = Add(body, "div", "outer");
        var near = Add(Add(outer, "div", "inner"), "p");
        var deep = Add(Add(Add(outer, "section"), "div", "inner"), "p");
        var away = Add(Add(body, "div", "inner"), "p");
        var engine = Engine("@scope (.outer) { @scope (:scope > .inner) { p { margin-left: 7px; } } }");

        Px(engine, near, PropertyId.MarginLeft).Should().Be(7);
        Px(engine, deep, PropertyId.MarginLeft).Should().Be(0);
        Px(engine, away, PropertyId.MarginLeft).Should().Be(0);
    }

    [Spec("css-cascade-6", "https://drafts.csswg.org/css-cascade-6/#scope-atrule", section: "2.5.1")]
    [SpecFact]
    public void Scope_nested_in_a_style_rule_takes_ampersand_as_the_parent_selector()
    {
        var body = Body();
        var card = Add(body, "div", "card");
        var img = Add(card, "img");
        var other = Add(Add(body, "div"), "img");
        var engine = Engine(".card { @scope (& > img) { :scope { margin-left: 6px; } } @scope { img { margin-top: 3px; } } }");

        Px(engine, img, PropertyId.MarginLeft).Should().Be(6);
        Px(engine, img, PropertyId.MarginTop).Should().Be(3);
        Px(engine, other, PropertyId.MarginLeft).Should().Be(0);
        Px(engine, other, PropertyId.MarginTop).Should().Be(0);
    }
}
