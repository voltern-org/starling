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
/// Container-relative lengths and <c>@container</c> size queries resolve against
/// the laid-out query container, not the viewport.
/// </summary>
[TestClass]
[Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#container-lengths", section: "5.1")]
public sealed class QueryContainerLayoutTests
{
    private static readonly Size Viewport = new(800, 600);

    private static BlockBox Layout(string css, string body)
    {
        var style = new StyleEngine(new CustomPropertyRegistry())
        {
            MediaContext = new MediaContext(ViewportWidthPx: Viewport.Width, ViewportHeightPx: Viewport.Height),
        };
        style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        return new LayoutEngine(style).LayoutDocument(HtmlParser.Parse($"<body style=\"margin:0\">{body}</body>"), Viewport);
    }

    [TestMethod]
    public void Cq_units_resolve_against_the_container_content_box()
    {
        var root = Layout(
            """
            .c { width: 400px; container-type: inline-size; }
            .t { inline-size: calc(min(100cqw - 4rem, 71.25rem) - 2px); height: 10cqh; }
            .s { width: 300px; height: 100px; padding: 10px; border: 5px solid; container-type: size; }
            .u { width: 10cqw; height: 50cqh; }
            """,
            "<div class=c><div id=t class=t></div></div><div class=s><div id=u class=u></div></div>");

        FindBox(root, "t")!.Frame.Width.Should().Be(334, "100cqw is the 400px container, not the 800px viewport");
        FindBox(root, "t")!.Frame.Height.Should().Be(60, "an inline-size container has no block axis, so cqh uses the viewport");
        var u = FindBox(root, "u")!.Frame;
        (u.Width, u.Height).Should().Be((30d, 50d), "a size container answers both axes with its content box");
    }

    [TestMethod]
    public void Nested_container_sized_in_outer_cq_units_resolves_its_descendants()
    {
        var root = Layout(
            """
            .outer { width: 400px; container-type: inline-size; }
            .inner { width: 50cqw; container-type: inline-size; }
            .n { width: 50cqw; height: 1px; }
            """,
            "<div class=outer><div class=inner><div id=n class=n></div></div></div>");

        FindBox(root, "n")!.Frame.Width.Should().Be(100);
    }

    [TestMethod]
    [Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#container-rule", section: "5.1")]
    public void Container_size_query_evaluates_against_the_container()
    {
        var root = Layout(
            """
            .c { width: 400px; container-type: inline-size; }
            .q { height: 20px; }
            @container (min-width: 500px) { .q { height: 50px; } }
            @container (max-width: 450px) { .q { width: 10px; } }
            """,
            "<div class=c><div id=q class=q></div></div>");

        var q = FindBox(root, "q")!.Frame;
        (q.Width, q.Height).Should().Be((10d, 20d), "the 400px container matches max-width: 450px and not min-width: 500px");
    }

    [TestMethod]
    [Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#container-rule", section: "3.2")]
    public void Container_query_without_an_eligible_container_does_not_match()
    {
        const string css = """
            .q { height: 5px; width: 10cqw; }
            @container (min-width: 500px) { .q { height: 44px; } }
            """;
        var none = Layout(css, "<div style=\"width:300px\"><div id=q class=q></div></div>");

        // cq* units still fall back to the small viewport.
        FindBox(none, "q")!.Frame.Should().Be(new Rect(0, 0, 80, 5));

        // A container exactly as wide as the viewport still matches.
        var full = Layout(css, "<div style=\"container-type:inline-size\"><div id=q class=q></div></div>");
        FindBox(full, "q")!.Frame.Height.Should().Be(44);
    }

    [TestMethod]
    [Spec("css-conditional-5", "https://www.w3.org/TR/css-conditional-5/#size-container")]
    [DataRow("horizontal-tb", "inline-size", "block-size")]
    [DataRow("vertical-rl", "block-size", "inline-size")]
    public void Logical_queries_follow_the_containers_writing_mode(string mode, string widthAxis, string heightAxis)
    {
        var root = Layout($$"""
            .c { writing-mode: {{mode}}; width: 120px; height: 80px; container-type: size; }
            #q { writing-mode: horizontal-tb; width: 5px; height: 5px; }
            @container (min-{{widthAxis}}: 120px) and ({{heightAxis}} = 80px) { #q { width: 20px; } }
            @container ({{widthAxis}} < 120px) { #q { height: 30px; } }
            """, "<div class=c><div id=q></div></div>");

        var box = FindBox(root, "q")!;
        (box.Frame.Width, box.Frame.Height).Should().Be((20d, 5d));
    }

    [TestMethod]
    [Spec("css-conditional-5", "https://www.w3.org/TR/css-conditional-5/#container-queries")]
    public void Compound_query_uses_one_ancestor_that_supports_every_axis()
    {
        var root = Layout("""
            .outer { container: panel / size; width: 300px; height: 100px; }
            .inner { container: panel / inline-size; width: 60px; height: 50px; }
            #q { width: 5px; height: 5px; }
            @container panel (width < 100px) or (height < 100px) { #q { width: 20px; } }
            @container panel (width = 300px) and (height = 100px) { #q { height: 30px; } }
            """, "<div class=outer><div class=inner><div id=q></div></div></div>");

        var box = FindBox(root, "q")!;
        (box.Frame.Width, box.Frame.Height).Should().Be((5d, 30d));
    }

    [TestMethod]
    [Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#container-rule", section: "3.2")]
    [Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#container-name", section: "4.2")]
    public void Named_query_selects_the_nearest_container_with_that_name()
    {
        var root = Layout(
            """
            .q { height: 5px; }
            .named { container: sig / inline-size; width: 600px; }
            .listed { container: other sig / inline-size; width: 600px; }
            .unnamed { container-type: inline-size; width: 600px; }
            .typeless { container-name: sig; width: 600px; }
            .narrow { container: sig / inline-size; width: 300px; }
            @container sig (width >= 28.5rem) { .q { height: 44px; } }
            """,
            """
            <div class=named><div class=q id=k1></div></div>
            <div class=unnamed><div class=q id=k3></div></div>
            <div class=typeless><div class=q id=k7></div></div>
            <div class=unnamed><div class=typeless><div class=q id=k8></div></div></div>
            <div class=listed><div class=q id=k9></div></div>
            <div class=named><div class=unnamed style="width:300px"><div class=q id=k10></div></div></div>
            <div class=named><div class=narrow><div class=q id=k11></div></div></div>
            """);

        string[] ids = ["k1", "k3", "k7", "k8", "k9", "k10", "k11"];
        ids.Select(id => FindBox(root, id)!.Frame.Height).Should().Equal(44, 5, 5, 5, 44, 44, 5);
    }

    [TestMethod]
    [Spec("css-sizing-4", "https://drafts.csswg.org/css-sizing-4/#aspect-ratio", section: "5")]
    public void Cqh_resolves_against_a_ratio_sized_container()
    {
        var root = Layout(
            """
            .row { display: flex; align-items: flex-start; }
            .c { width: 180px; aspect-ratio: 9 / 10; container-type: size; }
            #k { height: 100cqh; }
            #m { block-size: calc(100cqh - 64px); }
            """,
            "<div id=b class=c><div id=k></div></div><div class=row><div id=f class=c><div id=m></div></div></div>");

        FindBox(root, "b")!.Frame.Height.Should().Be(200, "the viewport-sized first pass must not grow the size container");
        FindBox(root, "k")!.Frame.Height.Should().Be(200);
        FindBox(root, "f")!.Frame.Height.Should().Be(200);
        FindBox(root, "m")!.Frame.Height.Should().Be(136);
    }

    [TestMethod]
    [Spec("css-contain-2", "https://drafts.csswg.org/css-contain-2/#containment-size", section: "3.1")]
    public void Container_is_not_sized_by_its_own_cq_descendant()
    {
        // Size containment keeps the auto-height container empty-sized, so its
        // child's 50cqh is 0 and max() gives 200px that overflows the container.
        var root = Layout(
            """
            .s { width: 300px; container-type: size; }
            .k { height: max(200px, 50cqh); }
            """,
            "<div id=s class=s><div id=k class=k></div></div>");

        FindBox(root, "k")!.Frame.Height.Should().Be(200);
        FindBox(root, "s")!.Frame.Height.Should().Be(0);
    }

    [TestMethod]
    public void Container_query_on_a_nested_container_follows_the_inner_size()
    {
        // The inner container is 400px when styled against the viewport and
        // 200px once the outer container is measured, so the query on .n only
        // matches on the pass after that.
        var root = Layout(
            """
            .outer { width: 400px; container-type: inline-size; }
            .inner { width: 50cqw; container-type: inline-size; }
            .n { height: 10px; }
            @container (max-width: 250px) { .n { height: 30px; } }
            """,
            "<div class=outer><div class=inner><div id=n class=n></div></div></div>");

        FindBox(root, "n")!.Frame.Height.Should().Be(30);
    }

    [TestMethod]
    public void Relayout_after_a_container_resize_matches_a_fresh_layout()
    {
        // Each script-forced layout of a document uses a new style engine. The
        // second layout must not answer with the container sizes of the first.
        const string css = """
            .outer { container-type: inline-size; }
            .inner { width: 50cqw; container-type: inline-size; }
            .n { width: 50cqw; height: 10px; }
            @container (max-width: 250px) { .n { height: 30px; } }
            """;
        var document = HtmlParser.Parse(
            "<body style=\"margin:0\"><div id=o class=outer style=\"width:400px\"><div class=inner><div id=n class=n></div></div></div></body>");
        var first = FindBox(LayoutAgain(css, document), "n")!.Frame;
        (first.Width, first.Height).Should().Be((100d, 30d));

        document.GetElementById("o")!.SetAttribute("style", "width:600px");
        var second = FindBox(LayoutAgain(css, document), "n")!.Frame;
        (second.Width, second.Height).Should().Be((150d, 10d), "the 300px inner container no longer matches max-width: 250px");

        document.GetElementById("o")!.SetAttribute("style", "width:400px");
        var third = FindBox(LayoutAgain(css, document), "n")!.Frame;
        (third.Width, third.Height).Should().Be((100d, 30d));
    }

    private static BlockBox LayoutAgain(string css, Starling.Dom.Document document)
    {
        var style = new StyleEngine(new CustomPropertyRegistry())
        {
            MediaContext = new MediaContext(ViewportWidthPx: Viewport.Width, ViewportHeightPx: Viewport.Height),
        };
        style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        return new LayoutEngine(style).LayoutDocument(document, Viewport);
    }

    [TestMethod]
    public void Identical_subtrees_in_containers_of_different_sizes_resolve_separately()
    {
        // The second and third containers share one computed style, so their
        // children have the same sharing key; each child must still resolve
        // 50cqw against its own container (Chrome: 50, 50, 100).
        var root = Layout(
            """
            .g { display: grid; grid-template-columns: 100px 100px 200px; }
            .c { container-type: inline-size; }
            .k { width: 50cqw; height: 10px; }
            """,
            "<div id=g class=g><div class=c><div class=k></div></div><div class=c><div class=k></div></div><div class=c><div class=k></div></div></div>");

        var k = FindBox(root, "g")!.Children.Select(c => c.Children[0].Frame).ToArray();
        k.Select(f => f.Width).Should().Equal(50d, 50d, 100d);
    }

    [TestMethod]
    public void Descendants_inherit_the_container_resolved_value()
    {
        var root = Layout(
            """
            .c { width: 400px; container-type: inline-size; }
            .t { line-height: 10cqw; }
            """,
            "<div class=c><div class=t><div id=k>x</div></div></div>");

        FindBox(root, "k")!.Frame.Height.Should().Be(40, "k inherits 10cqw of the 400px container, not of the viewport");
    }

    [TestMethod]
    public void Font_size_in_cq_units_resolves_against_the_container()
    {
        // Expected values from Chrome. An element's own font-size resolves
        // against its nearest ancestor container, not against itself.
        var root = Layout(
            """
            .s { width: 400px; height: 300px; container-type: size; }
            .i { width: 400px; container-type: inline-size; }
            .k { width: 1em; height: 1px; }
            .n { width: 200px; container-type: inline-size; font-size: 10cqw; }
            .lh { line-height: 2em; font-size: 5cqw; }
            """,
            """
            <div class=s>
            <div id=w class=k style="font-size:5cqw"></div>
            <div id=h class=k style="font-size:10cqh"></div>
            <div id=i class=k style="font-size:5cqi"></div>
            <div id=b class=k style="font-size:10cqb"></div>
            <div id=mn class=k style="font-size:10cqmin"></div>
            <div id=mx class=k style="font-size:10cqmax"></div>
            <div style="font-size:5cqw"><div id=em style="width:2em;height:1px"></div></div>
            </div>
            <div class=i>
            <div class=n><div id=own class=k></div></div>
            <div id=lh class=lh>x</div>
            </div>
            <div id=none class=k style="font-size:5cqw"></div>
            """);

        string[] ids = ["w", "h", "i", "b", "mn", "mx", "em", "own", "none"];
        ids.Select(id => FindBox(root, id)!.Frame.Width).Should().Equal(20d, 30d, 20d, 30d, 30d, 40d, 40d, 40d, 40d);
        FindBox(root, "lh")!.Frame.Height.Should().Be(40, "line-height 2em follows the 20px container-relative font size");
    }

    [TestMethod]
    public void Pseudo_element_cq_units_resolve_against_the_container()
    {
        var root = Layout(
            """
            .c { width: 400px; container-type: inline-size; }
            .p::before { content: "x"; display: inline-block; width: 50cqw; height: 1px; }
            """,
            "<div class=c><div id=p class=p></div></div>");

        // p > anonymous block > ::before
        FindBox(root, "p")!.Children[0].Children[0].Frame.Width.Should().Be(200);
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
