using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Html;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Layout.Box;
using Starling.Layout.Tree;
using Starling.Spec;
using Starling.Css.PropertiesValues;
namespace Starling.Layout.Tests;

/// <summary>
/// CSS 2.1 §9.5 float / clear. McMaster.com's category grid is float-based
/// (no flex, no grid), so float support is the largest missing piece for that
/// page. These tests cover left/right floats, line wrap, clear, and the nested
/// float pattern McMaster uses (an inline-floated &lt;ul&gt; whose children are
/// also floats).
/// </summary>
[TestClass]
public sealed class FloatLayoutTests
{
    private static LayoutEngine NewEngine() => new(new StyleEngine(new CustomPropertyRegistry()));

    private static BlockBox Layout(string html, Size viewport)
        => NewEngine().LayoutDocument(HtmlParser.Parse(html), viewport);

    [TestMethod]
    [DataRow(20, 0, DisplayName = "Zero height at the line top")]
    [DataRow(30, 100, DisplayName = "Zero height inside the line")]
    [DataRow(40, 10, DisplayName = "Zero height at the line bottom")]
    public void Cleared_zero_height_float_wraps_only_a_line_that_straddles_it(int clearTo, int secondLineX)
    {
        var root = Layout($$"""
            <body style="margin:0"><div style="width:500px;line-height:20px">
              <div style="float:left;width:10px;height:{{clearTo}}px"></div>
              <div style="clear:left;float:left;width:100px;height:0"></div>
              <span style="display:inline-block;vertical-align:bottom;width:300px;height:20px"></span>
              <span id="second" style="display:inline-block;vertical-align:bottom;width:300px;height:20px"></span>
            </div></body>
            """, new Size(600, 400));
        FindById(root, "second")!.Frame.Should().Be(new Rect(secondLineX, 20, 300, 20));
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#float-width", section: "10.3.5")]
    public void Floating_root_shrinks_and_aligns_to_the_viewport()
    {
        var root = Layout("""
            <html style="float:right"><body style="margin:0"><div style="width:120px;height:15px"></div></body></html>
            """, new Size(800, 600));
        root.Frame.Should().Be(new Rect(680, 0, 120, 15));
    }

    [TestMethod]
    public void Two_left_floats_sit_side_by_side_on_the_same_line()
    {
        // body has 8px UA margin → body content origin (8, 8). Two 60px floats
        // both pinned to the left edge: first at x=8, second at x=8+60=68.
        var root = Layout("""
            <body style="margin:0">
              <div id="a" style="float:left; width:60px; height:40px"></div>
              <div id="b" style="float:left; width:60px; height:40px"></div>
            </body>
            """, new Size(800, 600));

        var a = FindById(root, "a")!;
        var b = FindById(root, "b")!;

        // Both floats sit on the same horizontal band — same y, advancing x.
        a.Frame.Y.Should().BeApproximately(b.Frame.Y, 0.5);
        b.Frame.X.Should().BeApproximately(a.Frame.X + 60, 0.5);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#float-width", section: "10.3.5")]
    [DataRow("", "<div style='width:50px; height:5px'></div>", 400d, 50d)]
    [DataRow("padding:3px", "<div style='width:14px; height:5px'></div>", 400d, 20d)]
    [DataRow("min-width:120px", "<div style='width:10px; height:5px'></div>", 400d, 120d)]
    [DataRow("", "<div style='width:50px; height:5px'></div><div style='width:90px; height:5px'></div>", 60d, 90d)]
    [DataRow("", "<div style='display:inline-block; width:40px; height:5px'></div> <div style='display:inline-block; width:40px; height:5px'></div>", 60d, 60d)]
    [DataRow("display:flex", "<div style='flex:1'><div style='width:30px; height:10px'></div></div>", 400d, 30d)]
    [DataRow("display:grid", "<div style='width:30px; height:10px'></div>", 400d, 30d)]
    public void Auto_width_float_shrinks_to_fit(string floatStyle, string content, double containerWidth, double expected)
    {
        // Chrome: an auto-width float is as wide as its content, capped by
        // the containing block but not below its min-content width.
        var root = Layout($$"""
            <body style="margin:0"><div style="width:{{containerWidth}}px">
              <div id="f" style="float:left; {{floatStyle}}">{{content}}</div>
            </div></body>
            """, new Size(800, 600));

        FindById(root, "f")!.Frame.Width.Should().BeApproximately(expected, 0.5);
    }

    [TestMethod]
    public void Right_floats_pin_to_right_edge()
    {
        // 200px container, two 50px floats on the right: rightmost at the edge,
        // second one immediately to its left.
        var root = Layout("""
            <body style="margin:0">
              <div style="width:200px">
                <div id="a" style="float:right; width:50px; height:30px"></div>
                <div id="b" style="float:right; width:50px; height:30px"></div>
              </div>
            </body>
            """, new Size(400, 600));

        var a = FindById(root, "a")!;
        var b = FindById(root, "b")!;

        // The first-in-source float (#a) sits at the rightmost slot, #b to its
        // left (CSS 2.1 §9.5.1 rule 6: right floats stack right-to-left).
        a.Frame.X.Should().BeApproximately(150, 0.5); // 200 - 50
        b.Frame.X.Should().BeApproximately(100, 0.5); // 200 - 100
    }

    [TestMethod]
    public void Floats_wrap_to_a_new_line_when_they_overflow_the_container()
    {
        // 200px container, three 80px floats: two fit on line one (160px),
        // the third drops to a new line.
        var root = Layout("""
            <body style="margin:0">
              <div style="width:200px">
                <div id="a" style="float:left; width:80px; height:30px"></div>
                <div id="b" style="float:left; width:80px; height:30px"></div>
                <div id="c" style="float:left; width:80px; height:30px"></div>
              </div>
            </body>
            """, new Size(400, 600));

        var a = FindById(root, "a")!;
        var b = FindById(root, "b")!;
        var c = FindById(root, "c")!;

        a.Frame.Y.Should().BeApproximately(b.Frame.Y, 0.5);
        c.Frame.Y.Should().BeGreaterThan(a.Frame.Y);
        c.Frame.X.Should().BeApproximately(a.Frame.X, 0.5);
    }

    [TestMethod]
    public void Clear_left_pushes_following_block_below_active_left_float()
    {
        // 200px tall float; the next block has clear:left so it must drop
        // below the float's bottom.
        var root = Layout("""
            <body style="margin:0">
              <div id="f" style="float:left; width:60px; height:200px"></div>
              <div id="next" style="clear:left; width:100px; height:40px"></div>
            </body>
            """, new Size(400, 600));

        var f = FindById(root, "f")!;
        var next = FindById(root, "next")!;

        next.Frame.Y.Should().BeGreaterThanOrEqualTo(f.Frame.Y + f.Frame.Height - 0.5);
    }

    [TestMethod]
    public void Block_without_clear_flows_alongside_an_active_float()
    {
        // No clear → the next block's top edge should align with the float's
        // top, not be pushed below it (the float reserves a column on the left
        // but does not push subsequent in-flow blocks downward).
        var root = Layout("""
            <body style="margin:0">
              <div id="f" style="float:left; width:60px; height:200px"></div>
              <div id="next" style="height:40px"></div>
            </body>
            """, new Size(400, 600));

        var f = FindById(root, "f")!;
        var next = FindById(root, "next")!;
        next.Frame.Y.Should().BeApproximately(f.Frame.Y, 0.5);
    }

    [TestMethod]
    public void Mcmaster_style_nested_float_grid_lays_out_two_columns_then_wraps()
    {
        // Approximates .subcat ul/li from mcmaster.com: an outer float:left
        // container with width=144 (room for 2 × 72px tiles) holds float:left
        // 72×114 tiles. Three tiles → two on row one, one on row two.
        var root = Layout("""
            <body style="margin:0">
              <div id="ul" style="float:left; width:144px">
                <div id="t1" style="float:left; width:72px; height:114px"></div>
                <div id="t2" style="float:left; width:72px; height:114px"></div>
                <div id="t3" style="float:left; width:72px; height:114px"></div>
              </div>
            </body>
            """, new Size(800, 600));

        var t1 = FindById(root, "t1")!;
        var t2 = FindById(root, "t2")!;
        var t3 = FindById(root, "t3")!;

        t1.Frame.Y.Should().BeApproximately(t2.Frame.Y, 0.5);
        t2.Frame.X.Should().BeApproximately(t1.Frame.X + 72, 0.5);
        t3.Frame.Y.Should().BeApproximately(t1.Frame.Y + 114, 0.5);
        t3.Frame.X.Should().BeApproximately(t1.Frame.X, 0.5);
    }

    // The default test measurer gives 'a', 'b' and 'c' 8.32px and a space
    // 4.48px at 16px, so "aaaa aaaa" is 71.04px wide.
    private const string Text = "font:16px/20px Arial";

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#floats", section: "9.5")]
    [DataRow("float:left;width:100px;height:30px", "", 100d, 100d, 40d)]
    [DataRow("float:right;width:100px;height:30px", "", 0d, 0d, 40d)]
    [DataRow("float:left;width:100px;height:50px", "<br>aaaa<br>aaaa<br>aaaa", 100d, 0d, 100d)]
    [DataRow("float:left;width:200px;height:30px", "", 0d, 75.52d, 50d)]
    public void Line_boxes_beside_a_float_are_shortened(string floatStyle, string more, double firstX, double lastX, double height)
    {
        // Chrome: in a 200px block, three "aaaa" words fit one line (108.8px);
        // beside a 100px float only two fit, and a line that is still beside
        // the float starts after it. A float as wide as the block leaves no
        // room, so the lines move below it.
        var root = Layout($"""
            <body style="margin:0;{Text}"><div style="width:200px">
              <div style="{floatStyle}"></div><p id="p" style="margin:0">aaaa aaaa aaaa{more}</p>
            </div></body>
            """, new Size(800, 600));

        var p = FindById(root, "p")!;
        var fragments = Words(p);
        fragments[0].X.Should().BeApproximately(firstX, 0.01, "the first line starts beside a left float");
        fragments[^1].X.Should().BeApproximately(lastX, 0.01, "a line below the float starts at the block's edge");
        p.Frame.Height.Should().BeApproximately(height, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#floats", section: "9.5")]
    public void Lines_fit_between_a_left_and_a_right_float()
    {
        var root = Layout($"""
            <body style="margin:0;{Text}"><div style="width:200px">
              <div style="float:left;width:50px;height:50px"></div><div id="r" style="float:right;width:60px;height:50px"></div>
              <p id="p" style="margin:0">aaaa aaaa aaaa</p><p id="q" style="margin:0;text-align:right">aaaa</p>
            </div></body>
            """, new Size(800, 600));

        // The 90px between the floats holds "aaaa aaaa" (71.04px).
        var words = Words(FindById(root, "p")!);
        words[0].X.Should().BeApproximately(50, 0.01);
        words[^1].X.Should().BeApproximately(50, 0.01, "the second line is also beside both floats");
        words[^1].Y.Should().BeApproximately(20, 0.01);
        Words(FindById(root, "q")!)[0].X.Should().BeApproximately(140 - 33.28, 0.01, "text aligns to the right float");
        FindById(root, "r")!.Frame.X.Should().BeApproximately(140, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#floats", section: "9.5")]
    public void A_float_inside_a_block_shortens_the_lines_of_a_later_sibling()
    {
        // The float's block does not establish a block formatting context, so
        // the float stays in its parent's context and reaches the paragraph.
        var root = Layout($"""
            <body style="margin:0;{Text}"><div style="width:200px">
              <div id="d"><div style="float:left;width:100px;height:30px"></div></div>
              <p id="p" style="margin:0">aaaa aaaa aaaa</p>
            </div></body>
            """, new Size(800, 600));

        FindById(root, "d")!.Frame.Height.Should().Be(0);
        Words(FindById(root, "p")!)[0].X.Should().BeApproximately(100, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#normal-block", section: "10.6.3")]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#root-height", section: "10.6.7")]
    [DataRow("", 0d)]
    [DataRow("overflow:hidden", 40d)]
    [DataRow("display:flow-root", 40d)]
    [DataRow("display:inline-block", 40d)]
    public void Only_a_block_formatting_context_root_grows_to_hold_its_floats(string style, double height)
    {
        var root = Layout($"""
            <body style="margin:0;{Text}"><div id="b" style="{style}"><div style="float:left;width:20px;height:20px;margin:10px 0"></div></div></body>
            """, new Size(800, 600));

        FindById(root, "b")!.Frame.Height.Should().BeApproximately(height, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#float-position", section: "9.5.1")]
    [DataRow("<span id=f style='float:right'>bbb</span>", 175.04d, 0d, 0d)]
    [DataRow("<a id=f style='float:left' href=#>bbb</a>", 0d, 0d, 24.96d)]
    [DataRow("<span id=f style='float:left;width:150px'>bbb</span>", 0d, 20d, 0d)]
    public void A_float_in_inline_content_leaves_the_line(string floated, double floatX, double floatY, double textX)
    {
        // Chrome: the floated inline is blockified and placed at the top of
        // the current line when it fits beside the text already there,
        // which moves that text past a left float; otherwise it goes below
        // the line. The line keeps one line's height.
        var root = Layout($"""
            <body style="margin:0;{Text}"><div id="d" style="width:200px">aaaa aaaa {floated} cccc</div></body>
            """, new Size(800, 600));

        var f = FindById(root, "f")!;
        f.Frame.X.Should().BeApproximately(floatX, 0.01);
        f.Frame.Y.Should().BeApproximately(floatY, 0.01);
        f.Frame.Height.Should().BeApproximately(20, 0.01);
        Words(FindById(root, "d")!)[0].X.Should().BeApproximately(textX, 0.01);
        FindById(root, "d")!.Frame.Height.Should().BeApproximately(20, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#float-position", section: "9.5.1")]
    public void A_floated_image_does_not_raise_its_line()
    {
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), images: new ImageOfSize(40, 30));
        var root = engine.LayoutDocument(HtmlParser.Parse($"""
            <body style="margin:0;{Text}"><div id="d" style="width:200px"><img id="f" style="display:block;float:right" src="x.png">beside</div></body>
            """), new Size(800, 600));

        var image = FindById(root, "f")!;
        image.Frame.Should().Be(new Rect(160, 0, 40, 30));
        FindById(root, "d")!.Frame.Height.Should().BeApproximately(20, 0.01);
    }

    private sealed class ImageOfSize(double width, double height) : IImageResolver
    {
        public bool TryResolveUrl(string url, out ImageSource image)
        {
            image = null!;
            return false;
        }

        public bool TryResolve(Element element, out ResolvedImage image)
        {
            image = new ResolvedImage(NaturalSize.Of(width, height), DecodedImage.CreatePooled((int)width, (int)height, span => span.Fill(0xff)));
            return true;
        }
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#flow-control", section: "9.5.2")]
    [DataRow("clear:left;margin-top:10px;height:10px", 50d)]
    [DataRow("clear:left;margin-top:70px;height:10px", 70d)]
    [DataRow("clear:right;margin-top:10px;height:10px", 10d)]
    [DataRow("float:left;clear:left;width:10px;height:10px", 50d)]
    public void Clearance_puts_the_border_edge_at_the_float_bottom(string style, double y)
    {
        // Chrome: clearance places the border edge at the float's bottom, so
        // a top margin smaller than the float does not add to it.
        var root = Layout($"""
            <body style="margin:0;{Text}"><div style="width:200px;display:flow-root">
              <div style="float:left;width:100px;height:50px"></div><div id="c" style="{style}"></div>
            </div></body>
            """, new Size(800, 600));

        FindById(root, "c")!.Frame.Y.Should().BeApproximately(y, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#floats", section: "9.5")]
    [DataRow("overflow:hidden;height:10px", 100d, 0d, 100d)]
    [DataRow("display:flow-root;height:10px", 100d, 0d, 100d)]
    [DataRow("display:flow-root;height:10px;width:150px", 0d, 50d, 150d)]
    [DataRow("display:flex;height:10px", 100d, 0d, 100d)]
    [DataRow("height:10px", 0d, 0d, 200d)]
    public void A_block_formatting_context_root_does_not_overlap_a_float(string style, double x, double y, double width)
    {
        // Chrome: an auto-width root is narrowed beside the float; one too
        // wide for the space moves below it. A plain block overlaps it.
        var root = Layout($"""
            <body style="margin:0;{Text}"><div style="width:200px">
              <div style="float:left;width:100px;height:50px"></div><div id="b" style="{style}"></div>
            </div></body>
            """, new Size(800, 600));

        var b = FindById(root, "b")!;
        b.Frame.X.Should().BeApproximately(x, 0.01);
        b.Frame.Y.Should().BeApproximately(y, 0.01);
        b.Frame.Width.Should().BeApproximately(width, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#block-formatting", section: "9.4.1")]
    [DataRow("display:flex")]
    [DataRow("display:grid")]
    public void A_flex_or_grid_item_holds_its_own_floats(string container)
    {
        var root = Layout($"""
            <body style="margin:0;{Text}"><div style="{container};width:200px">
              <div id="i"><div style="float:left;width:50px;height:40px"></div>aaaa</div>
            </div></body>
            """, new Size(800, 600));

        var item = FindById(root, "i")!;
        item.Frame.Height.Should().BeApproximately(40, 0.01);
        Words(item)[0].X.Should().BeApproximately(50, 0.01);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The non-space text fragments in <paramref name="box"/>, in tree order.</summary>
    private static List<TextFragment> Words(Box.Box box)
    {
        var result = new List<TextFragment>();
        Collect(box);
        return result;

        void Collect(Box.Box b)
        {
            if (b is TextBox text)
            {
                result.AddRange(text.Fragments.Where(f => !string.IsNullOrWhiteSpace(f.Text)));
            }

            foreach (var child in b.Children)
            {
                Collect(child);
            }
        }
    }

    [TestMethod]
    [Spec("css-shapes-1", "https://www.w3.org/TR/css-shapes-1/#relation-to-box-model", section: "2")]
    [DataRow("span", DisplayName = "Inline block")]
    [DataRow("img", DisplayName = "Replaced inline")]
    public void A_tall_inline_moves_short_content_away_from_a_float_shape(string tag)
    {
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), images: new ImageOfSize(30, 30));
        var root = engine.LayoutDocument(HtmlParser.Parse($$"""
            <body style="margin:0; font-size:10px; line-height:10px"><div style="width:200px">
              <div style="float:left; width:100px; height:100px; shape-outside:inset(12px 60px 0 0)"></div>
              <span id="short" style="display:inline-block; vertical-align:top; width:20px; height:5px"></span><{{tag}} id="tall" src="x.png"
                style="display:inline-block; vertical-align:top; width:30px; height:30px"></{{tag}}>
            </div></body>
            """), new Size(400, 600));

        var shortBox = FindById(root, "short")!;
        var tallBox = FindById(root, "tall")!;
        shortBox.Frame.X.Should().BeApproximately(40, 0.01);
        tallBox.Frame.X.Should().BeApproximately(60, 0.01);
        tallBox.Frame.Y.Should().BeApproximately(shortBox.Frame.Y, 0.01);
    }

    [TestMethod]
    [Spec("css-shapes-1", "https://www.w3.org/TR/css-shapes-1/#relation-to-box-model", section: "2")]
    [DataRow("vertical-lr", "left", true, DisplayName = "Vertical LR left circle")]
    [DataRow("vertical-lr", "right", true, DisplayName = "Vertical LR right circle")]
    [DataRow("vertical-rl", "left", true, DisplayName = "Vertical RL left circle")]
    [DataRow("vertical-rl", "right", true, DisplayName = "Vertical RL right circle")]
    [DataRow("sideways-lr", "left", true, DisplayName = "Sideways LR left circle")]
    [DataRow("sideways-lr", "right", true, DisplayName = "Sideways LR right circle")]
    [DataRow("vertical-lr", "left", false, DisplayName = "Vertical LR left rectangle")]
    [DataRow("vertical-rl", "right", false, DisplayName = "Vertical RL right rectangle")]
    public void Vertical_lines_wrap_around_float_edges(string writingMode, string side, bool shaped)
    {
        var reversed = writingMode == "vertical-rl";
        var top = (side == "left") ^ (writingMode == "sideways-lr");
        var shape = shaped ? $"circle(10px at {(reversed ? 50 : 10)}px 30px)" : "none";
        var root = Layout($$"""
            <body style="margin:0">
                <div id="block" style="writing-mode:{{writingMode}};width:150px;height:200px;font:16px/20px sans-serif;text-align:{{side}}">
                    <div id="floated" style="float:{{side}};width:60px;height:60px;shape-outside:{{shape}}"></div>X
                </div>
            </body>
            """, new Size(400, 600));

        var floated = FindById(root, "floated")!;
        var position = floated.Frame with { X = floated.Frame.X + floated.Parent!.Frame.X, Y = floated.Frame.Y + floated.Parent!.Frame.Y };
        position.Should().Be(new Rect(reversed ? 90 : 0, top ? 0 : 140, 60, 60));
        var fragment = Words(FindById(root, "block")!).Single(f => f.Text == "X");
        var inlineEdge = top ? fragment.Y : fragment.Y + fragment.Height;
        inlineEdge.Should().BeApproximately(top ? (shaped ? 40 : 60) : (shaped ? 160 : 140), 0.01);
    }

    [TestMethod]
    [Spec("css-shapes-1", "https://www.w3.org/TR/css-shapes-1/#relation-to-box-model", section: "2")]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#float-position", section: "9.5.1")]
    public void Vertical_float_deferral_and_clearance_follow_the_block_axis()
    {
        var root = Layout("""
            <body style="margin:0">
                <div style="writing-mode:vertical-lr;width:150px;height:200px;line-height:0">
                    <span style="display:inline-block;width:20px;height:200px"></span>
                    <div id="floated" style="float:left;width:60px;height:60px;shape-outside:circle(10px at 10px 30px)"></div>
                    <span id="wrapped" style="display:inline-block;width:30px;height:150px"></span>
                    <div id="cleared" style="clear:left;width:10px"></div>
                </div>
            </body>
            """, new Size(400, 600));

        FindById(root, "floated")!.Frame.Should().Be(new Rect(20, 0, 60, 60));
        FindById(root, "wrapped")!.Frame.Should().Be(new Rect(20, 40, 30, 150));
        FindById(root, "cleared")!.Frame.X.Should().BeApproximately(80, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#floats", section: "9.5")]
    [DataRow("float:left;width:50px;height:50px", "width:50px;margin-right:1px", 50d, 0d, 50d, DisplayName = "Trailing margin can overflow beside a float")]
    [DataRow("float:right;width:75px;height:50px", "width:75px;margin-left:-50px", -50d, 0d, 75d, DisplayName = "Negative start margin expands the opportunity")]
    [DataRow("float:left;width:75px;height:50px", "margin-right:-50px", 75d, 0d, 75d, DisplayName = "Negative end margin expands auto width")]
    [DataRow("float:left;width:25px;height:50px", "margin-right:-25px", 25d, 0d, 75d, DisplayName = "Auto width fits within the containing block")]
    [DataRow("float:right;width:25px;height:50px", "width:40px;margin-left:auto", 35d, 0d, 40d, DisplayName = "Auto margin aligns beside a right float")]
    [DataRow("float:right;width:25px;height:50px;margin-top:20px", "width:90px", 0d, 70d, 90d, DisplayName = "A taller border box must clear the float")]
    public void A_formatting_context_fits_its_border_box_beside_rectangular_floats(
        string floatStyle, string blockStyle, double x, double y, double width)
    {
        var root = Layout($$"""
            <body style="margin:0"><div style="width:100px;margin-left:50px">
              <div style="{{floatStyle}}"></div>
              <div id="item" style="overflow:hidden;height:50px;{{blockStyle}}"></div>
            </div></body>
            """, new Size(400, 600));

        FindById(root, "item")!.Frame.Should().Be(new Rect(x, y, width, 50));
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#float-position", section: "9.5.1")]
    [DataRow("right", "left", 100, 475, DisplayName = "Oversized left float meets earlier right float")]
    [DataRow("left", "right", 100, 475, DisplayName = "Oversized right float meets earlier left float")]
    [DataRow("left", "left", 100, 425, DisplayName = "Oversized left float has an earlier float to its left")]
    [DataRow("right", "right", 100, 425, DisplayName = "Oversized right float has an earlier float to its right")]
    public void Oversized_floats_respect_adjacent_floats_outside_their_containing_block(
        string earlierSide, string placedSide, int inset, int width)
    {
        var root = Layout($$"""
            <body style="margin:0"><div style="display:flow-root;width:500px">
              <div style="float:{{earlierSide}};width:50px;height:100px"></div>
              <div style="margin-{{earlierSide}}:{{inset}}px">
                <div id="item" style="float:{{placedSide}};width:{{width}}px;height:10px"></div>
              </div>
            </div></body>
            """, new Size(600, 600));

        FindById(root, "item")!.Frame.Y.Should().BeApproximately(100, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#float-position", section: "9.5.1")]
    [DataRow(48, 20, DisplayName = "The whole unbroken line displaces the float")]
    [DataRow(160, 0, DisplayName = "The whole unbroken line fits beside the float")]
    public void A_float_inside_nowrap_accounts_for_following_text(int width, int floatTop)
    {
        var root = Layout($$"""
            <body style="margin:0"><div id="line" style="{{Text}};width:{{width}}px;white-space:nowrap">one
              <span id="item" style="float:right;width:20px;height:20px"></span>
              two three</div></body>
            """, new Size(400, 600));

        FindById(root, "item")!.Frame.Y.Should().BeApproximately(floatTop, 0.01);
        var words = Words(FindById(root, "line")!);
        words.Select(static word => word.Y).Should().OnlyContain(static y => y == 0);
        var one = words.Single(static word => word.Text == "one");
        var two = words.Single(static word => word.Text == "two");
        (two.X - one.X - one.Width).Should().BeApproximately(4.48, 0.01);
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#float-position", section: "9.5.1")]
    public void A_deferred_float_follows_the_unbroken_words_that_move_to_the_next_line()
    {
        var root = Layout($$"""
            <body style="margin:0"><div id="line" style="{{Text}};width:75px">
              <nobr>one two <span id="item" style="float:left;width:75px;height:20px"></span>three four</nobr>
            </div></body>
            """, new Size(400, 600));
        var wrapped = Layout($$"""
            <body style="margin:0"><div id="line" style="{{Text}};width:75px">zero
              <nobr>one two <span id="item" style="float:left;width:75px;height:20px"></span>three four</nobr>
            </div></body>
            """, new Size(400, 600));

        FindById(root, "item")!.Frame.Y.Should().BeApproximately(20, 0.01);
        FindById(wrapped, "item")!.Frame.Y.Should().BeApproximately(40, 0.01);
        Words(FindById(wrapped, "line")!).Where(static word => word.Text != "zero")
            .Should().OnlyContain(static word => word.Y == 20);
    }

    private static Box.Box? FindById(Box.Box root, string id)
    {
        if (root.Element?.GetAttribute("id") == id)
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var hit = FindById(child, id);
            if (hit is not null)
            {
                return hit;
            }
        }
        return null;
    }
}
