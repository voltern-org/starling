using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Dom;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Layout.Text;
using Starling.Layout.Tree;
using Starling.Spec;
using Starling.Css.PropertiesValues;

namespace Starling.Layout.Tests;

/// <summary>
/// css-sizing-4 §5 (aspect-ratio: transferred sizes) and css-sizing-3 §4-5
/// (intrinsic sizing keywords min-content / max-content / fit-content on the
/// inline axis) resolved in block layout.
/// </summary>
[TestClass]
[Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/")]
[Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/")]
public sealed class SizingKeywordsTests
{
    private static BlockBox Layout(string html, Size viewport)
        => new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(HtmlParser.Parse(html), viewport);

    private static BlockBox LayoutWithImage(string html, double intrinsicW, double intrinsicH, Size viewport)
    {
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), images: new FixedImageResolver(intrinsicW, intrinsicH));
        return engine.LayoutDocument(HtmlParser.Parse(html), viewport);
    }

    /// <summary>Advance width the test measurer assigns to <paramref name="text"/>
    /// at the default 16px font, so expectations track the heuristic measurer
    /// instead of hard-coding magic pixel numbers.</summary>
    private static double TextWidth(string text)
        => DefaultTextMeasurer.Instance.MeasureWidth(text, 16, FontSpec.Default);

    [TestMethod]
    [Spec("css-text-3", "https://www.w3.org/TR/css-text-3/#valdef-white-space-break-spaces")]
    [DataRow("max-content", "XX  ")]
    [DataRow("min-content", "XX ")]
    public void Break_spaces_counts_trailing_spaces_in_intrinsic_width(string width, string expectedText)
    {
        var root = Layout($"<body style='margin:0'><div id='box' style='width:{width};white-space:break-spaces'>XX  </div></body>",
            new Size(800, 600));

        FindById(root, "box")!.Frame.Width.Should().BeApproximately(TextWidth(expectedText), 0.01);
    }

    // ---- aspect-ratio (css-sizing-4 §5) ------------------------------------

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio", section: "5")]
    [TestMethod]
    public void Img_with_explicit_width_derives_height_from_natural_ratio()
    {
        var root = LayoutWithImage(
            """<body style="margin:0"><img src="x.png" style="width:400px"></body>""",
            intrinsicW: 200, intrinsicH: 100, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().Be(400);
        img.Frame.Height.Should().Be(200,
            "the 200x100 natural ratio transfers the 400px width into a 200px height");
    }

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio", section: "5")]
    [TestMethod]
    public void Div_with_ratio_and_definite_width_derives_height()
    {
        var root = Layout(
            """<body style="margin:0"><div style="width:300px; aspect-ratio: 2 / 1"></div></body>""",
            new Size(800, 600));

        var div = FindBox(root, "div")!;
        div.Frame.Width.Should().Be(300);
        div.Frame.Height.Should().Be(150,
            "aspect-ratio: 2/1 transfers the definite 300px width into a 150px height");
    }

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio", section: "5")]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#the-height-property", section: "10.5")]
    [TestMethod]
    public void Percentage_height_resolves_against_a_height_from_aspect_ratio()
    {
        // Chrome: the 400px-wide 4/1 box is a definite 100px tall, so its
        // children's percentage heights resolve against it.
        var root = Layout(
            """
            <body style="margin:0">
            <div style="width:400px; aspect-ratio:4/1"><div id="full" style="height:100%"></div></div>
            <div style="width:400px; aspect-ratio:4/1"><div id="half" style="height:50%"></div></div>
            </body>
            """,
            new Size(800, 600));

        FindById(root, "full")!.Frame.Height.Should().Be(100);
        FindById(root, "half")!.Frame.Height.Should().Be(50);
    }

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio-minimum", section: "5.1")]
    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#cyclic-percentage-contribution", section: "5.2.1")]
    [TestMethod]
    [DataRow("<div id='c' style='height:100%'>a<br>b<br>c<br>d</div>", 50d, 50d)]
    [DataRow("<div id='c' style='height:50%'>a<br>b<br>c<br>d</div>", 50d, 25d)]
    [DataRow("<div id='c' style='height:100%'>a<br>b<br>c<br>d</div><div style='height:10px'></div>", 60d, 50d)]
    [DataRow("<div id='c' style='height:200%'>a</div>", 100d, 100d)]
    [DataRow("<div id='c' style='max-height:100%'>a<br>b<br>c<br>d</div>", 50d, 50d)]
    [DataRow("<div id='c' style='min-height:100%'>a<br>b<br>c<br>d</div>", 80d, 80d)]
    [DataRow("<div id='c'>a<br>b<br>c<br>d</div>", 80d, 80d)]
    public void Content_minimum_of_an_aspect_ratio_box_resolves_child_percentages_against_the_ratio_height(string content, double boxHeight, double childHeight)
    {
        // Chrome: a 400px-wide 8/1 box has a 50px ratio height. Its children's
        // percentage heights resolve against 50px, and the content-based
        // minimum grows the box only past what that layout overflows.
        var root = Layout(
            $"""<body style="margin:0; font:16px/20px Arial"><div id="box" style="width:400px; aspect-ratio:8/1">{content}</div></body>""",
            new Size(800, 600));

        FindById(root, "box")!.Frame.Height.Should().Be(boxHeight);
        FindById(root, "c")!.Frame.Height.Should().Be(childHeight);
    }

    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#the-height-property", section: "10.5")]
    [TestMethod]
    public void Img_percentage_height_resolves_against_a_definite_parent_height()
    {
        // Chrome: a 600x390 image with width and height 100% fills a 240x238
        // parent; in an auto-height parent the height is auto and follows the
        // ratio (156).
        var root = LayoutWithImage(
            """
            <body style="margin:0">
            <div style="width:240px; height:238px"><img id="fixed" src="x.png" style="display:block; width:100%; height:100%"></div>
            <div style="width:240px"><img id="auto" src="x.png" style="display:block; width:100%; height:100%"></div>
            </body>
            """,
            intrinsicW: 600, intrinsicH: 390, new Size(800, 600));

        (FindById(root, "fixed")!.Frame.Width, FindById(root, "fixed")!.Frame.Height).Should().Be((240d, 238d));
        (FindById(root, "auto")!.Frame.Width, FindById(root, "auto")!.Frame.Height).Should().Be((240d, 156d));
    }

    private static Box.Box? FindById(Box.Box root, string id)
        => root.Element?.GetAttribute("id") == id ? root : root.Children.Select(c => FindById(c, id)).FirstOrDefault(b => b is not null);

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio-minimum", section: "5.2")]
    [TestMethod]
    public void Min_height_overrides_the_transferred_height()
    {
        var root = Layout(
            """<body style="margin:0"><div style="width:300px; aspect-ratio: 2 / 1; min-height:200px"></div></body>""",
            new Size(800, 600));

        var div = FindBox(root, "div")!;
        div.Frame.Height.Should().Be(200,
            "the transferred size respects the derived axis's min-height (150 -> 200)");
    }

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio-minimum", section: "5.2")]
    [TestMethod]
    public void Max_height_caps_the_transferred_height()
    {
        var root = Layout(
            """<body style="margin:0"><div style="width:300px; aspect-ratio: 2 / 1; max-height:100px"></div></body>""",
            new Size(800, 600));

        var div = FindBox(root, "div")!;
        div.Frame.Height.Should().Be(100,
            "the transferred size respects the derived axis's max-height (150 -> 100)");
    }

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio", section: "5.1")]
    [TestMethod]
    public void Aspect_ratio_property_overrides_natural_ratio_on_replaced()
    {
        var root = LayoutWithImage(
            """<body style="margin:0"><img src="x.png" style="width:400px; aspect-ratio: 1 / 1"></body>""",
            intrinsicW: 200, intrinsicH: 100, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Height.Should().Be(400,
            "a bare <ratio> beats the replaced element's natural 2:1 ratio");
    }

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio", section: "5.1")]
    [TestMethod]
    public void Auto_with_ratio_prefers_the_natural_ratio_on_replaced()
    {
        var root = LayoutWithImage(
            """<body style="margin:0"><img src="x.png" style="width:400px; aspect-ratio: auto 1 / 1"></body>""",
            intrinsicW: 200, intrinsicH: 100, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Height.Should().Be(200,
            "`auto && <ratio>` uses the natural ratio when the replaced element has one");
    }

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio", section: "5")]
    [TestMethod]
    public void Definite_height_transfers_into_the_auto_width()
    {
        var root = Layout(
            """<body style="margin:0"><div style="height:100px; aspect-ratio: 3 / 1"></div></body>""",
            new Size(800, 600));

        var div = FindBox(root, "div")!;
        div.Frame.Height.Should().Be(100);
        div.Frame.Width.Should().Be(300,
            "with width:auto and a definite height the ratio transfers the other way");
    }

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio", section: "5.1")]
    [TestMethod]
    [DataRow("div", "display:block; width:36px")]
    [DataRow("div", "display:flex; width:36px")]
    [DataRow("button", "display:flex; width:36px")]
    [DataRow("div", "display:block; height:36px")]
    [DataRow("div", "display:block; height:36px; float:left")]
    [DataRow("span", "height:36px", "display:flex")]
    [DataRow("span", "height:36px", "display:flex; flex-direction:column; align-items:start")]
    public void Aspect_ratio_sizes_the_border_box_under_border_box_sizing(string tag, string size, string parent = "")
    {
        var root = Layout(
            $"""<body style="margin:0; {parent}"><{tag} style="{size}; aspect-ratio:1; box-sizing:border-box; border:1px solid; padding:2px 7px"></{tag}></body>""",
            new Size(800, 600));

        var box = FindBox(root, tag)!;
        box.Frame.Width.Should().Be(36);
        box.Frame.Height.Should().Be(36,
            "with box-sizing:border-box the ratio relates the border box, so a square ratio gives a square border box");
    }

    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio-minimum", section: "5.2")]
    [Spec("css-contain-2", "https://drafts.csswg.org/css-contain-2/#containment-size", section: "3.1")]
    [TestMethod]
    public void Size_containment_stops_content_from_growing_a_ratio_sized_box()
    {
        var root = Layout(
            """
            <body style="margin:0">
              <div id="none" style="width:180px; aspect-ratio: 9 / 10"><div style="height:400px"></div></div>
              <div id="contain" style="width:180px; aspect-ratio: 9 / 10; contain:size"><div style="height:400px"></div></div>
              <div id="ctype" style="width:180px; aspect-ratio: 9 / 10; container-type:size"><div style="height:400px"></div></div>
              <div id="inline" style="width:180px; aspect-ratio: 9 / 10; container-type:inline-size"><div style="height:400px"></div></div>
            </body>
            """,
            new Size(800, 600));

        FindBoxById(root, "none")!.Frame.Height.Should().Be(400, "the automatic minimum lets overflowing content grow the box");
        FindBoxById(root, "contain")!.Frame.Height.Should().Be(200, "a size-contained box has no content-based minimum");
        FindBoxById(root, "ctype")!.Frame.Height.Should().Be(200, "container-type: size applies size containment");
        FindBoxById(root, "inline")!.Frame.Height.Should().Be(400, "inline-size containment leaves the block axis to its content");
    }

    // ---- intrinsic sizing keywords (css-sizing-3 §4-5) ---------------------

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#max-content", section: "4.1")]
    [TestMethod]
    public void Width_max_content_is_the_no_wrap_width()
    {
        var root = Layout(
            """<body style="margin:0"><div style="width:max-content">aaaa bbbb cccc</div></body>""",
            new Size(800, 600));

        var div = FindBox(root, "div")!;
        div.Frame.Width.Should().BeApproximately(TextWidth("aaaa bbbb cccc"), 0.01,
            "max-content lays the text on a single line and takes that width");
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#max-content", section: "4.1")]
    [TestMethod]
    public void Width_max_content_overflows_a_narrow_parent()
    {
        var root = Layout(
            """<body style="margin:0"><div style="width:100px"><div id="t" style="width:max-content">aaaa bbbb cccc dddd</div></div></body>""",
            new Size(800, 600));

        var inner = FindBoxById(root, "t")!;
        inner.Frame.Width.Should().BeApproximately(TextWidth("aaaa bbbb cccc dddd"), 0.01,
            "max-content does not clamp to the 100px available space — it overflows");
        inner.Frame.Width.Should().BeGreaterThan(100);
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#min-content", section: "4.2")]
    [TestMethod]
    public void Width_min_content_wraps_at_the_longest_word()
    {
        var root = Layout(
            """<body style="margin:0"><div style="width:min-content">aa bbbbbb cc</div></body>""",
            new Size(800, 600));

        var div = FindBox(root, "div")!;
        div.Frame.Width.Should().BeApproximately(TextWidth("bbbbbb"), 0.01,
            "min-content takes every wrap opportunity, leaving the longest word");
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#min-content", section: "4.2")]
    [Spec("uax-14", "https://www.unicode.org/reports/tr14/#ID", section: "ID")]
    [TestMethod]
    [DataRow("漢字漢字漢字", "漢")]
    [DataRow("漢字。漢字", "字。")]
    [DataRow("漢「字」漢", "「字」")]
    [DataRow("漢字<b>。</b>漢字", "字。")]
    public void Width_min_content_of_cjk_text_is_its_widest_unbreakable_cluster(string text, string widest)
    {
        // Each ideograph is a wrap opportunity, but punctuation that may not
        // start or end a line stays with its neighbor.
        var root = Layout(
            $"""<body style="margin:0"><div style="width:min-content">{text}</div></body>""",
            new Size(800, 600));

        var div = FindBox(root, "div")!;
        div.Frame.Width.Should().BeApproximately(TextWidth(widest), 0.01);
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#fit-content-size", section: "5.3")]
    [TestMethod]
    public void Fit_content_uses_max_content_when_space_allows()
    {
        var root = Layout(
            """<body style="margin:0"><div style="width:fit-content">aaaa aaaa</div></body>""",
            new Size(800, 600));

        var div = FindBox(root, "div")!;
        div.Frame.Width.Should().BeApproximately(TextWidth("aaaa aaaa"), 0.01,
            "fit-content = min(max-content, max(min-content, stretch)) -> max-content here");
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#fit-content-size", section: "5.3")]
    [TestMethod]
    public void Fit_content_clamps_to_the_available_space()
    {
        var root = Layout(
            """<body style="margin:0"><div style="width:100px"><div id="t" style="width:fit-content">aaaa aaaa aaaa aaaa aaaa</div></div></body>""",
            new Size(800, 600));

        var inner = FindBoxById(root, "t")!;
        inner.Frame.Width.Should().Be(100,
            "min-content < 100px stretch < max-content, so fit-content takes the stretch size");
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#fit-content-size", section: "5.3")]
    [TestMethod]
    public void Fit_content_never_drops_below_min_content()
    {
        var root = Layout(
            """<body style="margin:0"><div style="width:20px"><div id="t" style="width:fit-content">aaaa aaaa aaaa</div></div></body>""",
            new Size(800, 600));

        var inner = FindBoxById(root, "t")!;
        inner.Frame.Width.Should().BeApproximately(TextWidth("aaaa"), 0.01,
            "the 20px stretch is below min-content, so fit-content floors at min-content");
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#sizing-values", section: "4")]
    [TestMethod]
    public void Max_width_max_content_caps_a_stretched_block()
    {
        var root = Layout(
            """<body style="margin:0"><div style="max-width:max-content">aaaa aaaa</div></body>""",
            new Size(800, 600));

        var div = FindBox(root, "div")!;
        div.Frame.Width.Should().BeApproximately(TextWidth("aaaa aaaa"), 0.01,
            "the auto width stretches to 800px, then max-width:max-content clamps it down");
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#sizing-values", section: "4")]
    [TestMethod]
    public void Height_intrinsic_keyword_behaves_as_auto_in_horizontal_writing_mode()
    {
        var root = Layout(
            """<body style="margin:0"><div id="kw" style="height:min-content">aaaa</div><div id="auto">aaaa</div></body>""",
            new Size(800, 600));

        var keyword = FindBoxById(root, "kw")!;
        var auto = FindBoxById(root, "auto")!;
        keyword.Frame.Height.Should().Be(auto.Frame.Height,
            "block-axis intrinsic keywords behave as auto in a horizontal writing mode");
    }

    // ---- cyclic percentages (css-sizing-3 §5.2.1) ---------------------------

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#cyclic-percentage-contribution", section: "5.2.1")]
    [TestMethod]
    public void Percentage_width_image_contributes_its_natural_width_to_max_content()
    {
        var root = LayoutWithImage(
            """<body style="margin:0"><div id="k" style="width:max-content"><div style="padding:10px"><img src="x.png" style="display:block; width:100%; height:auto"></div></div></body>""",
            intrinsicW: 40, intrinsicH: 20, new Size(800, 600));

        FindBoxById(root, "k")!.Frame.Width.Should().Be(60, "the 40px natural width plus the wrapper's padding");
        var img = FindImage(root);
        img.Frame.Width.Should().Be(40, "100% then resolves against the sized container");
        img.Frame.Height.Should().Be(20);
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#cyclic-percentage-contribution", section: "5.2.1")]
    [TestMethod]
    public void Percentage_width_image_sizes_a_flex_item_from_its_natural_width()
    {
        var root = LayoutWithImage(
            """<body style="margin:0"><div style="display:flex"><div id="item" style="flex-shrink:0"><img src="x.png" style="display:block; width:100%; height:auto"></div></div></body>""",
            intrinsicW: 40, intrinsicH: 20, new Size(800, 600));

        FindBoxById(root, "item")!.Frame.Width.Should().Be(40, "the flex base size is the item's max-content width");
        FindImage(root).Frame.Width.Should().Be(40);
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#cyclic-percentage-contribution", section: "5.2.1")]
    [TestMethod]
    public void Percentage_min_width_padding_and_indent_resolve_against_zero_for_max_content()
    {
        var root = LayoutWithImage(
            """
            <body style="margin:0">
              <div id="min" style="width:max-content"><img src="x.png" style="display:block; min-width:50%"></div>
              <div id="pad" style="width:max-content"><div style="padding:0 5%; text-indent:10%">aaaa</div></div>
            </body>
            """,
            intrinsicW: 40, intrinsicH: 20, new Size(800, 600));

        FindBoxById(root, "min")!.Frame.Width.Should().Be(40);
        FindBoxById(root, "pad")!.Frame.Width.Should().BeApproximately(TextWidth("aaaa"), 0.01);
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#cyclic-percentage-contribution", section: "5.2.1")]
    [TestMethod]
    public void Percentage_width_inline_block_contributes_its_content_width_to_max_content()
    {
        var root = Layout(
            """<body style="margin:0"><div id="k" style="width:max-content"><span id="ib" style="display:inline-block; width:50%">aaaa</span></div></body>""",
            new Size(800, 600));

        var width = TextWidth("aaaa");
        FindBoxById(root, "k")!.Frame.Width.Should().BeApproximately(width, 0.01);
        FindBoxById(root, "ib")!.Frame.Width.Should().BeApproximately(width / 2, 0.01, "50% then resolves against the sized container");
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#max-content", section: "4.1")]
    [TestMethod]
    public void Auto_margins_and_right_floats_do_not_widen_max_content()
    {
        var root = Layout(
            """
            <body style="margin:0">
              <div id="margin" style="width:max-content"><div style="width:100px; height:10px; margin:0 auto"></div></div>
              <div id="float" style="width:max-content"><div style="float:right; width:100px; height:10px"></div></div>
            </body>
            """,
            new Size(800, 600));

        FindBoxById(root, "margin")!.Frame.Width.Should().Be(100, "there is no free space for auto margins to absorb");
        FindBoxById(root, "float")!.Frame.Width.Should().Be(100, "a right float contributes its own width, not its offset");
    }

    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#max-content", section: "4.1")]
    [Spec("css2", "https://www.w3.org/TR/CSS2/visudet.html#inline-width", section: "10.3.1")]
    [TestMethod]
    public void Inline_box_padding_and_border_count_on_both_edges_of_intrinsic_widths()
    {
        const string pad = "padding:0 12px; border:2px solid";
        var root = Layout(
            $"""
            <body style="margin:0">
              <div style="display:flex"><div id="flex"><span style="{pad}">flex item text</span></div><div>next</div></div>
              <div style="position:relative"><div id="abs" style="position:absolute"><span style="{pad}">abs two words</span></div></div>
              <div id="min" style="width:min-content"><span style="{pad}">mm content</span></div>
            </body>
            """,
            new Size(800, 600));

        FindBoxById(root, "flex")!.Frame.Width.Should().BeApproximately(TextWidth("flex item text") + 28, 0.01);
        FindBoxById(root, "abs")!.Frame.Width.Should().BeApproximately(TextWidth("abs two words") + 28, 0.01);

        // min-content: "mm" carries the start edge and "content" the end edge.
        FindBoxById(root, "min")!.Frame.Width.Should().BeApproximately(TextWidth("content") + 14, 0.01);
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/visudet.html#inlineblock-width", section: "10.3.9")]
    [Spec("css-display-3", "https://www.w3.org/TR/css-display-3/#inline-formatting-context", section: "2")]
    [TestMethod]
    public void Inline_block_lays_out_text_inside_nested_inline_elements()
    {
        var root = Layout(
            """
            <body style="margin:0">
              <div><span id="n1" style="display:inline-block"><span>plain nested</span></span></div>
              <div><span id="n3" style="display:inline-block">text <em>then em</em></span></div>
              <div><button id="n4" style="font-size:16px"><span>Button span</span></button></div>
            </body>
            """,
            new Size(800, 600));

        FindBoxById(root, "n1")!.Frame.Width.Should().BeApproximately(TextWidth("plain nested"), 0.01);
        FindBoxById(root, "n3")!.Frame.Width.Should().BeApproximately(TextWidth("text then em"), 0.01);
        var button = FindBoxById(root, "n4")!;
        (button.Frame.Width - button.Padding.Horizontal - button.Border.Horizontal)
            .Should().BeApproximately(TextWidth("Button span"), 0.01);
        Texts(button).Should().Equal("Button", " ", "span");
    }

    [Spec("css-flexbox-1", "https://drafts.csswg.org/css-flexbox-1/#algo-main-item", section: "9.2")]
    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#min-content", section: "4.2")]
    [TestMethod]
    public void Flex_item_width_keywords_set_its_flex_base_size()
    {
        var root = Layout(
            """
            <body style="margin:0">
              <div style="display:flex"><div id="min" style="width:min-content">aa bbbbbb cc</div></div>
              <div style="display:flex"><div id="max" style="width:max-content">aa bbbbbb cc</div></div>
            </body>
            """,
            new Size(800, 600));

        var min = FindBoxById(root, "min")!;
        min.Frame.Width.Should().BeApproximately(TextWidth("bbbbbb"), 0.01);
        min.Frame.Height.Should().BeApproximately(3 * 16 * 1.2, 0.01, "each word takes its own line");
        FindBoxById(root, "max")!.Frame.Width.Should().BeApproximately(TextWidth("aa bbbbbb cc"), 0.01);
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/tables.html#auto-table-layout", section: "17.5.2.2")]
    [TestMethod]
    public void Auto_width_table_is_as_wide_as_its_content()
    {
        var root = Layout(
            """<body style="margin:0"><table id="t"><tr><td><span style="padding:0 12px">cell text</span></td></tr></table></body>""",
            new Size(800, 600));

        // UA cell padding is 1px and border spacing 2px on each side.
        FindBoxById(root, "t")!.Frame.Width.Should().BeApproximately(TextWidth("cell text") + 24 + 2 + 4, 0.01);
    }

    [Spec("css2", "https://www.w3.org/TR/CSS2/visudet.html#inlineblock-width", section: "10.3.9")]
    [TestMethod]
    public void Inline_block_shrinks_to_the_available_width()
    {
        // 11 words of 33.28px with 4.48px spaces: 410.88px on one line, 8 words
        // (297.6px) fit 300px.
        const string text = "aaaa bbbb cccc dddd eeee ffff gggg hhhh iiii jjjj kkkk";
        var root = Layout(
            $"""
            <body style="margin:0; font-size:16px">
              <div style="width:300px"><span id="alone" style="display:inline-block">{text}</span></div>
              <div style="width:300px">lead <span id="after" style="display:inline-block">{text}</span></div>
              <div style="width:300px"><button id="button" style="font-size:16px">{text}</button></div>
              <div style="width:300px"><table id="table"><tr><td>{text}</td></tr></table></div>
            </body>
            """,
            new Size(800, 600));

        var alone = FindBoxById(root, "alone")!;
        alone.Frame.Width.Should().Be(300, "the max-content width is wider than the available 300px");
        alone.Frame.Height.Should().BeApproximately(2 * 16 * 1.2, 0.01);
        Texts(alone).Where(t => t != " ").Should().HaveCount(11);

        var after = FindBoxById(root, "after")!;
        (after.Frame.X, after.Frame.Width).Should().Be((0d, 300d), "it takes the whole line below \"lead\"");

        var button = FindBoxById(root, "button")!;
        button.Frame.Width.Should().Be(300);
        (button.Frame.Height - button.Padding.Vertical - button.Border.Vertical).Should().BeApproximately(2 * 16 * 1.2, 0.01);

        FindBoxById(root, "table")!.Frame.Width.Should().Be(300);
    }

    private static List<string> Texts(Box.Box box)
        => box is TextBox tb
            ? [.. tb.Fragments.Select(f => f.Text)]
            : [.. box.Children.SelectMany(Texts)];

    // ---- helpers ------------------------------------------------------------

    private static DecodedImage MakeImage()
        => DecodedImage.CreatePooled(1, 1, span => span.Fill(0xff));

    private sealed class FixedImageResolver : IImageResolver
    {
        public bool TryResolveUrl(string url, out ImageSource image)
        {
            image = null!;
            return false;
        }

        private readonly double _w;
        private readonly double _h;
        private readonly DecodedImage _image = MakeImage();

        public FixedImageResolver(double w, double h)
        {
            _w = w;
            _h = h;
        }

        public bool TryResolve(Element element, out ResolvedImage image)
        {
            image = new ResolvedImage(NaturalSize.Of(_w, _h), _image);
            return true;
        }
    }

    private static ImageBox FindImage(Box.Box root)
    {
        var hit = TryFind(root);
        return hit ?? throw new InvalidOperationException("No ImageBox in tree");

        static ImageBox? TryFind(Box.Box b)
        {
            if (b is ImageBox i)
            {
                return i;
            }

            foreach (var c in b.Children)
            {
                var h = TryFind(c);
                if (h is not null)
                {
                    return h;
                }
            }
            return null;
        }
    }

    private static Box.Box? FindBox(Box.Box root, string localName)
    {
        if (root.Element?.LocalName == localName)
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var hit = FindBox(child, localName);
            if (hit is not null)
            {
                return hit;
            }
        }
        return null;
    }

    private static Box.Box? FindBoxById(Box.Box root, string id)
    {
        if (root.Element?.GetAttribute("id") == id)
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var hit = FindBoxById(child, id);
            if (hit is not null)
            {
                return hit;
            }
        }
        return null;
    }
}
