using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Spec;
using Starling.Css.PropertiesValues;
namespace Starling.Layout.Tests.Position;

/// <summary>
/// Tests for <c>position: relative / absolute / fixed</c>. Frames are read
/// in document-space by walking up the box tree and summing parent
/// content-edge offsets — same trick the painter uses, since each
/// box's <c>Frame</c> is in its parent's content-box coordinate space.
/// </summary>
[TestClass]
public sealed class PositionLayoutTests
{
    private static LayoutEngine NewEngine() => new(new StyleEngine(new CustomPropertyRegistry()));

    private static BlockBox Layout(string html, Size viewport)
        => NewEngine().LayoutDocument(HtmlParser.Parse(html), viewport);

    [TestMethod]
    public void Position_relative_shifts_painted_box_by_left_and_top()
    {
        var root = Layout("""
            <body><div id="parent" style="width:400px; height:200px">
              <div id="a" style="width:100px; height:50px; position:relative; left:5px; top:10px"></div>
              <div id="b" style="width:100px; height:50px"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        var b = ById(root, "b")!;

        // Sibling 'b' is unaffected — it sits where 'a' would have been
        // before the shift (i.e. flow continues from a's pre-shift position).
        var aDoc = DocumentRectOf(a);
        var bDoc = DocumentRectOf(b);

        // a's pre-shift Y in document = body content top (which is body's
        // padding-box top, == 8 by default UA margin? Actually body sits at
        // (8,8) — the test only cares about the *delta* introduced by the
        // relative offset.
        // The relative shift adds (5, 10) to a's frame relative to parent.
        // So a.x.relativeToParent should be ~5, a.y.relativeToParent ~10.
        a.Frame.X.Should().BeApproximately(5, 0.5);
        a.Frame.Y.Should().BeApproximately(10, 0.5);

        // b sits where it would have without the shift — directly under
        // where 'a' was in normal flow, which is parent-content (0, 50).
        b.Frame.X.Should().BeApproximately(0, 0.5);
        b.Frame.Y.Should().BeApproximately(50, 0.5);
    }

    [SpecFact]
    [Spec("css-position-3", "https://www.w3.org/TR/css-position-3/#relpos-insets", "3.4")]
    [DataRow("absolute")]
    [DataRow("fixed")]
    public void Position_relative_shifts_a_box_inside_an_out_of_flow_box(string position)
    {
        var root = Layout($"""
            <body><div style="position:{position}; top:0; left:0; width:200px">
              <div id="a" style="height:20px"></div>
              <div id="b" style="height:20px; position:relative; left:5px; top:3px"></div>
            </div></body>
            """, new Size(800, 600));

        var b = ById(root, "b")!;
        (b.Frame.X, b.Frame.Y).Should().Be((5d, 23d));
    }

    [TestMethod]
    public void Position_absolute_with_top_left_positions_against_nearest_positioned_ancestor()
    {
        // The parent is position:relative so it becomes the containing block.
        var root = Layout("""
            <body><div id="parent" style="position:relative; width:400px; height:200px; padding:0">
              <div id="a" style="position:absolute; top:20px; left:30px; width:50px; height:40px"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        var parent = ById(root, "parent")!;

        // a's frame is in parent's content-box coords; parent has no padding
        // or border, so absolute coords inside parent are simply (left, top).
        a.Frame.X.Should().BeApproximately(30, 0.5);
        a.Frame.Y.Should().BeApproximately(20, 0.5);
        a.Frame.Width.Should().BeApproximately(50, 0.5);
        a.Frame.Height.Should().BeApproximately(40, 0.5);

        _ = parent;
    }

    [SpecFact]
    [Spec("css-writing-modes-3", "https://www.w3.org/TR/css-writing-modes-3/#vertical-layout", "7.1")]
    [DataRow("vertical-lr")]
    [DataRow("vertical-rl")]
    public void Position_absolute_shrink_wraps_the_vertical_inline_axis(string writingMode)
    {
        var root = Layout($"""
            <body><div style="position:relative; writing-mode:{writingMode}; width:200px; height:100px">
              <div id="a" style="position:absolute; left:10px; top:60px; padding-top:5%">
                <div style="width:10px; height:47px"></div>
                <div style="width:20px; height:30px"></div>
              </div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        a.Frame.Should().Be(new Rect(10, 60, 30, 52));
    }

    [SpecFact]
    [Spec("css-position-3", "https://www.w3.org/TR/css-position-3/#abspos-margins", "4.2")]
    [DataRow("", 100d, 37d)]
    [DataRow("width:190px; height:93px; margin:auto", 0d, 4d)]
    public void Position_absolute_resolves_overconstraints_in_the_containing_blocks_axes(string margins, double x, double y)
    {
        var root = Layout($"""
            <body><div style="position:relative; writing-mode:vertical-rl; direction:rtl; width:200px; height:100px">
              <div id="a" style="position:absolute; direction:ltr; width:80px; height:60px;
                  left:10px; right:20px; top:5px; bottom:3px; {margins}"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        (a.Frame.X, a.Frame.Y).Should().Be((x, y));
    }

    [SpecFact]
    [Spec("css-grid-1", "https://www.w3.org/TR/css-grid-1/#grid-containers", "5")]
    public void Position_absolute_lays_out_children_in_its_vertical_grid()
    {
        var root = Layout("""
            <body><div style="position:absolute; display:grid; writing-mode:vertical-lr; width:100px; height:100px;
                grid-template-columns:20px 30px; grid-template-rows:40px">
              <div id="a" style="grid-column:2; grid-row:1"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        a.Frame.Should().Be(new Rect(0, 20, 40, 30));
    }

    [SpecFact]
    [Spec("css-writing-modes-3", "https://www.w3.org/TR/css-writing-modes-3/#orthogonal-flows", "7.3")]
    public void Positioned_vertical_box_uses_a_horizontal_childs_block_size_in_its_inline_axis()
    {
        var root = Layout("""
            <body><div style="position:relative; width:200px; height:100px">
              <div id="a" style="position:absolute; writing-mode:vertical-lr; top:0; left:0">
                <div style="writing-mode:horizontal-tb; width:100px; font:20px/1 monospace">ABC</div>
              </div>
            </div></body>
            """, new Size(800, 600));

        ById(root, "a")!.Frame.Should().Be(new Rect(0, 0, 100, 20));
    }

    [TestMethod]
    public void Position_absolute_with_no_positioned_ancestor_uses_initial_containing_block()
    {
        // Wrapper is position:static; the absolute element should resolve
        // against the viewport (the ICB), not the wrapper.
        var root = Layout("""
            <body><div id="wrapper" style="margin:50px; padding:20px; width:200px; height:100px">
              <div id="a" style="position:absolute; top:7px; left:11px; width:50px; height:40px"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        // Document-space top-left should be (11, 7) regardless of nesting.
        var doc = DocumentRectOf(a);
        doc.X.Should().BeApproximately(11, 0.5);
        doc.Y.Should().BeApproximately(7, 0.5);
    }

    [TestMethod]
    public void Position_absolute_with_only_right_inset_aligns_right_edge_against_container()
    {
        var root = Layout("""
            <body><div id="parent" style="position:relative; width:400px; height:200px">
              <div id="a" style="position:absolute; right:30px; width:50px; height:40px"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        // parent content width = 400, right inset = 30, width = 50
        // → element's right edge = 400 - 30 = 370 → left = 320.
        a.Frame.X.Should().BeApproximately(320, 0.5);
        a.Frame.Width.Should().BeApproximately(50, 0.5);
    }

    [TestMethod]
    public void Position_absolute_with_both_left_and_right_and_auto_width_fills_the_gap()
    {
        var root = Layout("""
            <body><div id="parent" style="position:relative; width:400px; height:200px">
              <div id="a" style="position:absolute; left:30px; right:70px; height:40px"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        // width = 400 - 30 - 70 = 300.
        a.Frame.X.Should().BeApproximately(30, 0.5);
        a.Frame.Width.Should().BeApproximately(300, 0.5);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#abs-non-replaced-height", section: "10.6.4")]
    public void Absolute_box_lays_its_contents_out_at_its_inset_or_specified_height()
    {
        // Chrome: the insets or the height make the box's height known before
        // its contents, so grid rows and flex items fill it and percentage
        // heights inside resolve against it.
        var root = Layout("""
            <body style="margin:0">
            <div style="position:relative; width:400px; height:100px"><div style="position:absolute; inset:0; display:grid; grid-template-rows:repeat(2, minmax(0, 1fr))"><span id="row"></span><span></span></div></div>
            <div style="position:relative; width:400px; height:100px"><div style="position:absolute; top:0; width:400px; height:80px; display:flex; flex-direction:column"><span id="item" style="flex:1"></span><span style="flex:1"></span></div></div>
            <div style="position:relative; width:400px; height:100px"><div style="position:absolute; inset:10px"><div id="pct" style="height:50%"></div></div></div>
            </body>
            """, new Size(800, 600));

        ById(root, "row")!.Frame.Height.Should().Be(50);
        ById(root, "item")!.Frame.Height.Should().Be(40);
        ById(root, "pct")!.Frame.Height.Should().Be(40);
    }

    [TestMethod]
    public void Position_absolute_percentage_top_resolves_against_containing_block_height()
    {
        var root = Layout("""
            <body><div id="parent" style="position:relative; width:400px; height:200px">
              <div id="a" style="position:absolute; top:50%; left:0; width:50px; height:40px"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        // 50% of parent's 200px content height = 100.
        a.Frame.Y.Should().BeApproximately(100, 0.5);
    }

    [TestMethod]
    public void Position_fixed_positions_against_viewport_regardless_of_nesting()
    {
        var root = Layout("""
            <body><div id="outer" style="position:relative; margin:50px; padding:20px; width:300px; height:200px">
              <div id="middle" style="position:relative; padding:15px; width:200px; height:150px">
                <div id="a" style="position:fixed; top:0; left:0; width:80px; height:30px"></div>
              </div>
            </div></body>
            """, new Size(1000, 800));

        var a = ById(root, "a")!;
        var doc = DocumentRectOf(a);
        // Fixed → viewport (0,0).
        doc.X.Should().BeApproximately(0, 0.5);
        doc.Y.Should().BeApproximately(0, 0.5);
        a.Frame.Width.Should().BeApproximately(80, 0.5);
        a.Frame.Height.Should().BeApproximately(30, 0.5);
    }

    [TestMethod]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#containing-block-for-all-descendants", section: "2")]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#individual-transforms", section: "5")]
    [Spec("filter-effects-1", "https://www.w3.org/TR/filter-effects-1/#FilterProperty", section: "5")]
    [Spec("css-contain-2", "https://www.w3.org/TR/css-contain-2/#containment-layout", section: "3.2")]
    [Spec("css-will-change-1", "https://www.w3.org/TR/css-will-change-1/#will-change", section: "2")]
    [DataRow("transform:translateX(0)", true)]
    [DataRow("translate:0", true)]
    [DataRow("scale:1", true)]
    [DataRow("rotate:0deg", true)]
    [DataRow("perspective:100px", true)]
    [DataRow("transform-style:preserve-3d", true)]
    [DataRow("filter:blur(0)", true)]
    [DataRow("backdrop-filter:blur(0)", true)]
    [DataRow("contain:layout", true)]
    [DataRow("contain:paint", true)]
    [DataRow("contain:strict", true)]
    [DataRow("contain:content", true)]
    [DataRow("will-change:transform", true)]
    [DataRow("will-change:filter", true)]
    [DataRow("will-change:contain", true)]
    [DataRow("contain:size", false)]
    [DataRow("container-type:size", false)]
    [DataRow("will-change:opacity", false)]
    public void Transform_filter_and_containment_make_the_containing_block_for_fixed_and_absolute_descendants(string style, bool establishes)
    {
        // Chrome: the fixed and the absolute child sit at (5, 3) inside the
        // box at (100, 50) when the property establishes a containing block,
        // else at (5, 3) in the viewport.
        var root = Layout($"""
            <body style="margin:0"><div style="height:50px"></div>
            <div style="margin-left:100px; width:200px; height:30px; {style}">
              <div id="f" style="position:fixed; left:5px; top:3px; width:20px; height:10px"></div>
              <div id="a" style="position:absolute; left:5px; top:3px; width:20px; height:10px"></div>
            </div></body>
            """, new Size(800, 600));

        var (x, y) = establishes ? (105d, 53d) : (5d, 3d);
        foreach (var id in new[] { "f", "a" })
        {
            var rect = DocumentRectOf(ById(root, id)!);
            rect.X.Should().BeApproximately(x, 0.5, $"#{id} with {style}");
            rect.Y.Should().BeApproximately(y, 0.5, $"#{id} with {style}");
        }
    }

    [TestMethod]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transformable-element")]
    public void Transformed_non_atomic_inline_is_not_the_containing_block_for_fixed_descendants()
    {
        var root = Layout("""
            <body style="margin:0"><div style="height:50px"></div>
            <div style="margin-left:100px"><span style="transform:translateX(10px); will-change:transform">x
              <span id="f" style="position:fixed; left:5px; top:3px; width:20px; height:10px"></span></span>
            </div></body>
            """, new Size(800, 600));

        var rect = DocumentRectOf(ById(root, "f")!);
        rect.X.Should().BeApproximately(5, 0.5, "an inline box is not transformable");
        rect.Y.Should().BeApproximately(3, 0.5, "an inline box is not transformable");
    }

    [TestMethod]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#containing-block-for-all-descendants", section: "2")]
    public void Positioned_box_inside_a_transformed_box_is_the_nearer_containing_block()
    {
        // Chrome: an absolute child uses the nearer relative box (x 145); a
        // fixed child skips it for the transformed box (x 115).
        var root = Layout("""
            <body style="margin:0">
            <div style="margin-left:100px; width:200px; transform:translateX(10px)">
              <div style="position:relative; margin-left:30px; height:30px">
                <div id="f" style="position:fixed; left:5px; top:3px; width:20px; height:10px"></div>
                <div id="a" style="position:absolute; left:5px; top:3px; width:20px; height:10px"></div>
              </div>
            </div></body>
            """, new Size(800, 600));

        DocumentRectOf(ById(root, "f")!).X.Should().BeApproximately(105, 0.5, "layout leaves the 10px translation to paint");
        DocumentRectOf(ById(root, "a")!).X.Should().BeApproximately(135, 0.5);
    }

    [TestMethod]
    public void Absolutely_positioned_sibling_is_removed_from_flow_so_subsequent_sibling_stacks_normally()
    {
        // Three children: in-flow 'a' (50 tall), absolute 'pos' (should not
        // advance the cursor), in-flow 'b' (should sit at y=50, not y=100).
        var root = Layout("""
            <body><div id="parent" style="position:relative; width:400px; height:300px">
              <div id="a" style="width:100px; height:50px"></div>
              <div id="pos" style="position:absolute; top:200px; left:200px; width:50px; height:40px"></div>
              <div id="b" style="width:100px; height:50px"></div>
            </div></body>
            """, new Size(800, 600));

        var aBox = ById(root, "a")!;
        var bBox = ById(root, "b")!;
        var pos = ById(root, "pos")!;

        aBox.Frame.Y.Should().BeApproximately(0, 0.5);
        bBox.Frame.Y.Should().BeApproximately(50, 0.5); // 'pos' didn't advance the cursor.
        pos.Frame.X.Should().BeApproximately(200, 0.5);
        pos.Frame.Y.Should().BeApproximately(200, 0.5);
    }

    [TestMethod]
    public void Two_absolute_siblings_position_independently_against_the_same_containing_block()
    {
        var root = Layout("""
            <body><div id="parent" style="position:relative; width:400px; height:300px">
              <div id="a" style="position:absolute; top:10px; left:10px; width:50px; height:40px"></div>
              <div id="b" style="position:absolute; top:80px; left:120px; width:60px; height:30px"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        var b = ById(root, "b")!;
        a.Frame.X.Should().BeApproximately(10, 0.5);
        a.Frame.Y.Should().BeApproximately(10, 0.5);
        b.Frame.X.Should().BeApproximately(120, 0.5);
        b.Frame.Y.Should().BeApproximately(80, 0.5);
    }

    [TestMethod]
    public void Z_index_is_read_into_positioned_props_even_though_paint_order_unchanged()
    {
        // The point of this test is to exercise the parser path so a future
        // regression that drops z-index parsing trips a test. We don't try
        // to assert paint order here — that lands in a follow-up.
        var root = Layout("""
            <body><div id="parent" style="position:relative; width:200px; height:100px">
              <div id="a" style="position:absolute; top:0; left:0; z-index:5; width:50px; height:40px"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        var props = Starling.Layout.Position.PositionParser.Parse(a.Style);
        props.ZIndex.Should().Be(5);
        props.Kind.Should().Be(Starling.Layout.Position.PositionKind.Absolute);
    }

    [TestMethod]
    public void Position_absolute_resolves_against_padding_box_of_positioned_ancestor()
    {
        // Parent has padding:20px; the abs child's (top:0; left:0) should
        // map to the parent's padding-box top-left, i.e. inside the border
        // edge of the parent — not inside the parent's content box.
        var root = Layout("""
            <body><div id="parent" style="position:relative; padding:20px; width:200px; height:100px">
              <div id="a" style="position:absolute; top:0; left:0; width:30px; height:20px"></div>
            </div></body>
            """, new Size(800, 600));

        var parent = ById(root, "parent")!;
        var a = ById(root, "a")!;
        var parentDoc = DocumentRectOf(parent);
        var aDoc = DocumentRectOf(a);

        // Padding-box top-left coincides with the parent's frame top-left
        // here (no border). So a's doc top-left = parent's doc top-left.
        aDoc.X.Should().BeApproximately(parentDoc.X, 0.5);
        aDoc.Y.Should().BeApproximately(parentDoc.Y, 0.5);
    }

    [TestMethod]
    public void Position_absolute_height_auto_resolves_from_top_and_bottom()
    {
        // CSS 2.1 §10.6.4 — with height:auto and BOTH top and bottom specified,
        // the used height fills the gap between the insets (mirroring how width
        // derives from left+right). Regression: an inset-sized overlay (e.g. a
        // glow with `inset: ...`) collapsed to its zero content height and never
        // painted.
        var root = Layout("""
            <body><div id="parent" style="position:relative; width:400px; height:300px; padding:0">
              <div id="a" style="position:absolute; top:40px; bottom:60px; left:0; width:100px"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        a.Frame.Height.Should().BeApproximately(200, 0.5, "300 - top(40) - bottom(60)");
        a.Frame.Y.Should().BeApproximately(40, 0.5);
    }

    [SpecFact]
    [Spec("css-position-3", "https://drafts.csswg.org/css-position-3/#abspos-margins", section: "4.1")]
    public void Auto_margins_centre_a_sized_box_between_its_insets()
    {
        var root = Layout("""
            <body><div id="a" style="position:fixed; inset:0; margin:auto; width:100px; height:50px"></div></body>
            """, new Size(800, 600));

        DocumentRectOf(ById(root, "a")!).Should().Be(new Rect(350, 275, 100, 50));
    }

    [SpecFact]
    [Spec("css-position-3", "https://drafts.csswg.org/css-position-3/#abspos-margins", section: "4.1")]
    public void One_auto_margin_takes_the_slack_and_negative_slack_keeps_the_start_margin_at_zero()
    {
        var root = Layout("""
            <body>
              <div id="one" style="position:fixed; left:0; right:0; top:0; margin-left:auto; margin-right:10px; width:100px; height:10px"></div>
              <div id="wide" style="position:fixed; left:0; right:0; top:20px; margin:0 auto; width:900px; height:10px"></div>
            </body>
            """, new Size(800, 600));

        DocumentRectOf(ById(root, "one")!).X.Should().Be(690);
        DocumentRectOf(ById(root, "wide")!).X.Should().Be(0);
    }

    [SpecFact]
    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#valdef-width-fit-content", section: "3.2")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#flow-content-3", "15.3.3")]
    public void A_fit_content_box_between_insets_shrinks_to_its_contents_and_centres()
    {
        var root = Layout("""
            <body><div id="a" style="position:fixed; inset:0; margin:auto; width:fit-content; height:fit-content"><div style="width:120px; height:40px"></div></div></body>
            """, new Size(800, 600));

        DocumentRectOf(ById(root, "a")!).Should().Be(new Rect(340, 280, 120, 40));
    }

    [TestMethod]
    public void Position_absolute_explicit_height_ignores_bottom_inset()
    {
        // When height is explicit, bottom is over-constrained and ignored (the
        // box keeps its explicit height and is anchored by top).
        var root = Layout("""
            <body><div id="parent" style="position:relative; width:400px; height:300px; padding:0">
              <div id="a" style="position:absolute; top:40px; bottom:60px; left:0; width:100px; height:70px"></div>
            </div></body>
            """, new Size(800, 600));

        var a = ById(root, "a")!;
        a.Frame.Height.Should().BeApproximately(70, 0.5);
        a.Frame.Y.Should().BeApproximately(40, 0.5);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#abs-non-replaced-width", section: "10.3.7")]
    [Spec("css-display-3", "https://drafts.csswg.org/css-display-3/#transformations", section: "2.7")]
    public void Absolutely_positioned_inline_shrinks_to_fit_its_text()
    {
        var root = Layout("""
            <body style="margin:0"><div style="position:relative; width:400px; height:200px">
              <span id="ref" style="display:inline-block">Enter your email</span>
              <span id="fits" style="position:absolute; left:16px; top:50%">Enter your email</span>
              <span id="wraps" style="position:absolute; left:340px; top:0">Enter your email</span>
            </div></body>
            """, new Size(800, 600));

        var reference = ById(root, "ref")!.Frame;
        var fits = ById(root, "fits")!.Frame;
        var wraps = ById(root, "wraps")!.Frame;

        reference.Width.Should().BeInRange(61, 339, "the text is wider than the 60px left of the box at x=340");
        fits.Width.Should().BeApproximately(reference.Width, 0.5, "the max-content width fits in the containing block");
        fits.Height.Should().BeApproximately(reference.Height, 0.5, "the text stays on one line");
        wraps.Width.Should().BeLessThanOrEqualTo(60.5, "the available width is 400px - 340px");
        wraps.Height.Should().BeGreaterThan(reference.Height, "the text wraps at the available width");
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visuren.html#positioning-scheme", section: "9.3")]
    public void Positioned_box_offsets_its_text_once()
    {
        var root = Layout("""
            <body style="margin:0"><div style="position:relative; width:400px; height:200px">
              <div id="rel" style="position:relative; left:16px; top:5px">rel</div>
              <span id="abs" style="position:absolute; left:30px; top:100px">abs</span>
            </div></body>
            """, new Size(800, 600));

        foreach (var id in new[] { "rel", "abs" })
        {
            var box = ById(root, id)!;
            var text = (TextBox)FindBox(box, static b => b is TextBox)!;
            var glyphX = DocumentRectOf(text).X + text.Fragments[0].X;
            var glyphY = DocumentRectOf(text).Y + text.Fragments[0].Y;

            glyphX.Should().BeApproximately(DocumentRectOf(box).X, 0.5, $"#{id}'s text starts at its content edge");
            glyphY.Should().BeInRange(DocumentRectOf(box).Y - 0.5, DocumentRectOf(box).Y + 5, $"#{id}'s text sits on its first line");
        }
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#min-max-widths", section: "10.4")]
    public void Absolutely_positioned_width_is_clamped_by_min_and_max_width()
    {
        var root = Layout("""
            <body style="margin:0"><div style="position:relative; width:300px; height:200px">
              <div id="ref" style="position:absolute; left:10px; top:0">max-width wraps text</div>
              <div id="max" style="position:absolute; left:10px; top:40px; max-width:60px">max-width wraps text</div>
              <div id="min" style="position:absolute; left:10px; top:120px; min-width:150px">min</div>
              <div id="both" style="position:absolute; left:10px; top:160px; width:200px; max-width:80px">w</div>
            </div></body>
            """, new Size(800, 600));

        var reference = ById(root, "ref")!.Frame;
        var max = ById(root, "max")!.Frame;

        reference.Width.Should().BeGreaterThan(60);
        max.Width.Should().BeApproximately(60, 0.5);
        max.Height.Should().BeGreaterThan(reference.Height, "the text wraps at the max-width");
        ById(root, "min")!.Frame.Width.Should().BeApproximately(150, 0.5);
        ById(root, "both")!.Frame.Width.Should().BeApproximately(80, 0.5, "max-width clamps an explicit width too");
    }

    [TestMethod]
    [Spec("css-flexbox-1", "https://www.w3.org/TR/css-flexbox-1/#abspos-items", section: "4.1")]
    public void Absolutely_positioned_flex_container_lays_its_items_in_a_row()
    {
        var root = Layout("""
            <body style="margin:0"><div style="position:relative; width:300px; height:200px">
              <div id="auto" style="position:absolute; left:10px; top:5px; display:flex; gap:8px"><div id="a1">flex</div><div id="a2">row</div></div>
              <div id="sized" style="position:absolute; left:10px; top:60px; display:flex; gap:8px; width:200px"><div id="s1">flex</div><div id="s2">row</div></div>
              <span id="inline" style="position:absolute; left:10px; top:120px; display:inline-flex; gap:8px"><span id="i1">flex</span><span id="i2">row</span></span>
            </div></body>
            """, new Size(800, 600));

        foreach (var (container, first, second) in new[] { ("auto", "a1", "a2"), ("sized", "s1", "s2"), ("inline", "i1", "i2") })
        {
            var one = ById(root, first)!.Frame;
            var two = ById(root, second)!.Frame;
            two.Y.Should().BeApproximately(one.Y, 0.5, $"#{container} is a row");
            two.X.Should().BeApproximately(one.Right + 8, 0.5, $"#{container} keeps the 8px gap");
            ById(root, container)!.Frame.Height.Should().BeApproximately(one.Height, 0.5, $"#{container} is one line tall");
        }

        ById(root, "auto")!.Frame.Width.Should().BeApproximately(ById(root, "a2")!.Frame.Right, 0.5, "the row's max-content width includes the gap");
    }

    [TestMethod]
    [Spec("css-flexbox-1", "https://www.w3.org/TR/css-flexbox-1/#intrinsic-main-sizes", section: "9.9.1")]
    [Spec("css-flexbox-1", "https://www.w3.org/TR/css-flexbox-1/#intrinsic-cross-sizes", section: "9.9.2")]
    [DataRow("flex-direction:column; height:40px", "flex:1; width:20px", 20d)]
    [DataRow("flex-direction:column", "flex:0 0 50px; width:20px", 20d)]
    [DataRow("", "flex:1; width:20px", 20d)]
    [DataRow("", "flex:0 0 50px; width:20px", 50d)]
    [DataRow("", "flex:0 1 50px; width:20px", 20d)]
    [DataRow("", "flex:1 0 50px; width:20px", 50d)]
    [DataRow("", "flex:1 0 10px; width:20px", 20d)]
    [DataRow("flex-direction:column; height:40px", "flex:1; min-width:20px", 20d)]
    [DataRow("", "flex:1; min-width:20px", 20d)]
    [DataRow("", "width:50px; max-width:30px", 30d)]
    public void Absolutely_positioned_flex_container_shrinks_to_its_items_width(string container, string item, double expected)
    {
        // Chrome: a column container's width ignores flex-basis, which sizes
        // the height. In a row an item's max-content width is capped by its
        // flex base size when it cannot grow and floored by it when it cannot
        // shrink. min-width and max-width clamp the width in both.
        var root = Layout($"""
            <body style="margin:0"><div style="position:relative; width:300px; height:100px">
              <div id="c" style="position:absolute; left:0; top:0; display:flex; {container}"><div style="{item}"></div></div>
            </div></body>
            """, new Size(800, 600));

        ById(root, "c")!.Frame.Width.Should().BeApproximately(expected, 0.5);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/box.html#border-properties", section: "8.5")]
    public void Absolutely_positioned_border_adds_to_the_frame()
    {
        var root = Layout("""
            <body style="margin:0"><div style="position:relative; width:300px; height:200px">
              <div id="abs" style="position:absolute; left:10px; top:5px; width:100px; border:3px solid #036">abs border</div>
              <div id="flow" style="width:100px; border:3px solid #036">abs border</div>
            </div></body>
            """, new Size(800, 600));

        var abs = ById(root, "abs")!;
        var flow = ById(root, "flow")!;

        abs.Border.Left.Should().Be(3);
        abs.Frame.Width.Should().BeApproximately(106, 0.5);
        abs.Frame.Height.Should().BeApproximately(flow.Frame.Height, 0.5);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#abs-non-replaced-width", section: "10.3.7")]
    public void Absolutely_positioned_inline_with_auto_left_starts_at_its_place_in_the_line()
    {
        var root = Layout("""
            <body style="margin:0"><div style="position:relative; width:300px; height:200px">lead text <span id="abs" style="position:absolute; top:30px">static</span></div></body>
            """, new Size(800, 600));

        var lead = (TextBox)FindBox(root, static b => b is TextBox t && t.Text.StartsWith("lead", StringComparison.Ordinal))!;
        var leadEnd = DocumentRectOf(lead).X + lead.Fragments.Max(static f => f.X + f.Width);

        leadEnd.Should().BeGreaterThan(20);
        DocumentRectOf(ById(root, "abs")!).X.Should().BeApproximately(leadEnd, 0.5);
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/canvas.html#attr-canvas-width", section: "4.12.5")]
    public void Canvas_is_sized_by_its_width_and_height_attributes()
    {
        var root = Layout("""
            <body style="margin:0"><div style="position:relative; width:400px; height:300px">
              <canvas id="abs" style="position:absolute; left:10px; top:10px" width="50" height="30"></canvas>
              <canvas id="flow" width="50" height="30"></canvas><canvas id="default"></canvas>
            </div></body>
            """, new Size(800, 600));

        ById(root, "abs")!.Frame.Should().Be(new Rect(10, 10, 50, 30));
        ById(root, "flow")!.Frame.Should().Match<Rect>(r => r.Width == 50 && r.Height == 30);
        ById(root, "default")!.Frame.Should().Match<Rect>(r => r.Width == 300 && r.Height == 150);
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#the-input-element-as-a-text-entry-widget", section: "15.5.15")]
    public void Absolutely_positioned_text_input_keeps_its_size_attribute_width()
    {
        var root = Layout("""
            <body style="margin:0"><div style="position:relative; width:400px; height:300px">
              <input id="flow" value="input"><input id="abs" style="position:absolute; left:10px; top:40px" value="input">
            </div></body>
            """, new Size(800, 600));

        var flow = ById(root, "flow")!.Frame;
        var abs = ById(root, "abs")!.Frame;

        flow.Width.Should().BeGreaterThan(100, "an input is 20 columns wide by default");
        abs.Width.Should().BeApproximately(flow.Width, 0.5);
        abs.Height.Should().BeApproximately(flow.Height, 0.5);
    }

    // ----- helpers ------------------------------------------------------

    private static Box.Box? ById(Box.Box root, string id)
        => FindBox(root, b => b.Element?.GetAttribute("id") == id);

    private static Box.Box? FindBox(Box.Box root, Func<Box.Box, bool> pred)
    {
        if (pred(root))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var hit = FindBox(child, pred);
            if (hit is not null)
            {
                return hit;
            }
        }
        return null;
    }

    /// <summary>
    /// Resolve a box's <em>border-box</em> rect to document-space by walking
    /// up the box tree and summing each ancestor's content-box origin.
    /// Each box's <c>Frame</c> is in its parent's content-box
    /// coordinate space, so the content-box origin of a parent in document
    /// space is its own border-box origin + border-left + padding-left (and
    /// similarly for the y-axis).
    /// </summary>
    private static Rect DocumentRectOf(Box.Box box)
    {
        double x = box.Frame.X;
        double y = box.Frame.Y;
        var cur = box.Parent;
        while (cur is not null)
        {
            x += cur.Frame.X + cur.Border.Left + cur.Padding.Left;
            y += cur.Frame.Y + cur.Border.Top + cur.Padding.Top;
            cur = cur.Parent;
        }
        return new Rect(x, y, box.Frame.Width, box.Frame.Height);
    }
}
