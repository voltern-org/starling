using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Dom;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Layout.Inline;
using Starling.Layout.Tree;
using Starling.Spec;
using Starling.Css.PropertiesValues;

namespace Starling.Layout.Tests;

/// <summary>
/// CSS 2.1 §10.3.2 / §10.4 — used dimensions of a replaced element (<c>&lt;img&gt;</c>)
/// honour computed <c>width</c>, <c>height</c>, <c>min-*</c>, and <c>max-*</c>.
///
/// Regression: https://docs.htmlcsstoimage.com renders the just-the-docs theme
/// which ships <c>img { max-width: 100%; height: auto; }</c>. Prior to this
/// fix Starling ignored author CSS on <c>&lt;img&gt;</c> entirely and painted
/// at intrinsic pixel size, so the in-page hero image blew out the column.
/// </summary>
[TestClass]
public sealed class ImageReplacedSizingTests
{
    private static DecodedImage MakeImage(int w = 1, int h = 1)
        => DecodedImage.CreatePooled(w, h, span => span.Fill(0xff));

    private sealed class FixedImageResolver : IImageResolver
    {
        public bool TryResolveUrl(string url, out ImageSource image)
        {
            image = null!;
            return false;
        }

        private readonly double _w;
        private readonly double _h;
        private readonly DecodedImage _image;

        public FixedImageResolver(double w, double h)
        {
            _w = w;
            _h = h;
            _image = MakeImage();
        }

        public bool TryResolve(Element element, out ResolvedImage image)
        {
            image = new ResolvedImage(NaturalSize.Of(_w, _h), _image);
            return true;
        }
    }

