using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Spec;
using Starling.Css.PropertiesValues;
using LayoutBox = Starling.Layout.Box.Box;

namespace Starling.Engine.Tests;

/// <summary>
/// Regression coverage for the inter-word whitespace rendering bug: clicks
/// on the gap between two words inside a link must still resolve to the
/// anchor, and the selection painter must receive fragments that cover the
/// gaps so the highlight does not appear striped.
/// </summary>
[TestClass]
public sealed class BoxHitTesterTests
{
    private static BlockBox Layout(string html, Size viewport)
        => new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(HtmlParser.Parse(html), viewport);

    [TestMethod]
    [Spec("css-multicol-1", "https://www.w3.org/TR/css-multicol-1/#column-gaps")]
    public void Hit_testing_follows_column_fragments_across_the_gap()
    {
        var root = Layout("""
            <body style="margin:0">
              <div id="columns" style="columns:2;column-gap:20px;width:120px;height:50px">
                <div id="item" style="display:grid;height:100px"></div>
              </div>
            </body>
            """, new Size(200, 200));

        string? Hit(double x) => BoxHitTester.HitTest(root, x, 25, 0, 0, null).Box?.Element?.GetAttribute("id");

        Hit(25).Should().Be("item");
        Hit(95).Should().Be("item");
        Hit(60).Should().Be("columns");
    }

    [TestMethod]
    [Spec("css-break-3", "https://www.w3.org/TR/css-break-3/#fragmentation-model")]
    public void Vertical_columns_place_block_children_in_their_parent_continuations()
    {
        var root = Layout("""
            <body style="margin:0">
              <div id="columns" style="writing-mode:vertical-rl;columns:3;column-fill:auto;column-gap:0;width:60px;height:90px">
                <div style="width:150px;overflow:clip">
                  <div id="first" style="width:60px"></div>
                  <div id="second" style="width:60px"></div>
                  <div id="third" style="width:30px"></div>
                  <div id="overflow" style="width:30px"></div>
                </div>
              </div>
            </body>
            """, new Size(200, 200));

        string? Hit(double x, double y) => BoxHitTester.HitTest(root, x, y, 0, 0, null).Box?.Element?.GetAttribute("id");

        Hit(45, 15).Should().Be("first");
        Hit(45, 45).Should().Be("second");
        Hit(45, 75).Should().Be("third");
        Hit(15, 75).Should().Be("columns");
    }

    [TestMethod]
    [DataRow("li { position: relative; margin-top: -6px; background: #eee } li:nth-child(odd) { z-index: 1 }")]
    [DataRow("ul { position: relative; z-index: 0 } li:nth-child(3n) { position: relative; z-index: -1; margin: -4px 0 }")]
    [DataRow("ul { border-radius: 30px; overflow: hidden; height: 150px }")]
    [DataRow("ul { height: 120px; overflow: auto } li:nth-child(2) { pointer-events: none }")]
    [DataRow("li:nth-child(2n) { transform: rotate(3deg) translateX(10px) } li:nth-child(5) { visibility: hidden }")]
    [DataRow("li:nth-child(4) { position: fixed; top: 100px; left: 120px } li:nth-child(6) { position: sticky; top: 0 }")]
    [DataRow("li:nth-child(3) { clip-path: circle(20px) } li:nth-child(7) { float: right; width: 60px }")]
    public void An_indexed_hit_test_finds_the_box_a_fresh_one_finds(string rule)
    {
        var html = new System.Text.StringBuilder("<!doctype html><style>body { margin: 0; font: 16px/20px sans-serif } ul { margin: 0; padding: 8px }")
            .Append(rule).Append("</style><dialog open style='position: absolute; top: 200px'>top</dialog><ul>");
        for (var i = 0; i < 14; i++)
        {
            html.Append("<li>item number ").Append(i).Append(" <span>tail</span></li>");
        }

        var root = Layout(html.Append("</ul>").ToString(), new Size(300, 300));
        var index = new BoxHitTester.HitIndex();
        index.KeyTo(root);
        for (var y = 0.5; y < 300; y += 7)
        {
            for (var x = 0.5; x < 300; x += 13)
            {
                var fresh = BoxHitTester.HitTest(root, x, y, 0, 0, null, null, static box => box.Style, index: null);
                var indexed = BoxHitTester.HitTest(root, x, y, 0, 0, null, null, static box => box.Style, index);
                indexed.Box.Should().BeSameAs(fresh.Box, $"the point ({x}, {y}) hits the same box");
            }
        }
    }

