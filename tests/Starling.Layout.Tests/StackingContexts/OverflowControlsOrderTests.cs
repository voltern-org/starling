// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.PropertiesValues;
using Starling.Html;
using Starling.Layout.Compositor;

namespace Starling.Layout.Tests.StackingContexts;

/// <summary>
/// The full step sequence <see cref="StackingOrder.Collect"/> gives the root stacking
/// context of pages with scroll containers. Each step reads <c>Kind:label:depth</c>, where
/// the label is the element id, <c>text</c> or <c>anon</c>, and the depth is the state the
/// step receives: the number of content boxes entered from the root.
/// </summary>
[TestClass]
public sealed class OverflowControlsOrderTests
{
    private static string Steps(string body)
    {
        var html = $"<html id=html><body id=body style='margin:0'>{body}</body></html>";
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()))
            .LayoutDocument(HtmlParser.Parse(html), new Size(800, 600));
        var steps = new List<PaintStep<int>>();
        StackingOrder.Collect(root, 0, static b => b.Style, static (_, depth) => depth + 1, steps);
        return string.Join(" ", steps.Select(static s => $"{Short(s.Kind)}:{Label(s.Box)}:{s.State}"));
    }

    private static string Short(PaintStepKind kind) => kind switch
    {
        PaintStepKind.OwnContent => "own",
        PaintStepKind.StackingContext => "ctx",
        PaintStepKind.OverflowControls => "bars",
        PaintStepKind.CollapsedTableBorders => "borders",
        _ => kind.ToString(),
    };

    private static string Label(Box.Box box)
        => box.Element?.GetAttribute("id") ?? (box.Kind is Box.BoxKind.Text ? "text" : box.Kind is Box.BoxKind.AnonymousBlock ? "anon" : box.Element?.LocalName ?? "?");

    [TestMethod]
    public void Nested_scrollers_paint_inner_bars_before_outer_bars()
    {
        Steps("""
            <div id=outer style='overflow:auto;height:50px'>
              <div id=a style='height:20px'></div>
              <div id=inner style='overflow:scroll;height:30px'><div id=b style='height:90px'></div></div>
              <div id=c style='height:90px'></div>
            </div>
            <div id=after style='height:10px'></div>
            """).Should().Be(
            "own:body:0 own:outer:1 own:a:2 own:inner:2 own:b:3 bars:inner:2 own:c:2 bars:outer:1 own:after:1");
    }

    [TestMethod]
    public void Positioned_descendant_that_escapes_a_scroller_paints_after_its_bars()
    {
        Steps("""
            <div id=sc style='overflow:auto;height:50px'>
              <div id=flow style='height:90px'></div>
              <div id=abs style='position:absolute;top:0;width:10px;height:10px'></div>
              <div id=fixed style='position:fixed;top:0;width:10px;height:10px'></div>
            </div>
            <div id=after style='height:10px'></div>
            """).Should().Be(
            "own:body:0 own:sc:1 own:flow:2 bars:sc:1 own:after:1 own:abs:2 ctx:fixed:2");
    }

    [TestMethod]
    public void Positioned_descendant_contained_by_a_scroller_paints_before_its_bars()
    {
        Steps("""
            <div id=sc style='overflow:auto;height:50px;position:relative'>
              <div id=flow style='height:90px'></div>
              <div id=abs style='position:absolute;top:0;width:10px;height:10px'></div>
              <div id=rel style='position:relative;height:10px'><div id=deep style='height:5px'></div></div>
              <div id=neg style='position:relative;z-index:-1;height:10px'></div>
              <div id=pos style='position:relative;z-index:2;height:10px'></div>
            </div>
            <div id=after style='position:relative;height:10px'></div>
            """).Should().Be(
            "ctx:neg:2 own:body:0 own:sc:1 own:flow:2 own:abs:2 own:rel:2 own:deep:3 own:after:1 ctx:pos:2 bars:sc:1");
    }

    [TestMethod]
    public void Scroller_that_is_a_stacking_context_is_one_step_without_bars()
    {
        Steps("""
            <div id=ctx style='overflow:auto;height:50px;opacity:0.5'>
              <div id=inner style='overflow:auto;height:30px'><div id=a style='height:90px'></div></div>
            </div>
            <div id=sc style='overflow:auto;height:50px'>
              <div id=nested style='overflow:auto;height:30px;position:relative;z-index:1'><div id=b style='height:90px'></div></div>
              <div id=c style='height:90px'></div>
            </div>
            """).Should().Be(
            "own:body:0 own:sc:1 own:c:2 ctx:ctx:1 ctx:nested:2 bars:sc:1");
    }

    [TestMethod]
    public void Sibling_scrollers_with_floats_and_inline_content_get_their_own_bars()
    {
        Steps("""
            <div id=one style='overflow:auto;height:40px'>
              <div id=fl style='float:left;width:10px;height:90px'></div>
              <span id=sp>words</span>
              <div id=ib style='display:inline-block;overflow:auto;width:20px;height:20px'><div id=x style='height:90px'></div></div>
            </div>
            <div id=two style='overflow-x:scroll;overflow-y:hidden;height:40px'><div id=y style='width:2000px;height:10px'></div></div>
            <div id=three style='overflow:hidden;height:40px'><div id=z style='height:90px'></div></div>
            <table id=t style='border-collapse:collapse'><tr><td id=td style='border:1px solid'>
              <div id=cell style='overflow:auto;height:20px'><div id=w style='height:90px'></div></div>
            </td></tr></table>
            """).Should().Be(
            "own:body:0 own:one:1 own:anon:2 own:two:1 own:y:2 bars:two:1 own:three:1 own:z:2 own:t:1 own:tbody:2 own:tr:3 own:td:4 own:cell:5 own:w:6 bars:cell:5 borders:td:5 own:fl:3 own:text:3 own:text:3 own:sp:3 own:text:4 own:text:3 own:ib:3 own:x:4 bars:ib:3 own:text:3 bars:one:1");
    }

    [TestMethod]
    public void Positioned_descendant_that_escapes_only_the_inner_scroller_paints_before_the_outer_bars()
    {
        Steps("""
            <div id=outer style='overflow:auto;height:50px;position:relative'>
              <div id=inner style='overflow:auto;height:30px'>
                <div id=a style='height:90px'></div>
                <div id=abs style='position:absolute;top:0;width:10px;height:10px'></div>
              </div>
              <div id=b style='height:90px'></div>
            </div>
            <div id=after style='height:10px'></div>
            """).Should().Be(
            "own:body:0 own:after:1 own:outer:1 own:inner:2 own:a:3 bars:inner:2 own:b:2 own:abs:3 bars:outer:1");
    }

    [TestMethod]
    public void Collapsed_table_borders_inside_a_scroller_paint_before_its_bars()
    {
        Steps("""
            <div id=sc style='overflow:auto;height:50px'>
              <table id=t style='border-collapse:collapse'><tr><td id=td style='border:1px solid'>x</td></tr></table>
            </div>
            <div id=after style='height:10px'></div>
            """).Should().Be(
            "own:body:0 own:sc:1 own:t:2 own:tbody:3 own:tr:4 own:td:5 own:anon:6 borders:td:6 own:after:1 own:text:7 bars:sc:1");
    }
}
