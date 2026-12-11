// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.PropertiesValues;
using Starling.Css.Selectors;
using Starling.Dom;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Incremental;
using Starling.Layout.Verification;
using Starling.Paint;

namespace Starling.Engine.Tests;

/// <summary>After every change, the boxes and pixels a layout session brings
/// up to date from its retained styles and tree equal a layout of the same
/// document from scratch.</summary>
[TestClass]
public sealed class RetainedFrameAgreementTests
{
    private const int Rounds = 60;

    private static readonly string[] Classes = ["on", "wide", "gone", "float", "lift", "turn", "count", "pad"];

    private const string Css = """
        body { margin: 0; font: 16px/20px sans-serif }
        ul { margin: 0; padding: 0 }
        li { display: block; min-height: 20px; color: rgb(1, 2, 3) }
        li:hover { background-color: rgb(230, 230, 250); color: rgb(0, 0, 255) }
        li:hover::before { content: '> ' }
        li:focus-within { outline: 2px solid rgb(255, 0, 0) }
        .on { font-weight: bold; margin-left: 8px }
        .wide { width: 300px; padding: 4px }
        .gone { display: none }
        .float { float: left; width: 40px }
        .lift { position: relative; top: 3px; z-index: 2; opacity: 0.5 }
        .turn { transform: rotate(5deg) }
        .pad span { padding-left: 12px; color: rgb(0, 160, 0) }
        li[data-x] { border: 2px solid rgb(0, 128, 0) }
        li:nth-child(odd of .on) { background-color: rgb(250, 240, 200) }
        ul:has(> .gone) { padding-left: 10px }
        li.on + li { text-decoration-line: underline }
        .count { counter-increment: n }
        .count::after { content: ' #' counter(n, ab) }
        #x { color: rgb(0, 0, 200) }
        #x + li { margin-left: 6px }
        li:has(+ #y) { border-bottom: 3px solid rgb(0, 0, 0) }
        [id=y] span { font-size: 20px }
        """;

    // Sheets a frame adds, removes and reorders, one per kind of rule, so that a rule kind the retained path
    // mishandles shows up as a divergence.
    private static readonly string[] SheetPool =
    [
        "@counter-style ab { system: cyclic; symbols: 'aaa' 'b'; suffix: '' }",
        "@layer low, high; @layer high { li { color: rgb(9, 9, 9) } } @layer low { li { color: rgb(200, 0, 0); padding-left: 3px } }",
        "@property --g { syntax: '<length>'; inherits: true; initial-value: 3px } li { padding-top: var(--g) }",
        "@keyframes spin { to { transform: rotate(1turn) } } .turn { animation: spin 1s }",
        "@container (min-width: 100px) { li span { color: rgb(0, 99, 0); padding-right: 2px } } ul { container-type: inline-size }",
        "@media (min-width: 100px) { li::before { content: '- ' } } @supports (display: grid) { .on::first-letter { font-size: 24px } }",
        "@font-face { font-family: corpus; src: url(missing.woff) } li span { font-family: corpus, monospace }",
        "::placeholder { color: rgb(1, 1, 1) } ::backdrop { background-color: rgb(0, 0, 0) } input { padding: 3px }",
        "@scope (ul) { li:nth-child(3n) { margin-left: 5px } } li { counter-increment: n 2 }",
        "li { display: list-item; list-style-type: ab; margin-left: 30px }",
    ];

    [TestMethod]
    [DataRow(1, "")]
    [DataRow(2, "")]
    [DataRow(3, "")]
    [DataRow(4, "")]
    [DataRow(1, "dialog")]
    [DataRow(2, "dialog")]
    [DataRow(3, "dialog")]
    [DataRow(4, "dialog")]
    public void Frames_from_retained_styles_match_a_layout_from_scratch(int seed, string container)
    {
        var random = new Random(seed);
        var html = new StringBuilder("<!doctype html><html><head></head><body><div id=outer><p>behind</p>")
            .Append(container.Length > 0 ? $"<{container} id=top>" : "").Append("<ul>");
        for (var i = 0; i < 24; i++)
        {
            html.Append(i % 3 == 0 ? "<li class=count>item " : "<li>item ").Append(i).Append(" <span>s</span></li>");
        }

        var document = HtmlParser.Parse(html.Append("</ul><p>tail <input size=4> <svg width=20 height=20><g fill='rgb(255, 0, 0)'><rect width=20 height=20 /></g></svg></p>")
            .Append(container.Length > 0 ? $"</{container}>" : "").Append("</div></body></html>").ToString());
        ShowModal(document);
        List<StyleSheet> sheets = [CssParser.ParseStyleSheet(Css)];
        var style = NewStyle(sheets, new SelectorMatchContext());
        var session = new LayoutSession(style);
        var viewport = new Size(400, 1000);
        var painter = new Painter();
        using var measurer = new ImageSharpTextMeasurer();
        session.LayoutFrame(document, viewport, measurer, nowMs: null);

        for (var round = 0; round < Rounds; round++)
        {
            var changesSheets = random.Next(4) == 0;
            var change = changesSheets ? ChangeSheets(random, document, style, sheets) : Mutate(random, document, style);
            var rebuilds = session.FrameRebuilds;
            var root = session.LayoutFrame(document, viewport, measurer, nowMs: null);
            if (changesSheets)
            {
                session.FrameRebuilds.Should().Be(rebuilds, $"{change} rebuilds only the boxes it changes");
            }

            var copy = HtmlParser.Parse("<!doctype html>" + HtmlSerializer.SerializeNode(document.DocumentElement!));
            ShowModal(copy);
            var reference = new LayoutEngine(NewStyle(sheets, Mapped(style.InteractionContext!, document, copy)), measurer)
                .LayoutDocument(copy, viewport);
            LayoutVerifier.FindFirstDivergence(root, reference).Should().BeNull($"after {change}");
            using var frame = painter.PaintLaidOut(root, viewport, scrollState: null);
            using var expected = painter.PaintLaidOut(reference, viewport, scrollState: null);
            frame.Rgba.AsSpan().SequenceEqual(expected.Rgba).Should().BeTrue($"the pixels after {change}");
        }

        session.FrameRestyles.Should().BeGreaterThan(Rounds / 2);
    }

