using AwesomeAssertions;
using Starling.Css;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Spec;
using Starling.Css.PropertiesValues;

namespace Starling.Layout.Tests;

/// <summary>
/// CSS Grid item placement: grid-row/grid-column line numbers (positive and
/// negative), span N, grid-template-areas + grid-area named placement with
/// rectangle validation (§7.3), and sparse auto-placement that flows around
/// explicitly placed items (css-grid-1 §8.5). Assertions are item frames in
/// the grid container's content-box space.
/// </summary>
[TestClass]
public sealed class GridPlacementTests
{
    private static BlockBox Layout(string html, Size viewport, string? css = null)
    {
        var engine = new StyleEngine(new CustomPropertyRegistry());
        if (css is not null)
        {
            engine.AddStyleSheet(CssParser.ParseStyleSheet(css, StyleOrigin.Author));
        }

        return new LayoutEngine(engine).LayoutDocument(HtmlParser.Parse(html), viewport);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#line-placement", section: "8.3")]
    public void Grid_area_naming_no_line_starts_at_the_first_implicit_line()
    {
        // grid-template resets the areas, so no line is named b: every
        // implicit line takes the name, and the item occupies the track after
        // the first implicit line (column 4, row 3). The empty implicit
        // tracks are 0px, so with 10px gaps it starts at 90+180+0 + 3 gaps
        // and 30+0 + 2 gaps.
        var root = Layout("""
            <body style="margin:0">
            <div style="display:grid; width:300px; gap:10px; grid-template-areas:'a b'; grid-template:30px / 1fr 2fr">
              <div id="b" style="grid-area:b; height:30px"></div><div id="next" style="height:30px"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "b")!.Frame.X.Should().BeApproximately(300, 0.5);
        ById(root, "b")!.Frame.Y.Should().BeApproximately(50, 0.5);
        ById(root, "next")!.Frame.X.Should().Be(0);
        ById(root, "next")!.Frame.Width.Should().BeApproximately(90, 0.5);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#line-placement", section: "8.3")]
    public void Grid_column_line_numbers_span_tracks()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:300px; grid-template-columns:100px 100px 100px">
              <div id="a" style="grid-column:1 / 3; height:20px"></div>
              <div id="b" style="height:20px"></div>
            </div></body>
            """, new Size(1000, 600));

        var a = ById(root, "a")!;
        a.Frame.X.Should().Be(0);
        a.Frame.Width.Should().Be(200, "lines 1 to 3 cover the first two 100px tracks");
        var b = ById(root, "b")!;
        b.Frame.X.Should().Be(200, "auto placement flows around the explicit item");
        b.Frame.Y.Should().Be(0);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#line-placement", section: "8.3")]
    public void Negative_line_numbers_count_from_the_explicit_grid_end()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:300px; grid-template-columns:100px 100px 100px">
              <div id="a" style="grid-column:-2 / -1; height:20px"></div>
              <div id="b" style="height:20px"></div>
            </div></body>
            """, new Size(1000, 600));

        var a = ById(root, "a")!;
        a.Frame.X.Should().Be(200, "-2 is the line before the last of three tracks");
        a.Frame.Width.Should().Be(100);
        ById(root, "b")!.Frame.X.Should().Be(0, "auto placement uses the free leading cell");
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-placement-errors", section: "8.3.1")]
    public void Reversed_grid_lines_span_between_the_resolved_endpoints()
    {
        var root = Layout("""
            <div style="display:grid; grid-template:20px 30px 40px / 25px 75px">
              <div id="item" style="grid-column:-1 / 1; grid-row:4 / 2"></div>
              <div id="equal" style="grid-column:2 / -2; grid-row:1"></div>
            </div>
            """, new Size(300, 200));

        ById(root, "item")!.Frame.Should().Be(new Rect(0, 20, 100, 70));
        ById(root, "equal")!.Frame.Should().Be(new Rect(25, 0, 75, 20));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#placement-shorthands", section: "8.4")]
    public void Grid_column_line_with_span_end()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:300px; grid-template-columns:100px 100px 100px">
              <div id="a" style="grid-column:2 / span 2; height:20px"></div>
              <div id="b" style="height:20px"></div>
            </div></body>
            """, new Size(1000, 600));

        var a = ById(root, "a")!;
        a.Frame.X.Should().Be(100);
        a.Frame.Width.Should().Be(200);
        ById(root, "b")!.Frame.X.Should().Be(0);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#line-placement", section: "8.3")]
    public void Named_grid_lines_select_the_track_on_each_axis()
    {
        var root = Layout("""
            <div style="display:grid; grid-template-columns:30px [content body] 70px [end]; grid-template-rows:20px [caption] 40px">
              <div id="item" style="grid-column:body / end; grid-row:caption"></div>
            </div>
            """, new Size(300, 200));

        ById(root, "item")!.Frame.Should().Be(new Rect(30, 20, 70, 40));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#line-placement", section: "8.3")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-placement-errors", section: "8.3.1")]
    public void Named_spans_count_matching_lines_from_the_opposite_edge()
    {
        var root = Layout("""
            <div style="display:grid; grid-template-columns:[mark] 10px 20px [mark] 30px 40px [mark] 50px; grid-auto-columns:5px; grid-auto-rows:8px">
              <div id="forward" style="grid-column:1 / span 2 mark"></div>
              <div id="backward" style="grid-column:span mark / 5"></div>
              <div id="implicit" style="grid-column:4 / span mark 2"></div>
              <div id="unanchored" style="grid-row:4; grid-column:span 2 mark / auto"></div>
            </div>
            """, new Size(300, 200));

        ById(root, "forward")!.Frame.Should().Be(new Rect(0, 0, 100, 8));
        ById(root, "backward")!.Frame.Should().Be(new Rect(30, 8, 70, 8));
        ById(root, "implicit")!.Frame.Should().Be(new Rect(60, 16, 95, 8));
        ById(root, "unanchored")!.Frame.Should().Be(new Rect(0, 24, 10, 8));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#repeat-to-fill", section: "7.2.3.2")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#line-placement", section: "8.3")]
    public void Repeated_grid_lines_count_each_boundary_once_from_either_end()
    {
        var root = Layout("""
            <div style="display:grid; width:100px; grid-template-columns:repeat(auto-fill, [step] 10px [middle] 15px [step]); grid-template-rows:repeat(3, [step] 10px [step])">
              <div id="item" style="grid-column:2 step / step -1; grid-row:2 step / step -1"></div>
            </div>
            """, new Size(300, 200));

        ById(root, "item")!.Frame.Should().Be(new Rect(25, 10, 75, 20));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#implicit-named-lines", section: "7.3.3")]
    public void Area_edges_and_explicit_grid_lines_share_names_in_track_order()
    {
        var root = Layout("""
            <div style="display:grid; grid-template-areas:'. tile .'; grid-template-columns:10px 20px [tile-start] 30px; grid-template-rows:[panel-start] 20px [panel-end]">
              <div id="item" style="grid-column:1 tile-start / 2 tile-start; grid-row:panel"></div>
            </div>
            """, new Size(300, 200));

        ById(root, "item")!.Frame.Should().Be(new Rect(10, 0, 20, 20));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#overlarge-grids", section: "5.4")]
    public void Oversized_implicit_placements_stay_inside_the_last_grid_track()
    {
        var root = Layout("""
            <div style="display:grid; grid-template:12px / 2px; grid-auto-columns:1px">
              <div id="named" style="grid-row:1; grid-column:10008 slot / span 3"></div>
              <div id="numeric" style="grid-row:1; grid-column:10009 / 10012"></div>
              <div id="crossing" style="grid-row:1; grid-column:9999 / span 8"></div>
            </div>
            """, new Size(300, 200));

        ById(root, "named")!.Frame.Should().Be(new Rect(10000, 0, 1, 12));
        ById(root, "numeric")!.Frame.Should().Be(new Rect(10000, 0, 1, 12));
        ById(root, "crossing")!.Frame.Should().Be(new Rect(9999, 0, 2, 12));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#subgrids", section: "9")]
    public void Subgrid_merges_local_and_parent_line_names_within_its_span()
    {
        var root = Layout("""
            <div style="display:grid; grid-template:12px / [slot] 10px [slot] 20px 30px [slot] 40px [slot] 50px">
              <div style="display:grid; grid-column:2 / 5; grid-template:12px / subgrid [] [slot] [] [last]">
                <div style="display:grid; grid-column:1 / -1; grid-template:12px / subgrid">
                  <div id="item" style="grid-column:2 slot / last"></div>
                </div>
              </div>
            </div>
            """, new Size(300, 200));

        ById(root, "item")!.Frame.Should().Be(new Rect(20, 0, 70, 12));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#repeat-to-fill", section: "7.2.3.2")]
    public void Subgrid_name_repeats_leave_room_for_fixed_line_names()
    {
        var root = Layout("""
            <div style="display:grid; grid-template:12px 12px / 10px 20px 30px 40px">
              <div style="display:grid; grid-column:1 / -1; grid-template:12px / subgrid [first] repeat(auto-fill, [middle]) [last]">
                <div id="filled" style="grid-column:2 middle / last"></div>
              </div>
              <div style="display:grid; grid-column:1 / -1; grid-template:12px / subgrid [first] repeat(auto-fill, [middle]) repeat(8, [last])">
                <div id="fixed" style="grid-column:1 last / 3 last"></div>
              </div>
            </div>
            """, new Size(300, 200));

        ById(root, "filled")!.Frame.Should().Be(new Rect(30, 0, 70, 12));
        ById(root, "fixed")!.Frame.Should().Be(new Rect(10, 0, 50, 12));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#subgrids", section: "9")]
    public void Subgrid_uses_the_parent_tracks_it_spans_on_both_axes()
    {
        var root = Layout("""
            <div style="display:grid; gap:10px; grid-template:15px 25px 35px / 20px 40px 60px">
              <div id="sub" style="grid-area:2 / 2 / 4 / 4; display:grid; grid-template:subgrid / subgrid">
                <div id="a"></div><div id="b"></div><div id="c"></div><div id="d"></div>
              </div>
            </div>
            """, new Size(300, 200));

        ById(root, "sub")!.Frame.Should().Be(new Rect(30, 25, 110, 70));
        ById(root, "a")!.Frame.Should().Be(new Rect(0, 0, 40, 25));
        ById(root, "d")!.Frame.Should().Be(new Rect(50, 35, 60, 35));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#subgrids", section: "9")]
    public void Subgrid_centers_its_gap_and_insets_its_outer_tracks()
    {
        var root = Layout("""
            <div style="display:grid; grid-template-columns:40px 60px; column-gap:10px">
              <div style="display:grid; grid-column:1 / -1; grid-template-columns:subgrid; column-gap:20px; padding:0 4px">
                <div id="a" style="height:8px"></div><div id="b" style="height:12px"></div>
              </div>
            </div>
            """, new Size(300, 200));

        ById(root, "a")!.Frame.Should().Be(new Rect(0, 0, 31, 8));
        ById(root, "b")!.Frame.Should().Be(new Rect(51, 0, 51, 12));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#subgrids", section: "9")]
    public void Column_subgrid_measures_its_row_after_placing_items_side_by_side()
    {
        var root = Layout("""
            <div id="grid" style="display:grid; grid-template-columns:30px 70px">
              <div id="sub" style="display:grid; grid-column:1 / -1; grid-template-columns:subgrid; width:5px; justify-self:end">
                <div style="height:12px"></div><div style="height:18px"></div>
              </div>
            </div>
            """, new Size(300, 200));

        ById(root, "grid")!.Frame.Height.Should().Be(18);
        ById(root, "sub")!.Frame.Should().Be(new Rect(0, 0, 100, 18));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-item-margins", section: "6.1")]
    [DataRow("horizontal-tb", "rtl", 32, 4)]
    [DataRow("vertical-rl", "ltr", 32, 4)]
    [DataRow("vertical-rl", "rtl", 32, 48)]
    [DataRow("vertical-lr", "rtl", 16, 48)]
    public void Grid_starts_at_the_writing_mode_edge_with_physical_margins(string mode, string direction, int x, int y)
    {
        var root = Layout($"""
            <div style="display:grid;width:80px;height:80px;grid-template-columns:80px;writing-mode:{mode};direction:{direction}">
              <div id="item" style="grid-area:1/1;width:40px;height:20px;margin:4px 8px 12px 16px"></div>
            </div>
            """, new Size(300, 200));

        ById(root, "item")!.Frame.Should().Be(new Rect(x, y, 40, 20));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-track", section: "3")]
    public void Vertical_grid_columns_run_top_to_bottom_and_rows_run_right_to_left()
    {
        var root = Layout("""
            <div style="display:grid;width:80px;height:60px;grid-template:20px 30px / 15px 25px;writing-mode:vertical-rl">
              <div id="item" style="grid-area:2 / 2"></div>
            </div>
            """, new Size(300, 200));

        ById(root, "item")!.Frame.Should().Be(new Rect(30, 15, 30, 25));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-placement-algo", section: "8.5")]
    public void Auto_placement_uses_order_and_preserves_source_order_for_ties()
    {
        var root = Layout("""
            <div style="display:grid; grid-template:10px 20px / 30px 40px">
              <div id="last" style="order:2"></div><div id="firstTie"></div>
              <div id="first" style="order:-1"></div><div id="secondTie"></div>
            </div>
            """, new Size(300, 200));

        ById(root, "first")!.Frame.Should().Be(new Rect(0, 0, 30, 10));
        ById(root, "firstTie")!.Frame.Should().Be(new Rect(30, 0, 40, 10));
        ById(root, "secondTie")!.Frame.Should().Be(new Rect(0, 10, 30, 20));
        ById(root, "last")!.Frame.Should().Be(new Rect(30, 10, 40, 20));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-placement-algo", section: "8.5")]
    public void Auto_placement_flows_around_a_fully_definite_item()
    {
        // `a` is pinned to row 2 / column 2; auto items fill (0,0), (0,1) and
        // then skip the occupied cell to land at (1,0).
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:200px; grid-template-columns:100px 100px; grid-template-rows:50px 50px">
              <div id="a" style="grid-row:2; grid-column:2"></div>
              <div id="b"></div><div id="c"></div><div id="d"></div>
            </div></body>
            """, new Size(1000, 600));

        var a = ById(root, "a")!;
        a.Frame.X.Should().Be(100);
        a.Frame.Y.Should().Be(50);
        ById(root, "b")!.Frame.X.Should().Be(0);
        ById(root, "b")!.Frame.Y.Should().Be(0);
        ById(root, "c")!.Frame.X.Should().Be(100);
        ById(root, "c")!.Frame.Y.Should().Be(0);
        var d = ById(root, "d")!;
        d.Frame.X.Should().Be(0, "the cell next to it is taken by the explicit item");
        d.Frame.Y.Should().Be(50);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-placement-algo", section: "8.5")]
    public void Sparse_auto_placement_does_not_backfill_holes()
    {
        // Two span-2 items leave a hole at (0,2); sparse packing places the
        // next single-cell item after the cursor, not back in the hole.
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:300px; grid-template-columns:100px 100px 100px">
              <div id="a" style="grid-column:span 2; height:20px"></div>
              <div id="b" style="grid-column:span 2; height:20px"></div>
              <div id="c" style="height:20px"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.Y.Should().Be(0);
        var b = ById(root, "b")!;
        b.Frame.Y.Should().Be(20, "a 2-track span no longer fits row 1 after the first item");
        b.Frame.X.Should().Be(0);
        var c = ById(root, "c")!;
        c.Frame.Y.Should().Be(20, "sparse flow never returns to the row-1 hole");
        c.Frame.X.Should().Be(200);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-template-areas-property", section: "7.3")]
    public void Grid_template_areas_places_named_items()
    {
        var root = Layout(
            """
            <body style="margin:0"><div id="g" class="shell">
              <div id="h" style="grid-area:head"></div>
              <div id="n" style="grid-area:nav"></div>
              <div id="m" style="grid-area:main"></div>
              <div id="f" style="grid-area:foot"></div>
            </div></body>
            """,
            new Size(1000, 600),
            """
            .shell { display:grid; width:400px; height:300px;
                     grid-template-columns:100px 1fr; grid-template-rows:50px 1fr 30px;
                     grid-template-areas:"head head" "nav main" "foot foot"; }
            """);

        var h = ById(root, "h")!;
        h.Frame.Should().Be(new Rect(0, 0, 400, 50), "head spans both columns of row 1");
        var n = ById(root, "n")!;
        n.Frame.Should().Be(new Rect(0, 50, 100, 220));
        var m = ById(root, "m")!;
        m.Frame.Should().Be(new Rect(100, 50, 300, 220));
        var f = ById(root, "f")!;
        f.Frame.Should().Be(new Rect(0, 270, 400, 30));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-template-areas-property", section: "7.3")]
    public void Non_rectangular_template_areas_are_dropped()
    {
        // "a" forms an L shape, which makes the whole declaration invalid.
        // No line is then named a, so p starts at the first implicit line in
        // each axis (§8.3): the 0px track after the two columns, and the row
        // after q's auto-placed row.
        var root = Layout(
            """
            <body style="margin:0"><div id="g" class="bad">
              <div id="p" style="grid-area:a; height:20px"></div>
              <div id="q" style="height:20px"></div>
            </div></body>
            """,
            new Size(1000, 600),
            """.bad { display:grid; width:200px; grid-template-columns:100px 100px; grid-template-areas:"a a" ". a"; }""");

        var p = ById(root, "p")!;
        p.Frame.X.Should().Be(200);
        p.Frame.Y.Should().Be(20);
        var q = ById(root, "q")!;
        q.Frame.X.Should().Be(0, "with the areas dropped q auto-places in the first cell");
        q.Frame.Y.Should().Be(0);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#placement", section: "8")]
    public void Definite_row_beyond_content_creates_empty_implicit_rows()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:200px; row-gap:10px">
              <div id="a" style="grid-row:3; height:30px"></div>
            </div></body>
            """, new Size(1000, 600));

        var a = ById(root, "a")!;
        a.Frame.Y.Should().Be(20, "two empty zero-height implicit rows still keep their gaps");
        ById(root, "g")!.Frame.Height.Should().Be(50);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#placement-shorthands", section: "8.4")]
    public void Grid_area_line_numbers_span_both_axes()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:200px; grid-template-columns:100px 100px; grid-template-rows:40px 40px">
              <div id="a" style="grid-area:1 / 1 / 3 / 3"></div>
              <div id="b" style="height:20px"></div>
            </div></body>
            """, new Size(1000, 600));

        var a = ById(root, "a")!;
        a.Frame.Width.Should().Be(200);
        a.Frame.Height.Should().Be(80);
        var b = ById(root, "b")!;
        b.Frame.Y.Should().Be(80, "the explicit area fills rows 1-2, so auto flow opens row 3");
        b.Frame.X.Should().Be(0);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-template-areas-property", section: "7.3")]
    [Spec("css-values-4", "https://www.w3.org/TR/css-values-4/#custom-idents", section: "4.2")]
    public void Grid_area_names_match_case_sensitively()
    {
        var root = Layout(
            """
            <body style="margin:0"><div id="g" class="card">
              <div id="v" style="grid-area:leadingVisual; height:20px"></div>
              <div id="h" style="grid-area:heading; height:20px"></div>
              <div id="x" style="grid-area:LEADINGVISUAL; height:20px"></div>
            </div></body>
            """,
            new Size(1000, 600),
            """.card { display:grid; width:200px; grid-template-columns:100px 100px; grid-template-areas:"leadingVisual leadingVisual" "heading heading"; }""");

        ById(root, "v")!.Frame.Should().Be(new Rect(0, 0, 200, 20), "the camelCase name matches its area exactly");
        ById(root, "h")!.Frame.Should().Be(new Rect(0, 20, 200, 20));
        ById(root, "x")!.Frame.Y.Should().Be(40, "a name differing only in case names no area");
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-placement-algo", section: "8.5")]
    public void Items_locked_to_a_row_add_implicit_columns()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:200px; grid-template-columns:100px; grid-auto-columns:50px">
              <div id="a" style="grid-row:1; height:10px"></div>
              <div id="b" style="grid-row:1; height:10px"></div>
              <div id="c" style="grid-row:1; height:10px"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.X.Should().Be(0);
        ById(root, "b")!.Frame.X.Should().Be(100, "the row has no free explicit column, so an implicit one is added");
        ById(root, "c")!.Frame.X.Should().Be(150);
        ById(root, "c")!.Frame.Y.Should().Be(0);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-auto-flow-property", section: "7.7")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-placement-algo", section: "8.5")]
    public void Column_flow_fills_each_column_and_adds_implicit_columns()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:400px; grid-auto-flow:column; grid-template-rows:30px 30px; grid-auto-columns:70px">
              <div id="a"></div><div id="b"></div><div id="c"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.Should().Be(new Rect(0, 0, 70, 30));
        ById(root, "b")!.Frame.Should().Be(new Rect(0, 30, 70, 30), "column flow fills column 1 top to bottom");
        ById(root, "c")!.Frame.Should().Be(new Rect(70, 0, 70, 30), "the third item opens an implicit grid-auto-columns column");
        ById(root, "g")!.Frame.Height.Should().Be(60, "column flow never adds rows past the explicit two");
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-placement-algo", section: "8.5")]
    public void Column_flow_places_row_spanning_items_in_successive_columns()
    {
        // Each item has a definite row span and an automatic column, so each
        // one opens the next implicit column instead of stacking in one cell.
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:400px; grid-auto-flow:column; grid-auto-columns:50px; grid-auto-rows:20px">
              <div id="a" style="grid-row:1 / span 2"></div>
              <div id="b" style="grid-row:1 / span 2"></div>
              <div id="c" style="grid-row:1 / span 2"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.Should().Be(new Rect(0, 0, 50, 40));
        ById(root, "b")!.Frame.Should().Be(new Rect(50, 0, 50, 40));
        ById(root, "c")!.Frame.Should().Be(new Rect(100, 0, 50, 40));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-placement-algo", section: "8.5")]
    public void Column_flow_with_a_definite_row_moves_to_the_next_column_when_the_row_is_earlier()
    {
        // `b` is locked to row 2 and stays in the cursor's column; `c` is
        // locked to row 1, before the cursor, so the cursor moves one column on.
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:400px; grid-auto-flow:column; grid-template-rows:30px 30px; grid-auto-columns:60px">
              <div id="a"></div>
              <div id="b" style="grid-row:2"></div>
              <div id="c" style="grid-row:1"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.Should().Be(new Rect(0, 0, 60, 30));
        ById(root, "b")!.Frame.Should().Be(new Rect(0, 30, 60, 30));
        ById(root, "c")!.Frame.Should().Be(new Rect(60, 0, 60, 30));
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-auto-flow-property", section: "7.7")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-placement-algo", section: "8.5")]
    public void Column_dense_flow_backfills_holes_that_sparse_flow_skips()
    {
        // Two row-span-2 items leave row 3 of column 1 empty. Sparse flow puts
        // `c` after the cursor in column 2; dense flow returns to the hole.
        const string Items = """
            <div class="a" style="grid-row:span 2"></div>
            <div class="b" style="grid-row:span 2"></div>
            <div class="c"></div>
            """;
        var root = Layout(
            $"""
            <body style="margin:0">
              <div id="sparse" class="g" style="grid-auto-flow:column">{Items}</div>
              <div id="dense" class="g" style="grid-auto-flow:column dense">{Items}</div>
            </body>
            """,
            new Size(1000, 600),
            ".g { display:grid; width:300px; grid-template-rows:20px 20px 20px; grid-auto-columns:50px }");

        Box.Box Item(string grid, string cls)
            => FindBox(ById(root, grid)!, b => b.Element?.GetAttribute("class") == cls)!;

        Item("sparse", "b").Frame.Should().Be(new Rect(50, 0, 50, 40));
        Item("sparse", "c").Frame.Should().Be(new Rect(50, 40, 50, 20), "sparse flow does not return to column 1");
        Item("dense", "b").Frame.Should().Be(new Rect(50, 0, 50, 40));
        Item("dense", "c").Frame.Should().Be(new Rect(0, 40, 50, 20), "dense flow fills the hole in column 1");
    }

    private static Box.Box? ById(Box.Box root, string id)
        => FindBox(root, b => b.Element?.GetAttribute("id") == id);

    private static Box.Box? FindBox(Box.Box root, Func<Box.Box, bool> pred)
    {
        if (pred(root))
        {
            return root;
        }

        foreach (var c in root.Children)
        {
            var hit = FindBox(c, pred);
            if (hit is not null)
            {
                return hit;
            }
        }
        return null;
    }
}
