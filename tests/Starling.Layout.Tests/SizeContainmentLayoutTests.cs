// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Spec;
using Starling.Css.PropertiesValues;

namespace Starling.Layout.Tests;

/// <summary>
/// A size-contained box is sized as if it had no content, then its content is
/// laid out into that size. Expected values come from Chrome at 800x600 with
/// a 14px sans-serif font.
/// </summary>
[TestClass]
[Spec("css-contain-2", "https://drafts.csswg.org/css-contain-2/#containment-size", section: "3.1")]
public sealed class SizeContainmentLayoutTests
{
    private static readonly Size Viewport = new(800, 600);

    [TestMethod]
    [Spec("css-contain-2", "https://drafts.csswg.org/css-contain-2/#content-visibility")]
    public void Hidden_contents_use_the_intrinsic_size_override_and_keep_child_geometry()
    {
        var root = Layout("", """
            <div id=host style="content-visibility:hidden;contain-intrinsic-size:100px 25px">
              <div id=child style="width:60px;height:50px"></div>
            </div>
            """);

        Size(root, "host").Should().Be((800d, 25d));
        Size(root, "child").Should().Be((60d, 50d));
    }

    private static BlockBox Layout(string css, string body)
    {
        var style = new StyleEngine(new CustomPropertyRegistry())
        {
            MediaContext = new MediaContext(ViewportWidthPx: Viewport.Width, ViewportHeightPx: Viewport.Height),
        };
        style.AddStyleSheet(CssParser.ParseStyleSheet("body { margin: 0; font: 14px/16px sans-serif; } " + css));
        return new LayoutEngine(style).LayoutDocument(HtmlParser.Parse($"<body>{body}</body>"), Viewport);
    }

    [TestMethod]
    [Spec("css-conditional-5", "https://drafts.csswg.org/css-conditional-5/#container-type", section: "5.1")]
    public void Block_with_auto_height_ignores_its_content()
    {
        var root = Layout(
            ".k { height: 60px; }",
            """
            <div id=a style="container-type:size;padding:5px"><div id=k class=k>a</div></div>
            <div id=b style="contain:size;border:2px solid"><div>b</div></div>
            <div id=c style="container-type:size;min-height:30px"><div>c</div></div>
            <div id=d style="container-type:inline-size"><div>d</div></div>
            """);

        Size(root, "a").Should().Be((800d, 10d), "only the padding remains");
        Size(root, "b").Should().Be((800d, 4d), "only the border remains");
        Size(root, "c").Should().Be((800d, 30d), "min-height still applies");
        Size(root, "d").Should().Be((800d, 16d), "inline-size containment leaves the block size to the content");
        Size(root, "k").Should().Be((790d, 60d), "the content is still laid out in the contained box");
    }

    [TestMethod]
    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#intrinsic-size-override", section: "4.1")]
    public void Contain_intrinsic_size_replaces_the_empty_size()
    {
        var root = Layout(
            "",
            """
            <div id=a style="container-type:size;contain-intrinsic-size:40px 25px"><div>a</div></div>
            <div id=b style="width:fit-content;contain:inline-size;contain-intrinsic-size:77px 9px">b fit</div>
            """);

        Size(root, "a").Should().Be((800d, 25d));
        Size(root, "b").Should().Be((77d, 16d), "inline-size containment takes only the width");
    }

    [TestMethod]
    public void Percent_height_inside_a_contained_auto_height_block_stays_auto()
    {
        var root = Layout(
            "",
            """
            <div id=a style="container-type:size;min-height:40px"><div id=ak style="height:50%">a</div></div>
            <div id=g style="display:grid;container-type:size;contain-intrinsic-size:none 60px"><div id=gk style="height:50%">g</div></div>
            """);

        Size(root, "ak").Should().Be((800d, 16d), "the auto height is indefinite for percentages");
        Size(root, "g").Should().Be((800d, 60d));
        Size(root, "gk").Should().Be((800d, 30d), "a grid area is definite once the rows are sized");
    }

    [TestMethod]
    [Spec("css-contain-2", "https://drafts.csswg.org/css-contain-2/#containment-inline-size", section: "3.2")]
    public void Intrinsic_widths_ignore_contained_content()
    {
        var root = Layout(
            "",
            """
            <div id=mc style="width:min-content;container-type:inline-size">mc min content width</div>
            <div>
              <span id=i1 style="display:inline-block;container-type:size;padding:3px">i1 text</span><span
                    id=i2 style="display:inline-block;container-type:inline-size">i2 inline size</span>
            </div>
            <div style="overflow:hidden"><div id=f1 style="float:left;container-type:size">f1 float</div><div
                 id=f2 style="float:left;container-type:inline-size">f2 float inline</div></div>
            """);

        Size(root, "mc").Should().Be((0d, 64d), "four words wrap at zero width");
        Size(root, "i1").Should().Be((6d, 6d));
        Size(root, "i2").Should().Be((0d, 48d));
        Size(root, "f1").Should().Be((0d, 0d));
        Size(root, "f2").Should().Be((0d, 48d));
    }