    /// <summary>
    /// The inline formatter emits a fragment for the space between two
    /// words on the same line; this is the precondition the hit-tester and
    /// selection painter rely on.
    /// </summary>
    [TestMethod]
    public void Inter_word_space_is_emitted_as_a_text_fragment()
    {
        var root = Layout("<body><p>hello world</p></body>", new Size(800, 600));
        var fragments = FlattenTextBoxes(root).SelectMany(tb => tb.Fragments).ToList();

        fragments.Select(f => f.Text).Should().Contain(" ");
        var space = fragments.First(f => f.Text == " ");
        space.Width.Should().BeGreaterThan(0, "the space fragment must have a positive advance");
    }

    [TestMethod]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#containing-block-for-all-descendants", section: "2")]
    public void Fixed_box_inside_a_transformed_box_is_hit_where_it_scrolled_to()
    {
        // The transformed box is the fixed box's containing block, so with the
        // page scrolled by 1000 the fixed box is still at page-Y 1100.
        var root = Layout("""
            <body style="margin:0">
              <div style="height:1100px"></div>
              <div style="transform:translateX(0);height:100px"><div id="bar" style="position:fixed;top:0;left:0;width:800px;height:50px"></div></div>
              <div style="height:3000px"></div>
            </body>
            """, new Size(800, 600));

        var hit = BoxHitTester.HitTest(root, 400, 1120, viewportX: 0, viewportY: 1000, scrollOffsets: null);

        hit.Box?.Element?.GetAttribute("id").Should().Be("bar");
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/zindex.html", section: "E.2")]
    public void Point_hits_the_box_that_paints_on_top_across_stacking_levels()
    {
        // The z-index 5 box sits in a non-positioned wrapper, so it joins the
        // root stacking context and paints above the later z-index 1 sibling.
        var root = Layout("""
            <body style="margin:0">
              <div><div id="top" style="position:relative;z-index:5;height:50px"></div></div>
              <div id="under" style="position:relative;z-index:1;margin-top:-50px;height:50px"></div>
            </body>
            """, new Size(800, 600));

        var hit = BoxHitTester.HitTest(root, 25, 25);

        hit.Box?.Element?.GetAttribute("id").Should().Be("top");
    }

    [TestMethod]
    public void CollectFragments_includes_inter_word_whitespace()
    {
        var root = Layout("<body><p>hello world</p></body>", new Size(800, 600));
        var placed = BoxHitTester.CollectFragments(root);

        placed.Should().Contain(f => f.Text == "hello");
        placed.Should().Contain(f => f.Text == "world");
        placed.Should().Contain(f => f.Text == " ",
            "the selection painter needs the space fragment so its highlight rectangle is contiguous between words");
    }

    [TestMethod]
    public void CollectFragments_emits_space_fragment_between_neighbouring_words()
    {
        // Wide viewport keeps "hello world" on a single line; the gap
        // between the two word fragments must be filled by a third
        // whitespace fragment, not left as bare canvas.
        var root = Layout("<body><p>hello world</p></body>", new Size(800, 600));
        var all = BoxHitTester.CollectFragments(root);
        var hello = all.First(f => f.Text == "hello");
        var world = all.First(f => f.Text == "world");
        var space = all.First(f => f.Text == " " && f.Y == hello.Y);

        // The space fragment should sit between the two word fragments
        // with no gap on either side (within a small fp tolerance).
        space.X.Should().BeApproximately(hello.X + hello.Width, 0.5);
        (space.X + space.Width).Should().BeApproximately(world.X, 0.5);
    }

    [TestMethod]
    public void HitTest_inside_word_inside_link_returns_anchor()
    {
        // Baseline: clicking on a word of a link has always worked. Asserts
        // the hit-test wiring (the test scaffolding) is correct before we
        // start probing the inter-word gap.
        var root = Layout("<body><a href=\"https://example.org\">hello world</a></body>", new Size(800, 600));
        var placed = BoxHitTester.CollectFragments(root);
        var hello = placed.First(f => f.Text == "hello");

        var hit = BoxHitTester.HitTest(root, hello.X + (hello.Width / 2), hello.Y + (hello.Height / 2));

        hit.IsHit.Should().BeTrue();
        hit.LinkAnchor.Should().NotBeNull();
        hit.LinkAnchor!.LocalName.Should().Be("a");
    }

    [TestMethod]
    public void HitTest_on_inter_word_space_inside_link_returns_anchor()
    {
        // Regression: previously the hit-tester skipped whitespace
        // fragments, so the gap between "hello" and "world" inside an
        // <a> reported no hit and the click missed the link.
        var root = Layout("<body><a href=\"https://example.org\">hello world</a></body>", new Size(800, 600));
        var placed = BoxHitTester.CollectFragments(root);
        var space = placed.First(f => f.Text == " ");

        var hit = BoxHitTester.HitTest(root, space.X + (space.Width / 2), space.Y + (space.Height / 2));

        hit.IsHit.Should().BeTrue("a click inside the link should hit even on the inter-word gap");
        hit.LinkAnchor.Should().NotBeNull();
        hit.LinkAnchor!.LocalName.Should().Be("a");
    }

    [TestMethod]
    public void ResolveCursor_on_inter_word_space_inside_link_is_pointer()
    {
        // Regression: with the whitespace skip in place, hovering the gap
        // produced no hit and the cursor fell back to default — visually
        // the cursor flickered to an arrow between every word of a link.
        var root = Layout("<body><a href=\"https://example.org\">hello world</a></body>", new Size(800, 600));
        var placed = BoxHitTester.CollectFragments(root);
        var space = placed.First(f => f.Text == " ");

        var hit = BoxHitTester.HitTest(root, space.X + (space.Width / 2), space.Y + (space.Height / 2));

        BoxHitTester.ResolveCursor(hit).Should().Be(PageCursor.Pointer);
    }

    [TestMethod]
    public void HitTest_on_inter_word_space_outside_link_still_hits_text()
    {
        // Outside a link, clicking the gap should still register as a
        // text-content hit (so the I-beam cursor and drag-select origin
        // work uniformly across the line).
        var root = Layout("<body><p>hello world</p></body>", new Size(800, 600));
        var placed = BoxHitTester.CollectFragments(root);
        var space = placed.First(f => f.Text == " ");

        var hit = BoxHitTester.HitTest(root, space.X + (space.Width / 2), space.Y + (space.Height / 2));

        hit.IsHit.Should().BeTrue();
        hit.LinkAnchor.Should().BeNull();
        BoxHitTester.ResolveCursor(hit).Should().Be(PageCursor.Text);
    }

    [TestMethod]
    [DataRow("url(x.cur), crosshair", PageCursor.Crosshair)]
    [DataRow("url(x.cur) 2 2, crosshair", PageCursor.Crosshair)]
    [DataRow("url(a.cur), url(b.cur) 1 1, zoom-in", PageCursor.ZoomIn)]
    [DataRow("url(x.cur) crosshair", PageCursor.Default)]
    [DataRow("none", PageCursor.None)]
    [DataRow("NWSE-RESIZE", PageCursor.NwseResize)]
    [Spec("css-ui-4", "https://www.w3.org/TR/css-ui-4/#cursor", section: "5.1.1")]
    public void ResolveCursor_takes_the_keyword_that_ends_an_image_cursor_list(string cursor, PageCursor expected)
    {
        var root = Layout($"<body style=\"margin:0\"><div style=\"width:50px;height:50px;cursor:{cursor}\"></div></body>",
            new Size(200, 200));

        BoxHitTester.ResolveCursor(BoxHitTester.HitTest(root, 10, 10)).Should().Be(expected);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visufx.html#visibility", section: "11.2")]
    public void Point_over_a_hidden_overlay_hits_the_box_painted_under_it()
    {
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div id="target" style="position:absolute;left:0;top:0;width:200px;height:40px"></div>
              <div id="overlay" style="position:absolute;left:0;top:0;width:300px;height:60px;visibility:hidden;z-index:5"></div>
            </body>
            """, new Size(800, 600));

        var hit = BoxHitTester.HitTest(root, 50, 20);

        Target(hit).Should().Be("target");
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visufx.html#visibility", section: "11.2")]
    public void Visible_child_of_a_hidden_box_is_still_hit()
    {
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div style="position:absolute;left:0;top:0;width:300px;height:60px;visibility:hidden;z-index:5">
                <div id="shown" style="visibility:visible;width:100px;height:30px"></div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 50, 15)).Should().Be("shown");
        Target(BoxHitTester.HitTest(root, 200, 45)).Should().Be("body");
    }

    [TestMethod]
    [Spec("css-ui-4", "https://www.w3.org/TR/css-ui-4/#pointer-events-control")]
    public void Point_over_a_pointer_events_none_overlay_hits_the_link_under_it()
    {
        var root = Layout("""
            <body style="margin:0;height:600px">
              <a id="link" href="#x" style="position:absolute;left:0;top:0;width:200px;height:40px">L</a>
              <div id="overlay" style="position:absolute;left:0;top:0;width:300px;height:60px;pointer-events:none;z-index:5"></div>
            </body>
            """, new Size(800, 600));

        var hit = BoxHitTester.HitTest(root, 50, 20);

        (hit.LinkAnchor?.GetAttribute("id")).Should().Be("link");
    }

    [TestMethod]
    [Spec("css-ui-4", "https://www.w3.org/TR/css-ui-4/#pointer-events-control")]
    public void Pointer_events_auto_child_of_a_pointer_events_none_box_is_still_hit()
    {
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div style="position:absolute;left:0;top:0;width:300px;height:60px;pointer-events:none;z-index:5">
                <div id="opted-in" style="pointer-events:auto;width:100px;height:30px"></div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 50, 15)).Should().Be("opted-in");
        Target(BoxHitTester.HitTest(root, 200, 45)).Should().Be("body");
    }

    [TestMethod]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transform-rendering")]
    public void Translated_box_is_hit_where_it_paints_not_where_it_was_laid_out()
    {
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div id="moved" style="position:absolute;left:0;top:100px;width:100px;height:40px;transform:translateX(300px)">
                <div id="inner" style="width:50px;height:20px"></div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 380, 130)).Should().Be("moved");
        Target(BoxHitTester.HitTest(root, 320, 110)).Should().Be("inner");
        Target(BoxHitTester.HitTest(root, 50, 120)).Should().Be("body");
    }

    [TestMethod]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transform-rendering")]
    public void Scaled_box_is_hit_around_its_transform_origin()
    {
        // scale(2) about the default 50% 50% origin grows the 100x100 box at
        // (100,100) to cover (50,50)-(250,250).
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div id="scaled" style="position:absolute;left:100px;top:100px;width:100px;height:100px;transform:scale(2)"></div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 60, 60)).Should().Be("scaled");
        Target(BoxHitTester.HitTest(root, 240, 240)).Should().Be("scaled");
        Target(BoxHitTester.HitTest(root, 40, 40)).Should().Be("body");
    }

    [TestMethod]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transform-origin-property")]
    public void Scaled_box_is_hit_around_a_corner_transform_origin()
    {
        // scale(2) about the top-left corner grows the 100x100 box at
        // (100,100) to cover (100,100)-(300,300).
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div id="scaled" style="position:absolute;left:100px;top:100px;width:100px;height:100px;transform:scale(2);transform-origin:left top"></div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 290, 290)).Should().Be("scaled");
        Target(BoxHitTester.HitTest(root, 90, 150)).Should().Be("body");
    }

    [TestMethod]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#perspective-property")]
    public void Perspective_box_is_hit_where_its_trapezoid_paints()
    {
        // The 100x100 box at 50..150 tilts to a trapezoid with a top edge near
        // y 70 and x 57.5..142.5, and a bottom edge near y 143 and x 39..161.
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div id="stage" style="display:flow-root;width:200px;height:200px;perspective:200px">
                <div id="tilted" style="margin:50px;width:100px;height:100px;transform:rotateX(45deg)"></div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 45, 138)).Should().Be("tilted");
        Target(BoxHitTester.HitTest(root, 54, 74)).Should().Be("stage");
        Target(BoxHitTester.HitTest(root, 100, 147)).Should().Be("stage");
    }

    [TestMethod]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#3d-rendering-contexts")]
    public void Point_over_a_3d_context_hits_the_nearest_plane()
    {
        // A cube turned 30deg: the front face covers x 78..172 in front of
        // the back face (x 35..116) and the right face (x 116..172), and the
        // left face covers x 35..78. The back face comes last in tree order.
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div style="position:relative;width:200px;height:200px;perspective:400px">
                <div id="cube" style="position:absolute;left:50px;top:50px;width:100px;height:100px;transform-style:preserve-3d;transform:rotateY(30deg)">
                  <div id="left" style="position:absolute;inset:0;transform:rotateY(-90deg) translateZ(50px)"></div>
                  <div id="front" style="position:absolute;inset:0;transform:translateZ(50px)"></div>
                  <div id="right" style="position:absolute;inset:0;transform:rotateY(90deg) translateZ(50px)"></div>
                  <div id="back" style="position:absolute;inset:0;transform:rotateY(180deg) translateZ(50px)"></div>
                </div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 100, 100)).Should().Be("front");
        Target(BoxHitTester.HitTest(root, 150, 100)).Should().Be("front");
        Target(BoxHitTester.HitTest(root, 55, 100)).Should().Be("left");
    }

    [TestMethod]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#3d-rendering-contexts")]
    public void Coplanar_planes_are_hit_in_painting_order()
    {
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div style="position:relative;width:200px;height:200px;transform-style:preserve-3d">
                <div style="position:absolute;inset:0;transform-style:preserve-3d;transform:translateZ(0)">
                  <div id="grandchild" style="position:absolute;left:50px;top:50px;width:100px;height:100px;transform:translateZ(0)"></div>
                </div>
                <div id="later" style="position:absolute;left:50px;top:50px;width:100px;height:100px;transform:translateZ(0)"></div>
                <div style="position:absolute;left:0;top:180px;width:20px;height:20px;transform:rotateX(30deg)"></div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 100, 100)).Should().Be("later");
    }

    [TestMethod]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-clip-edge")]
    [DataRow("hidden")]
    [DataRow("auto")]
    public void Clipping_overflow_leaves_the_border_to_the_box(string overflow)
    {
        var root = Layout($$"""
            <body style="margin:0;height:600px">
              <div id="box" style="position:absolute;left:50px;top:50px;width:100px;height:100px;border:10px solid #000;overflow:{{overflow}}">
                <div id="child" style="margin-left:-60px;width:240px;height:50px"></div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 155, 70)).Should().Be("child");
        Target(BoxHitTester.HitTest(root, 165, 70)).Should().Be("box");
    }

