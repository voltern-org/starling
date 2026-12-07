// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.PropertiesValues;
using Starling.Dom;

namespace Starling.Css.Spec.Tests.HtmlRendering;

/// <summary>
/// The computed style that
/// <see href="https://html.spec.whatwg.org/multipage/rendering.html#presentational-hints">HTML §15.2</see>
/// presentational hints give elements: author declarations of zero
/// specificity that any author rule overrides.
/// </summary>
[TestClass]
[Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#presentational-hints", section: "15.2")]
public sealed class PresentationalHintTests
{
    private static Element Body(out Document doc)
    {
        doc = new Document();
        var html = doc.CreateElement("html");
        doc.AppendChild(html);
        return (Element)html.AppendChild(doc.CreateElement("body"));
    }

    private static Element Add(Node parent, string tag, params (string Name, string Value)[] attributes)
    {
        var element = parent.OwnerDocument!.CreateElement(tag);
        foreach (var (name, value) in attributes)
        {
            element.SetAttribute(name, value);
        }

        parent.AppendChild(element);
        return element;
    }

    private static StyleEngine Engine(string css = "")
    {
        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: true);
        if (css.Length > 0)
        {
            engine.AddStyleSheet(CssParser.ParseStyleSheet(css));
        }

        return engine;
    }

    private static string Value(StyleEngine engine, Element element, string property) => engine.Compute(element).GetPropertyValue(property);

    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#tables-2", section: "15.3.8")]
    [TestMethod]
    [DataRow("groups", "solid", "solid", "none", "none", "none")]
    [DataRow("ROWS", "none", "none", "solid", "none", "none")]
    [DataRow("cols", "none", "none", "none", "solid", "none")]
    [DataRow("all", "none", "none", "none", "solid", "solid")]
    [DataRow("none", "none", "none", "none", "none", "none")]
    public void Rules_selects_the_collapsed_edges_of_its_table_parts(
        string rules, string groupBlock, string groupInline, string rowBlock, string cellInline, string cellBlock)
    {
        var table = Add(Body(out _), "table", ("rules", rules));
        var columns = Add(table, "colgroup");
        var group = Add(table, "tbody");
        var row = Add(group, "tr");
        var cell = Add(row, "td");
        var engine = Engine();

        Value(engine, table, "border-collapse").Should().Be("collapse");
        Value(engine, table, "border-top-style").Should().Be("hidden");
        Value(engine, group, "border-top-style").Should().Be(groupBlock);
        Value(engine, columns, "border-left-style").Should().Be(groupInline);
        Value(engine, row, "border-top-style").Should().Be(rowBlock);
        Value(engine, cell, "border-left-style").Should().Be(cellInline);
        Value(engine, cell, "border-top-style").Should().Be(cellBlock);
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#tables-2", section: "15.3.8")]
    [SpecFact]
    public void Table_attributes_style_the_table_and_reach_its_cells()
    {
        var body = Body(out _);
        var table = Add(body, "table", ("bgcolor", "#00ff00"), ("width", "200"), ("cellspacing", "4"), ("cellpadding", "3"), ("border", "2"), ("align", "center"));
        var row = Add(Add(table, "tbody"), "tr", ("valign", "top"), ("height", "30"));
        var cell = Add(row, "td", ("bgcolor", "red"), ("align", "right"), ("nowrap", ""), ("width", "50%"));
        var engine = Engine();

        Value(engine, table, "background-color").Should().Be("rgb(0, 255, 0)");
        Value(engine, table, "width").Should().Be("200px");
        Value(engine, table, "border-spacing").Should().Be("4px");
        Value(engine, table, "border-top-width").Should().Be("2px");
        Value(engine, table, "border-top-style").Should().Be("outset");
        Value(engine, table, "margin-left").Should().Be("auto");
        Value(engine, row, "vertical-align").Should().Be("top");
        Value(engine, row, "height").Should().Be("30px");
        Value(engine, cell, "background-color").Should().Be("rgb(255, 0, 0)");
        Value(engine, cell, "text-align").Should().Be("right");
        Value(engine, cell, "white-space").Should().Be("nowrap");
        Value(engine, cell, "width").Should().Be("50%");
        Value(engine, cell, "padding-left").Should().Be("3px");
        Value(engine, cell, "border-left-width").Should().Be("1px");
        Value(engine, cell, "border-left-style").Should().Be("inset");
        Value(engine, cell, "vertical-align").Should().Be("top", "the UA sheet makes a cell inherit vertical-align from its row");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#presentational-hints", section: "15.2")]
    [SpecFact]
    public void Any_author_rule_overrides_a_hint()
    {
        var body = Body(out _);
        var cell = Add(Add(Add(body, "table"), "tr"), "td", ("bgcolor", "red"), ("width", "40"));
        var engine = Engine("* { background-color: rgb(0, 0, 255) } :where(td) { width: 10px }");

        Value(engine, cell, "background-color").Should().Be("rgb(0, 0, 255)");
        Value(engine, cell, "width").Should().Be("10px");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#phrasing-content-3", section: "15.3.3")]
    [SpecFact]
    public void Font_and_body_attributes_set_colors_fonts_and_margins()
    {
        var body = Body(out _);
        body.SetAttribute("text", "#0000ff");
        body.SetAttribute("link", "lime");
        body.SetAttribute("marginwidth", "7");
        var font = Add(body, "font", ("color", "#f00"), ("face", "monospace"), ("size", "+2"));
        var small = Add(body, "font", ("size", "1"));
        var link = Add(body, "a", ("href", "#x"));
        var anchor = Add(body, "a");
        var engine = Engine();

        Value(engine, body, "color").Should().Be("rgb(0, 0, 255)");
        Value(engine, body, "margin-left").Should().Be("7px");
        Value(engine, font, "color").Should().Be("rgb(255, 0, 0)");
        Value(engine, font, "font-family").Should().Be("monospace");
        Value(engine, font, "font-size").Should().Be("24px", "size +2 is x-large");
        Value(engine, small, "font-size").Should().Be("10px", "size 1 is x-small");
        Value(engine, link, "color").Should().Be("rgb(0, 255, 0)");
        Value(engine, anchor, "color").Should().Be("rgb(0, 0, 255)", "an a without href is not a link and inherits");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#flow-content-3", section: "15.3.4")]
    [SpecFact]
    public void Align_hspace_and_vspace_place_blocks_and_embedded_content()
    {
        var body = Body(out _);
        var div = Add(body, "div", ("align", "center"));
        var p = Add(body, "p", ("align", "JUSTIFY"));
        var left = Add(body, "img", ("align", "left"), ("hspace", "5"), ("vspace", "2"), ("width", "30"), ("height", "10"), ("border", "1"));
        var middle = Add(body, "img", ("align", "absmiddle"));
        var engine = Engine();

        Value(engine, div, "text-align").Should().Be("center");
        Value(engine, p, "text-align").Should().Be("justify");
        Value(engine, left, "float").Should().Be("left");
        Value(engine, left, "margin-left").Should().Be("5px");
        Value(engine, left, "margin-top").Should().Be("2px");
        Value(engine, left, "width").Should().Be("30px");
        Value(engine, left, "height").Should().Be("10px");
        Value(engine, left, "border-top-width").Should().Be("1px");
        Value(engine, middle, "vertical-align").Should().Be("middle");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#bidi-rendering", section: "15.3.5")]
    [SpecFact]
    public void Dir_sets_direction_from_the_attribute_and_inherits_it()
    {
        var body = Body(out _);
        var rtl = Add(body, "div", ("dir", "rtl"));
        var child = Add(rtl, "span");
        var auto = Add(body, "div", ("dir", "auto"));
        var engine = Engine();

        Value(engine, rtl, "direction").Should().Be("rtl");
        Value(engine, rtl, "unicode-bidi").Should().Be("isolate");
        Value(engine, child, "direction").Should().Be("rtl");
        Value(engine, auto, "direction").Should().Be("ltr");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/common-microsyntaxes.html#rules-for-parsing-a-legacy-colour-value", section: "2.3.6.4")]
    [TestMethod]
    [DataRow("red", "rgb(255, 0, 0)")]
    [DataRow("#abc", "rgb(170, 187, 204)")]
    [DataRow("ff0000", "rgb(255, 0, 0)")]
    [DataRow("chucknorris", "rgb(192, 0, 0)")]
    [DataRow("#1234567890", "rgb(18, 86, 144)")]
    [DataRow(" #0f0 ", "rgb(0, 255, 0)")]
    public void Legacy_color_values_parse_like_html(string attribute, string color)
    {
        var body = Body(out _);
        var font = Add(body, "font", ("color", attribute));

        Value(Engine(), font, "color").Should().Be(color);
    }
}
