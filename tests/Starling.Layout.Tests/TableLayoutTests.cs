using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Spec;
using Starling.Css.PropertiesValues;

namespace Starling.Layout.Tests;

/// <summary>
/// CSS 2.1 §17 table formatting: column widths, row heights, cell placement,
/// border spacing and anonymous table objects. Expected geometry comes from
/// Chrome on the same markup.
/// </summary>
[TestClass]
[Spec("css2", "https://www.w3.org/TR/CSS2/tables.html")]
public sealed class TableLayoutTests
{
    private static BlockBox Layout(string html)
        => new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(HtmlParser.Parse(html), new Size(800, 600));

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#caption-position", section: "17.4.1")]
    public void Bottom_caption_and_grid_fit_together_beside_a_float()
    {
        var root = Layout("""
            <body style="margin:0;width:200px"><div style="float:left;width:100px;height:40px"></div>
              <table style="border-spacing:0;caption-side:bottom">
                <caption id="caption" style="width:150px;height:30px">Caption</caption>
                <tr><td id="cell" style="width:80px;height:20px;padding:0"></td></tr>
              </table></body>
            """);
        BorderBox(root, "cell").Should().Be(new Rect(0, 40, 80, 20));
        BorderBox(root, "caption").Should().Be(new Rect(0, 60, 150, 30));
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#height-layout", section: "17.5.3")]
    public void Floated_table_height_contains_its_rows()
    {
        var root = Layout("""
            <body style="margin:0"><div id="table" style="float:left;display:table;width:50px;height:10px">
              <div style="width:200px;height:100px"></div>
            </div></body>
            """);
        BorderBox(root, "table").Should().Be(new Rect(0, 0, 200, 100));
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#model", section: "17.4")]
    public void Caption_uses_its_specified_width_in_an_empty_table()
    {
        var root = Layout("""
            <body style="margin:0"><table><caption id="caption" style="width:200px;text-align:left">
              <span style="float:left;width:50px;height:20px"></span>caption
            </caption></table></body>
            """);
        BorderBox(root, "caption").Width.Should().Be(200);
    }

    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#table-layout", section: "17.5")]
    [SpecFact]
    public void Right_to_left_tables_place_cells_and_columns_from_the_right_edge()
    {
        var root = Layout("""
            <body style="margin:0"><table style="direction:rtl;border-spacing:3px">
              <colgroup id="group"><col id="first"><col id="second"></colgroup>
              <tr><td id="a" style="width:20px;height:12px;padding:0"></td>
                <td id="b" style="width:30px;padding:0"></td></tr>
            </table></body>
            """);

        BorderBox(root, "a").Should().Be(new Rect(36, 3, 20, 12));
        BorderBox(root, "b").Should().Be(new Rect(3, 3, 30, 12));
        BorderBox(root, "first").Should().Be(BorderBox(root, "a"));
        BorderBox(root, "second").Should().Be(BorderBox(root, "b"));
        BorderBox(root, "group").Should().Be(new Rect(3, 3, 53, 12));
    }

    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#collapsing-borders", section: "17.6.2")]
    [SpecFact]
    public void Collapsing_tables_ignore_padding_and_border_spacing()
    {
        var root = Layout("""
            <body style="margin:0; border-collapse:collapse">
              <table id="table" style="padding:11px; border-spacing:7px 9px"><tr>
                <td id="a" style="width:20px;height:12px;padding:0"></td><td id="b" style="width:30px;padding:0"></td>
              </tr></table>
            </body>
            """);

        BorderBox(root, "table").Should().Be(new Rect(0, 0, 50, 12));
        BorderBox(root, "b").Should().Be(new Rect(20, 0, 30, 12));
    }

    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#border-conflict-resolution", section: "17.6.2.1")]
    [TestMethod]
    [DataRow("tr")]
    [DataRow("colgroup")]
    [DataRow("col")]
    [DataRow("tbody")]
    public void Hidden_table_part_borders_suppress_coincident_cell_edges(string part)
    {
        string Style(string display) => part == display ? "style='border-style:hidden'" : "";
        var root = Layout($"""
            <body style="margin:0"><table id="table" style="border-collapse:collapse">
            <colgroup {Style("colgroup")}><col {Style("col")}></colgroup><tbody {Style("tbody")}><tr {Style("tr")}>
            <td id="cell" style="padding:0;border:6px solid;width:24px;height:12px"></td>
            </tr></tbody></table></body>
            """);

        BorderBox(root, "table").Should().Be(new Rect(0, 0, 24, 12));
        BorderBox(root, "cell").Should().Be(new Rect(0, 0, 24, 12));
    }

    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#border-conflict-resolution", section: "17.6.2.1")]
    [SpecFact]
    public void Hidden_cell_border_removes_the_adjacent_cells_facing_border()
    {
        var root = Layout("""
            <body style="margin:0"><table id="table" style="border-collapse:collapse"><tr>
              <td id="a" style="padding:0;width:20px;height:12px;border-right:hidden"></td>
              <td id="b" style="padding:0;width:30px;border-left:8px solid"></td>
            </tr></table></body>
            """);

        BorderBox(root, "table").Should().Be(new Rect(0, 0, 50, 12));
        BorderBox(root, "b").Should().Be(new Rect(20, 0, 30, 12));
    }

    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#collapsing-borders", section: "17.6.2")]
    [SpecFact]
    public void Collapsed_cells_share_the_winning_width_at_each_edge()
    {
        var root = Layout("""
            <body style="margin:0"><table id="table" style="border-collapse:collapse;border:6px solid"><tr>
              <td id="a" style="padding:0;width:20px;height:12px;border:2px solid;border-right-width:8px"></td>
              <td id="b" style="padding:0;width:30px;border:2px solid"></td>
            </tr></table></body>
            """);

        BorderBox(root, "table").Should().Be(new Rect(0, 0, 70, 24));
        BorderBox(root, "a").Should().Be(new Rect(3, 3, 27, 18));
        BorderBox(root, "b").Should().Be(new Rect(30, 3, 37, 18));
    }

    [Spec("css2", "https://www.w3.org/TR/CSS22/tables.html#height-layout", section: "17.5.3")]
    [TestMethod]
    [DataRow("2")]
    [DataRow("0")]
    public void Rowspans_reserve_columns_and_end_at_the_row_group(string span)
    {
        var root = Layout($"""
            <body style="margin:0"><table style="border-spacing:0">
              <tbody><tr><td id="span" rowspan="{span}" style="padding:0;width:30px"></td>
                <td style="padding:0;width:20px;height:16px"></td></tr>
              <tr><td id="next" style="padding:0;height:24px"></td></tr></tbody>
              <tbody><tr><td id="later" style="padding:0;height:8px"></td><td style="padding:0"></td></tr></tbody>
            </table></body>
            """);

        BorderBox(root, "span").Should().Be(new Rect(0, 0, 30, 40));
        BorderBox(root, "next").Should().Be(new Rect(30, 16, 20, 24));
        BorderBox(root, "later").Should().Be(new Rect(0, 40, 30, 8));
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#auto-table-layout", section: "17.5.2.2")]
    [SpecFact]
    public void Auto_layout_places_cells_in_columns_separated_by_border_spacing()
    {
        // Chrome: the table is 90px wide (2 + 52 + 2 + 32 + 2). The row group
        // and rows span the columns; the spanning cell covers both columns.
        var root = Layout(
            """
            <body style="margin:0"><table id="t">
              <tr id="r1"><td id="a"><div style="width:50px;height:20px"></div></td><td id="b"><div style="width:30px;height:10px"></div></td></tr>
              <tr id="r2"><td id="c" colspan="2"><div style="width:10px;height:5px"></div></td></tr>
            </table></body>
            """);

        BorderBox(root, "t").Should().Be(new Rect(0, 0, 90, 35));
        BorderBox(root, "r1").Should().Be(new Rect(2, 2, 86, 22));
        BorderBox(root, "a").Should().Be(new Rect(2, 2, 52, 22));
        BorderBox(root, "b").Should().Be(new Rect(56, 2, 32, 22));
        BorderBox(root, "r2").Should().Be(new Rect(2, 26, 86, 7));
        BorderBox(root, "c").Should().Be(new Rect(2, 26, 86, 7));
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#auto-table-layout", section: "17.5.2.2")]
    [SpecFact]
    public void Auto_layout_gives_extra_width_to_auto_columns_by_max_content()
    {
        var root = Layout(
            """
            <body style="margin:0">
            <table style="width:300px;border-spacing:0"><tr>
              <td id="a" style="padding:0"><div style="width:50px;height:20px"></div></td>
              <td id="b" style="padding:0"><div style="width:30px;height:10px"></div></td></tr></table>
            <table style="width:600px;border-spacing:0"><tr>
              <td id="fixed" style="width:100px;padding:0"><div style="width:20px;height:5px"></div></td>
              <td id="auto" style="padding:0"><div style="width:20px;height:5px"></div></td></tr></table>
            <table style="width:600px;border-spacing:0"><tr>
              <td id="pct" style="width:25%;padding:0"><div style="width:20px;height:5px"></div></td>
              <td id="rest" style="padding:0"><div style="width:20px;height:5px"></div></td></tr></table>
            </body>
            """);

        BorderBox(root, "a").Width.Should().Be(187.5);
        BorderBox(root, "b").Width.Should().Be(112.5);
        BorderBox(root, "fixed").Width.Should().Be(100);
        BorderBox(root, "auto").Width.Should().Be(500);
        BorderBox(root, "pct").Width.Should().Be(150);
        BorderBox(root, "rest").Width.Should().Be(450);
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#fixed-table-layout", section: "17.5.2.1")]
    [SpecFact]
    public void Fixed_layout_takes_column_widths_from_the_first_row()
    {
        // The GitHub file table: a zero-height header row sets the widths, and
        // later rows follow them whatever their content.
        var root = Layout(
            """
            <body style="margin:0"><table style="width:600px;table-layout:fixed;border-spacing:0;border:1px solid">
              <thead><tr style="height:0">
                <th style="width:40%;padding:0 0 0 16px"></th><th style="padding:0 0 0 16px"></th><th style="width:136px;padding:0 16px"></th></tr></thead>
              <tbody><tr>
                <td id="name" style="padding:0"><div style="width:500px;height:40px"></div></td>
                <td id="message" style="padding:0"></td>
                <td id="age" style="padding:0"></td></tr></tbody>
            </table>
            <table style="width:600px;table-layout:fixed;border-spacing:0"><tr>
              <td id="span" colspan="2" style="width:200px;padding:0"></td><td id="third" style="padding:0"></td></tr>
              <tr><td id="first" style="padding:0"></td><td id="second" style="padding:0"></td><td style="padding:0"></td></tr></table>
            </body>
            """);

        BorderBox(root, "name").Should().Be(new Rect(1, 1, 255.2, 40));
        BorderBox(root, "message").X.Should().BeApproximately(256.2, 1e-9);
        BorderBox(root, "message").Width.Should().BeApproximately(174.8, 1e-9);
        BorderBox(root, "age").Should().Be(new Rect(431, 1, 168, 40));
        BorderBox(root, "span").Width.Should().Be(200);
        BorderBox(root, "third").Width.Should().Be(400);
        BorderBox(root, "first").Width.Should().Be(100);
        BorderBox(root, "second").Width.Should().Be(100);
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#height-layout", section: "17.5.3")]
    [SpecFact]
    public void Row_height_is_a_minimum_and_cells_fill_the_row()
    {
        // A 40px row whose cell needs 41px (1px border + 40px content) grows
        // to 41px, so the next row starts 41px lower.
        var root = Layout(
            """
            <body style="margin:0"><table style="width:300px;border-spacing:0"><tbody>
              <tr id="r1" style="height:40px"><td style="padding:0"><div style="height:40px"></div></td></tr>
              <tr id="r2" style="height:40px"><td id="c2" style="padding:0;border-top:1px solid"><div style="height:40px"></div></td></tr>
              <tr id="r3" style="height:40px"><td style="padding:0"><div style="height:10px"></div></td></tr>
            </tbody></table></body>
            """);

        BorderBox(root, "r1").Should().Be(new Rect(0, 0, 300, 40));
        BorderBox(root, "r2").Should().Be(new Rect(0, 40, 300, 41));
        BorderBox(root, "c2").Height.Should().Be(41);
        BorderBox(root, "r3").Should().Be(new Rect(0, 81, 300, 40));
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#height-layout", section: "17.5.3")]
    [SpecFact]
    public void Cell_content_is_aligned_by_vertical_align()
    {
        // HTML's UA sheet makes body cells vertical-align: middle.
        var root = Layout(
            """
            <body style="margin:0"><table style="border-spacing:0"><tr>
              <td style="padding:0"><div style="width:10px;height:40px"></div></td>
              <td style="padding:0"><div id="middle" style="width:10px;height:10px"></div></td>
              <td style="padding:0;vertical-align:top"><div id="top" style="width:10px;height:10px"></div></td>
              <td style="padding:0;vertical-align:bottom"><div id="bottom" style="width:10px;height:10px"></div></td>
            </tr></table></body>
            """);

        BorderBox(root, "middle").Y.Should().Be(15);
        BorderBox(root, "top").Y.Should().Be(0);
        BorderBox(root, "bottom").Y.Should().Be(30);
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#height-layout", section: "17.5.3")]
    [SpecFact]
    public void Baseline_cells_share_the_first_line_baseline()
    {
        // The second cell's 12px top padding moves the row baseline down, so
        // the first cell's text moves down by 12px and the row grows by 12px.
        var root = Layout(
            """
            <body style="margin:0;font:16px/20px sans-serif"><table id="t" style="border-spacing:0"><tr>
              <td style="padding:0;vertical-align:baseline"><span id="a">aaa</span><br>bbb</td>
              <td style="padding:12px 0 0 0;vertical-align:baseline"><span id="b">ccc</span></td>
            </tr></table></body>
            """);

        BorderBox(root, "t").Height.Should().Be(52);
        TextTop(root, "a").Should().Be(TextTop(root, "b"));
        TextTop(root, "a").Should().Be(12);
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#separated-borders", section: "17.6.1")]
    [SpecFact]
    public void Border_spacing_and_table_padding_surround_the_cells()
    {
        var root = Layout(
            """
            <body style="margin:0"><table id="t" style="border-spacing:4px 6px;padding:3px;border:2px solid">
              <tr><td id="c" style="padding:5px"><div style="width:50px;height:20px"></div></td></tr></table></body>
            """);

        BorderBox(root, "t").Should().Be(new Rect(0, 0, 78, 52));
        BorderBox(root, "c").Should().Be(new Rect(9, 11, 60, 30));
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#auto-table-layout", section: "17.5.2.2")]
    [SpecFact]
    public void Specified_table_width_does_not_shrink_below_the_columns()
    {
        var root = Layout(
            """<body style="margin:0"><table id="t" style="width:30px"><tr><td><div style="width:50px;height:20px"></div></td></tr></table></body>""");

        BorderBox(root, "t").Width.Should().Be(56);
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#anonymous-boxes", section: "17.2.1")]
    [SpecFact]
    public void Anonymous_table_objects_wrap_cells_without_a_row_or_table()
    {
        var root = Layout(
            """
            <body style="margin:0">
              <div style="display:table"><div id="a" style="display:table-cell"><div style="width:50px;height:20px"></div></div><div id="b" style="display:table-cell"><div style="width:30px;height:10px"></div></div></div>
              <div><span id="c" style="display:table-cell"><div style="width:50px;height:20px"></div></span><span id="d" style="display:table-cell"><div style="width:30px;height:10px"></div></span></div>
            </body>
            """);

        BorderBox(root, "a").Should().Be(new Rect(0, 0, 50, 20));
        BorderBox(root, "b").Should().Be(new Rect(50, 0, 30, 20));
        BorderBox(root, "c").Should().Be(new Rect(0, 20, 50, 20));
        BorderBox(root, "d").Should().Be(new Rect(50, 20, 30, 20));
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#table-display", section: "17.2")]
    [SpecFact]
    public void Table_is_block_level_and_stacks_after_siblings()
    {
        var root = Layout(
            """<body style="margin:0"><div id="before">before</div><table id="t"><tr><td>x</td></tr></table><div id="after">after</div></body>""");

        var before = BorderBox(root, "before");
        var table = BorderBox(root, "t");
        table.Y.Should().Be(before.Y + before.Height);
        BorderBox(root, "after").Y.Should().Be(table.Y + table.Height);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The border box of the element with <paramref name="id"/> in
    /// document coordinates.</summary>
    private static Rect BorderBox(Box.Box root, string id)
    {
        var box = Find(root, id) ?? throw new InvalidOperationException($"no box for #{id}");
        var x = box.Frame.X;
        var y = box.Frame.Y;
        for (var parent = box.Parent; parent is not null; parent = parent.Parent)
        {
            x += parent.Frame.X + parent.Border.Left + parent.Padding.Left;
            y += parent.Frame.Y + parent.Border.Top + parent.Padding.Top;
        }

        return new Rect(x, y, box.Frame.Width, box.Frame.Height);
    }

    /// <summary>The document Y of the first text line in the inline element
    /// with <paramref name="id"/>. Fragments are rooted at the content box of
    /// the block that holds the inline formatting context.</summary>
    private static double TextTop(Box.Box root, string id)
    {
        var span = Find(root, id) ?? throw new InvalidOperationException($"no box for #{id}");
        var text = span.Children.OfType<TextBox>().First();
        var context = span.Parent!;
        while (context is InlineBox)
        {
            context = context.Parent!;
        }

        var y = text.Fragments[0].Y + context.Border.Top + context.Padding.Top;
        for (var b = context; b is not null; b = b.Parent)
        {
            y += b.Frame.Y + (b.Parent is { } p ? p.Border.Top + p.Padding.Top : 0);
        }

        return y;
    }

    private static Box.Box? Find(Box.Box box, string id)
    {
        if (box.Element?.Id == id)
        {
            return box;
        }

        foreach (var child in box.Children)
        {
            if (Find(child, id) is { } hit)
            {
                return hit;
            }
        }

        return null;
    }
}