    [TestMethod]
    public void Absolutely_positioned_box_ignores_contained_content()
    {
        var root = Layout(
            "",
            """
            <div style="position:relative;height:60px">
              <div id=a1 style="position:absolute;container-type:size;top:0;left:0">a1 abs</div>
              <div id=a2 style="position:absolute;container-type:inline-size;top:0;left:200px;contain-intrinsic-size:50px">a2 abs inline</div>
            </div>
            """);

        Size(root, "a1").Should().Be((0d, 0d));
        Size(root, "a2").Should().Be((50d, 32d), "the text wraps in the contained width");
    }

    [TestMethod]
    public void Flex_items_ignore_contained_content()
    {
        var root = Layout(
            "",
            """
            <div id=row style="display:flex;align-items:flex-start"><div id=r1 style="container-type:size">r1 item</div><div
                 id=r2 style="container-type:inline-size">r2 item inline</div><div id=r3>r3 control</div></div>
            <div style="display:flex;height:50px"><div id=s1 style="container-type:size">s1 stretch</div></div>
            <div id=col style="display:flex;flex-direction:column;width:200px"><div id=c1 style="container-type:size">c1 col</div><div
                 id=c2 style="container-type:inline-size">c2 col inline</div></div>
            <div style="display:flex"><div id=p style="container-type:size;contain-intrinsic-size:none 60px"><div id=pk style="height:50%">p</div></div></div>
            """);

        Size(root, "r1").Should().Be((0d, 0d));
        Size(root, "r2").Should().Be((0d, 48d));
        Size(root, "row").Should().Be((800d, 48d));
        Size(root, "s1").Should().Be((0d, 50d));
        Size(root, "c1").Should().Be((200d, 0d));
        Size(root, "c2").Should().Be((200d, 16d));
        Size(root, "col").Should().Be((200d, 16d));
        Size(root, "p").Should().Be((0d, 60d));
        Size(root, "pk").Should().Be((0d, 30d), "the stretched item gives its content a definite height");
    }

    [TestMethod]
    public void Grid_items_ignore_contained_content()
    {
        var root = Layout(
            "",
            """
            <div id=g style="display:grid;grid-template-columns:auto auto 1fr;align-items:start"><div
                 id=g1 style="container-type:size">g1</div><div id=g2 style="container-type:inline-size">g2 inline</div><div id=g3>g3</div></div>
            """);

        Size(root, "g1").Should().Be((0d, 0d));
        Size(root, "g2").Should().Be((0d, 32d));
        Size(root, "g3").Should().Be((800d, 16d));
        Size(root, "g").Should().Be((800d, 32d));
    }

    [TestMethod]
    public void Contained_flex_and_grid_containers_ignore_their_items()
    {
        var root = Layout(
            "",
            """
            <div id=f style="display:flex;container-type:size"><div id=fi>flex item</div></div>
            <div id=g style="display:grid;container-type:size"><div id=gi>grid item</div></div>
            <div id=t style="display:grid;container-type:size;grid-template-rows:30px auto;row-gap:5px"><div>t</div><div style="height:90px">t2</div></div>
            """);

        Size(root, "f").Should().Be((800d, 0d));
        Size(root, "fi").Item2.Should().Be(0, "the item stretches to the empty container");
        Size(root, "g").Should().Be((800d, 0d));
        Size(root, "t").Should().Be((800d, 35d), "explicit tracks and gaps still size the container; the auto row is empty");
    }

    [TestMethod]
    public void Containment_does_not_apply_to_table_cells_or_plain_inlines()
    {
        var root = Layout(
            "",
            """
            <table><tr><td id=td style="container-type:size">td cell</td></tr></table>
            <div id=dc style="display:contents;container-type:size"><div id=dci>dc child</div></div>
            """);

        Size(root, "td").Item2.Should().BeGreaterThanOrEqualTo(16, "a table cell keeps its content height (Chrome: 18)");
        Size(root, "dci").Should().Be((800d, 16d));
    }

    [TestMethod]
    [Spec("css-contain-2", "https://drafts.csswg.org/css-contain-2/#containment-layout", section: "3.3")]
    public void Layout_contained_atomic_inline_sits_on_the_baseline_by_its_bottom_edge()
    {
        // The strut has no ascent or descent at font-size 0, so the baseline
        // sits at the middle of the 20px line.
        var root = Layout(
            "div { font-size: 0; line-height: 20px; } span { font-size: 14px; }",
            """
            <div id=a><span style="display:inline-flex;height:30px;contain:layout"><span>x</span></span></div>
            <div id=b><span style="display:inline-block;height:30px;contain:content">x</span></div>
            <div id=c><span style="display:inline-flex;height:30px"><span>x</span></span></div>
            <div id=e><span id=ek style="display:inline-block;height:4px;contain:strict"></span></div>
            """);

        Size(root, "a").Item2.Should().Be(40, "the half line below the baseline adds to the 30px box");
        Size(root, "b").Item2.Should().Be(40);
        Size(root, "c").Item2.Should().Be(30, "an uncontained box keeps its text baseline");
        Size(root, "e").Item2.Should().Be(20);
        FindBox(root, "ek")!.Frame.Y.Should().Be(6, "the box's bottom edge is on the baseline");
    }

    private static (double, double) Size(Box.Box root, string id)
    {
        var frame = FindBox(root, id)!.Frame;
        return (Math.Round(frame.Width, 1), Math.Round(frame.Height, 1));
    }

    private static Box.Box? FindBox(Box.Box root, string id)
    {
        if (root.Element?.GetAttribute("id") == id)
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBox(child, id) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
