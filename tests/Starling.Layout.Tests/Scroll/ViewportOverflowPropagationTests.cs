// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.PropertiesValues;
using Starling.Dom;
using Starling.Html;
using Starling.Layout.Incremental;
using Starling.Layout.Scroll;
using Starling.Layout.Text;
using Starling.Layout.Verification;
using Starling.Spec;

namespace Starling.Layout.Tests.Scroll;

/// <summary>A 200x100 viewport. Each page holds 300px of content.</summary>
[TestClass]
public sealed class ViewportOverflowPropagationTests
{
    private const string Propagation = "https://www.w3.org/TR/css-overflow-3/#overflow-propagation";
    private static readonly Size Viewport = new(200, 100);

    private static (Document Doc, LayoutSession Session, ScrollStateStore Store) Lay(string html)
    {
        var doc = HtmlParser.Parse(html);
        doc.RecordLayoutMutations = true;
        var store = new ScrollStateStore();
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry())) { ScrollState = store };
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        return (doc, session, store);
    }

    private static void Relayout(LayoutSession session, Document doc)
        => session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

    private static (Document Doc, LayoutSession Session, ScrollStateStore Store, StyleEngine Style) LayWith(string css, string html, double? nowMs, bool frames = true)
    {
        var doc = HtmlParser.Parse(html);
        doc.RecordLayoutMutations = true;
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        var store = new ScrollStateStore();
        var session = new LayoutSession(style) { ScrollState = store };
        if (nowMs is { } t)
        {
            style.AnimationEngine.Tick(t);
        }

        if (frames)
        {
            session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs);
        }
        else
        {
            session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs);
        }

        return (doc, session, store, style);
    }

    private static Box.Box BodyBox(LayoutSession session, Document doc)
        => session.Root!.Children.Single(b => ReferenceEquals(b.Element, doc.Body));

    [TestMethod]
    [DataRow("visible", DisplayName = "body overflow visible")]
    [DataRow("hidden", DisplayName = "body overflow hidden")]
    [DataRow("visible hidden", DisplayName = "body overflow-y hidden")]
    public void Color_restyle_of_the_body_keeps_its_boxes(string overflow)
    {
        var css = $"body{{margin:0;overflow:{overflow}}} body:has(#t:checked){{color:rgb(255,0,0)}}";
        var (doc, session, store, _) = LayWith(css, "<body><div id=c style='height:300px'>text <input id=t type=checkbox></div></body>", nowMs: null);
        var root = session.Root;
        var body = BodyBox(session, doc);
        var overflowBefore = store.ViewportOverflow;

        doc.GetElementById("t")!.SetAttribute("checked", "");
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        session.Root.Should().BeSameAs(root, "a color change keeps the box tree");
        BodyBox(session, doc).Should().BeSameAs(body);
        body.Style!.GetPropertyValue("color").Should().Be("rgb(255, 0, 0)");
        body.Style.GetPropertyValue("overflow-y").Should().Be("visible");
        store.ViewportOverflow.Should().Be(overflowBefore);
        store.TryGet(doc.Body!, out _).Should().BeFalse("the body's used overflow stays visible");
        store.Root.MaxOffsetY.Should().Be(200);
        var full = new StyleEngine(new CustomPropertyRegistry());
        full.AddStyleSheet(CssParser.ParseStyleSheet(css));
        LayoutVerifier.FindFirstDivergence(session.Root!, new LayoutEngine(full).LayoutDocument(doc, Viewport)).Should().BeNull();
    }

    [TestMethod]
    [DataRow("visible", DisplayName = "body overflow visible")]
    [DataRow("hidden", DisplayName = "body overflow hidden")]
    public void Animation_frame_of_the_body_keeps_its_boxes(string overflow)
    {
        var (doc, session, store, style) = LayWith(
            $"@keyframes pad {{ from {{ padding-top: 0px }} to {{ padding-top: 100px }} }} body{{margin:0;overflow:{overflow};animation:pad 1s linear infinite}}",
            "<body><div id=c style='height:300px'></div></body>", nowMs: 0, frames: false);
        style.AnimationEngine.Tick(100);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 100);
        var root = session.Root;
        var body = BodyBox(session, doc);
        var overflowBefore = store.ViewportOverflow;

        style.AnimationEngine.Tick(500);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 500);

        session.Root.Should().BeSameAs(root, "a padding frame keeps the box tree");
        BodyBox(session, doc).Should().BeSameAs(body);
        body.Padding.Top.Should().Be(50);
        body.Style!.GetPropertyValue("overflow-y").Should().Be("visible");
        store.ViewportOverflow.Should().Be(overflowBefore);
        store.TryGet(doc.Body!, out _).Should().BeFalse("the body's used overflow stays visible");
        store.Root.MaxOffsetY.Should().Be(250, "the body's content and padding overflow into the document");
    }

    [SpecFact]
    [Spec("css-overflow-3", Propagation, "3.3")]
    public void Body_whose_overflow_propagates_is_not_a_scroll_container()
    {
        var (doc, _, store) = Lay("<body style='margin:0;height:100px;overflow:auto'><div style='height:300px'></div></body>");

        store.TryGet(doc.Body!, out _).Should().BeFalse("the body's used overflow is visible");
        store.Root.MaxOffsetY.Should().Be(200, "the body's content overflows into the document");
    }

    [SpecFact]
    [Spec("css-overflow-3", Propagation, "3.3")]
    public void Root_overflow_propagates_and_body_keeps_its_own()
    {
        var (doc, _, store) = Lay("""
            <html style='overflow:hidden;height:100%'><body style='margin:0;height:100px;overflow:auto'>
            <div style='height:300px'></div></body></html>
            """);

        store.TryGet(doc.Body!, out var body).Should().BeTrue();
        body.MaxOffsetY.Should().Be(200);
        store.TryGet(doc.DocumentElement!, out _).Should().BeFalse("the root's used overflow is visible");
    }

    [SpecFact]
    [Spec("css-overflow-3", Propagation, "3.3")]
    public void Root_overflow_hidden_does_not_clip_the_document_scrolling_area()
    {
        var (_, _, store) = Lay("<html style='overflow:hidden;height:100%'><body style='margin:0'><div style='height:300px'></div></body></html>");

        store.Root.MaxOffsetY.Should().Be(200, "the root's used overflow is visible, so its content overflows into the viewport");
    }

    [SpecFact]
    [Spec("css-contain-1", "https://www.w3.org/TR/css-contain-1/#contain-property", "2")]
    [DataRow("contain:paint", "", DisplayName = "root contains")]
    [DataRow("", "contain:paint;", DisplayName = "body contains")]
    [DataRow("", "content-visibility:auto;", DisplayName = "body content-visibility")]
    [DataRow("container-type:size", "", DisplayName = "root size container")]
    public void Containment_on_html_or_body_keeps_the_body_overflow_on_the_body(string rootStyle, string bodyStyle)
    {
        var (doc, _, store) = Lay($"""
            <html style='{rootStyle}'><body style='{bodyStyle}margin:0;height:100px;overflow:auto'><div style='height:300px'></div></body></html>
            """);

        store.TryGet(doc.Body!, out var body).Should().BeTrue();
        body.MaxOffsetY.Should().Be(200);
    }

    [SpecFact]
    [Spec("css-overflow-3", Propagation, "3.3")]
    public void Body_overflow_propagates_from_an_html_root_only()
    {
        var doc = new Document();
        var root = doc.CreateElementNS("urn:x", "html");
        doc.AppendChild(root);
        var body = doc.CreateElementNS(Element.HtmlNamespace, "body");
        body.SetAttribute("style", "display:block;height:100px;overflow:auto");
        var content = doc.CreateElementNS(Element.HtmlNamespace, "div");
        content.SetAttribute("style", "display:block;height:300px");
        body.AppendChild(content);
        root.AppendChild(body);
        var store = new ScrollStateStore();
        new LayoutSession(new StyleEngine(new CustomPropertyRegistry())) { ScrollState = store }
            .Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        store.TryGet(body, out var state).Should().BeTrue("the root is not an HTML html element");
        state.MaxOffsetY.Should().Be(200);
    }

    [SpecFact]
    [Spec("css-overflow-3", Propagation, "3.3")]
    public void Body_overflow_hidden_does_not_establish_a_formatting_context()
    {
        var (doc, session, _) = Lay("<body style='margin:0;overflow:hidden'><div style='margin-top:20px;height:10px'></div></body>");

        session.Root!.Children.Single(b => ReferenceEquals(b.Element, doc.Body)).Frame.Y
            .Should().Be(20, "the child's top margin collapses through the body");
    }

    [TestMethod]
    [DataRow("overflow:scroll", ViewportOverflowValue.Scroll, false, DisplayName = "overflow")]
    [DataRow("overflow:hidden;contain:paint", ViewportOverflowValue.Auto, true, DisplayName = "contain")]
    [DataRow("overflow:hidden;content-visibility:auto", ViewportOverflowValue.Auto, true, DisplayName = "content-visibility")]
    [DataRow("overflow:hidden;container-type:size", ViewportOverflowValue.Auto, true, DisplayName = "container-type")]
    [DataRow("overflow:hidden;display:none", ViewportOverflowValue.Auto, false, DisplayName = "display none")]
    public void Frame_restyle_of_the_body_that_changes_the_propagation_moves_it(string bodyStyle, ViewportOverflowValue viewportY, bool bodyScrolls)
    {
        const string Css = "body{margin:0;height:100px}";
        var (doc, session, store, _) = LayWith(Css, "<body style='overflow:hidden'><div style='height:300px'></div></body>", nowMs: null);
        store.ViewportOverflow.Y.Should().Be(ViewportOverflowValue.Hidden);

        doc.Body!.SetAttribute("style", bodyStyle);
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        store.ViewportOverflow.Y.Should().Be(viewportY);
        store.TryGet(doc.Body!, out _).Should().Be(bodyScrolls);
        var full = new StyleEngine(new CustomPropertyRegistry());
        full.AddStyleSheet(CssParser.ParseStyleSheet(Css));
        LayoutVerifier.FindFirstDivergence(session.Root!, new LayoutEngine(full).LayoutDocument(doc, Viewport)).Should().BeNull();
    }

    [SpecFact]
    [Spec("css-overflow-3", Propagation, "3.3")]
    public void Restyling_the_body_or_root_moves_the_propagation()
    {
        var (doc, session, store) = Lay("<body style='margin:0;height:100px'><div id=c style='height:300px'></div></body>");
        var body = doc.Body!;

        body.SetAttribute("style", "margin:0;height:100px;overflow:auto");
        Relayout(session, doc);
        store.TryGet(body, out _).Should().BeFalse("the body's overflow now propagates");

        doc.GetElementById("c")!.SetAttribute("style", "height:400px");
        Relayout(session, doc);
        store.TryGet(body, out _).Should().BeFalse("a relayout inside the body keeps the propagation");
        store.Root.MaxOffsetY.Should().Be(300);

        doc.DocumentElement!.SetAttribute("style", "overflow:hidden");
        Relayout(session, doc);
        store.TryGet(body, out var own).Should().BeTrue("the root's overflow now propagates instead");
        own.MaxOffsetY.Should().Be(300);
    }
}
