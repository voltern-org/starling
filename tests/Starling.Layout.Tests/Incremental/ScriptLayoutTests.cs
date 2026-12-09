// SPDX-License-Identifier: Apache-2.0
using System.Reflection;
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Layout.Incremental;
using Starling.Layout.Text;
using Starling.Layout.Tree;
using Starling.Layout.Verification;
using Starling.Spec;
using Starling.Css.PropertiesValues;

namespace Starling.Layout.Tests.Incremental;

/// <summary>
/// Script reads lay the document out again after each batch of writes. Each
/// layout must give what a layout of the current document from scratch gives.
/// </summary>
[TestClass]
public sealed class ScriptLayoutTests
{
    private static readonly Size Viewport = new(800, 600);

    private static StyleEngine Engine(StyleSheet sheet)
    {
        var style = new StyleEngine(new CustomPropertyRegistry())
        {
            MediaContext = new MediaContext(ViewportWidthPx: Viewport.Width, ViewportHeightPx: Viewport.Height),
        };
        style.AddStyleSheet(sheet);
        return style;
    }

    private static BlockBox FromScratch(
        Document document, StyleSheet sheet, ITextMeasurer? measurer = null, IImageResolver? images = null)
        => new LayoutEngine(Engine(sheet), measurer, images).LayoutDocument(document, Viewport);

    private static BlockBox ForScript(LayoutSession session, Document document, ITextMeasurer? measurer = null)
        => session.LayoutForScript(document, Viewport, measurer ?? DefaultTextMeasurer.Instance, CancellationToken.None);

    private static Document Parse(string body) => HtmlParser.Parse($"<body style=\"margin:0\">{body}</body>");

    private static Box.Box Find(Box.Box box, string id)
        => FindOrNull(box, id) ?? throw new AssertFailedException($"no box for #{id}");