    private static void ShowModal(Document document)
    {
        if (document.GetElementById("top") is { } top)
        {
            top.RemoveAttribute("open");
            HtmlDialog.ShowModal(top);
        }
    }

    private static StyleEngine NewStyle(List<StyleSheet> sheets, SelectorMatchContext interaction)
    {
        var style = new StyleEngine(new CustomPropertyRegistry());
        foreach (var sheet in sheets)
        {
            style.AddStyleSheet(sheet);
        }

        style.InteractionContext = interaction;
        return style;
    }

    // Adds or removes a pool sheet, or reverses the order of the added ones, as a host refreshes the author sheets
    // of its retained engine after the document's sheets change.
    private static string ChangeSheets(Random random, Document document, StyleEngine style, List<StyleSheet> sheets)
    {
        string change;
        var index = random.Next(SheetPool.Length + 1);
        if (index == SheetPool.Length)
        {
            sheets.Reverse(1, sheets.Count - 1);
            change = "reverse the added sheets";
        }
        else if (sheets.FindIndex(sheet => sheet.Source == SheetPool[index]) is var at and > 0)
        {
            sheets.RemoveAt(at);
            change = $"remove sheet {index}";
        }
        else
        {
            sheets.Add(CssParser.ParseStyleSheet(SheetPool[index]));
            change = $"add sheet {index}";
        }

        style.ClearAuthorStyleSheets();
        foreach (var sheet in sheets)
        {
            style.AddStyleSheet(sheet);
        }

        // The document records a change to its sheets.
        var head = document.GetElementsByTagName("head")[0]!;
        head.RemoveChild(head.AppendChild(document.CreateElement("style")));
        return change;
    }

    private static string Mutate(Random random, Document document, StyleEngine style)
    {
        var list = document.GetElementsByTagName("ul")[0]!;
        var items = list.ChildNodes.OfType<Element>().ToList();
        var item = items[random.Next(items.Count)];
        var index = items.IndexOf(item);
        switch (random.Next(11))
        {
            case 10:
                var outer = document.GetElementById("outer")!;
                var outerClass = Classes[random.Next(Classes.Length)];
                outer.SetAttribute("class", outer.GetAttribute("class") == outerClass ? "" : outerClass);
                return $"class of the outer div to '{outerClass}'";
            case 0:
            case 1:
                style.InteractionContext = new SelectorMatchContext { HoveredElement = random.Next(4) == 0 ? null : item };
                return $"hover on item {index}";
            case 2:
                style.InteractionContext = new SelectorMatchContext
                {
                    HoveredElement = style.InteractionContext!.HoveredElement,
                    FocusedElement = item.DescendantElements().FirstOrDefault() ?? item,
                };
                return $"focus in item {index}";
            case 3:
            case 4:
                var name = Classes[random.Next(Classes.Length)];
                var tokens = (item.GetAttribute("class") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
                if (!tokens.Remove(name))
                {
                    tokens.Add(name);
                }

                item.SetAttribute("class", string.Join(' ', tokens));
                return $"class of item {index} to '{item.GetAttribute("class")}'";
            case 5:
                if (item.HasAttribute("data-x"))
                {
                    item.RemoveAttribute("data-x");
                }
                else
                {
                    item.SetAttribute("data-x", "");
                }

                return $"data-x of item {index}";
            case 6:
                if (random.Next(2) == 0 && items.Count > 4)
                {
                    list.RemoveChild(item);
                    return $"remove item {index}";
                }

                var inserted = document.CreateElement("li");
                inserted.AppendChild(document.CreateTextNode("new"));
                list.InsertBefore(inserted, item);
                return $"insert before item {index}";
            case 7:
                if (random.Next(2) == 0)
                {
                    var group = document.GetElementsByTagName("g")[0]!;
                    group.SetAttribute("fill", group.GetAttribute("fill") == "rgb(255, 0, 0)" ? "rgb(0, 0, 255)" : "rgb(255, 0, 0)");
                    return "fill of the svg group";
                }

                var input = document.GetElementsByTagName("input")[0]!;
                input.SetAttribute("size", input.GetAttribute("size") == "4" ? "12" : "4");
                return "size of the input";
            case 8:
                if (random.Next(3) == 0)
                {
                    item.RemoveAttribute("id");
                    return $"id of item {index} removed";
                }

                var id = random.Next(2) == 0 ? "x" : "y";
                document.GetElementById(id)?.RemoveAttribute("id");
                item.SetAttribute("id", id);
                return $"id of item {index} to {id}";
            default:
                var text = (Starling.Dom.Text)item.FirstChild!;
                text.Data = text.Data.Length > 12 ? "item" : text.Data + " longer";
                return $"text of item {index}";
        }
    }

    // The same interaction state over the elements of a copy of the document.
    private static SelectorMatchContext Mapped(SelectorMatchContext context, Document from, Document to)
    {
        var source = from.DescendantElements().ToList();
        var target = to.DescendantElements().ToList();
        Element? Map(Element? element) => element is null || !element.IsConnected ? null : target[source.IndexOf(element)];
        return new SelectorMatchContext
        {
            HoveredElement = Map(context.HoveredElement),
            FocusedElement = Map(context.FocusedElement),
        };
    }
}
