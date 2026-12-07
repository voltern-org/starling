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
/// CSS Grid track sizing: grid-template-rows, minmax(), fr distribution with
/// minimum floors (§11.7), repeat(auto-fill|auto-fit) (§7.2.3), fit-content(),
/// and track lists that arrive through calc()/var() substitution. Assertions
/// are item frames in the grid container's content-box space.
/// </summary>
[TestClass]
public sealed class GridTrackSizingTests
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

    [SpecFact]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-item-sizing", "6.2")]
    public void Orthogonal_grid_item_sizes_to_its_vertical_contents()
    {
        var root = Layout("""
            <body><div style="display:grid; grid:100px / 200px; place-items:start">
              <div id="item" style="writing-mode:vertical-lr">
                <div style="width:10px; height:47px"></div>
                <div style="width:20px; height:30px"></div>
              </div>
            </div></body>
            """, new Size(800, 600));

        ById(root, "item")!.Frame.Should().Be(new Rect(0, 0, 30, 47));
    }

    [SpecFact]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#grid-items", "6")]
    public void Direct_text_in_a_vertical_grid_forms_a_vertical_line()
    {
        var root = Layout("""
            <body><div id="grid" style="display:grid; writing-mode:vertical-lr; place-items:start;
                grid:100px / 100px; font:20px/1 monospace">ABC</div></body>
            """, new Size(800, 600));

        var item = ById(root, "grid")!.Children.Single();
        var text = (TextBox)item.Children.Single();
        var fragment = text.Fragments.Single();
        fragment.Text.Should().Be("ABC");
        fragment.Width.Should().Be(20);
        item.Frame.Width.Should().Be(20);
        item.Frame.Height.Should().Be(fragment.Height);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#track-sizing", section: "7.2")]
    public void Grid_template_rows_sizes_fixed_rows()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:400px; grid-template-rows:50px 100px">
              <div id="a"></div><div id="b"></div>
            </div></body>
            """, new Size(1000, 600));

        var a = ById(root, "a")!;
        var b = ById(root, "b")!;
        a.Frame.Y.Should().Be(0);
        a.Frame.Height.Should().Be(50, "first explicit row is 50px and the item stretches");
        b.Frame.Y.Should().Be(50);
        b.Frame.Height.Should().Be(100);
        a.Frame.Width.Should().Be(400, "the single implicit auto column stretches to the container");
        ById(root, "g")!.Frame.Height.Should().Be(150, "auto container height is the sum of the rows");
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#track-sizing", section: "7.2.1")]
    public void Percentage_row_against_indefinite_height_behaves_as_auto_and_keeps_its_slot()
    {
        // 50% of an indefinite container height behaves as auto — the track
        // must still occupy its slot. Dropping it would shift the 100px size
        // onto row 1 and push item b into an implicit zero-height row.
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:400px; grid-template-rows:50% 100px">
              <div id="a"></div><div id="b"></div>
            </div></body>
            """, new Size(1000, 600));

        var a = ById(root, "a")!;
        var b = ById(root, "b")!;
        a.Frame.Height.Should().Be(0, "an auto row with empty content collapses");
        b.Frame.Y.Should().Be(0);
        b.Frame.Height.Should().Be(100, "the 100px definition stays on the second track");
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#track-sizing", section: "7.2.1")]
    public void Percent_calc_row_against_indefinite_height_behaves_as_auto_and_keeps_its_slot()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:400px; grid-template-rows:calc(50% - 10px) 100px">
              <div id="a"></div><div id="b"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.Height.Should().Be(0);
        var b = ById(root, "b")!;
        b.Frame.Y.Should().Be(0);
        b.Frame.Height.Should().Be(100);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#fr-unit", section: "11.7")]
    public void Fr_rows_split_a_definite_height_proportionally()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:400px; height:300px; grid-template-rows:1fr 2fr">
              <div id="a"></div><div id="b"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.Height.Should().Be(100);
        var b = ById(root, "b")!;
        b.Frame.Y.Should().Be(100);
        b.Frame.Height.Should().Be(200);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#fr-unit", section: "11.7")]
    public void Fr_columns_share_space_left_by_fixed_tracks_and_gaps()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:720px; gap:10px; grid-template-columns:100px 1fr 2fr">
              <div id="a"></div><div id="b"></div><div id="c"></div>
            </div></body>
            """, new Size(1000, 600));

        // free = 720 - 2*10 - 100 = 600; 1fr = 200.
        var b = ById(root, "b")!;
        var c = ById(root, "c")!;
        b.Frame.X.Should().Be(110);
        b.Frame.Width.Should().Be(200);
        c.Frame.X.Should().Be(320);
        c.Frame.Width.Should().Be(400);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#valdef-grid-template-columns-minmax", section: "7.2.5")]
    public void Minmax_with_min_greater_than_max_uses_min()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:500px; grid-template-columns:minmax(200px, 100px) 1fr">
              <div id="a"></div><div id="b"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.Width.Should().Be(200, "max < min means max is treated as min");
        var b = ById(root, "b")!;
        b.Frame.X.Should().Be(200);
        b.Frame.Width.Should().Be(300);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#fr-unit", section: "11.7")]
    public void Fr_distribution_respects_minmax_minimum_floors()
    {
        // 200px total: minmax(150px,1fr) floors at 150, so the second 1fr
        // track only gets the remaining 50 instead of an equal 100/100 split.
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:200px; grid-template-columns:minmax(150px, 1fr) 1fr">
              <div id="a"></div><div id="b"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.Width.Should().Be(150);
        var b = ById(root, "b")!;
        b.Frame.X.Should().Be(150);
        b.Frame.Width.Should().Be(50);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#algo-track-sizing", section: "11.5")]
    public void Github_page_shell_columns_auto_zero_minmax_calc()
    {
        // The GitHub .Layout shell: an auto sidebar column, a 0 divider track,
        // and minmax(0, calc(100% - 296px - 24px)) for the content. The calc
        // resolves against the container width; the content track then grows
        // from 0 toward that limit with the free space that is actually left.
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:1000px; column-gap:24px; grid-template-columns:auto 0 minmax(0, calc(100% - 296px - 24px))">
              <div id="side" style="width:296px"></div><div id="zero"></div><div id="main"></div>
            </div></body>
            """, new Size(1200, 800));

        var side = ById(root, "side")!;
        var main = ById(root, "main")!;
        side.Frame.X.Should().Be(0);
        side.Frame.Width.Should().Be(296, "the auto track sizes to the sidebar's max-content width");
        // free = 1000 - 2*24 - 296 = 656; limit = calc(...) = 680, so 656 wins.
        main.Frame.X.Should().Be(344, "296 + 24 + 0 + 24");
        main.Frame.Width.Should().Be(656);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#algo-single-span-items", section: "12.5.1")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#min-size-auto", section: "6.6")]
    public void Auto_column_in_a_definite_grid_starts_from_the_items_minimum_contribution()
    {
        // Expected widths from Chrome. An auto minimum takes the item's
        // minimum contribution: its min-width, 0 for a scroll container, or
        // its min-content width. The track then grows only into free space.
        const string text = "A library for efficient similarity search and clustering of dense vectors.";
        var root = Layout($$"""
            <body style="margin:0; font:10px/1.2 sans-serif">
            <div class="g"><p id="zero" class="nw" style="min-width:0">{{text}}</p></div>
            <div class="g"><p id="clip" class="nw" style="overflow:hidden">{{text}}</p></div>
            <div class="g"><p id="auto" class="nw">{{text}}</p></div>
            <div class="g"><p id="wrap">{{text}}</p></div>
            <div class="g"><p id="min" class="nw" style="min-width:200px">{{text}}</p></div>
            <div class="g" style="grid-template-columns:auto 100px"><p id="beside" class="nw" style="min-width:0">{{text}}</p><p id="fixed">x</p></div>
            </body>
            """, new Size(800, 600), ".g { display:grid; width:170px } p { margin:0 } .nw { white-space:nowrap }");

        string[] shrunk = ["zero", "clip", "wrap"];
        shrunk.Select(id => ById(root, id)!.Frame.Width).Should().AllBeEquivalentTo(170d);
        ById(root, "auto")!.Frame.Width.Should().BeGreaterThan(300, "the automatic minimum keeps the nowrap line whole");
        ById(root, "min")!.Frame.Width.Should().Be(200);
        ById(root, "beside")!.Frame.Width.Should().Be(70);
        ById(root, "fixed")!.Frame.X.Should().Be(70);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#algo-single-span-items", section: "12.5.1")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#algo-flex-tracks", section: "12.7")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#min-size-auto", section: "6.6")]
    public void Auto_minimum_rows_in_a_definite_grid_start_from_the_items_minimum_contribution()
    {
        // Expected row heights from Chrome: a 20px grid with rows `X 5px`
        // and a wrapping item 36px tall. With min-height:auto the first row
        // keeps the content height, flexible or not; with min-height:0,
        // overflow:hidden or a smaller min-height it takes the 15px left.
        const string text = "A library for efficient similarity search and clustering of dense vectors.";
        string[] cases =
        [
            "auto|", "auto|min-height:0", "auto|overflow:hidden", "auto|min-height:10px",
            "minmax(auto,1fr)|", "minmax(auto,1fr)|min-height:0",
            "1fr|", "1fr|min-height:0", "1fr|overflow:hidden", "1fr|min-height:10px",
        ];
        var body = string.Concat(cases.Select((c, i) =>
            $"""<div class="g" style="grid-template-rows:{c.Split('|')[0]} 5px"><p style="{c.Split('|')[1]}">{text}</p><div id="r{i}"></div></div>"""));
        var root = Layout(
            $"""<body style="margin:0; font:10px/1.2 sans-serif">{body}</body>""",
            new Size(800, 600),
            ".g { display:grid; width:170px; height:20px; margin-bottom:60px } p { margin:0 }");

        Enumerable.Range(0, cases.Length).Select(i => ById(root, $"r{i}")!.Frame.Y)
            .Should().Equal(36d, 15d, 15d, 15d, 36d, 15d, 36d, 15d, 15d, 15d);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#algo-flex-tracks", section: "12.7")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#min-size-auto", section: "6.6")]
    public void Flexible_column_keeps_the_items_minimum_contribution()
    {
        // Expected widths from Chrome: 1fr is minmax(auto, 1fr), so a nowrap
        // item keeps its line unless min-width or overflow lets it shrink.
        const string text = "A library for efficient similarity search and clustering of dense vectors.";
        var root = Layout($$"""
            <body style="margin:0; font:10px/1.2 sans-serif">
            <div class="g"><p id="auto" class="nw">{{text}}</p><div></div></div>
            <div class="g"><p id="zero" class="nw" style="min-width:0">{{text}}</p><div></div></div>
            <div class="g"><p id="clip" class="nw" style="overflow:hidden">{{text}}</p><div></div></div>
            <div class="g"><p id="min" class="nw" style="min-width:50px">{{text}}</p><div></div></div>
            <div class="g" style="grid-template-columns:1fr 1fr"><p id="long" class="nw">{{text}}</p><p id="short" class="nw" style="width:20px">x</p></div>
            </body>
            """, new Size(800, 600), ".g { display:grid; width:170px; grid-template-columns:1fr 20px } p { margin:0 } .nw { white-space:nowrap }");

        ById(root, "auto")!.Frame.Width.Should().BeGreaterThan(300, "the automatic minimum keeps the nowrap line whole");
        string[] shrunk = ["zero", "clip", "min"];
        shrunk.Select(id => ById(root, id)!.Frame.Width).Should().AllBeEquivalentTo(150d);
        var longItem = ById(root, "long")!.Frame;
        ById(root, "short")!.Frame.X.Should().Be(longItem.Width, "the long track is inflexible once its minimum exceeds the fr share");
        ById(root, "short")!.Frame.Width.Should().Be(20);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#track-sizing", section: "7.2")]
    public void Track_list_routed_through_a_custom_property_is_honored()
    {
        var root = Layout(
            """<body style="margin:0"><div id="g" class="g"><div id="a"></div><div id="b"></div></div></body>""",
            new Size(1000, 600),
            ".g { display:grid; --cols: 120px 1fr; grid-template-columns: var(--cols); width:400px }");

        ById(root, "a")!.Frame.Width.Should().Be(120, "the track list arrives after var() substitution");
        var b = ById(root, "b")!;
        b.Frame.X.Should().Be(120);
        b.Frame.Width.Should().Be(280);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-repeat", section: "7.2.3.2")]
    public void Repeat_auto_fill_derives_count_from_definite_width_and_gaps()
    {
        // floor((430 + 10) / (100 + 10)) = 4 columns.
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:430px; gap:10px; grid-template-columns:repeat(auto-fill, 100px)">
              <div id="i1" style="height:20px"></div><div id="i2" style="height:20px"></div>
              <div id="i3" style="height:20px"></div><div id="i4" style="height:20px"></div>
              <div id="i5" style="height:20px"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "i2")!.Frame.X.Should().Be(110);
        ById(root, "i4")!.Frame.X.Should().Be(330, "the fourth item still fits the first row");
        var i5 = ById(root, "i5")!;
        i5.Frame.X.Should().Be(0, "a fifth item wraps because only four tracks fit");
        i5.Frame.Y.Should().Be(30, "row height 20 + row gap 10");
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-repeat", section: "7.2.3.2")]
    public void Repeat_auto_fill_keeps_empty_tracks()
    {
        // Four minmax(100px,1fr) tracks fit; with auto-fill the two empty
        // tracks stay, so each track keeps its equal 1fr share of 100px.
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:430px; gap:10px; grid-template-columns:repeat(auto-fill, minmax(100px, 1fr))">
              <div id="a"></div><div id="b"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.Width.Should().Be(100);
        ById(root, "b")!.Frame.X.Should().Be(110);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-repeat", section: "7.2.3.2")]
    public void Repeat_auto_fit_collapses_empty_tracks()
    {
        // Same grid as the auto-fill case, but auto-fit collapses the two
        // empty tracks (and their gaps), so the two occupied 1fr tracks split
        // the whole 430px minus one gap: 210 each.
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:430px; gap:10px; grid-template-columns:repeat(auto-fit, minmax(100px, 1fr))">
              <div id="a"></div><div id="b"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "a")!.Frame.Width.Should().Be(210);
        var b = ById(root, "b")!;
        b.Frame.X.Should().Be(220);
        b.Frame.Width.Should().Be(210);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#fit-content", section: "7.2.5")]
    public void Fit_content_clamps_a_content_sized_track()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:400px; grid-template-columns:fit-content(150px) 1fr">
              <div id="a" style="width:300px"></div><div id="b"></div>
            </div></body>
            """, new Size(1000, 600));

        // The 300px item's contribution is clamped to fit-content's 150px.
        var b = ById(root, "b")!;
        b.Frame.X.Should().Be(150);
        b.Frame.Width.Should().Be(250);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#algo-track-sizing", section: "11")]
    public void Auto_column_sizes_to_content_next_to_fr()
    {
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:400px; grid-template-columns:auto 1fr">
              <div id="a" style="width:100px"></div><div id="b"></div>
            </div></body>
            """, new Size(1000, 600));

        var b = ById(root, "b")!;
        b.Frame.X.Should().Be(100, "the auto track takes its item's width, not an equal fr share");
        b.Frame.Width.Should().Be(300);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#algo-content", section: "12.5")]
    public void Centered_flex_item_content_contributes_its_width_not_its_measurement_offset()
    {
        // Each flex item centers its children inside the max-content measurement
        // box. Its contribution is the children's extent (120px), not how far
        // the centered children sit from the start of that box.
        var root = Layout("""
            <body style="margin:0">
            <main style="display:grid; width:600px; justify-items:center">
              <div id="mark" style="grid-area:1/1; width:60px; height:20px"></div>
              <div id="column" style="grid-area:1/1; display:flex; flex-direction:column; align-items:center">
                <b style="width:120px; height:10px"></b>
              </div>
            </main>
            <main style="display:grid; justify-items:center">
              <div id="row" style="display:flex; justify-content:center">
                <b style="width:50px; height:10px"></b><b style="width:70px; height:10px"></b>
              </div>
            </main>
            </body>
            """, new Size(1280, 600));

        ById(root, "mark")!.Frame.X.Should().Be(270, "(600 - 60) / 2");
        var column = ById(root, "column")!;
        column.Frame.Width.Should().Be(120);
        column.Frame.X.Should().Be(240);
        var row = ById(root, "row")!;
        row.Frame.Width.Should().Be(120, "a row's items and the space between them all count");
        row.Frame.X.Should().Be(580, "(1280 - 120) / 2");
    }

    [TestMethod]
    [Spec("css-sizing-3", "https://www.w3.org/TR/css-sizing-3/#box-sizing", section: "3.3")]
    public void Percentage_height_of_grid_area_honors_box_sizing()
    {
        // 50% of the 120px row is 60px. With border-box that is the border box
        // and max-height:42px caps the border box; content-box adds the 14px
        // of padding and border. Expected values were measured in Chromium.
        var root = Layout("""
            <body style="margin:0"><div style="display:grid; grid-template-rows:120px; grid-template-columns:100px 100px 100px">
              <div id="border" style="box-sizing:border-box; height:50%; padding:5px 0; border:2px solid"></div>
              <div id="capped" style="box-sizing:border-box; height:50%; max-height:42px; padding:5px 0; border:2px solid"></div>
              <div id="content" style="height:50%; padding:5px 0; border:2px solid"></div>
            </div></body>
            """, new Size(1000, 600));

        ById(root, "border")!.Frame.Height.Should().Be(60);
        ById(root, "capped")!.Frame.Height.Should().Be(42);
        ById(root, "content")!.Frame.Height.Should().Be(74);
    }

    [TestMethod]
    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio", section: "5")]
    [Spec("css-align-3", "https://drafts.csswg.org/css-align-3/#align-self-property", section: "6.1")]
    [Spec("css-contain-2", "https://drafts.csswg.org/css-contain-2/#containment-size", section: "3.1")]
    public void Grid_item_with_aspect_ratio_transfers_its_width_into_its_height()
    {
        var root = Layout("""
            <body style="margin:0"><div style="display:grid; grid-template-columns:200px 200px 200px">
              <div id="normal" style="width:180px; aspect-ratio:9/10"></div>
              <div id="stretch" style="width:180px; aspect-ratio:9/10; align-self:stretch"></div>
              <div id="tall" style="height:300px"></div>
              <div id="auto" style="aspect-ratio:2/1"></div>
              <div id="contain" style="width:180px; aspect-ratio:9/10; contain:size"><div style="height:400px"></div></div>
            </div></body>
            """, new Size(1000, 800));

        ById(root, "normal")!.Frame.Height.Should().Be(200, "align-self: normal behaves as start for a ratio-sized item");
        ById(root, "stretch")!.Frame.Height.Should().Be(300, "an explicit stretch still fills the 300px row");
        ById(root, "auto")!.Frame.Height.Should().Be(100, "the stretched 200px width transfers through the ratio");
        ById(root, "contain")!.Frame.Height.Should().Be(200, "size containment removes the content-based floor");
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/box.html#padding-properties", section: "8.4")]
    [Spec("css-align-3", "https://drafts.csswg.org/css-align-3/#column-row-gap", section: "8.1")]
    public void Vertical_padding_and_row_gap_percentages_use_their_own_bases()
    {
        var root = Layout("""
            <body style="margin:0">
              <div style="display:grid; width:200px"><div id="pad" style="padding-top:10%; padding-bottom:5%; height:5px"></div></div>
              <div id="auto" style="display:grid; row-gap:10%"><div style="height:50px"></div><div id="auto2" style="height:50px"></div></div>
              <div style="display:grid; row-gap:10%; height:200px; align-content:start"><div style="height:5px"></div><div id="definite2" style="height:5px"></div></div>
            </body>
            """, new Size(1000, 800));

        ById(root, "pad")!.Frame.Height.Should().Be(35, "vertical padding percentages resolve against the 200px width");
        ById(root, "auto")!.Frame.Height.Should().Be(100, "an indefinite-height gap counts as 0 for the grid's size");
        ById(root, "auto2")!.Frame.Y.Should().Be(60, "the gap then resolves against the 100px content box");
        ById(root, "definite2")!.Frame.Y.Should().Be(25);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#item-margins", section: "6.1")]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#auto-margins", section: "10.2")]
    [Spec("css-align-3", "https://drafts.csswg.org/css-align-3/#justify-self-property", section: "6.1")]
    public void Item_margins_shrink_and_offset_the_item_inside_its_area()
    {
        var root = Layout("""
            <body style="margin:0">
              <div style="display:grid; grid-template-columns:200px 200px"><div id="m" style="margin:10px 20px 5px 30px"></div><div style="height:50px"></div></div>
              <div style="display:grid; grid-template-columns:200px 100px; width:300px"><div id="pct" style="grid-column:2; margin-left:10%; margin-top:10%; height:10px"></div></div>
              <div style="display:grid; grid-template-columns:200px; grid-template-rows:100px"><div id="auto" style="margin:auto; width:50px; height:20px"></div></div>
              <div style="display:grid; grid-template-columns:200px; grid-template-rows:100px"><div id="autol" style="margin-left:auto; justify-self:start; width:50px; height:20px"></div></div>
              <div style="display:grid; grid-template-columns:200px; grid-template-rows:100px"><div id="autot" style="margin-top:auto"><div style="height:10px"></div></div></div>
              <div style="display:grid; grid-template-columns:200px; grid-template-rows:100px; justify-items:center; align-items:end"><div id="al" style="width:50px; height:20px; margin:5px 15px"></div></div>
              <div style="display:grid; grid-template-columns:100px"><div id="nc" style="margin-top:10px"><div id="ncc" style="margin-top:20px; height:5px"></div></div></div>
            </body>
            """, new Size(1280, 800));

        var m = ById(root, "m")!.Frame;
        (m.X, m.Y, m.Width, m.Height).Should().Be((30d, 10d, 150d, 35d), "a stretched item fills its area less its margins");
        var pct = ById(root, "pct")!.Frame;
        (pct.X, pct.Y).Should().Be((210d, 10d), "percentage margins resolve against the 100px area's inline size");
        var auto = ById(root, "auto")!.Frame;
        (auto.X, auto.Y).Should().Be((75d, 40d), "auto margins split the free space in both axes");
        ById(root, "autol")!.Frame.X.Should().Be(150, "an auto margin absorbs free space before justify-self applies");
        var autot = ById(root, "autot")!.Frame;
        (autot.Y, autot.Height).Should().Be((90d, 10d), "an auto block margin stops stretch and pushes the item to the end");
        var al = ById(root, "al")!.Frame;
        (al.X, al.Y).Should().Be((75d, 75d), "alignment places the margin box");
        ById(root, "nc")!.Frame.Height.Should().Be(25, "a grid item's margin does not collapse with its child's");
        ById(root, "ncc")!.Frame.Y.Should().Be(20);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#min-size-contribution", section: "11.5")]
    [Spec("css-sizing-3", "https://www.w3.org/TR/css-sizing-3/#cyclic-percentage-contribution", section: "5.2.1")]
    public void Item_margins_count_in_track_size_contributions()
    {
        var root = Layout("""
            <body style="margin:0">
              <div style="display:grid; grid-template-columns:max-content min-content; justify-content:start">
                <div id="mx" style="width:40px; height:10px; margin-left:10px; margin-right:5px"></div>
                <div id="mn" style="width:30px; height:10px; margin-left:20px"></div>
                <div id="below" style="height:10px"></div>
              </div>
              <div style="display:grid; grid-template-columns:auto; justify-content:start"><div id="ac" style="width:50px; height:10px; margin:0 7px 0 13px"></div></div>
              <div id="rows" style="display:grid; grid-template-columns:100px"><div style="height:10px; margin:7px 0 3px"></div><div id="r2" style="height:10px; margin-top:4px"></div></div>
              <div style="display:grid; grid-template-columns:auto; justify-content:start"><div id="pct" style="width:50px; height:10px; margin-left:10%"></div></div>
            </body>
            """, new Size(1280, 800));

        ById(root, "mx")!.Frame.X.Should().Be(10);
        ById(root, "mn")!.Frame.X.Should().Be(75, "the max-content column is 40 + 15 of margins");
        ById(root, "below")!.Frame.Width.Should().Be(55);
        ById(root, "ac")!.Frame.X.Should().Be(13);
        ById(root, "rows")!.Frame.Height.Should().Be(34, "rows are 7 + 10 + 3 and 4 + 10");
        ById(root, "r2")!.Frame.Y.Should().Be(24);
        ById(root, "pct")!.Frame.X.Should().Be(5, "a percentage margin contributes 0, then resolves against the 50px track");
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#intrinsic-sizes", section: "5.2")]
    [Spec("css-sizing-3", "https://www.w3.org/TR/css-sizing-3/#cyclic-percentage-contribution", section: "5.2.1")]
    public void Nested_grid_in_a_flex_row_takes_its_max_content_width()
    {
        // The flex row sizes #outer from its max-content width. Under that
        // constraint the grids have no free space to stretch their auto
        // column into, and the percentage width counts as auto.
        var root = Layout("""
            <body style="margin:0"><div style="display:flex">
              <div id="outer" style="display:inline-grid; min-width:0; flex-shrink:0">
                <div id="inner" style="display:grid; min-width:0; overflow:hidden; border:1px solid">
                  <div id="item">
                    <span style="display:inline-block; width:120px; height:10px"></span>
                    <div id="fill" style="width:100%; aspect-ratio:2/1"></div>
                  </div>
                </div>
              </div>
            </div></body>
            """, new Size(1280, 800));

        ById(root, "item")!.Frame.Width.Should().Be(120, "the widest content is the 120px inline-block");
        ById(root, "inner")!.Frame.Width.Should().Be(122, "content plus the 1px borders");
        ById(root, "outer")!.Frame.Width.Should().Be(122);
        var fill = ById(root, "fill")!;
        fill.Frame.Width.Should().Be(120, "100% resolves against the sized grid item");
        fill.Frame.Height.Should().Be(60, "aspect-ratio transfers the resolved width");
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#algo-flex-tracks", section: "12.7")]
    public void Fr_columns_under_a_max_content_constraint_share_the_largest_content_size()
    {
        // No definite free space: the flex fraction is the largest item
        // contribution per fr, so both 1fr columns are 150px.
        var root = Layout("""
            <body style="margin:0"><div style="display:flex">
              <div id="g" style="display:grid; grid-template-columns:1fr 1fr">
                <div id="a" style="width:50px; height:10px"></div>
                <div id="b" style="width:150px; height:10px"></div>
              </div>
            </div></body>
            """, new Size(1280, 800));

        ById(root, "g")!.Frame.Width.Should().Be(300);
        ById(root, "b")!.Frame.X.Should().Be(150);
    }

    [TestMethod]
    [Spec("css-grid-2", "https://www.w3.org/TR/css-grid-2/#track-sizes", section: "7.2.1")]
    [Spec("css-sizing-3", "https://www.w3.org/TR/css-sizing-3/#cyclic-percentage-contribution", section: "5.2.1")]
    public void Percentage_columns_and_gap_do_not_size_a_max_content_grid()
    {
        // While the grid's own width is being found, percentage tracks count
        // as auto and the percentage gap as zero. Both then resolve against
        // the 120px result: two 60px columns 12px apart.
        var root = Layout("""
            <body style="margin:0"><div id="g" style="display:grid; width:max-content; grid-template-columns:50% 50%; column-gap:10%">
              <div id="a" style="width:40px; height:10px"></div>
              <div id="b" style="width:80px; height:10px"></div>
            </div></body>
            """, new Size(1280, 800));

        ById(root, "g")!.Frame.Width.Should().Be(120);
        ById(root, "b")!.Frame.X.Should().Be(72);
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
