// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Layout.Incremental;
using Starling.Layout.Text;
using Starling.Layout.Verification;
using Starling.Spec;
using Starling.Css.PropertiesValues;

namespace Starling.Layout.Tests;

/// <summary>
/// <see href="https://www.w3.org/TR/css-lists-3/#auto-numbering">CSS Lists 3 §4</see>:
/// counters and their rendered text in generated content and markers.
/// </summary>
[TestClass]
public sealed class CounterLayoutTests
{
    [TestMethod]
    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#generate-a-counter", section: "2.2")]
    public void Generated_counter_uses_original_value_for_range_and_sign()
    {
        var root = Layout("""
            <body><p style="counter-reset: x -2"></p><p style="counter-reset: x -5"></p></body>
            """,
            """
            @counter-style wrapped {
                system: numeric;
                symbols: '0' '1' '2' '3' '4' '5' '6' '7' '8' '9';
                range: -3 3;
                negative: '(' ')';
                prefix: '#';
                suffix: '!';
            }
            p::before { content: counter(x, wrapped) }
            """);

        GeneratedTexts(root).Should().Equal("(2)", "-5");
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#nested-counters", section: "4.4")]
    public void Counters_join_every_nested_instance()
    {
        var root = Layout(
            "<body><ol><li>a</li><li>b<ol><li>c</li><li>d</li></ol></li><li>e</li></ol></body>",
            """ol { counter-reset: item } li { display: block; counter-increment: item } li::before { content: counters(item, ".") " " }""");

        GeneratedTexts(root).Should().Equal("1 ", "2 ", "2.1 ", "2.2 ", "3 ");
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#creating-a-counter", section: "4.4.1")]
    public void Sibling_resets_start_new_counters()
    {
        var root = Layout(
            "<body><div><p>a</p><p>b</p></div><div><p>c</p></div></body>",
            """div { counter-reset: c } p { counter-increment: c } p::before { content: counter(c) }""");

        GeneratedTexts(root).Should().Equal("1", "2", "1");
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#counter-properties", section: "4.1")]
    public void An_increment_without_a_reset_instantiates_the_counter()
    {
        var root = Layout(
            "<body><p>a</p><p>b</p><p>c</p></body>",
            """p { counter-increment: x 2 } p::before { content: counter(x, upper-roman) }""");

        GeneratedTexts(root).Should().Equal("II", "IV", "VI");
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#counter-properties", section: "4.1")]
    public void Counter_set_overrides_after_increments()
    {
        var root = Layout(
            "<body><h2>a</h2><h2 class=s>b</h2><h2>c</h2></body>",
            """body { counter-reset: sec } h2 { counter-increment: sec } h2.s { counter-set: sec 7 } h2::before { content: counter(sec) }""");

        GeneratedTexts(root).Should().Equal("1", "7", "8");
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#list-item-counter", section: "4.5")]
    [DataRow("<ol><li>a</li><li>b</li><li>c</li></ol>", new[] { "1. ", "2. ", "3. " })]
    [DataRow("<ol start=5><li>a</li><li>b</li></ol>", new[] { "5. ", "6. " })]
    [DataRow("<ol reversed><li>a</li><li>b</li><li>c</li></ol>", new[] { "3. ", "2. ", "1. " })]
    [DataRow("<ol start=5 reversed><li>a</li><li>b</li></ol>", new[] { "5. ", "4. " })]
    [DataRow("<ol><li value=10>a</li><li>b</li></ol>", new[] { "10. ", "11. " })]
    [DataRow("<ol><li>a</li><li style=display:none>b</li><li>c</li></ol>", new[] { "1. ", "2. " })]
    public void List_item_counter_numbers_markers(string list, string[] expected)
    {
        var root = Layout($"<body>{list}</body>");

        MarkerTexts(root).Should().Equal(expected);
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#list-item-counter", section: "4.5")]
    public void Marker_content_reads_the_list_item_counter()
    {
        var root = Layout(
            "<body><ol><li>a</li><li>b</li></ol></body>",
            """li::marker { content: "(" counter(list-item, lower-alpha) ") " }""");

        MarkerTexts(root).Should().Equal("(a) ", "(b) ");
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#list-item-counter", section: "4.5")]
    public void Any_list_item_element_gets_a_marker()
    {
        var root = Layout(
            "<body><div class=l>a</div><div class=l>b</div></body>",
            """.l { display: list-item; list-style-type: decimal }""");

        MarkerTexts(root).Should().Equal("1. ", "2. ");
    }

    [TestMethod]
    [Spec("css-counter-styles-3", "https://www.w3.org/TR/css-counter-styles-3/#the-counter-style-rule", section: "3")]
    public void Counter_style_rules_render_markers()
    {
        var root = Layout(
            "<body><ol><li>a</li><li>b</li></ol></body>",
            """@counter-style paren { system: numeric; symbols: "0" "1" "2" "3" "4" "5" "6" "7" "8" "9"; prefix: "("; suffix: ") " } ol { list-style-type: paren }""");

        MarkerTexts(root).Should().Equal("(1) ", "(2) ");
    }

    private static BlockBox Layout(string html, string? css = null)
    {
        var engine = new StyleEngine(new CustomPropertyRegistry());
        if (css is not null)
        {
            engine.AddStyleSheet(CssParser.ParseStyleSheet(css, StyleOrigin.Author));
        }

        return new LayoutEngine(engine).LayoutDocument(HtmlParser.Parse(html), new Size(800, 600));
    }

    private static List<string> GeneratedTexts(Box.Box box)
    {
        var texts = new List<string>();
        Walk(box);
        return texts;

        void Walk(Box.Box node)
        {
            if (node is TextBox { TextNode: null } text)
            {
                texts.Add(text.Text);
            }

            foreach (var child in node.Children)
            {
                Walk(child);
            }
        }
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#list-item-counter", section: "4.6")]
    public void Appending_an_item_to_a_long_list_numbers_it_and_keeps_the_other_items()
    {
        var items = string.Concat(Enumerable.Range(1, 50).Select(i => $"<li>item {i}</li>"));
        var document = HtmlParser.Parse($"<body><ol id=list>{items}</ol></body>");
        document.RecordLayoutMutations = true;
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()));
        var first = FindElementBox(Relayout(session, document), "li");

        var list = document.GetElementById("list")!;
        var item = document.CreateElement("li");
        item.TextContent = "item 51";
        list.AppendChild(item);
        var root = RelayoutAndVerify(session, document);

        MarkerTexts(root).Should().HaveCount(51).And.EndWith("51. ");
        FindElementBox(root, "li").Should().BeSameAs(first, "the items before the new one are not rebuilt");
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#list-item-counter", section: "4.6")]
    public void Removing_the_first_item_renumbers_the_rest()
    {
        var document = HtmlParser.Parse("<body><ol id=list><li>a</li><li>b</li><li>c</li></ol></body>");
        document.RecordLayoutMutations = true;
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()));
        Relayout(session, document);

        var list = document.GetElementById("list")!;
        list.RemoveChild(list.FirstElementChild!);

        MarkerTexts(RelayoutAndVerify(session, document)).Should().Equal("1. ", "2. ");
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#counter-functions", section: "4.3")]
    public void Removing_an_element_updates_the_counters_after_it()
    {
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(
            """body { counter-reset: c } p { counter-increment: c } p::before { content: counter(c) ". " }""", StyleOrigin.Author));
        var document = HtmlParser.Parse("<body><div id=a><p>x</p></div><div id=b><p>y</p><p>z</p></div></body>");
        document.RecordLayoutMutations = true;
        var session = new LayoutSession(style);
        Relayout(session, document);

        var first = document.GetElementById("a")!;
        first.RemoveChild(first.FirstElementChild!);
        var root = Relayout(session, document);

        GeneratedTexts(root).Should().Equal("1. ", "2. ");
        LayoutVerifier.FindFirstDivergence(root, new LayoutEngine(style).LayoutDocument(document, Viewport)).Should().BeNull();
    }

    [TestMethod]
    [Spec("css-pseudo-4", "https://www.w3.org/TR/css-pseudo-4/#generated-content", section: "2")]
    [DataRow("<body><div id=box><p>one</p></div></body>", "box")]
    [DataRow("<body><div id=box>one</div></body>", "box")]
    [DataRow("<body><ol><li id=item>x</li></ol></body>", "item")]
    [DataRow("<body><ul><li id=item><p>x</p></li></ul></body>", "item")]
    public void Child_list_changes_keep_the_parents_generated_boxes(string html, string id)
    {
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(
            """#box::before { content: "B" } #box::after { content: "A" } li::before { content: "<" } li::after { content: ">" }""", StyleOrigin.Author));
        var document = HtmlParser.Parse(html);
        document.RecordLayoutMutations = true;
        var session = new LayoutSession(style);
        var body = FindElementBox(Relayout(session, document), "body");

        {
            var parent = document.GetElementById(id)!;
            var appended = document.CreateElement("span");
            appended.TextContent = "end";
            parent.AppendChild(appended);
            Verify();

            var first = document.CreateElement("span");
            first.TextContent = "start";
            parent.InsertBefore(first, parent.FirstChild);
            Verify();

            parent.RemoveChild(first);
            Verify();
        }

        void Verify()
        {
            var retained = Relayout(session, document);
            FindElementBox(retained, "body").Should().BeSameAs(body, "the change is spliced, not rebuilt");
            var fresh = new LayoutEngine(style).LayoutDocument(document, Viewport);
            LayoutVerifier.FindFirstDivergence(retained, fresh).Should().BeNull();
            GeneratedTexts(retained).Should().Equal(GeneratedTexts(fresh));
            MarkerTexts(retained).Should().Equal(MarkerTexts(fresh));
        }
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#auto-numbering", section: "4")]
    [DataRow("<body><ol reversed id=list><li>a</li><li>b</li></ol></body>")]
    [DataRow("<body><ol id=list><li>a</li></ol><p><span id=split>x<div>block</div>y</span></p></body>")]
    [DataRow("<body><ol id=list><li>a</li></ol><p><span id=split>x<div>block</div>y</span></p><div class=count>z</div></body>")]
    public void Counter_changes_that_fall_back_agree_with_a_full_build(string html)
    {
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(
            """#split::before { content: counter(list-item) } .count::after { content: counters(list-item, ".") }""", StyleOrigin.Author));
        var document = HtmlParser.Parse(html);
        document.RecordLayoutMutations = true;
        var session = new LayoutSession(style);
        Relayout(session, document);

        var list = document.GetElementById("list")!;
        var item = document.CreateElement("li");
        item.TextContent = "new";
        list.InsertBefore(item, list.FirstChild);
        var retained = Relayout(session, document);
        var fresh = new LayoutEngine(style).LayoutDocument(document, Viewport);

        LayoutVerifier.FindFirstDivergence(retained, fresh).Should().BeNull();
        MarkerTexts(retained).Should().Equal(MarkerTexts(fresh));
        GeneratedTexts(retained).Should().Equal(GeneratedTexts(fresh));
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#auto-numbering", section: "4")]
    [DataRow("""<body><ol id=list><li>a</li></ol><div class=flex><span>x</span></div></body>""")]
    [DataRow("""<body><ol id=list><li>a</li></ol><div class=count>y</div></body>""")]
    [DataRow("<body><ol id=list><li>a</li></ol><div><span>\n  <div>block</div>y</span></div></body>")]
    public void Counter_changes_keep_the_retained_boxes(string html)
    {
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(
            """.flex { display: flex } .flex::before { content: ""; position: absolute } .count::before { display: block; content: counter(list-item) }""", StyleOrigin.Author));
        var document = HtmlParser.Parse(html);
        document.RecordLayoutMutations = true;
        var session = new LayoutSession(style);
        var body = FindElementBox(Relayout(session, document), "body");

        var list = document.GetElementById("list")!;
        var item = document.CreateElement("li");
        item.TextContent = "new";
        list.InsertBefore(item, list.FirstChild);
        var retained = Relayout(session, document);
        var fresh = new LayoutEngine(style).LayoutDocument(document, Viewport);

        FindElementBox(retained, "body").Should().BeSameAs(body, "the counters change in place");
        LayoutVerifier.FindFirstDivergence(retained, fresh).Should().BeNull();
        GeneratedTexts(retained).Should().Equal(GeneratedTexts(fresh));
    }

    private static readonly Size Viewport = new(800, 600);

    private static BlockBox Relayout(LayoutSession session, Starling.Dom.Document document)
        => session.Layout(document, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

    private static BlockBox RelayoutAndVerify(LayoutSession session, Starling.Dom.Document document)
    {
        var retained = Relayout(session, document);
        LayoutVerifier.FindFirstDivergence(retained, new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(document, Viewport)).Should().BeNull();
        return retained;
    }

    private static Box.Box? FindElementBox(Box.Box box, string localName)
    {
        if (box.Element?.LocalName == localName)
        {
            return box;
        }

        foreach (var child in box.Children)
        {
            if (FindElementBox(child, localName) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<string> MarkerTexts(Box.Box box)
    {
        var texts = new List<string>();
        Walk(box);
        return texts;

        void Walk(Box.Box node)
        {
            if (node is MarkerBox { Content: MarkerContent.Text text })
            {
                texts.Add(text.Value);
            }

            foreach (var child in node.Children)
            {
                Walk(child);
            }
        }
    }
}
