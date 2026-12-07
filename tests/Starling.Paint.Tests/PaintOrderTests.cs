// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Html;
using Starling.Spec;
using LayoutSize = Starling.Layout.Size;

namespace Starling.Paint.Tests;

/// <summary>
/// CSS 2.2 Appendix E paint order inside a stacking context: negative
/// z-index, in-flow blocks, floats, inline content, positioned boxes and other
/// stacking contexts with z-index auto or 0 in tree order, then positive
/// z-index in ascending order. Each case overlaps a green box and a red box;
/// Chrome shows green.
/// </summary>
[TestClass]
public sealed class PaintOrderTests
{
    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#the-height-property")]
    public void Inline_block_percentage_height_uses_the_block_height_for_its_paint_clip()
    {
        using var bitmap = new Painter().RenderDocument(HtmlParser.Parse("""
            <body style="margin:0"><div style="height:100px;line-height:20px">
              <span style="display:inline-block;vertical-align:top;contain:paint;width:20px;height:50%">
                <span style="display:block;height:100px;background:lime"></span>
              </span>
            </div></body>
            """), new LayoutSize(100, 100));

        bitmap.GetPixel(10, 49).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255));
        bitmap.GetPixel(10, 50).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
    }

    [TestMethod]
    [Spec("css-contain-2", "https://drafts.csswg.org/css-contain-2/#paint-containment")]
    [DataRow("contain:paint")]
    [DataRow("contain:layout style paint")]
    [DataRow("content-visibility:auto")]
    public void Paint_containment_clips_overflow_at_the_extended_padding_edge(string containment)
    {
        using var bitmap = new Painter().RenderDocument(HtmlParser.Parse($"""
            <body style="margin:0">
              <div style="{containment};overflow-clip-margin:5px;width:25px;height:30px;border:5px solid black">
                <div style="width:75px;height:20px;background:lime"></div>
              </div>
            </body>
            """), new LayoutSize(100, 100));

        bitmap.GetPixel(33, 12).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255));
        bitmap.GetPixel(37, 12).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
    }

    [TestMethod]
    [Spec("css-contain-2", "https://drafts.csswg.org/css-contain-2/#content-visibility")]
    public void Hidden_contents_paint_only_the_container_decorations()
    {
        using var bitmap = new Painter().RenderDocument(HtmlParser.Parse("""
            <body style="margin:0">
              <div style="content-visibility:hidden;width:40px;height:30px;background:lime">
                <div style="background:red;height:30px"></div>
                <div style="position:fixed;z-index:3;left:30px;top:0;width:40px;height:30px;background:red"></div>
              </div>
            </body>
            """), new LayoutSize(100, 100));

        bitmap.GetPixel(20, 15).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255));
        bitmap.GetPixel(50, 15).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/zindex.html", section: "E.2")]
    [Spec("css-flexbox-1", "https://drafts.csswg.org/css-flexbox-1/#painting", section: "4.3")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#z-order", section: "6.5")]
    [DataRow("""<div style="display:grid;grid-template:50px / 50px"><div style="grid-area:1/1;order:2;background:#0f0"></div><div style="grid-area:1/1;background:#f00"></div></div>""", 25)]
    [DataRow("""<div style="position:relative;height:50px"><div style="position:absolute;z-index:2;inset:0;background:#0f0"></div><div style="position:absolute;z-index:1;inset:0;background:#f00"></div></div>""", 25)]
    [DataRow("""<div style="position:relative;top:50px;width:50px;height:50px;background:#0f0"></div><div style="width:50px;height:50px;background:#f00"></div>""", 75)]
    [DataRow("""<div style="width:50px;height:50px;background:#0f0"></div><div style="position:relative;z-index:-1;top:-50px;width:50px;height:50px;background:#f00"></div>""", 25)]
    [DataRow("""<div style="display:flex"><div style="z-index:1;width:50px;height:50px;background:#0f0"></div><div style="margin-left:-50px;width:50px;height:50px;background:#f00"></div></div>""", 25)]
    [DataRow("""<div style="position:relative;height:50px;background:#0f0"><div style="position:relative;z-index:-1;height:50px;background:#f00"></div></div>""", 25)]
    [DataRow("""<div style="position:relative;height:50px;background:#f00"><div style="position:relative;height:50px;background:#0f0"></div></div>""", 25)]
    [DataRow("""<style>#p::before{content:"";position:absolute;z-index:1;inset:0;background:#0f0}</style><div id="p" style="position:relative;height:50px"><div style="position:relative;height:50px;background:#f00"></div></div>""", 25)]
    [DataRow("""<div style="isolation:isolate;height:50px;background:#f00"><div style="position:relative;z-index:-1;height:50px;background:#0f0"></div></div>""", 25)]
    [DataRow("""<div style="float:left;width:50px;height:50px;background:#0f0"></div><div style="height:50px;background:#f00"></div>""", 25)]
    [DataRow("""<div style="isolation:isolate;height:50px;background:#0f0"></div><div style="margin-top:-50px;height:50px;background:#f00"></div>""", 25)]
    [DataRow("""<div style="transform:translateX(0);height:50px;background:#0f0"></div><div style="margin-top:-50px;height:50px;background:#f00"></div>""", 25)]
    [DataRow("""<div><div style="position:relative;z-index:5;height:50px;background:#0f0"></div></div><div style="position:relative;z-index:1;margin-top:-50px;height:50px;background:#f00"></div>""", 25)]
    [DataRow("""<div style="position:relative;z-index:1;height:50px"><div style="position:relative;z-index:5;height:50px;background:#f00"></div></div><div style="position:relative;z-index:2;margin-top:-50px;height:50px;background:#0f0"></div>""", 25)]
    [DataRow("""<div style="position:fixed;top:0;left:0;width:50px;height:50px;background:#0f0"></div><div style="height:50px;background:#f00"></div>""", 25)]
    [DataRow("""<div style="overflow:hidden;height:50px"><div style="position:relative;z-index:1;height:50px;background:#0f0"></div></div><div style="position:relative;margin-top:-50px;height:50px;background:#f00"></div>""", 25)]
    public void Sibling_with_the_higher_paint_layer_paints_on_top(string body, int pixelY)
    {
        using var bitmap = new Painter().RenderDocument(
            HtmlParser.Parse($"""<body style="margin:0; width:50px">{body}</body>"""), new LayoutSize(100, 100));

        bitmap.GetPixel(25, pixelY).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255));
    }

    [TestMethod]
    [Spec("css-tables-3", "https://www.w3.org/TR/css-tables-3/#border-collapsing", section: "3.7")]
    public void Column_border_stops_at_a_cell_that_spans_the_grid_line()
    {
        using var bitmap = new Painter().RenderDocument(HtmlParser.Parse("""
            <body style="margin:0"><table style="border-collapse:collapse">
              <col style="border-right:4px solid red"><col>
              <tr><td style="padding:0;width:20px;height:12px"></td><td style="padding:0;width:20px"></td></tr>
              <tr><td colspan="2" style="padding:0;height:12px;background:green"></td></tr>
            </table></body>
            """), new LayoutSize(100, 60));

        bitmap.GetPixel(22, 6).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        bitmap.GetPixel(22, 18).Should().Be(((byte)0, (byte)128, (byte)0, (byte)255));
    }

    [TestMethod]
    [Spec("css-tables-3", "https://www.w3.org/TR/css-tables-3/#border-collapsing", section: "3.7")]
    public void Row_border_stops_at_a_cell_spanning_both_rows()
    {
        using var bitmap = new Painter().RenderDocument(HtmlParser.Parse("""
            <body style="margin:0"><table style="border-collapse:collapse">
              <tr style="border-bottom:4px solid red"><td rowspan="2" style="padding:0;width:20px;background:green"></td>
                <td style="padding:0;width:20px;height:12px"></td></tr>
              <tr><td style="padding:0;height:12px"></td></tr>
            </table></body>
            """), new LayoutSize(100, 60));

        bitmap.GetPixel(10, 14).Should().Be(((byte)0, (byte)128, (byte)0, (byte)255));
        bitmap.GetPixel(30, 14).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
    }

    [TestMethod]
    [Spec("css-tables-3", "https://www.w3.org/TR/css-tables-3/#drawing-cell-borders", section: "5.3.3")]
    [DataRow("tr")]
    [DataRow("td")]
    public void Positioned_table_parts_keep_their_collapsed_border_above_the_cell_background(string part)
    {
        using var bitmap = new Painter().RenderDocument(HtmlParser.Parse($$"""
            <style>{{part}} { position: relative } td { width:20px; height:12px; padding:0; background:yellow; border:4px solid green }</style>
            <body style="margin:0"><table style="border-collapse:collapse"><tr><td></td><td></td></tr></table></body>
            """), new LayoutSize(100, 60));

        bitmap.GetPixel(3, 9).Should().Be(((byte)0, (byte)128, (byte)0, (byte)255));
        bitmap.GetPixel(26, 9).Should().Be(((byte)0, (byte)128, (byte)0, (byte)255));
        bitmap.GetPixel(10, 9).Should().Be(((byte)255, (byte)255, (byte)0, (byte)255));
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#table-display", section: "17.2")]
    [Spec("css-tables-3", "https://www.w3.org/TR/css-tables-3/#drawing-cell-borders", section: "5.3.3")]
    public void Reordered_header_and_body_keep_their_own_side_of_the_border_joint()
    {
        using var bitmap = new Painter().RenderDocument(HtmlParser.Parse("""
            <style>thead { border:10px solid green } tbody { border:10px solid orange }
              td { padding:0;width:30px;height:20px }</style>
            <body style="margin:0"><table style="border-collapse:collapse">
              <tbody><tr><td></td></tr></tbody><thead><tr><td></td></tr></thead>
            </table></body>
            """), new LayoutSize(80, 80));

        bitmap.GetPixel(2, 33).Should().Be(((byte)0, (byte)128, (byte)0, (byte)255));
        bitmap.GetPixel(2, 37).Should().Be(((byte)255, (byte)165, (byte)0, (byte)255));
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#border-conflict-resolution", section: "17.6.2.1")]
    public void Rightmost_cell_wins_an_equal_border_in_a_right_to_left_table()
    {
        using var bitmap = new Painter().RenderDocument(HtmlParser.Parse("""
            <body style="margin:0"><table style="direction:rtl;border-collapse:collapse">
              <tr><td style="direction:ltr;width:20px;height:12px;padding:0;border-left:4px solid green"></td>
                <td style="direction:ltr;width:30px;padding:0;border-right:4px solid red"></td></tr>
            </table></body>
            """), new LayoutSize(100, 60));

        bitmap.GetPixel(31, 6).Should().Be(((byte)0, (byte)128, (byte)0, (byte)255));
        bitmap.GetPixel(1, 6).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#border-conflict-resolution", section: "17.6.2.1")]
    public void Collapsed_border_winners_paint_at_the_grid_lines()
    {
        using var bitmap = new Painter().RenderDocument(HtmlParser.Parse("""
            <body style="margin:0"><table style="border-collapse:collapse;border:6px solid green"><tr>
              <td style="width:20px;height:12px;padding:0;border:2px solid red;border-right:8px solid blue"></td>
              <td style="width:30px;padding:0;border:2px solid red"></td>
            </tr></table></body>
            """), new LayoutSize(100, 60));

        bitmap.GetPixel(4, 10).Should().Be(((byte)0, (byte)128, (byte)0, (byte)255));
        bitmap.GetPixel(32, 10).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
        bitmap.GetPixel(65, 10).Should().Be(((byte)0, (byte)128, (byte)0, (byte)255));
        bitmap.GetPixel(70, 10).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/zindex.html", section: "E.2")]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-control", section: "3")]
    public void Z_index_box_inside_an_overflow_clip_stays_clipped()
    {
        using var bitmap = new Painter().RenderDocument(
            HtmlParser.Parse("""<body style="margin:0"><div style="overflow:hidden;width:50px;height:50px"><div style="position:relative;z-index:1;width:100px;height:50px;background:#f00"></div></div><div style="position:relative;margin-top:-50px;height:10px"></div></body>"""),
            new LayoutSize(100, 100));

        bitmap.GetPixel(75, 25).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
    }
}