    [TestMethod]
    [Spec("css-overflow-4", "https://drafts.csswg.org/css-overflow-4/#overflow-clip-margin")]
    [DataRow("overflow-clip-margin:20px", 165, 175)]
    [DataRow("border:10px solid #000", 155, 165)]
    public void Overflow_clip_is_hit_up_to_its_clip_edge(string style, int inside, int outside)
    {
        var root = Layout($$"""
            <body style="margin:0;height:600px">
              <div id="clip" style="position:absolute;left:50px;top:50px;width:100px;height:100px;overflow:clip;{{style}}">
                <div id="child" style="margin-left:-60px;width:220px;height:50px"></div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, inside, 70)).Should().Be("child");
        Target(BoxHitTester.HitTest(root, outside, 70)).Should().NotBe("child");
    }

    [TestMethod]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-clip")]
    public void Overflow_clip_in_a_3d_context_is_not_hit_outside_its_clip_edge()
    {
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div id="stage" style="position:absolute;left:50px;top:50px;width:100px;height:100px;transform-style:preserve-3d;overflow:clip">
                <div id="turned" style="position:absolute;inset:0;transform:translateX(80px) rotateY(20deg)"></div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 140, 100)).Should().Be("turned");
        Target(BoxHitTester.HitTest(root, 170, 100)).Should().NotBe("turned");
    }

    [TestMethod]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#backface-visibility-property")]
    [DataRow("rotateY(0deg)", "front")]
    [DataRow("rotateY(180deg)", "back")]
    public void Card_flip_is_hit_on_the_face_turned_to_the_viewer(string turn, string face)
    {
        var root = Layout($$"""
            <body style="margin:0;height:600px">
              <div style="position:relative;width:200px;height:200px;perspective:600px">
                <div style="position:absolute;left:50px;top:50px;width:100px;height:100px;transform-style:preserve-3d;transform:{{turn}}">
                  <div id="front" style="position:absolute;inset:0;backface-visibility:hidden"></div>
                  <div id="back" style="position:absolute;inset:0;backface-visibility:hidden;transform:rotateY(180deg)"></div>
                </div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 100, 100)).Should().Be(face);
    }

    [TestMethod]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transformable-element")]
    public void Transformed_non_atomic_inline_is_hit_in_place()
    {
        var root = Layout("""
            <body style="margin:0;height:600px;font-size:20px;line-height:20px">
              <div><span id="inline" style="transform:translateX(100px)">XX</span></div>
              <div><span id="block" style="display:inline-block;width:20px;height:20px;transform:translateX(100px)"></span></div>
            </body>
            """, new Size(800, 600));

        BoxHitTester.HitTest(root, 5, 10).Box?.Parent?.Element?.Id.Should().Be("inline", "an inline box is not transformable");
        Target(BoxHitTester.HitTest(root, 110, 30)).Should().Be("block", "an inline-block is transformable");
    }

    [TestMethod]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#backface-visibility-property")]
    public void Hidden_back_face_is_not_hit()
    {
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div id="back" style="position:absolute;left:0;top:0;width:200px;height:200px;transform:rotateY(180deg);backface-visibility:hidden"></div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 100, 100)).Should().Be("body");
    }

    [TestMethod]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transform-function-lists")]
    public void Box_with_a_non_invertible_transform_is_not_hit()
    {
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div id="flat" style="position:absolute;left:0;top:0;width:200px;height:200px;transform:scale(0)"></div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 100, 100)).Should().Be("body");
    }

    [TestMethod]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-properties")]
    public void Point_outside_an_overflow_hidden_box_does_not_hit_its_clipped_child()
    {
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div id="under" style="position:absolute;left:300px;top:0;width:100px;height:40px"></div>
              <div id="clip" style="position:absolute;left:0;top:0;width:150px;height:40px;overflow:hidden;z-index:1">
                <div id="wide" style="width:600px;height:40px"></div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 350, 20)).Should().Be("under");
        Target(BoxHitTester.HitTest(root, 100, 20)).Should().Be("wide");
    }

    [TestMethod]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-properties")]
    public void Point_outside_an_overflow_hidden_ancestor_does_not_hit_its_positioned_descendant()
    {
        // The positioned child joins the root stacking context, but the
        // painter still crops it to the non-context ancestor that clips.
        var root = Layout("""
            <body style="margin:0;height:600px">
              <div id="under" style="position:absolute;left:300px;top:0;width:100px;height:40px"></div>
              <div style="width:150px;height:40px;overflow:hidden">
                <div id="wide" style="position:relative;z-index:2;width:600px;height:40px"></div>
              </div>
            </body>
            """, new Size(800, 600));

        Target(BoxHitTester.HitTest(root, 350, 20)).Should().Be("under");
        Target(BoxHitTester.HitTest(root, 100, 20)).Should().Be("wide");
    }

    [TestMethod]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#scrollport")]
    [DataRow("auto")]
    [DataRow("hidden")]
    public void Child_scrolled_out_of_the_scrollport_is_not_hit(string overflow)
    {
        var root = Layout($"""
            <body style="margin:0;height:600px">
              <div id="above" style="height:50px"></div>
              <div id="scroller" style="width:200px;height:100px;overflow:{overflow}">
                <div id="s0" style="height:40px"></div><div id="s1" style="height:40px"></div>
                <div id="s2" style="height:40px"></div><div id="s3" style="height:40px"></div>
                <div id="s4" style="height:40px"></div><div id="s5" style="height:40px"></div>
              </div>
            </body>
            """, new Size(800, 600));

        (double X, double Y) Offsets(Starling.Dom.Element el) => el.GetAttribute("id") == "scroller" ? (0, 120) : (0, 0);

        Target(BoxHitTester.HitTest(root, 20, 30, 0, 0, Offsets)).Should().Be("above");
        Target(BoxHitTester.HitTest(root, 20, 60, 0, 0, Offsets)).Should().Be("s3");
    }

    /// <summary>The hit element's id, or its tag name when it has none.</summary>
    private static string? Target(BoxHitTester.HitResult hit)
        => hit.Box?.Element is { } element
            ? element.GetAttribute("id") is { Length: > 0 } id ? id : element.LocalName
            : null;

    private static IEnumerable<TextBox> FlattenTextBoxes(LayoutBox box)
    {
        if (box is TextBox tb) { yield return tb; yield break; }
        foreach (var child in box.Children)
        {
            foreach (var inner in FlattenTextBoxes(child))
            {
                yield return inner;
            }
        }
    }
}