    private static Box.Box? FindOrNull(Box.Box box, string id)
    {
        if (box.Element?.GetAttribute("id") == id)
        {
            return box;
        }

        foreach (var child in box.Children)
        {
            if (FindOrNull(child, id) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    [TestMethod]
    [DataRow("<div id=t style=\"height:10px\"></div><div>after</div>", "height:30px", DisplayName = "block height moves later siblings")]
    [DataRow("<div id=t style=\"font-size:10px\"><p>some text that wraps when it grows</p></div>", "font-size:40px", DisplayName = "font size reaches inherited text")]
    [DataRow("<div style=\"display:flex\"><div id=t style=\"width:10px\">a</div><div style=\"flex:1\">b</div></div>", "width:100px", DisplayName = "flex item resizes its sibling")]
    [DataRow("<div style=\"display:grid;grid-template-columns:auto 1fr\"><div id=t style=\"width:10px\">a</div><div>b</div></div>", "width:200px", DisplayName = "grid item resizes its track")]
    [DataRow("<div style=\"display:grid;grid-template-columns:auto 1fr\"><div><p>x <span id=t style=\"display:inline-block;width:10px\">a</span></p></div><div>b</div></div>", "display:inline-block;width:200px", DisplayName = "deep write resizes an auto grid track")]
    [DataRow("<div style=\"display:grid;grid-template-columns:auto auto;align-items:start\"><div style=\"display:flex\"><span>aaa bbb</span><span>ccc</span></div><div id=t style=\"height:5px\">x</div></div><div>after</div>", "height:15px;width:300px", DisplayName = "write in one grid item keeps a clean item's track")]
    [DataRow("<div id=t style=\"float:left;width:50px;height:50px\"></div><p>text beside the float wraps around it</p>", "float:left;width:300px;height:80px", DisplayName = "float pushes text")]
    [DataRow("<div><div id=t style=\"float:left;width:50px;height:50px\"></div></div><div><p>text beside the float wraps around it</p></div>", "float:right;width:300px;height:80px", DisplayName = "float in an earlier block pushes later text")]
    [DataRow("<div style=\"float:left;width:50px;height:80px\"></div><p id=t>text beside the float</p><p>more text beside the float</p>", "font-size:30px", DisplayName = "text beside a float grows")]
    [DataRow("<div style=\"float:left;width:50px;height:80px\"></div><div id=t style=\"overflow:hidden;height:10px\"></div><p>text beside the float</p>", "overflow:hidden;height:100px", DisplayName = "root beside a float grows")]
    [DataRow("<div>text before <div id=t>x</div> text after</div>", "float:right;width:50px", DisplayName = "block in inline content starts to float")]
    [DataRow("<div id=t style=\"display:none\">x</div><div>after</div>", "display:block", DisplayName = "hidden element appears")]
    [DataRow("<div id=t>x</div><div>after</div>", "display:none", DisplayName = "element disappears")]
    [DataRow("<div id=t>x</div><div>after</div>", "display:inline", DisplayName = "block becomes inline")]
    [DataRow("<div style=\"position:relative;height:100px\"><div id=t style=\"height:20px\"></div><div>after</div></div>", "position:absolute;top:30px;height:20px", DisplayName = "element leaves the flow")]
    [DataRow("<p>aa <span id=t style=\"font-size:10px\">bb</span> cc</p><div>after</div>", "font-size:30px", DisplayName = "inline span grows its line")]
    [DataRow("<div id=t style=\"position:relative;height:50px\"><div style=\"position:absolute;bottom:0;height:10px;width:10px\"></div></div>", "position:relative;height:150px", DisplayName = "absolute child follows its container")]
    [DataRow("<div id=t style=\"opacity:0\">x</div>", "opacity:1;transform:translateY(20px)", DisplayName = "paint-only write")]
    public void Inline_style_write_matches_a_layout_from_scratch(string body, string written)
    {
        var sheet = CssParser.ParseStyleSheet("");
        var document = Parse(body);
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);

        document.GetElementById("t")!.SetAttribute("style", written);
        var relaid = ForScript(session, document);

        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
    }

    [TestMethod]
    public void Writes_to_an_element_and_its_descendant_match_a_layout_from_scratch()
    {
        var sheet = CssParser.ParseStyleSheet("");
        var document = Parse("<div id=a style=\"font-size:10px\"><div id=b style=\"width:10em;height:1em\"></div></div><div>after</div>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);

        document.GetElementById("b")!.SetAttribute("style", "width:20em;height:2em");
        document.GetElementById("a")!.SetAttribute("style", "font-size:20px");
        var relaid = ForScript(session, document);

        Find(relaid, "b").Frame.Width.Should().Be(400);
        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
    }

    [TestMethod]
    public void Inline_style_write_that_resizes_a_container_restyles_what_reads_it()
    {
        var sheet = CssParser.ParseStyleSheet(".c { container-type: inline-size; } .k { width: 50cqw; height: 1px; margin-left: 5cqw; }");
        var document = Parse("<div id=c class=c style=\"width:200px\"><div id=k class=k></div></div>");
        var session = new LayoutSession(Engine(sheet));
        Find(ForScript(session, document), "k").Frame.Width.Should().Be(100);

        document.GetElementById("c")!.SetAttribute("style", "width:400px");
        var relaid = ForScript(session, document);

        Find(relaid, "k").Frame.Width.Should().Be(200);
        session.Style.Compute(document.GetElementById("k")!, context: null).Get(PropertyId.MarginLeft)
            .Should().Be(new CssLength(20, CssLengthUnit.Px), "a script reads computed style from the session's engine");
        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
    }

    [TestMethod]
    [Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#container-lengths", section: "5.1")]
    public void Inline_style_write_that_resizes_a_container_restyles_a_cq_font_size()
    {
        var sheet = CssParser.ParseStyleSheet(".c { container-type: inline-size; } .f { font-size: 5cqw; } .k { width: 2em; height: 1px; }");
        var document = Parse("<div id=c class=c style=\"width:200px\"><div class=f><div id=k class=k></div></div></div>");
        var session = new LayoutSession(Engine(sheet));
        Find(ForScript(session, document), "k").Frame.Width.Should().Be(20);

        document.GetElementById("c")!.SetAttribute("style", "width:400px");
        var relaid = ForScript(session, document);

        Find(relaid, "k").Frame.Width.Should().Be(40);
        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
    }

    [TestMethod]
    public void Inline_style_write_that_creates_the_first_container_restyles_what_reads_it()
    {
        var sheet = CssParser.ParseStyleSheet(".k { width: 50cqw; height: 1px; }");
        var document = Parse("<div id=c style=\"width:300px\"><div id=k class=k></div></div>");
        var session = new LayoutSession(Engine(sheet));
        Find(ForScript(session, document), "k").Frame.Width.Should().Be(400, "without a container cqw uses the viewport");

        document.GetElementById("c")!.SetAttribute("style", "width:300px;container-type:inline-size");
        var relaid = ForScript(session, document);

        Find(relaid, "k").Frame.Width.Should().Be(150);
    }

    [TestMethod]
    public void Container_sizes_set_by_another_layout_with_the_engine_are_not_reused()
    {
        var sheet = CssParser.ParseStyleSheet(".c { width: 50%; container-type: inline-size; } .k { width: 50cqw; height: 1px; }");
        var document = Parse("<div id=c class=c><div id=k class=k></div></div>");
        var session = new LayoutSession(Engine(sheet));
        Find(ForScript(session, document), "k").Frame.Width.Should().Be(200);
        new LayoutEngine(session.Style).LayoutDocument(document, new Size(400, 600), nowMs: 0);

        document.GetElementById("k")!.SetAttribute("style", "height:2px");
        var relaid = ForScript(session, document);

        Find(relaid, "k").Frame.Width.Should().Be(200);
    }

    [TestMethod]
    public void Layout_after_an_aborted_layout_matches_a_layout_from_scratch()
    {
        var sheet = CssParser.ParseStyleSheet(".s { width: 10px; height: 1px; } .on + .s { width: 50px; }");
        var document = Parse("<div id=a></div><div id=s class=s></div><div id=b style=\"height:5px\"></div>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);

        document.GetElementById("a")!.SetAttribute("class", "on");
        var act = () => session.LayoutForScript(document, Viewport, DefaultTextMeasurer.Instance, new CancellationToken(canceled: true));
        act.Should().Throw<OperationCanceledException>();
        var relaid = ForScript(session, document);

        Find(relaid, "s").Frame.Width.Should().Be(50);
        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
    }

    [TestMethod]
    public void Class_write_restyles_the_following_sibling()
    {
        var sheet = CssParser.ParseStyleSheet(".s { width: 10px; height: 1px; } .on + .s { width: 50px; }");
        var document = Parse("<div id=a></div><div id=s class=s></div>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);

        document.GetElementById("a")!.SetAttribute("style", "height:5px");
        document.GetElementById("a")!.SetAttribute("class", "on");
        var relaid = ForScript(session, document);

        Find(relaid, "s").Frame.Width.Should().Be(50);
    }

    public static IEnumerable<object[]> DomChanges()
    {
        static object[] Row(string name, string css, string body, Action<Document> change) => [name, css, body, change];

        static Element Get(Document document, string id) => document.GetElementById(id)!;

        static Element Div(Document document, string className)
        {
            var div = document.CreateElement("div");
            div.SetAttribute("class", className);
            return div;
        }

        const string Box = ".k { width: 10px; height: 1px; } ";

        yield return Row(
            "class write restyles a later sibling",
            Box + ".on ~ .s .k { width: 50px; }",
            "<div id=a></div><div></div><div class=s><div id=k class=k></div></div>",
            d => Get(d, "a").SetAttribute("class", "on"));
        yield return Row(
            "class write moves an nth-child of match",
            Box + ":nth-child(2 of .on) { width: 50px; }",
            "<div id=a class=k></div><div id=b class=\"k on\"></div><div id=c class=\"k on\"></div>",
            d => Get(d, "a").SetAttribute("class", "k on"));
        yield return Row(
            "class write restyles a :has() anchor's other descendants",
            Box + ".p:has(.on) .k { width: 50px; }",
            "<div class=p><div><span id=a></span></div><div id=k class=k></div></div>",
            d => Get(d, "a").SetAttribute("class", "on"));
        yield return Row(
            "class removal restyles a :has() anchor's later sibling",
            Box + ".p:has(> .on) + .k { width: 50px; }",
            "<div class=p><div id=a class=on></div></div><div id=k class=k></div>",
            d => Get(d, "a").RemoveAttribute("class"));
        yield return Row(
            "class write restyles a previous sibling anchor",
            Box + ".k:has(+ .on) { width: 50px; }",
            "<div id=k class=k></div><div id=a></div>",
            d => Get(d, "a").SetAttribute("class", "on"));
        yield return Row(
            "class write matched by an attribute selector on class",
            Box + "[class~=on] + .k { width: 50px; }",
            "<div id=a></div><div id=k class=k></div>",
            d => Get(d, "a").SetAttribute("class", "x on"));
        yield return Row(
            "class write matched by an attribute selector on class inside :has()",
            Box + ".p:has([class^=o]) .k { width: 50px; }",
            "<div class=p><div id=a></div><div id=k class=k></div></div>",
            d => Get(d, "a").SetAttribute("class", "on"));
        yield return Row(
            "class write restyles descendants",
            Box + ".on .k { width: 50px; }",
            "<div id=a><div><div id=k class=k></div></div></div>",
            d => Get(d, "a").SetAttribute("class", "on"));
        yield return Row(
            "data attribute write restyles a later sibling",
            Box + "[data-open] + .k { width: 50px; }",
            "<div id=a></div><div id=k class=k></div>",
            d => Get(d, "a").SetAttribute("data-open", ""));
        yield return Row(
            "data attribute write restyles a :has() anchor",
            Box + ".p:has([data-open=yes]) .k { width: 50px; }",
            "<div class=p><div id=a data-open=no></div><div id=k class=k></div></div>",
            d => Get(d, "a").SetAttribute("data-open", "yes"));
        yield return Row(
            "data attribute write reaches attr() content",
            "#a::before { content: attr(data-label); }",
            "<span id=a data-label=x></span><span>after</span>",
            d => Get(d, "a").SetAttribute("data-label", "a much longer label"));
        yield return Row(
            "insert restyles siblings by position",
            Box + ".k:first-child { width: 50px; } .k + .k { height: 3px; }",
            "<div id=p><div class=k></div><div class=k></div></div>",
            d => Get(d, "p").InsertBefore(Div(d, "k"), Get(d, "p").FirstChild));
        yield return Row(
            "insert restyles a :has() anchor's other descendants",
            Box + ".p:has(.on) .k { width: 50px; }",
            "<div class=p><div id=q></div><div id=k class=k></div></div>",
            d => Get(d, "q").AppendChild(Div(d, "on")));
        yield return Row(
            "insert of a subtree with a deep match restyles a :has() anchor",
            Box + ".p:has(.on) + .k { width: 50px; }",
            "<div class=p><div id=q></div></div><div id=k class=k></div>",
            d =>
            {
                var outer = Div(d, "x");
                outer.AppendChild(Div(d, "on"));
                Get(d, "q").AppendChild(outer);
            });
        yield return Row(
            "removal restyles a :has() anchor",
            Box + ".p:has(.on) .k { width: 50px; }",
            "<div class=p><div id=q><div id=a class=on></div></div><div id=k class=k></div></div>",
            d => Get(d, "a").RemoveFromParent());
        yield return Row(
            "removal then a write to the removed element restyles a :has() anchor",
            Box + ".p:has(.on) .k { width: 50px; }",
            "<div class=p><div id=q><div id=a class=on></div></div><div id=k class=k></div></div>",
            d =>
            {
                var a = Get(d, "a");
                a.RemoveFromParent();
                a.SetAttribute("class", "off");
            });
        yield return Row(
            "removal from a subtree removed later restyles a :has() anchor",
            Box + ".p:has(.on) .k { width: 50px; }",
            "<div class=p><div id=q><div id=a class=on></div></div><div id=k class=k></div></div>",
            d =>
            {
                Get(d, "a").RemoveFromParent();
                Get(d, "q").RemoveFromParent();
            });
        yield return Row(
            "insert between siblings breaks a :has() adjacency",
            Box + ".p:has(.a + .b) .k { width: 50px; }",
            "<div class=p><div id=q><div class=a></div><div class=b></div></div><div id=k class=k></div></div>",
            d => Get(d, "q").InsertBefore(d.CreateElement("div"), Get(d, "q").LastChild));
        yield return Row(
            "insert changes an nth-child inside :has()",
            Box + ".p:has(.i:nth-child(2)) .k { width: 50px; }",
            "<div class=p><div id=q><div class=i></div></div><div id=k class=k></div></div>",
            d => Get(d, "q").InsertBefore(d.CreateElement("div"), Get(d, "q").FirstChild));
        yield return Row(
            "insert into an empty element restyles it and its sibling",
            Box + ".e:empty { height: 0; } .e { height: 20px; } .e:empty + .k { width: 50px; }",
            "<div><div id=e class=e></div><div id=k class=k></div></div>",
            d => Get(d, "e").AppendChild(d.CreateElement("span")));
        yield return Row(
            "removal of the last child empties its parent",
            Box + ".e:empty { height: 0; } .e { height: 20px; } .e:empty + .k { width: 50px; }",
            "<div><div id=e class=e><span id=a></span></div><div id=k class=k></div></div>",
            d => Get(d, "a").RemoveFromParent());
        yield return Row(
            "text insert into an empty element restyles it",
            Box + ".e:empty { height: 0; } .e { height: 20px; }",
            "<div><div id=e class=e></div><div id=k class=k></div></div>",
            d => Get(d, "e").AppendChild(d.CreateTextNode("x")));
        yield return Row(
            "text that becomes empty restyles its parent",
            Box + ".e:empty + .k { width: 50px; }",
            "<div><div id=e class=e>x</div><div id=k class=k></div></div>",
            d => ((Starling.Dom.Text)Get(d, "e").FirstChild!).Data = "");
        yield return Row(
            "insert of an empty element inside :has()",
            Box + ".p:has(div:last-child:empty) .k { width: 50px; }",
            "<div class=p><div id=q><div>x</div></div><div id=k class=k></div></div>",
            d => Get(d, "q").AppendChild(d.CreateElement("div")));
        yield return Row(
            "inner HTML replaces a subtree",
            Box + ".p:has(.on) .k { width: 50px; } .w { height: 7px; }",
            "<div class=p><div id=q><span>old</span></div><div id=k class=k></div></div>",
            d => Get(d, "q").InnerHTML = "<div class=w></div><div class=on>new text</div>");
        yield return Row(
            "insert keeps the parent's generated content",
            ".p::before { content: \"before\"; display: block; } .p::after { content: \"after\"; }",
            "<div id=p class=p><span>a</span></div><div>after</div>",
            d => Get(d, "p").AppendChild(d.CreateTextNode(" more text")));
        yield return Row(
            "insert renumbers list items",
            "li { height: 10px; }",
            "<ol id=p><li>a</li><li>b</li></ol>",
            d => Get(d, "p").InsertBefore(d.CreateElement("li"), Get(d, "p").FirstChild));
        yield return Row(
            "insert into a display contents parent",
            Box,
            "<div style=\"display:flex\"><div id=p style=\"display:contents\"><div class=k></div></div><div class=k></div></div>",
            d => Get(d, "p").AppendChild(Div(d, "k")));
        yield return Row(
            "move between parents",
            Box + ".p2 > .k { width: 50px; }",
            "<div id=p1><div id=k class=k></div></div><div id=p2 class=p2></div>",
            d => Get(d, "p2").AppendChild(Get(d, "k")));
        yield return Row(
            "text change grows an inline block",
            "span { display: inline-block; }",
            "<p><span id=w>aa</span> <span>bb</span></p><div>after</div>",
            d => ((Starling.Dom.Text)Get(d, "w").FirstChild!).Data = "a much longer word than before");
        yield return Row(
            "class write on an inline block word",
            ".word { display: inline-block; } .big { font-size: 40px; }",
            "<h1><span class=line><span id=w class=word>aa</span> <span class=word>bb</span></span></h1><div>after</div>",
            d => Get(d, "w").SetAttribute("class", "word big"));
        yield return Row(
            "insert of a block into an inline",
            "",
            "<p><span id=s>aa <b>bb</b></span> cc</p><div>after</div>",
            d => Get(d, "s").AppendChild(d.CreateElement("div")).AppendChild(d.CreateTextNode("block")));
        yield return Row(
            "insert of an element no :has() argument matches",
            Box + ".p:has(.on) .k { width: 50px; } .p span { display: block; height: 4px; }",
            "<div class=p><div id=q></div><div id=k class=k></div></div>",
            d => Get(d, "q").AppendChild(d.CreateElement("span")));
        yield return Row(
            "class write no :has() argument reads",
            Box + ".p:has(.on) .k { width: 50px; } .x { height: 4px; }",
            "<div class=p><div id=q></div><div id=k class=k></div></div>",
            d => Get(d, "q").SetAttribute("class", "x"));
        yield return Row(
            "removed element moved into a detached tree and written",
            Box + ".p:has(.on) .k { width: 50px; }",
            "<div class=p><div id=q><div id=a class=on></div></div><div id=k class=k></div></div>",
            d =>
            {
                var a = Get(d, "a");
                a.RemoveFromParent();
                d.CreateElement("div").AppendChild(a);
                a.SetAttribute("class", "off");
            });
        yield return Row(
            "insert into an element a :has() argument tests for emptiness",
            Box + ".p:has(.e:empty) .k { width: 50px; }",
            "<div class=p><div><div id=e class=e></div></div><div id=k class=k></div></div>",
            d => Get(d, "e").AppendChild(d.CreateElement("span")));
        yield return Row(
            "child insert restyles a :has() parent's later sibling",
            Box + ".p:has(> .on) + .k { width: 50px; }",
            "<div><div id=p class=p></div><div id=k class=k></div></div>",
            d => Get(d, "p").AppendChild(Div(d, "on")));
        yield return Row(
            "child removal restyles a :has() parent's descendants",
            Box + ".p:has(> .on) .k { width: 50px; }",
            "<div id=p class=p><div id=a class=on></div><div id=k class=k></div></div>",
            d => Get(d, "a").RemoveFromParent());
        yield return Row(
            "child insert moves a positional :has() child match",
            Box + ".p:has(> .i:first-child) .k { width: 50px; }",
            "<div id=p class=p><div class=i></div><div id=k class=k></div></div>",
            d => Get(d, "p").InsertBefore(d.CreateElement("span"), Get(d, "p").FirstChild));
        yield return Row(
            "inline word becomes an inline block",
            ".big { display: inline-block; font-size: 40px; }",
            "<h1><span class=line><span id=w>aa</span> <span>bb</span></span></h1><div>after</div>",
            d => Get(d, "w").SetAttribute("class", "big"));
        yield return Row(
            "inline block word becomes inline",
            ".word { display: inline-block; }",
            "<h1><span class=line><span id=w class=word>aa</span> <span class=word>bb</span></span></h1><div>after</div>",
            d => Get(d, "w").SetAttribute("style", "display:inline"));
        yield return Row(
            "insert restyles through a :has() anchor before an ancestor",
            Box + ".p:has(~ .q .on) ~ .q .k { width: 50px; }",
            "<div class=p></div><div class=q><div id=r></div><div id=k class=k></div></div>",
            d => Get(d, "r").AppendChild(Div(d, "on")));
        yield return Row(
            "insert under no possible :has() anchor",
            Box + ".a:has(div:empty) .k { width: 50px; } .w { height: 4px; }",
            "<div class=b><div id=q></div><div id=k class=k></div></div>",
            d => Get(d, "q").AppendChild(Div(d, "w")));
        yield return Row(
            "attribute write inside a hidden element",
            Box,
            "<div style=\"display:none\"><meta id=a name=x content=a></div><div id=k class=k></div>",
            d => Get(d, "a").SetAttribute("content", "b"));
        yield return Row(
            "attribute write inside a hidden element reaches a :has() anchor",
            Box + ".p:has([title=y]) .k { width: 50px; }",
            "<div class=p><div style=\"display:none\"><span id=a title=x></span></div><div id=k class=k></div></div>",
            d => Get(d, "a").SetAttribute("title", "y"));
        yield return Row(
            "checked write inside a hidden element reaches a :has() anchor",
            Box + ".p:has(:checked) .k { width: 50px; }",
            "<div class=p><div style=\"display:none\"><input id=a type=checkbox></div><div id=k class=k></div></div>",
            d => Get(d, "a").SetAttribute("checked", ""));
        yield return Row(
            "checkedness write restyles a :checked sibling",
            Box + "input:checked + .k { width: 50px; }",
            "<input id=a type=checkbox><div id=k class=k></div>",
            d => HtmlFormControls.SetChecked(Get(d, "a"), true));
        yield return Row(
            "selectedness write restyles a :checked option",
            "option { display: block; height: 10px; } option:checked { height: 40px; }",
            "<select id=s multiple><option id=a>x</option><option>y</option></select><div>after</div>",
            d => HtmlFormControls.SetOptionSelected(Get(d, "a"), true));
        yield return Row(
            "attribute write inside an element shown in the same batch",
            Box + ".on > .h { display: block; } .h { display: none; } img { display: block; }",
            "<div id=g><div class=h><img id=a width=10 height=10></div></div><div id=k class=k></div>",
            d =>
            {
                Get(d, "g").SetAttribute("class", "on");
                Get(d, "a").SetAttribute("width", "40");
            });
        yield return Row(
            "list item value renumbers its later siblings",
            "li { height: 10px; }",
            "<ol><li id=a>a</li><li>b</li></ol>",
            d => Get(d, "a").SetAttribute("value", "7"));
        yield return Row(
            "attribute write on a visible custom element read by attr()",
            "x-a::before { content: attr(datetime); }",
            "<p><x-a id=a datetime=1>t</x-a> b</p><div>after</div>",
            d => Get(d, "a").SetAttribute("datetime", "a much longer value"));
        yield return Row(
            "attribute write on a visible custom element selected by a sibling",
            Box + "x-a[datetime=b] + .k { width: 50px; }",
            "<x-a id=a datetime=a>t</x-a><div id=k class=k></div>",
            d => Get(d, "a").SetAttribute("datetime", "b"));
        yield return Row(
            "class write that no selector names",
            Box + ".k { width: 30px; }",
            "<div id=a class=x><div class=k></div></div><div>after</div>",
            d => Get(d, "a").SetAttribute("class", "x loaded"));
        yield return Row(
            "class write read by attr() in a sheet",
            ".p::before { content: attr(class); }",
            "<p><span id=a class=\"p x\">t</span> b</p><div>after</div>",
            d => Get(d, "a").SetAttribute("class", "p a much longer list"));
        yield return Row(
            "class write read by attr() in an inline style",
            "",
            "<div style=\"width:100px\"><span id=a class=x style=\"display:inline-block;width:calc(attr(class px, 5px) * 2)\">t</span></div>",
            d => Get(d, "a").SetAttribute("class", "40"));
        yield return Row(
            "class write matched by a class attribute selector",
            Box + "[class$=ed] .k { width: 30px; }",
            "<div id=a class=x><div class=k></div></div><div>after</div>",
            d => Get(d, "a").SetAttribute("class", "x loaded"));
        yield return Row(
            "class token removed that a selector names",
            Box + ".on .k { width: 30px; }",
            "<div id=a class=\"x on\"><div class=k></div></div><div>after</div>",
            d => Get(d, "a").SetAttribute("class", "x"));
        yield return Row(
            "start write on a visible ordered list",
            "li { height: 10px; }",
            "<ol id=a><li>a</li><li>b</li></ol><div>after</div>",
            d => Get(d, "a").SetAttribute("start", "70000"));
        yield return Row(
            "height write on a visible canvas",
            "canvas { display: block; }",
            "<canvas id=a width=10 height=10></canvas><div>after</div>",
            d => Get(d, "a").SetAttribute("height", "40"));
        yield return Row(
            "attribute write on an element inside an svg",
            "",
            "<svg width=20 height=20><rect id=a width=5 height=5></rect></svg><div>after</div>",
            d => Get(d, "a").SetAttribute("height", "10"));
        yield return Row(
            "attribute write on an svg element",
            "",
            "<p>a <svg id=a width=20 height=20><rect width=5 height=5></rect></svg> b</p><div>after</div>",
            d => Get(d, "a").SetAttribute("width", "60"));
        yield return Row(
            "insert into a hidden element",
            Box,
            "<div id=h style=\"display:none\"><span>x</span></div><div id=k class=k></div>",
            d => Get(d, "h").AppendChild(Div(d, "k")));
        yield return Row(
            "insert into a hidden element that an :empty rule shows",
            Box + ".h { display: none; } .h:empty { display: block; height: 6px; }",
            "<div><div id=h class=h><span id=a>x</span></div></div><div id=k class=k></div>",
            d => Get(d, "a").RemoveFromParent());
        yield return Row(
            "insert into a hidden element that a :has() rule shows",
            Box + ".h { display: none; } .h:has(> .on) { display: block; height: 6px; }",
            "<div><div id=h class=h><span>x</span></div></div><div id=k class=k></div>",
            d => Get(d, "h").AppendChild(Div(d, "on")));

        static Action<Document> Restyle(string style) => d => Get(d, "a").SetAttribute("style", style);

        yield return Row(
            "inline becomes a block inside a line of text",
            "",
            "<p>aa <span id=a>bb</span> cc</p><div>after</div>",
            Restyle("display:block"));
        yield return Row(
            "inline leaves the flow inside a line of text",
            "p { position: relative; }",
            "<p>aa <span id=a>bb</span> cc</p><div>after</div>",
            Restyle("position:absolute;top:3px"));
        yield return Row(
            "block becomes inline between blocks and whitespace",
            "",
            "<div>\n <div>x</div>\n <div id=a>y</div>\n <div>z</div>\n</div>",
            Restyle("display:inline"));
        yield return Row(
            "block becomes inline beside generated content",
            ".p::before { content: 'B'; } .p::after { content: 'A'; display: block; }",
            "<div class=p> <div id=a>y</div> </div>",
            Restyle("display:inline"));
        yield return Row(
            "block becomes inline in a list item",
            "",
            "<ul><li> <div id=a>y</div> t</li></ul>",
            Restyle("display:inline"));
        yield return Row(
            "block becomes inline beside preserved whitespace",
            "",
            "<div style=\"white-space:pre\"><div>x</div>  <div id=a>y</div>  </div>",
            Restyle("display:inline"));
        yield return Row(
            "block becomes inline after a display contents sibling",
            "",
            "<div><div style=\"display:contents\"> <div>c</div> </div> <div id=a>y</div></div>",
            Restyle("display:inline"));
        yield return Row(
            "block becomes inline beside an inline split around a block",
            "",
            "<div><span>a<div>b</div>c</span> <div id=a>y</div></div>",
            Restyle("display:inline"));
        yield return Row(
            "inline becomes a block inside an inline",
            "",
            "<p><span>aa <span id=a>bb</span> cc</span></p>",
            Restyle("display:block"));
        yield return Row(
            "inline becomes a block inside an inline block",
            "",
            "<p>t <span style=\"display:inline-block\">aa <span id=a>bb</span> cc</span></p>",
            Restyle("display:block"));
        yield return Row(
            "inline becomes a block beside a template",
            "",
            "<p><template shadowrootmode=open>s <slot></slot> t</template>aa <span id=a>bb</span> cc</p>",
            Restyle("display:block"));
        yield return Row(
            "node moved out of a removed subtree into a detached tree",
            Box + ".p:has(.on) .k { width: 50px; }",
            "<div class=p><div id=q><span id=r><b id=a class=on></b></span></div><div id=k class=k></div></div>",
            d =>
            {
                var a = Get(d, "a");
                Get(d, "r").RemoveFromParent();
                d.CreateElement("div").AppendChild(a);
            });
        yield return Row(
            "node moved out of a removed subtree into the document",
            Box + ".p:has(.on) .k { width: 50px; }",
            "<div class=p><div id=q><span id=r><b id=a class=on></b></span></div><div id=k class=k></div></div><div id=z></div>",
            d =>
            {
                var a = Get(d, "a");
                Get(d, "r").RemoveFromParent();
                Get(d, "z").AppendChild(a);
            });
        yield return Row(
            "node moved out of a removed subtree and written",
            Box + ".p:has(.on) .k { width: 50px; }",
            "<div class=p><div id=q><span id=r><b id=a class=on></b></span></div><div id=k class=k></div></div>",
            d =>
            {
                var a = Get(d, "a");
                Get(d, "r").RemoveFromParent();
                d.CreateElement("div").AppendChild(a);
                a.SetAttribute("class", "off");
            });
        yield return Row(
            "attribute write shows the written element",
            Box + ".h { display: none; } .h[title=y] { display: block; height: 9px; }",
            "<div><div id=a class=h title=x></div></div><div id=k class=k></div>",
            d => Get(d, "a").SetAttribute("title", "y"));
        yield return Row(
            "text moved out of a removed subtree empties nothing it left",
            Box + ".e:empty + .k { width: 50px; }",
            "<div><div id=e class=e><span id=r>x</span></div><div id=k class=k></div></div><div id=z></div>",
            d =>
            {
                var r = Get(d, "r");
                r.RemoveFromParent();
                Get(d, "z").AppendChild(r.FirstChild!);
            });
        yield return Row(
            "write to a detached element and insert it",
            Box + ".on { width: 50px; }",
            "<div id=p></div>",
            d =>
            {
                var div = Div(d, "k");
                div.SetAttribute("class", "k on");
                Get(d, "p").AppendChild(div);
            });
        yield return Row(
            "insert restyles a :has() anchor inside :where()",
            Box + ".g:where(:has(.on)) .k { width: 50px; }",
            "<div class=g><div id=q></div><div id=k class=k></div></div>",
            d => Get(d, "q").AppendChild(Div(d, "on")));
        yield return Row(
            "insert under an element that fails the compound around :is(:has())",
            Box + ".g:is(:has(.on)) .k { width: 50px; } .on { height: 4px; }",
            "<div class=h><div id=q></div><div id=k class=k></div></div>",
            d => Get(d, "q").AppendChild(Div(d, "on")));
        yield return Row(
            "insert restyles a :has() anchor inside :not()",
            Box + ".p:not(:has(.on)) .k { width: 50px; }",
            "<div class=p><div id=q></div><div id=k class=k></div></div>",
            d => Get(d, "q").AppendChild(Div(d, "on")));
        yield return Row(
            "insert into an element :where(:empty) tests inside :has()",
            Box + ".p:has(.e:where([hidden], :empty)) .k { width: 50px; }",
            "<div class=p><div><div id=e class=e></div></div><div id=k class=k></div></div>",
            d => Get(d, "e").AppendChild(d.CreateElement("span")));
        yield return Row(
            "insert of an empty element :where(:empty) tests inside :has()",
            Box + ".p:has(.e:where([hidden], :empty)) .k { width: 50px; }",
            "<div class=p><div id=q></div><div id=k class=k></div></div>",
            d => Get(d, "q").AppendChild(Div(d, "e")));
        yield return Row(
            "insert of an empty element that fails the compound around :where(:empty)",
            Box + ".p:has(.e:where([hidden], :empty)) .k { width: 50px; } .w { height: 4px; }",
            "<div class=p><div id=q></div><div id=k class=k></div></div>",
            d => Get(d, "q").AppendChild(Div(d, "w")));
        yield return Row(
            "text insert fills the empty sibling a :has() inside :where() tests",
            Box + ".g:where(:has(+ .b:where([hidden], :empty):last-child)) .k { width: 50px; }",
            "<div><div class=g><div id=k class=k></div></div><div id=b class=b></div></div>",
            d => Get(d, "b").AppendChild(d.CreateTextNode("x")));
        yield return Row(
            "insert after the last child a :has() inside :where() tests",
            Box + ".g:where(:has(+ .b:where([hidden], :empty):last-child)) .k { width: 50px; }",
            "<div id=o><div class=g><div id=k class=k></div></div><div class=b></div></div>",
            d => Get(d, "o").AppendChild(d.CreateElement("div")));
        yield return Row(
            "insert into an element :not(:empty) tests inside :has()",
            Box + ".p:has(.e:not(:empty)) .k { width: 50px; }",
            "<div class=p><div><div id=e class=e></div></div><div id=k class=k></div></div>",
            d => Get(d, "e").AppendChild(d.CreateElement("span")));
        yield return Row(
            "insert before an element :is() tests through a sibling inside :has()",
            Box + ".p:has(.x:is(.a + .b)) .k { width: 50px; }",
            "<div class=p><div id=q><div id=t class=\"x b\"></div></div><div id=k class=k></div></div>",
            d => Get(d, "q").InsertBefore(Div(d, "a"), Get(d, "t")));
        yield return Row(
            "insert of an element :is() tests through an ancestor inside :has()",
            Box + ".p:has(.x:is(.a .b)) .k { width: 50px; }",
            "<div class=p><div class=a><div id=q></div></div><div id=k class=k></div></div>",
            d => Get(d, "q").AppendChild(Div(d, "x b")));
    }

    public static string DomChangeName(MethodInfo method, object[] row) => (string)row[0];

    [TestMethod]
    [DynamicData(nameof(DomChanges), DynamicDataDisplayName = nameof(DomChangeName))]
    public void Dom_change_matches_a_layout_from_scratch(string name, string css, string body, Action<Document> change)
    {
        var sheet = CssParser.ParseStyleSheet(css);
        var document = Parse(body);
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);
        ForScript(session, document);

        change(document);
        var relaid = ForScript(session, document);

        var scratch = FromScratch(document, sheet);
        LayoutVerifier.FindFirstDivergence(relaid, scratch).Should().BeNull(name);
        FirstStyleDivergence(relaid, scratch).Should().BeNull(name);
    }

    // The painter reads each box's style, and a stale style need not move a box.
    private static string? FirstStyleDivergence(Box.Box actual, Box.Box expected)
    {
        if (actual.Element != expected.Element || !actual.Style!.ValuesEqual(expected.Style))
        {
            return $"<{expected.Element?.LocalName ?? "anonymous"} id={expected.Element?.GetAttribute("id")}>";
        }

        if (actual.Children.Count != expected.Children.Count)
        {
            return $"children of <{expected.Element?.LocalName ?? "anonymous"}>";
        }

        for (var i = 0; i < actual.Children.Count; i++)
        {
            if (FirstStyleDivergence(actual.Children[i], expected.Children[i]) is { } divergence)
            {
                return divergence;
            }
        }

        return null;
    }

    private static StyleEngine Engine(IEnumerable<StyleSheet> sheets)
    {
        var style = Engine(CssParser.ParseStyleSheet(""));
        foreach (var sheet in sheets)
        {
            style.AddStyleSheet(sheet);
        }

        return style;
    }

    // The engine a script layout after a sheet change uses, as the painter
    // picks it.
    private static LayoutSession Restyled(LayoutSession session, StyleEngine style, Document document)
        => session.TryAdoptStyle(style, document) ? session : new LayoutSession(style);

    private const string Base = ".k { width: 10px; height: 1px; }";

    [TestMethod]
    [DataRow(Base + "|.zz { width: 50px; }", "0", "0 1", "<div class=k></div>", DisplayName = "added sheet matches nothing")]
    [DataRow(Base + "|.k { height: 20px; }", "0", "0 1", "<div><p><span class=k style=\"display:block\">x</span></p></div><div>after</div>", DisplayName = "added sheet restyles a deep element")]
    [DataRow(Base + "|.k { width: 30px; }|.k { width: 20px; height: 9px; }", "0 1", "0 2 1", "<div class=k></div><div>after</div>", DisplayName = "sheet added before a later sheet loses to it")]
    [DataRow(Base + "|.k { height: 20px; }", "0 1", "0", "<div class=k></div><div>after</div>", DisplayName = "removed sheet")]
    [DataRow(Base + "|.p { font-size: 30px; }", "0", "0 1", "<div class=p><p>text in a block that inherits the size</p></div><div>after</div>", DisplayName = "added rule sets an inherited font size")]
    [DataRow(Base + "|.k::before { content: 'XX'; display: block; height: 7px; }", "0", "0 1", "<div class=k></div><div>after</div>", DisplayName = "added rule generates a pseudo-element")]
    [DataRow(Base + "|.a + .k { height: 12px; }", "0", "0 1", "<div class=a></div><div class=k></div><div>after</div>", DisplayName = "added rule selects a sibling")]
    [DataRow(Base + "|@media (min-width: 100px) { .k { height: 12px; } }", "0", "0 1", "<div class=k></div><div>after</div>", DisplayName = "added rule in a media query")]
    [DataRow(Base + "|@keyframes f { from { opacity: 0; } } .k { height: 3px; }", "0", "0 1", "<div class=k></div><div>after</div>", DisplayName = "added sheet with keyframes")]
    [DataRow("@layer b { .k { width: 10px; height: 5px; } } @layer a { .k { height: 9px; } }|@layer a, b;", "0", "1 0", "<div class=k></div><div>after</div>", DisplayName = "added sheet reorders layers")]
    [DataRow(".k { width: 10px; height: var(--h, 2px); }|@property --h { syntax: '<length>'; inherits: false; initial-value: 17px; }", "0", "0 1", "<div class=k></div><div>after</div>", DisplayName = "added sheet registers a property")]
    [DataRow(".k { width: 10px; height: 5px; }|.k { height: 9px; }|.zz { width: 1px; }", "0 1 2", "1 2 0", "<div class=k></div><div>after</div>", DisplayName = "sheets reordered")]
    [DataRow(".k { width: 10px; height: var(--h, 2px); }|:root { --h: 17px; }", "0", "0 1", "<div><div class=k></div></div><div>after</div>", DisplayName = "added rule sets a custom property on the root")]
    [DataRow(Base + "|.p:has(.k) { height: 40px; }", "0", "0 1", "<div class=p><div class=k></div></div><div>after</div>", DisplayName = "added rule with :has()")]
    [DataRow(Base + "|.on .k { height: 11px; }", "0", "0 1", "<div id=a><div class=k></div></div><div>after</div>", DisplayName = "added rule matches after a class write in the same batch")]
    [DataRow(Base + "|.on + .k { height: 11px; }|.k { width: 20px; }", "0 1 2", "0 2", "<div id=a class=on></div><div class=k></div><div>after</div>", DisplayName = "removed sibling rule after a class write in the same batch")]
    public void Sheet_change_matches_a_layout_from_scratch(string sheets, string before, string after, string body)
    {
        var pool = sheets.Split('|').Select(text => CssParser.ParseStyleSheet(text)).ToArray();
        StyleSheet[] Pick(string indexes) => [.. indexes.Split(' ').Select(i => pool[int.Parse(i, System.Globalization.CultureInfo.InvariantCulture)])];
        var document = Parse(body);
        var session = new LayoutSession(Engine(Pick(before)));
        ForScript(session, document);
        ForScript(session, document);

        if (document.GetElementById("a") is { } written)
        {
            written.SetAttribute("class", written.GetAttribute("class") is null ? "on" : "off");
        }

        var relaid = ForScript(Restyled(session, Engine(Pick(after)), document), document);

        var scratch = new LayoutEngine(Engine(Pick(after))).LayoutDocument(document, Viewport);
        LayoutVerifier.FindFirstDivergence(relaid, scratch).Should().BeNull();
        FirstStyleDivergence(relaid, scratch).Should().BeNull();
    }

    [TestMethod]
    public void Media_change_matches_a_layout_from_scratch()
    {
        var sheet = CssParser.ParseStyleSheet(".k { width: 10px; height: 1px; } @media (min-width: 900px) { .k { height: 30px; } }");
        var document = Parse("<div class=k></div><div>after</div>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);
        StyleEngine Wide()
        {
            var style = Engine(sheet);
            style.MediaContext = style.MediaContext with { ViewportWidthPx = 1000 };
            return style;
        }

        var relaid = ForScript(Restyled(session, Wide(), document), document);

        LayoutVerifier.FindFirstDivergence(relaid, new LayoutEngine(Wide()).LayoutDocument(document, Viewport)).Should().BeNull();
    }

    [TestMethod]
    [DataRow(true, DisplayName = "shadow sheet added")]
    [DataRow(false, DisplayName = "shadow sheet removed")]
    public void Shadow_sheet_change_matches_a_layout_from_scratch(bool add)
    {
        var shadowSheet = CssParser.ParseStyleSheet(":host { display: block; height: 31px; } .s { display: block; height: 13px; }");
        var document = Parse("<div><div id=host><span>x</span></div></div><div>after</div>");
        var shadow = document.GetElementById("host")!.AttachShadow(new ShadowRootInit
        {
            Mode = ShadowRootMode.Open,
            DelegatesFocus = false,
            SlotAssignment = SlotAssignmentMode.Named,
            Clonable = false,
            Serializable = false,
        });
        shadow.InnerHTML = "<span class=s>s</span><slot></slot>";
        StyleEngine Styled(bool withSheet)
        {
            var style = Engine([]);
            if (withSheet)
            {
                style.AddStyleSheet(shadowSheet, shadow);
            }

            return style;
        }

        var session = new LayoutSession(Styled(!add));
        ForScript(session, document);

        var relaid = ForScript(Restyled(session, Styled(add), document), document);

        var scratch = new LayoutEngine(Styled(add)).LayoutDocument(document, Viewport);
        LayoutVerifier.FindFirstDivergence(relaid, scratch).Should().BeNull();
        FirstStyleDivergence(relaid, scratch).Should().BeNull();
    }

    private static ShadowRoot AttachOpenShadow(Element host) => host.AttachShadow(new ShadowRootInit
    {
        Mode = ShadowRootMode.Open,
        DelegatesFocus = false,
        SlotAssignment = SlotAssignmentMode.Named,
        Clonable = false,
        Serializable = false,
    });

    [TestMethod]
    [DataRow(true, DisplayName = "empty shadow root attached to a visible element")]
    [DataRow(false, DisplayName = "slot attribute write moves a child to another slot")]
    public void Flat_tree_change_matches_a_layout_from_scratch(bool attach)
    {
        var sheet = CssParser.ParseStyleSheet("p { height: 10px; margin: 0; }");
        var document = Parse("<div><div id=host><p id=c>x</p><p>y</p></div></div><div>after</div>");
        var host = document.GetElementById("host")!;
        if (!attach)
        {
            AttachOpenShadow(host).InnerHTML = "<div style=\"height:20px\"><slot name=a></slot></div><div style=\"width:40px\"><slot></slot></div>";
        }

        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);

        if (attach)
        {
            AttachOpenShadow(host);
        }
        else
        {
            document.GetElementById("c")!.SetAttribute("slot", "a");
        }

        var relaid = ForScript(session, document);

        var scratch = FromScratch(document, sheet);
        LayoutVerifier.FindFirstDivergence(relaid, scratch).Should().BeNull();
        FirstStyleDivergence(relaid, scratch).Should().BeNull();
    }

    [TestMethod]
    [DataRow(true, DisplayName = "slot inserted before the assigned slot")]
    [DataRow(false, DisplayName = "assigned slot removed")]
    public void Slot_change_moves_slotted_children(bool insert)
    {
        var sheet = CssParser.ParseStyleSheet("");
        var document = Parse("<div id=host><p id=c style=\"height:10px\">x</p></div>");
        var shadow = document.GetElementById("host")!.AttachShadow(new ShadowRootInit
        {
            Mode = ShadowRootMode.Open,
            DelegatesFocus = false,
            SlotAssignment = SlotAssignmentMode.Named,
            Clonable = false,
            Serializable = false,
        });
        shadow.InnerHTML = "<div id=a style=\"height:20px\"></div><div id=b><slot></slot></div>";
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);
        ForScript(session, document);

        if (insert)
        {
            shadow.FirstChild!.AppendChild(document.CreateElement("slot"));
        }
        else
        {
            shadow.LastChild!.FirstChild!.RemoveFromParent();
            shadow.FirstChild!.AppendChild(document.CreateElement("slot"));
            ForScript(session, document);
            shadow.FirstChild!.FirstChild!.RemoveFromParent();
            shadow.LastChild!.AppendChild(document.CreateElement("slot"));
        }

        var relaid = ForScript(session, document);

        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
    }

    [TestMethod]
    public void Write_below_an_element_restyled_by_the_previous_layout_inherits_its_new_style()
    {
        var sheet = CssParser.ParseStyleSheet(".on { font-size: 20px; } .k { width: 10em; height: 1px; }");
        var document = Parse("<div id=a style=\"font-size:10px\"><div><div id=k class=k></div></div></div><div id=after></div>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);

        document.GetElementById("a")!.SetAttribute("class", "on");
        document.GetElementById("a")!.SetAttribute("style", "");
        ForScript(session, document);
        document.GetElementById("k")!.SetAttribute("style", "height:2px");
        var relaid = ForScript(session, document);

        Find(relaid, "k").Frame.Width.Should().Be(200);
        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
        FirstStyleDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
    }

    [TestMethod]
    public void Element_hidden_by_a_rebuilt_parent_appears_after_a_write()
    {
        var sheet = CssParser.ParseStyleSheet(".hide > .c { display: none; } .c { height: 10px; }");
        var document = Parse("<div id=p><div id=c class=c></div></div><div id=after></div>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);
        document.GetElementById("p")!.SetAttribute("class", "hide");
        ForScript(session, document);

        document.GetElementById("c")!.SetAttribute("style", "display:block");
        var relaid = ForScript(session, document);

        Find(relaid, "after").Frame.Y.Should().Be(10);
        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
    }

    [TestMethod]
    public void Write_inside_an_element_whose_rebuild_was_refused_matches_a_layout_from_scratch()
    {
        var sheet = CssParser.ParseStyleSheet(".ib { display: inline-block; }");
        var document = Parse("<p><span id=w>aa <b id=b>bb</b></span> cc</p><div id=after></div>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);
        document.GetElementById("w")!.SetAttribute("class", "ib");
        ForScript(session, document);

        document.GetElementById("b")!.SetAttribute("style", "display:block;height:30px");
        var relaid = ForScript(session, document);

        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
    }

    [TestMethod]
    public void Inline_style_write_reaches_a_sibling_selected_on_the_style_attribute()
    {
        var sheet = CssParser.ParseStyleSheet(".s { width: 10px; height: 1px; } [style*=\"wide\"] + .s { width: 50px; }");
        var document = Parse("<div id=a style=\"--x:narrow\"></div><div id=s class=s></div>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);

        document.GetElementById("a")!.SetAttribute("style", "--x:wide");
        var relaid = ForScript(session, document);

        Find(relaid, "s").Frame.Width.Should().Be(50);
    }

    [TestMethod]
    public void Inserted_element_is_laid_out()
    {
        var sheet = CssParser.ParseStyleSheet("");
        var document = Parse("<div id=p><div style=\"height:10px\"></div></div><div id=after></div>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);

        var added = document.CreateElement("div");
        added.SetAttribute("style", "height:25px");
        document.GetElementById("p")!.AppendChild(added);
        var relaid = ForScript(session, document);

        Find(relaid, "after").Frame.Y.Should().Be(35);
    }

    [TestMethod]
    public void Engine_changed_in_place_restyles_without_a_document_write()
    {
        var sheet = CssParser.ParseStyleSheet(".s { width: 10px; height: 1px; } @media (prefers-color-scheme: dark) { .s { width: 50px; } }");
        var document = Parse("<div id=s class=s></div>");
        var session = new LayoutSession(Engine(sheet));
        Find(ForScript(session, document), "s").Frame.Width.Should().Be(10);

        session.Style.MediaContext = session.Style.MediaContext with { ColorScheme = ColorScheme.Dark };
        var relaid = ForScript(session, document);

        Find(relaid, "s").Frame.Width.Should().Be(50);
    }

    [TestMethod]
    public void Image_that_loads_between_layouts_takes_its_size()
    {
        var sheet = CssParser.ParseStyleSheet("");
        var document = Parse("<img id=i><div id=after></div>");
        var images = new LoadingImageResolver();
        var session = new LayoutSession(Engine(sheet), images);
        ForScript(session, document);

        images.Load(120, 40);
        document.GetElementById("after")!.SetAttribute("style", "height:5px");
        var relaid = ForScript(session, document);

        Find(relaid, "i").Frame.Width.Should().Be(120);
        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet, images: images)).Should().BeNull();
    }

    [TestMethod]
    public void Image_that_loads_with_no_DOM_change_takes_its_size_in_the_next_layout()
    {
        var sheet = CssParser.ParseStyleSheet("");
        var document = Parse("<img id=i><div id=after></div>");
        var images = new LoadingImageResolver();
        var session = new LayoutSession(Engine(sheet), images);
        session.Layout(document, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        images.Load(120, 40);
        var relaid = session.Layout(document, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        Find(relaid, "i").Frame.Width.Should().Be(120);
        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet, images: images)).Should().BeNull();
    }

    [TestMethod]
    public void New_measurer_measures_the_text_again()
    {
        var sheet = CssParser.ParseStyleSheet("");
        var document = Parse("<p id=p>text</p>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);

        var tall = new TallLineMeasurer();
        var relaid = ForScript(session, document, tall);

        Find(relaid, "p").Frame.Height.Should().Be(Find(FromScratch(document, sheet, tall), "p").Frame.Height);
    }

    [TestMethod]
    public void Write_drained_by_another_layout_still_restyles()
    {
        var sheet = CssParser.ParseStyleSheet(".c { width: 10em; height: 1px; }");
        var document = Parse("<div id=p style=\"font-size:10px\"><div id=c class=c></div></div>");
        var session = new LayoutSession(Engine(sheet));
        ForScript(session, document);

        document.GetElementById("p")!.SetAttribute("style", "font-size:20px");
        Find(FromScratch(document, sheet), "c").Frame.Width.Should().Be(200);
        var relaid = ForScript(session, document);

        Find(relaid, "c").Frame.Width.Should().Be(200);
    }

    [TestMethod]
    public void Layout_after_a_script_layout_drained_the_writes_restyles()
    {
        var sheet = CssParser.ParseStyleSheet(".c { width: 10em; height: 1px; }");
        var document = Parse("<div id=p style=\"font-size:10px\"><div id=c class=c></div></div>");
        var session = new LayoutSession(Engine(sheet));
        Find(FromScratch(document, sheet), "c").Frame.Width.Should().Be(100);
        Find(FromScratch(document, sheet), "c").Frame.Width.Should().Be(100);
        ForScript(session, document);

        document.GetElementById("p")!.SetAttribute("style", "font-size:20px");
        ForScript(session, document);

        Find(FromScratch(document, sheet), "c").Frame.Width.Should().Be(200);
    }

    [TestMethod]
    public void Max_content_probe_of_a_nested_flex_item_leaves_no_frames_behind()
    {
        var sheet = CssParser.ParseStyleSheet("""
            .root { display: flex; flex-direction: column; }
            .groups { display: flex; width: 1248px; margin: 0; padding: 0; }
            .column { display: flex; flex-direction: column; margin: 0; padding: 0; }
            .link { display: flex; width: calc(min(100% + 24px, 480px)); }
            .icon { width: 24px; height: 24px; flex-shrink: 0; }
            """);
        var document = Parse("""
            <div class=root><ul class=groups>
            <li><div class=column><ul class=column><li><a id=a1 class=link><span class=icon></span><span class=column><span>Title</span><span>Repository hosting, code review, and collaboration</span></span></a></li></ul></div></li>
            <li><div class=column><ul class=column><li><a id=a2 class=link><span class=icon></span><span class=column><span>Title</span><span>Automate any workflow</span></span></a></li></ul></div></li>
            </ul><div id=t style="height:10px"></div></div>
            """);
        var session = new LayoutSession(Engine(sheet));
        var first = ForScript(session, document);
        Find(first, "a1").Frame.Width.Should().BeLessThanOrEqualTo(480);
        Find(first, "a2").Frame.Width.Should().BeLessThanOrEqualTo(480);
        LayoutVerifier.FindFirstDivergence(first, FromScratch(document, sheet)).Should().BeNull();

        document.GetElementById("t")!.SetAttribute("style", "height:20px");
        var relaid = ForScript(session, document);

        LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
    }

    [TestMethod]
    public void Absolutely_positioned_child_does_not_widen_a_grid_item_on_relayout()
    {
        var sheet = CssParser.ParseStyleSheet("""
            .cell { display: grid; width: 170px; }
            .tile { grid-area: 1 / 1; }
            .panel { grid-area: 1 / 1; display: grid; position: relative; min-width: 0; }
            .panel::before { content: ""; position: absolute; top: 0; left: 0; right: -1px; bottom: -1px; }
            .name { margin: 0; white-space: nowrap; }
            """);
        var document = Parse("<div class=cell><div id=t class=tile></div><a id=p class=panel><p class=name>a repository name wider than its cell</p></a></div>");
        var session = new LayoutSession(Engine(sheet));
        var width = Find(ForScript(session, document), "p").Frame.Width;

        for (var i = 1; i <= 3; i++)
        {
            document.GetElementById("t")!.SetAttribute("style", $"--opacity: 0.{i}");
            var relaid = ForScript(session, document);

            Find(relaid, "p").Frame.Width.Should().Be(width, "an absolutely positioned box adds nothing to its container's max-content width");
            LayoutVerifier.FindFirstDivergence(relaid, FromScratch(document, sheet)).Should().BeNull();
        }
    }

    private sealed class LoadingImageResolver : IImageResolver
    {
        public bool TryResolveUrl(string url, out ImageSource image)
        {
            image = null!;
            return false;
        }

        private readonly DecodedImage _image = DecodedImage.CreatePooled(1, 1, span => span.Fill(0xff));
        private (double Width, double Height)? _size;

        public int Version { get; private set; }

        public void Load(double width, double height)
        {
            _size = (width, height);
            Version++;
        }

        public bool TryResolve(Element element, out ResolvedImage image)
        {
            if (_size is { } size)
            {
                image = new ResolvedImage(NaturalSize.Of(size.Width, size.Height), _image);
                return true;
            }

            image = default;
            return false;
        }
    }

    private sealed class TallLineMeasurer : ITextMeasurer
    {
        private readonly DefaultTextMeasurer _inner = DefaultTextMeasurer.Instance;

        public double MeasureWidth(string text, double fontSize, FontSpec spec) => _inner.MeasureWidth(text, fontSize, spec);

        public ShapedRun Shape(string text, double fontSize, FontSpec spec) => _inner.Shape(text, fontSize, spec);

        public double NormalLineHeight(double fontSize, FontSpec spec) => 3 * _inner.NormalLineHeight(fontSize, spec);

        public double Baseline(double fontSize, FontSpec spec) => _inner.Baseline(fontSize, spec);

        public double XHeight(double fontSize, FontSpec spec) => _inner.XHeight(fontSize, spec);

        public CharWidths? CharWidths(double fontSize, FontSpec spec) => _inner.CharWidths(fontSize, spec);
    }
}