    private static BlockBox Layout(string html, double intrinsicW, double intrinsicH, Size viewport)
    {
        var resolver = new FixedImageResolver(intrinsicW, intrinsicH);
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), images: resolver);
        return engine.LayoutDocument(HtmlParser.Parse(html), viewport);
    }

    private static ImageBox FindImage(Box.Box root)
    {
        if (root is ImageBox img)
        {
            return img;
        }

        foreach (var child in root.Children)
        {
            var hit = TryFind(child);
            if (hit is not null)
            {
                return hit;
            }
        }
        throw new InvalidOperationException("No ImageBox in tree");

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

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#abs-replaced-width", section: "10.3.8")]
    public void Absolutely_positioned_img_with_auto_size_takes_its_intrinsic_size()
    {
        var auto = FindImage(Layout(
            """<body style="margin:0"><div style="position:relative"><img src="x.png" style="position:absolute; left:10px; top:10px"></div></body>""",
            intrinsicW: 40, intrinsicH: 20, new Size(800, 600)));
        var byHeight = FindImage(Layout(
            """<body style="margin:0"><div style="position:relative"><img src="x.png" style="position:absolute; left:10px; top:10px; height:10px"></div></body>""",
            intrinsicW: 40, intrinsicH: 20, new Size(800, 600)));

        auto.Frame.Should().Be(new Rect(10, 10, 40, 20));
        byHeight.Frame.Width.Should().Be(20, "the width follows the ratio of a set height");
        byHeight.Frame.Height.Should().Be(10);
    }

    [TestMethod]
    public void Img_without_css_uses_intrinsic_dimensions()
    {
        // Sanity: no author CSS, the box keeps the intrinsic 200×100.
        var root = Layout(
            """<body style="margin:0"><img src="x.png"></body>""",
            intrinsicW: 200, intrinsicH: 100, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().Be(200);
        img.Frame.Height.Should().Be(100);
    }

    [TestMethod]
    public void Img_max_width_100_percent_scales_oversized_image_down_to_container()
    {
        // The docs.htmlcsstoimage.com regression: a 1200×600 image inside a
        // 400-px column with `max-width: 100%; height: auto;` must shrink to
        // 400×200 (preserving aspect ratio), not paint at 1200×600.
        var root = Layout(
            """
            <body style="margin:0">
              <div style="width:400px">
                <img src="big.png" style="max-width:100%; height:auto">
              </div>
            </body>
            """,
            intrinsicW: 1200, intrinsicH: 600, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(400, 0.5);
        img.Frame.Height.Should().BeApproximately(200, 0.5,
            "height:auto with max-width:100% must preserve the 2:1 aspect ratio");
    }

    [TestMethod]
    public void Img_max_width_100_percent_leaves_smaller_image_alone()
    {
        // max-width is an *upper* bound: a naturally-narrow image keeps its
        // intrinsic size when it already fits.
        var root = Layout(
            """
            <body style="margin:0">
              <div style="width:400px">
                <img src="small.png" style="max-width:100%; height:auto">
              </div>
            </body>
            """,
            intrinsicW: 120, intrinsicH: 60, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(120, 0.5);
        img.Frame.Height.Should().BeApproximately(60, 0.5);
    }

    [TestMethod]
    public void Img_width_percentage_resolves_against_container()
    {
        // 50% of a 600-px column = 300 px wide; height auto preserves ratio.
        var root = Layout(
            """
            <body style="margin:0">
              <div style="width:600px">
                <img src="x.png" style="width:50%; height:auto">
              </div>
            </body>
            """,
            intrinsicW: 1000, intrinsicH: 500, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(300, 0.5);
        img.Frame.Height.Should().BeApproximately(150, 0.5);
    }

    [TestMethod]
    public void Img_explicit_width_and_height_are_used_verbatim()
    {
        // Both axes specified: no aspect-ratio preservation, no clamping.
        var root = Layout(
            """<body style="margin:0"><img src="x.png" style="width:50px; height:80px"></body>""",
            intrinsicW: 1000, intrinsicH: 1000, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(50, 0.5);
        img.Frame.Height.Should().BeApproximately(80, 0.5);
    }

    [TestMethod]
    public void Img_only_width_specified_preserves_aspect_ratio()
    {
        var root = Layout(
            """<body style="margin:0"><img src="x.png" style="width:100px"></body>""",
            intrinsicW: 400, intrinsicH: 200, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(100, 0.5);
        img.Frame.Height.Should().BeApproximately(50, 0.5);
    }

    [TestMethod]
    public void Img_only_height_specified_preserves_aspect_ratio()
    {
        var root = Layout(
            """<body style="margin:0"><img src="x.png" style="height:25px"></body>""",
            intrinsicW: 400, intrinsicH: 200, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Height.Should().BeApproximately(25, 0.5);
        img.Frame.Width.Should().BeApproximately(50, 0.5);
    }

    [TestMethod]
    public void Img_max_height_clamps_and_preserves_aspect_ratio_when_width_auto()
    {
        // Intrinsic 400×200, max-height 50 ⇒ scaled to 100×50.
        var root = Layout(
            """<body style="margin:0"><img src="x.png" style="max-height:50px"></body>""",
            intrinsicW: 400, intrinsicH: 200, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Height.Should().BeApproximately(50, 0.5);
        img.Frame.Width.Should().BeApproximately(100, 0.5);
    }

    [TestMethod]
    public void Img_min_width_floor_expands_smaller_image()
    {
        // Intrinsic 40×20, min-width 100 ⇒ expanded to 100×50 (ratio kept
        // because height is auto/intrinsic).
        var root = Layout(
            """<body style="margin:0"><img src="x.png" style="min-width:100px"></body>""",
            intrinsicW: 40, intrinsicH: 20, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(100, 0.5);
        img.Frame.Height.Should().BeApproximately(50, 0.5);
    }

    [TestMethod]
    public void Img_max_width_none_disables_the_clamp()
    {
        // `none` is the initial value: an explicit `max-width: none` must
        // not collapse the image to zero (the same regression class the
        // block-level max-width tests guard against).
        var root = Layout(
            """<body style="margin:0"><img src="x.png" style="max-width:none"></body>""",
            intrinsicW: 1200, intrinsicH: 600, new Size(400, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(1200, 0.5);
        img.Frame.Height.Should().BeApproximately(600, 0.5);
    }

    [TestMethod]
    public void Img_explicit_width_overrides_html_width_attribute()
    {
        // The HTML `width` attribute is a presentational hint; author CSS
        // outranks it. Intrinsic 1200×600 with HTML width=800 would land at
        // 800×400 in BoxTreeBuilder, but the inline CSS `width:200px` must
        // win at layout time.
        var root = Layout(
            """<body style="margin:0"><img src="x.png" width="800" style="width:200px; height:auto"></body>""",
            intrinsicW: 1200, intrinsicH: 600, new Size(900, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(200, 0.5);
        // Height tracks the *box-tree* aspect ratio (which folded in the
        // 800×400 HTML hint), so 200 / 800 * 400 = 100.
        img.Frame.Height.Should().BeApproximately(100, 0.5);
    }

    // Expected sizes were measured in Chromium.
    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#attributes-for-embedded-content-and-images", section: "15.4.3")]
    [DataRow("""style="height:auto" """, 400d, 200d)]
    [DataRow("""style="width:auto; height:auto" """, 200d, 100d)]
    [DataRow("", 400d, 400d)]
    public void Img_width_and_height_attributes_are_hints_that_yield_to_the_natural_ratio(string style, double width, double height)
    {
        // The attributes map to `width`, `height` and `aspect-ratio: auto w / h`,
        // so a loaded image keeps its natural ratio wherever CSS leaves an axis auto.
        var root = Layout(
            $"""<body style="margin:0"><img src="x.png" width="400" height="400" {style}></body>""",
            intrinsicW: 200, intrinsicH: 100, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(width, 0.5);
        img.Frame.Height.Should().BeApproximately(height, 0.5);
    }

    [TestMethod]
    public void Absolutely_positioned_image_height_auto_follows_intrinsic_ratio()
    {
        // CSS 2.1 §10.6.5 — an absolutely-positioned <img> with width set and
        // height auto takes its height from the intrinsic aspect ratio, not the
        // (zero) content height. Regression: the hero's decorative "echo" birds
        // collapsed to h=0 and never painted.
        var root = Layout(
            """<body><div style="position:relative; width:400px; height:300px">"""
            + """<img src="x.png" style="position:absolute; top:10px; left:10px; width:100px"></div></body>""",
            intrinsicW: 200, intrinsicH: 100, new Size(800, 600));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(100, 0.5);
        img.Frame.Height.Should().BeApproximately(50, 0.5, "100px width at a 200:100 intrinsic ratio");
    }

    [TestMethod]
    public void Image_with_opacity_establishes_a_stacking_context()
    {
        var root = Layout(
            """<body><img src="x.png" style="opacity:0.5"></body>""",
            intrinsicW: 80, intrinsicH: 80, new Size(800, 600));

        var img = FindImage(root);
        img.Hints.HasFlag(Compositor.LayerHint.OpacityLessThanOne).Should().BeTrue(
            "opacity < 1 on an <img> establishes a stacking context");
    }

    [TestMethod]
    public void Percentage_max_height_scales_image_inside_percentage_height_grid_item()
    {
        // A logo item takes height:100% of its 160px grid row. The image's
        // max-height:100% then resolves against that height (200 → 160, width
        // follows the 5:2 ratio), the calc(100% - 200px) spacer clamps to 0,
        // and the column is re-sized with the scaled image (css-grid-2 §12.1
        // step 3). Expected values were measured in Chromium.
        var root = Layout("""
            <body style="margin:0">
            <div style="display:grid; height:160px; grid-template-rows:minmax(0,1fr); justify-items:center; align-items:center; padding:0 96px">
              <div id="logo" style="grid-area:1/1; height:100%; max-height:230px; text-align:center; margin:0 48px">
                <div id="spacer" style="height:calc(100% - 200px)"></div>
                <img src="x.png" width="500" height="200" style="max-height:100%; max-width:100%; width:auto; vertical-align:bottom"></div>
            </div>
            </body>
            """, intrinsicW: 500, intrinsicH: 200, new Size(1280, 720));

        var img = FindImage(root);
        img.Frame.Width.Should().BeApproximately(400, 0.5);
        img.Frame.Height.Should().BeApproximately(160, 0.5);
        var (x, y) = PagePosition(root, img);
        x.Should().BeApproximately(440, 0.5, "(1280 - 400) / 2");
        y.Should().BeApproximately(0, 0.5);
        var logo = FindBox(root, b => b.Element?.Id == "logo")!;
        logo.Frame.Width.Should().BeApproximately(400, 0.5);
        logo.Frame.Height.Should().BeApproximately(160, 0.5);
        FindBox(root, b => b.Element?.Id == "spacer")!.Frame.Height.Should().Be(0);
    }

    // Expected sizes for the <video> tests were measured in Chromium.
    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#embedded-content-rendering-rules", section: "15.4.1")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#attributes-for-embedded-content-and-images", section: "15.4.3")]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#inline-replaced-width", section: "10.3.2")]
    [Spec("css2", "https://www.w3.org/TR/CSS21/visudet.html#inline-replaced-height", section: "10.6.2")]
    [DataRow("""<video></video>""", 300d, 150d)]
    [DataRow("""<video width="120" height="60"></video>""", 120d, 60d)]
    [DataRow("""<video width="100"></video>""", 100d, 150d)]
    [DataRow("""<video style="width:600px"></video>""", 600d, 150d)]
    [DataRow("""<video style="height:300px"></video>""", 300d, 300d)]
    [DataRow("""<video style="width:100px;max-width:50px"></video>""", 50d, 150d)]
    [DataRow("""<video style="display:block;width:200px;aspect-ratio:2/1"></video>""", 200d, 100d)]
    public void Video_without_poster_is_replaced_with_no_natural_ratio(string video, double width, double height)
    {
        // Without a poster or video data the element has no natural size or
        // ratio, so each auto axis takes the 300x150 default object size.
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), images: NullImageResolver.Instance);
        var root = engine.LayoutDocument(
            HtmlParser.Parse($"""<body style="margin:0">{video}</body>"""), new Size(800, 600));

        var box = FindImage(root);
        box.Element!.LocalName.Should().Be("video");
        box.Frame.Width.Should().BeApproximately(width, 0.5);
        box.Frame.Height.Should().BeApproximately(height, 0.5);
    }

    // Expected sizes for <audio controls> were measured in Chromium.
    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#embedded-content-rendering-rules", section: "15.4.1")]
    [DataRow("""<audio controls>Fallback</audio>""", 300d, 54d)]
    [DataRow("""<audio controls style="width:120px"></audio>""", 120d, 54d)]
    [DataRow("""<audio controls style="display:block;height:30px"></audio>""", 300d, 30d)]
    public void Audio_with_controls_is_replaced_by_its_control_bar(string audio, double width, double height)
    {
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), images: NullImageResolver.Instance);
        var root = engine.LayoutDocument(
            HtmlParser.Parse($"""<body style="margin:0">{audio}</body>"""), new Size(800, 600));

        var box = FindImage(root);
        box.Element!.LocalName.Should().Be("audio");
        box.Frame.Width.Should().BeApproximately(width, 0.5);
        box.Frame.Height.Should().BeApproximately(height, 0.5);
        box.Children.Should().BeEmpty();
        FindBox(root, b => b is TextBox t && t.Text.Contains("Fallback", StringComparison.Ordinal)).Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#embedded-content-rendering-rules", section: "15.4.1")]
    public void Audio_without_controls_generates_no_box_whatever_the_author_display()
    {
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), images: NullImageResolver.Instance);
        var root = engine.LayoutDocument(
            HtmlParser.Parse("""<body style="margin:0"><audio style="display:block !important;width:100px;height:40px">Fallback</audio></body>"""),
            new Size(800, 600));

        FindBox(root, b => b.Element?.LocalName == "audio").Should().BeNull();
        FindBox(root, b => b is TextBox t && t.Text.Contains("Fallback", StringComparison.Ordinal)).Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/media.html#the-video-element", section: "4.8.9")]
    [DataRow("""<video poster="p.png"></video>""", 200d, 100d)]
    [DataRow("""<video poster="p.png" width="100"></video>""", 100d, 50d)]
    [DataRow("""<video poster="p.png" style="width:300px"></video>""", 300d, 150d)]
    public void Video_poster_supplies_the_natural_size(string video, double width, double height)
    {
        var root = Layout($"""<body style="margin:0">{video}</body>""", intrinsicW: 200, intrinsicH: 100, new Size(800, 600));

        var box = FindImage(root);
        box.Element!.LocalName.Should().Be("video");
        box.Frame.Width.Should().BeApproximately(width, 0.5);
        box.Frame.Height.Should().BeApproximately(height, 0.5);
    }

    [SpecFact]
    [Spec("css-grid-2", "https://drafts.csswg.org/css-grid-2/#grid-item-sizing", section: "6.2")]
    public void Replaced_grid_item_with_normal_alignment_keeps_its_natural_size()
    {
        var root = Layout("""
            <body style="margin:0">
            <div style="display:grid; grid-template-columns:200px 200px 200px; grid-template-rows:100px">
              <img id="natural" src="a.png">
              <img id="stretched" src="a.png" style="justify-self:stretch; align-self:stretch">
              <div id="block"></div>
            </div></body>
            """, intrinsicW: 40, intrinsicH: 20, new Size(800, 600));

        Size SizeOf(string id)
        {
            var frame = FindBox(root, b => b.Element?.Id == id)!.Frame;
            return new Size(frame.Width, frame.Height);
        }

        SizeOf("natural").Should().Be(new Size(40, 20), "normal alignment does not stretch an item with a natural size");
        SizeOf("stretched").Should().Be(new Size(200, 100));
        SizeOf("block").Should().Be(new Size(200, 100));
    }

    [SpecFact]
    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#replaced-percentage-min-contribution", section: "5.2.2")]
    [Spec("css-grid-2", "https://drafts.csswg.org/css-grid-2/#min-size-auto", section: "6.6")]
    public void Replaced_grid_item_sized_by_a_percentage_does_not_widen_a_flexible_column()
    {
        const string Grid = "display:grid; grid-template-columns:1fr 1fr; width:400px";
        var root = Layout($"""
            <body style="margin:0">
            <div style="{Grid}"><img id="natural" src="a.png"><div></div></div>
            <div style="{Grid}"><img id="capped" src="a.png" style="max-width:100%"><div></div></div>
            <div style="{Grid}"><img id="filling" src="a.png" style="width:100%"><div></div></div>
            <div style="{Grid}"><img id="floored" src="a.png" style="max-width:100%; min-width:300px"><div></div></div>
            </body>
            """, intrinsicW: 600, intrinsicH: 120, new Size(800, 600));

        double WidthOf(string id) => FindBox(root, b => b.Element?.Id == id)!.Frame.Width;
        WidthOf("natural").Should().Be(600, "a natural size is the automatic minimum");
        WidthOf("capped").Should().Be(200, "a percentage max-width makes the minimum contribution 0");
        WidthOf("filling").Should().Be(200, "a percentage width makes the minimum contribution 0");
        WidthOf("floored").Should().Be(300, "a specified min-width is the minimum contribution");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/media.html#the-video-element", section: "4.8.9")]
    public void Video_source_track_and_fallback_children_are_not_rendered()
    {
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), images: NullImageResolver.Instance);
        var root = engine.LayoutDocument(
            HtmlParser.Parse("""<body><video><source src="x.mp4"><track src="x.vtt">Fallback text</video></body>"""),
            new Size(800, 600));

        FindImage(root).Children.Should().BeEmpty();
        FindBox(root, b => b is TextBox t && t.Text.Contains("Fallback", StringComparison.Ordinal))
            .Should().BeNull("a video's children are fallback content and never render");
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#block-replaced-width", section: "10.3.4")]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#inline-replaced-height", section: "10.6.2")]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visuren.html#anonymous-block-level", section: "9.2.1.1")]
    [DataRow("margin:5px auto", "", 100d, 25d, 100d)]
    [DataRow("margin-left:auto", "", 200d, 20d, 90d)]
    [DataRow("", "text-align:center", 0d, 20d, 90d)]
    [DataRow("", "line-height:80px", 0d, 80d, 210d)]
    [DataRow("margin-top:10px", "padding-top:1px", 0d, 31d, 101d)]
    public void Block_level_img_is_a_block_box_between_line_boxes(string imageStyle, string parentStyle, double x, double y, double parentHeight)
    {
        var root = Layout(
            $"""<body style="margin:0; font:16px/20px sans-serif"><div id="p" style="width:300px; {parentStyle}">a<img src="x.png" style="display:block; {imageStyle}">b</div></body>""",
            intrinsicW: 100, intrinsicH: 50, new Size(800, 600));

        var parent = FindBox(root, b => b.Element?.Id == "p")!;
        var image = FindImage(root);
        var (px, py) = PagePosition(root, parent);
        var (ix, iy) = PagePosition(root, image);
        (ix - px).Should().Be(x, "auto margins of a block-level replaced box absorb the free space and text-align does not move it");
        (iy - py).Should().Be(y, "the image sits between the line boxes of the text before and after it");
        image.Frame.Width.Should().Be(100);
        image.Frame.Height.Should().Be(50);
        parent.Frame.Height.Should().Be(parentHeight, "the image takes no line box, so line-height does not size it");
    }

    [TestMethod]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#min-max-widths", section: "10.4")]
    [DataRow("display:block; min-width:150px; max-height:40px", 150d, 40d)]
    [DataRow("display:block; max-width:80px; min-height:60px", 80d, 60d)]
    [DataRow("display:block; max-width:80px; max-height:30px", 60d, 30d)]
    [DataRow("display:block; min-width:150px; min-height:100px", 200d, 100d)]
    [DataRow("min-width:150px; max-height:40px", 150d, 40d)]
    public void Auto_sized_img_resolves_conflicting_min_and_max_by_the_constraint_table(string style, double width, double height)
    {
        // Chrome with a 100x50 image: a minimum on one axis and a maximum on
        // the other give up the ratio and take both limits.
        var image = FindImage(Layout(
            $"""<body style="margin:0"><div><img src="x.png" style="{style}"></div></body>""",
            intrinsicW: 100, intrinsicH: 50, new Size(800, 600)));

        (image.Frame.Width, image.Frame.Height).Should().Be((width, height));
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#attributes-for-embedded-content-and-images", section: "15.4.3")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#replaced-elements", section: "15.4.1")]
    [DataRow("", 300d, 150d)]
    [DataRow("width=110", 110d, 150d)]
    [DataRow("width=110 height=40", 110d, 40d)]
    public void Iframe_without_a_document_raster_is_a_replaced_box(string attributes, double width, double height)
    {
        // Chrome: 300x150 by default, and each attribute sets its own axis.
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(
            HtmlParser.Parse($"""<body style="margin:0"><iframe {attributes} style="display:block; border:0"></iframe></body>"""),
            new Size(800, 600));

        var frame = FindBox(root, b => b.Element?.LocalName == "iframe")!;
        (frame.Frame.Width, frame.Frame.Height).Should().Be((width, height));
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#images-3", section: "15.4.4")]
    [DataRow("alt=\"broken image alt\" width=80 height=30", 80d, 30d)]
    [DataRow("width=80 height=30", 80d, 30d)]
    [DataRow("alt=\"\" width=80 height=30", 80d, 30d)]
    [DataRow("alt=\"alt\" width=80 height=30 style=\"display:block; width:50px\"", 50d, 30d)]
    public void Block_level_broken_img_keeps_a_box_sized_by_its_attributes(string attributes, double width, double height)
    {
        // Chrome: a block-level image that fails to load is a block box of
        // its CSS size, else its width and height attributes.
        var markup = attributes.Contains("style", StringComparison.Ordinal) ? attributes : attributes + " style=\"display:block\"";
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(
            HtmlParser.Parse($"""<body style="margin:0"><div id="p"><img src="nope.png" {markup}></div></body>"""),
            new Size(800, 600));

        var image = FindBox(root, b => b.Element?.LocalName == "img")!;
        (image.Frame.Width, image.Frame.Height).Should().Be((width, height));
        FindBox(root, b => b.Element?.Id == "p")!.Frame.Height.Should().Be(height);
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#attributes-for-embedded-content-and-images", section: "15.4.3")]
    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio", section: "5.1")]
    [DataRow("alt=\"broken image alt\" style=\"display:block; max-width:100%; height:auto\"")]
    [DataRow("style=\"display:block; max-width:100%; height:auto\"")]
    [DataRow("alt=\"\" style=\"display:block; max-width:100%; height:auto\"")]
    [DataRow("alt=\"broken image alt\" style=\"display:block; width:100%; height:auto\"")]
    public void Block_level_broken_img_with_auto_height_keeps_its_attribute_ratio(string attributes)
    {
        // Chrome: author height:auto overrides the height attribute, so the
        // 1280 / 900 ratio sets the height of the 400px wide box.
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(
            HtmlParser.Parse($"""<body style="margin:0"><div style="width:400px"><img src="nope.png" width="1280" height="900" {attributes}></div></body>"""),
            new Size(800, 600));

        var image = FindBox(root, b => b.Element?.LocalName == "img")!;
        (image.Frame.Width, image.Frame.Height).Should().Be((400d, 281.25d));
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#images-3", section: "15.4.2")]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#inline-width", section: "10.3.1")]
    public void Inline_broken_img_with_alt_is_an_inline_box_around_its_text()
    {
        // Chrome: the box is the alt text's inline box; the width and height
        // attributes and max-width do not size it.
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(
            HtmlParser.Parse("""<body style="margin:0; font:16px/20px sans-serif"><div style="width:400px"><img src="nope.png" width="1280" height="900" alt="alt text" style="max-width:100%; height:auto"></div><div><span>alt text</span></div></body>"""),
            new Size(800, 600));

        var image = FindBox(root, b => b.Element?.LocalName == "img");
        var span = (InlineBox)FindBox(root, b => b.Element?.LocalName == "span")!;
        image.Should().BeOfType<InlineBox>();
        var spanRect = BorderBoxes(span).Single();
        spanRect.Width.Should().BePositive();
        BorderBoxes((InlineBox)image!).Single().Should().Be(spanRect);

        static List<Rect> BorderBoxes(InlineBox box)
        {
            var rects = new List<Rect>();
            InlineBoxFragments.IsFragmented(box, out var metrics).Should().BeTrue();
            InlineBoxFragments.CollectBorderBoxes(box, metrics!, rects);
            return rects;
        }
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#images-3", section: "15.4.2")]
    public void Inline_broken_img_without_alt_keeps_a_box_sized_by_its_attributes()
    {
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(
            HtmlParser.Parse("""<body style="margin:0"><div><img src="nope.png" width="80" height="30" title="title"></div></body>"""),
            new Size(800, 600));

        var image = FindBox(root, b => b.Element?.LocalName == "img")!;
        (image.Frame.Width, image.Frame.Height).Should().Be((80d, 30d));
    }

    [TestMethod]
    [Spec("css-sizing-3", "https://drafts.csswg.org/css-sizing-3/#box-sizing", section: "5.1")]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#inline-replaced-height", section: "10.6.2")]
    public void Block_level_img_with_border_box_sizing_keeps_its_ratio_in_the_content_box()
    {
        // Chrome: a 480x300 image, width:100% of 240px with a 1px border,
        // has a 238px content box and a 148.75px content height.
        var image = FindImage(Layout(
            """<body style="margin:0"><div style="width:240px"><img src="x.png" style="display:block; box-sizing:border-box; border:1px solid; width:100%; height:auto"></div></body>""",
            intrinsicW: 480, intrinsicH: 300, new Size(800, 600)));

        image.Frame.Width.Should().Be(240);
        image.Frame.Height.Should().Be(150.75);
    }

    [SpecFact]
    [Spec("css-flexbox-1", "https://drafts.csswg.org/css-flexbox-1/#flex-items", section: "4")]
    [Spec("css-grid-2", "https://drafts.csswg.org/css-grid-2/#grid-items", section: "6")]
    public void Each_replaced_child_of_a_flex_or_grid_container_is_its_own_item()
    {
        // The gap separates each image from the previous one (40 + 50,
        // 90 + 40 + 50) and from the following text run (40 + 8), and each
        // grid image starts its own track (200 + 10).
        var root = Layout("""
            <body style="margin:0">
            <div style="display:flex; gap:50px; width:600px">
              <img id="f1" src="a.png"> <img id="f2" src="a.png"> <img id="f3" src="a.png">
            </div>
            <div style="display:grid; grid-template-columns:200px 200px; column-gap:10px">
              <img id="g1" src="a.png"> <img id="g2" src="a.png">
            </div>
            <h3 style="display:flex; gap:8px; margin:0"><img src="a.png">Title</h3></body>
            """, intrinsicW: 40, intrinsicH: 20, new Size(800, 600));

        double X(string id) => PagePosition(root, FindBox(root, b => b.Element?.Id == id)!).X;
        X("f1").Should().BeApproximately(0, 0.5);
        X("f2").Should().BeApproximately(90, 0.5);
        X("f3").Should().BeApproximately(180, 0.5);
        X("g1").Should().BeApproximately(0, 0.5);
        X("g2").Should().BeApproximately(210, 0.5);
        var title = FindBox(root, b => b is TextBox { Text: "Title" })!.Parent!;
        PagePosition(root, title).X.Should().BeApproximately(48, 0.5);
    }

    [SpecFact]
    [Spec("css-flexbox-1", "https://drafts.csswg.org/css-flexbox-1/#algo-main-item", section: "9.2")]
    [Spec("css-grid-2", "https://drafts.csswg.org/css-grid-2/#grid-items", section: "6")]
    public void Replaced_item_uses_its_own_flex_and_grid_item_properties()
    {
        // 500px rows with a 10px gap and 40x30 images. order:-1 moves the
        // second image to the start, so the auto margin pushes the first one
        // to the end (500 - 40); flex:1 grows the second image into
        // the rest of the row (500 - 40 - 10), and its auto height follows the
        // grown width through the natural 4:3 ratio.
        var root = Layout("""
            <body style="margin:0">
            <div style="display:flex; gap:10px; width:500px; height:60px">
              <img id="auto" src="a.png" style="width:40px; margin-left:auto"><img id="first" src="a.png" style="width:40px; order:-1">
            </div>
            <div style="display:flex; gap:10px; width:500px; height:60px; align-items:flex-start">
              <img id="end" src="a.png" style="width:40px; align-self:flex-end"><img id="grow" src="a.png" style="flex:1">
            </div>
            <div style="display:grid; grid-template-columns:100px 100px">
              <img id="col2" src="a.png" style="width:40px; grid-column:2"><img id="right" src="a.png" style="width:40px; justify-self:end">
            </div></body>
            """, intrinsicW: 40, intrinsicH: 30, new Size(800, 600));

        Rect Page(string id)
        {
            var box = FindBox(root, b => b.Element?.Id == id)!;
            var (x, y) = PagePosition(root, box);
            return new Rect(x, y, box.Frame.Width, box.Frame.Height);
        }

        Page("first").X.Should().BeApproximately(0, 0.5);
        Page("auto").X.Should().BeApproximately(460, 0.5);
        Page("auto").Height.Should().BeApproximately(60, 0.5, "align-items:stretch stretches an auto height");
        Page("end").Y.Should().BeApproximately(60 + 30, 0.5, "align-self:flex-end puts it at the bottom of the 60px line");
        Page("grow").X.Should().BeApproximately(50, 0.5);
        Page("grow").Width.Should().BeApproximately(450, 0.5);
        Page("grow").Height.Should().BeApproximately(450 * 30 / 40d, 0.5);
        Page("col2").X.Should().BeApproximately(100, 0.5);
        Page("right").Should().Be(new Rect(60, 120 + 30, 40, 30));
    }

    private static Box.Box? FindBox(Box.Box root, Func<Box.Box, bool> pred)
    {
        if (pred(root))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBox(child, pred) is { } hit)
            {
                return hit;
            }
        }

        return null;
    }

    /// <summary>Border-box origin of <paramref name="target"/> in page coordinates.</summary>
    private static (double X, double Y) PagePosition(Box.Box root, Box.Box target)
    {
        return Walk(root, 0, 0) ?? throw new InvalidOperationException("target not in tree");

        (double, double)? Walk(Box.Box box, double x, double y)
        {
            x += box.Frame.X;
            y += box.Frame.Y;
            if (box == target)
            {
                return (x, y);
            }

            foreach (var child in box.Children)
            {
                if (Walk(child, x + box.Padding.Left + box.Border.Left, y + box.Padding.Top + box.Border.Top) is { } hit)
                {
                    return hit;
                }
            }

            return null;
        }
    }
}
