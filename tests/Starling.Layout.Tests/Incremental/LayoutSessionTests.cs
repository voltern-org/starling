using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.WebAnimations;
using Starling.Dom;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Layout.Incremental;
using Starling.Layout.Text;
using Starling.Layout.Tree;
using Starling.Layout.Verification;
using Starling.Spec;
using Starling.Css.PropertiesValues;

namespace Starling.Layout.Tests.Incremental;

[TestClass]
public sealed class LayoutSessionTests
{
    private static readonly Size Viewport = new(400, 600);

    private static Document Parse(string html)
    {
        var doc = HtmlParser.Parse(html);
        doc.RecordLayoutMutations = true;
        return doc;
    }

    // The reference: a full rebuild of the document as it stands now, the
    // always-correct output the incremental result must match.
    private static BlockBox FullRebuild(Document doc)
        => new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(doc, Viewport);

    private static BlockBox FullRebuildWith(Document doc, string css)
    {
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        return new LayoutEngine(style).LayoutDocument(doc, Viewport);
    }

    private static (LayoutSession Session, MetricRecorder Metrics) SessionWith(string css)
    {
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        var metrics = new MetricRecorder();
        return (new LayoutSession(style, loggerFactory: NullLoggerFactory.Instance), metrics);
    }

    private static Starling.Dom.Text FirstText(Element el)
        => (Starling.Dom.Text)el.FirstChild!;

    // ---- text mutation: the Animations-demo case ----------------------------

    [TestMethod]
    public void Text_change_relays_incrementally_and_matches_full_rebuild()
    {
        var doc = Parse("<body><div id=a>alpha</div><div id=b>beta</div><div id=c>gamma</div></body>");
        using var metrics = new MetricRecorder();
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()), loggerFactory: NullLoggerFactory.Instance);

        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        var baselineFullRebuild = metrics.CountOf("layout.incremental.full_rebuild");
        (metrics.CountOf("layout.incremental.full_rebuild") - baselineFullRebuild + 1).Should().Be(1);

        // Grow the middle div's text so its block (and everything after it) shifts.
        FirstText(doc.GetElementById("b")!).Data =
            "beta beta beta beta beta beta beta beta beta beta beta beta wraps onto lines";

        var baselineRelayout = metrics.CountOf("layout.incremental.relayout");
        var baselineFullRebuild2 = metrics.CountOf("layout.incremental.full_rebuild");
        var incremental = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        // The incremental path was actually taken (not a silent full-rebuild fallback)...
        (metrics.CountOf("layout.incremental.relayout") - baselineRelayout).Should().Be(1);
        (metrics.CountOf("layout.incremental.full_rebuild") - baselineFullRebuild2).Should().Be(0);
        // ...and it matches a full rebuild exactly.
        LayoutVerifier.FindFirstDivergence(incremental, FullRebuild(doc)).Should().BeNull();
    }

    [TestMethod]
    public void Unrelated_clean_siblings_keep_their_geometry_across_a_text_change()
    {
        var doc = Parse("<body><div id=a>alpha</div><div id=b>beta</div><div id=c>gamma</div></body>");
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()));
        var first = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        // #a precedes the change, so its position must be untouched; capture it.
        var aBefore = FindById(first, "a")!.Frame;

        FirstText(doc.GetElementById("c")!).Data = "gamma is now considerably longer than before";
        var after = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        FindById(after, "a")!.Frame.Should().Be(aBefore);
        LayoutVerifier.FindFirstDivergence(after, FullRebuild(doc)).Should().BeNull();
    }

    // ---- attribute mutation --------------------------------------------------

    [TestMethod]
    public void Style_attribute_change_relays_incrementally_and_matches_full_rebuild()
    {
        var doc = Parse("<body><div id=a>alpha</div><div id=b style='height:10px'>beta</div><div id=c>gamma</div></body>");
        using var metrics = new MetricRecorder();
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()), loggerFactory: NullLoggerFactory.Instance);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        // A layout-relevant attribute write — height grows, so #c shifts down.
        doc.GetElementById("b")!.SetAttribute("style", "height:120px");

        var baselineRelayout = metrics.CountOf("layout.incremental.relayout");
        var incremental = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        (metrics.CountOf("layout.incremental.relayout") - baselineRelayout).Should().Be(1);
        LayoutVerifier.FindFirstDivergence(incremental, FullRebuild(doc)).Should().BeNull();
    }

    [TestMethod]
    public void Resizing_a_query_container_restyles_its_cq_descendants()
    {
        var doc = Parse("<body style='margin:0'><div id=c style='width:200px'><div id=t>x</div></div></body>");
        var css = "#c { container-type: inline-size; } #t { width: 50cqw; }";
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        var session = new LayoutSession(style);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        doc.GetElementById("c")!.SetAttribute("style", "width:300px");
        var relaid = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        FindById(relaid, "t")!.Frame.Width.Should().Be(150);
        LayoutVerifier.FindFirstDivergence(relaid, FullRebuildWith(doc, css)).Should().BeNull();
    }

    [TestMethod]
    [Spec("css-contain-3", "https://www.w3.org/TR/css-contain-3/#container-lengths", section: "5.1")]
    public void Resizing_a_query_container_restyles_a_cq_font_size()
    {
        var doc = Parse("<body style='margin:0'><div id=c style='width:200px'><div id=f><div id=t></div></div></div></body>");
        var css = "#c { container-type: inline-size; } #f { font-size: 5cqw; } #t { width: 2em; height: 1px; }";
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        var session = new LayoutSession(style);
        FindById(session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null), "t")!.Frame.Width.Should().Be(20);

        doc.GetElementById("c")!.SetAttribute("style", "width:400px");
        var relaid = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        FindById(relaid, "t")!.Frame.Width.Should().Be(40);
        LayoutVerifier.FindFirstDivergence(relaid, FullRebuildWith(doc, css)).Should().BeNull();
    }

    // ---- structural mutations: reconciled incrementally (Phase 3) ------------

    [TestMethod]
    public void Child_insert_relays_incrementally_and_matches_full_rebuild()
    {
        var doc = Parse("<body><div id=a>alpha</div><div id=b>beta</div></body>");
        using var metrics = new MetricRecorder();
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()), loggerFactory: NullLoggerFactory.Instance);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        var added = doc.CreateElement("div");
        added.AppendChild(doc.CreateTextNode("delta"));
        doc.GetElementById("a")!.ParentNode!.AppendChild(added);

        var baselineRelayout = metrics.CountOf("layout.incremental.relayout");
        var baselineFullRebuild = metrics.CountOf("layout.incremental.full_rebuild");
        var rebuilt = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        (metrics.CountOf("layout.incremental.relayout") - baselineRelayout).Should().Be(1);
        (metrics.CountOf("layout.incremental.full_rebuild") - baselineFullRebuild).Should().Be(0, "only the initial full build happened before this action");
        LayoutVerifier.FindFirstDivergence(rebuilt, FullRebuild(doc)).Should().BeNull();
    }

    [TestMethod]
    public void Child_remove_relays_incrementally_and_matches_full_rebuild()
    {
        var doc = Parse("<body><div id=a>alpha</div><div id=b>beta</div><div id=c>gamma</div></body>");
        using var metrics = new MetricRecorder();
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()), loggerFactory: NullLoggerFactory.Instance);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        var b = doc.GetElementById("b")!;
        b.ParentNode!.RemoveChild(b);

        var baselineRelayout = metrics.CountOf("layout.incremental.relayout");
        var rebuilt = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        (metrics.CountOf("layout.incremental.relayout") - baselineRelayout).Should().Be(1);
        LayoutVerifier.FindFirstDivergence(rebuilt, FullRebuild(doc)).Should().BeNull();
    }

    [TestMethod]
    public void Insert_reuses_unchanged_sibling_boxes_by_identity()
    {
        // §3a: a structural insert must reuse the unchanged siblings' box objects,
        // not rebuild them. Reference-identity across the relayout proves it.
        var doc = Parse("<body><main id=main><section id=a>alpha</section><section id=b>beta</section></main></body>");
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()));
        var first = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        var aBox = FindById(first, "a");
        var bBox = FindById(first, "b");

        var added = doc.CreateElement("section");
        added.AppendChild(doc.CreateTextNode("gamma"));
        doc.GetElementById("main")!.AppendChild(added);

        var after = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        ReferenceEquals(FindById(after, "a"), aBox).Should().BeTrue("unchanged sibling #a is reused, not rebuilt");
        ReferenceEquals(FindById(after, "b"), bBox).Should().BeTrue("unchanged sibling #b is reused, not rebuilt");
        FindById(after, "a")!.Element!.Id.Should().Be("a"); // sanity
        LayoutVerifier.FindFirstDivergence(after, FullRebuild(doc)).Should().BeNull();
    }

    [TestMethod]
    public void TextContent_write_reuses_the_element_box_and_keeps_its_frame()
    {
        // textContent removes and re-inserts the text node: a child splice under
        // the same element, so the element's box survives the relayout.
        var doc = Parse(
            "<body style=\"margin:0\"><div id=base style=\"width:240px;height:200px\">base</div>" +
            "<div id=status style=\"position:absolute;left:0;top:170px;width:240px;height:20px\">running 16 ms</div></body>");
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()));
        var first = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 0);
        var before = FindById(first, "status")!;
        var frame = before.Frame;

        doc.GetElementById("status")!.TextContent = "running 32 ms";
        var after = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 16);

        ReferenceEquals(after, first).Should().BeTrue("incremental reconcile retains the root box");
        ReferenceEquals(FindById(after, "status"), before).Should().BeTrue("a text-only change reuses the element's box");
        FindById(after, "status")!.Frame.Should().Be(frame, "the fixed-size status line keeps its frame");
        LayoutVerifier.FindFirstDivergence(after, FullRebuild(doc)).Should().BeNull();
    }

    [TestMethod]
    public void Positional_selector_restyle_on_insert_is_detected_and_matches_full_rebuild()
    {
        // A geometry-affecting :nth-child rule: inserting at the front shifts every
        // sibling's parity, so the re-cascade + style-equality gate must rebuild the
        // shifted siblings rather than reuse them stale.
        const string css = "section:nth-child(even) { padding-left: 40px; }";
        var doc = Parse("<body><main id=main><section id=a>a</section><section id=b>b</section><section id=c>c</section></main></body>");
        var (session, metrics) = SessionWith(css);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        var lead = doc.CreateElement("section");
        lead.AppendChild(doc.CreateTextNode("lead"));
        var main = doc.GetElementById("main")!;
        main.InsertBefore(lead, main.FirstChild);

        var after = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        LayoutVerifier.FindFirstDivergence(after, FullRebuildWith(doc, css))
            .Should().BeNull("positional restyle must be re-cascaded, not reused stale");
        metrics.Dispose();
    }

    // ---- selector-aware invalidation (plan §7) -------------------------------

    [TestMethod]
    public void Selector_referenced_data_attribute_change_relays_incrementally()
    {
        // Author CSS keyed on a data-* attribute: flipping it must invalidate and
        // relayout, even though the static heuristic treats data-* as cosmetic.
        const string css = "div[data-state=\"open\"] { padding-left: 40px; }";
        var doc = Parse("<body><div id=a data-state=\"closed\">alpha</div><div id=b>beta</div></body>");
        var (session, metrics) = SessionWith(css);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        // The layout pass taught the document which attributes the CSS selects on.
        doc.StyleReferencedAttributes.Should().Contain("data-state");

        var before = doc.LayoutInvalidationVersion;
        doc.GetElementById("a")!.SetAttribute("data-state", "open");
        doc.LayoutInvalidationVersion.Should().Be(before + 1, "a write to a selector-referenced attribute is layout-relevant");

        var baselineRelayout = metrics.CountOf("layout.incremental.relayout");
        var incremental = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        (metrics.CountOf("layout.incremental.relayout") - baselineRelayout).Should().Be(1);
        LayoutVerifier.FindFirstDivergence(incremental, FullRebuildWith(doc, css)).Should().BeNull();
        metrics.Dispose();
    }

    [TestMethod]
    public void Has_selector_forces_full_rebuild_on_structural_change()
    {
        const string css = "main:has(section) { padding: 10px; }";
        var doc = Parse("<body><main id=main><section id=a>a</section></main></body>");
        var (session, metrics) = SessionWith(css);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        var added = doc.CreateElement("section");
        added.AppendChild(doc.CreateTextNode("b"));
        doc.GetElementById("main")!.AppendChild(added);

        var baselineFullRebuild = metrics.CountOf("layout.incremental.full_rebuild");
        var baselineRelayout = metrics.CountOf("layout.incremental.relayout");
        var after = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        (metrics.CountOf("layout.incremental.full_rebuild") - baselineFullRebuild).Should().Be(1, "a :has rule forces structural full rebuild");
        (metrics.CountOf("layout.incremental.relayout") - baselineRelayout).Should().Be(0);
        LayoutVerifier.FindFirstDivergence(after, FullRebuildWith(doc, css)).Should().BeNull();
        metrics.Dispose();
    }

    [TestMethod]
    public void Insert_inline_between_blocks_rewraps_anonymous_correctly()
    {
        // Mixed content: a block, then text — the text is in an anonymous block.
        var doc = Parse("<body><div id=host><p>block</p>tail text</div></body>");
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()), loggerFactory: NullLoggerFactory.Instance);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        // Insert a bare text node before the <p> — changes how inline runs bucket.
        var host = doc.GetElementById("host")!;
        host.InsertBefore(doc.CreateTextNode("lead text "), host.FirstChild);

        var rebuilt = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        LayoutVerifier.FindFirstDivergence(rebuilt, FullRebuild(doc))
            .Should().BeNull("localized anonymous re-wrapping must match a full build");
    }

    // ---- a no-op frame reuses everything and stays correct -------------------

    [TestMethod]
    public void Frame_with_no_mutations_reuses_the_whole_tree()
    {
        var doc = Parse("<body><div id=a>alpha</div><div id=b>beta</div></body>");
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()), loggerFactory: NullLoggerFactory.Instance);
        var first = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        var again = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        again.Should().BeSameAs(first);
        LayoutVerifier.FindFirstDivergence(again, FullRebuild(doc)).Should().BeNull();
    }

    [TestMethod]
    public void Mutations_around_a_block_inside_an_inline_match_full_rebuild()
    {
        // CSS 2.1 §9.2.1.1 splits #s around #d. Edits inside the block, to the
        // split inline itself and to its children must give the same tree as a
        // full build.
        var doc = Parse("<body><p>x</p><span id=s>before<div id=d>block</div>after</span><p>y</p></body>");
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()), loggerFactory: NullLoggerFactory.Instance);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        FirstText(doc.GetElementById("d")!).Data = "block text that is long enough to wrap onto a second line in a 400px viewport";
        LayoutVerifier.FindFirstDivergence(session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null), FullRebuild(doc))
            .Should().BeNull("a text edit inside the block");

        doc.GetElementById("s")!.SetAttribute("style", "font-size:30px");
        LayoutVerifier.FindFirstDivergence(session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null), FullRebuild(doc))
            .Should().BeNull("a style change on the split inline");

        var added = doc.CreateElement("div");
        added.AppendChild(doc.CreateTextNode("second block"));
        doc.GetElementById("s")!.AppendChild(added);
        LayoutVerifier.FindFirstDivergence(session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null), FullRebuild(doc))
            .Should().BeNull("a block appended to the split inline");

        var em = doc.CreateElement("em");
        em.AppendChild(doc.CreateTextNode("tail"));
        doc.GetElementById("s")!.ParentNode!.AppendChild(em);
        LayoutVerifier.FindFirstDivergence(session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null), FullRebuild(doc))
            .Should().BeNull("an inline appended next to the split inline");
    }

    // ---- the in-session dual-run safety net (plan §2g) -----------------------

    [TestMethod]
    public void Self_verification_passes_across_a_sequence_of_text_changes()
    {
        var doc = Parse("<body><div id=a>alpha</div><div id=b>beta</div><div id=c>gamma</div></body>");
        using var metrics = new MetricRecorder();
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()), loggerFactory: NullLoggerFactory.Instance) { VerifyAgainstFullRebuild = true };

        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        var baselineVerifyOk = metrics.CountOf("layout.incremental.verify_ok");
        var baselineDivergent = metrics.CountOf("layout.incremental.divergent");
        var baselineRelayout = metrics.CountOf("layout.incremental.relayout");

        FirstText(doc.GetElementById("b")!).Data = "beta grew a lot longer than it used to be and wraps";
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        FirstText(doc.GetElementById("a")!).Data = "alpha";
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        (metrics.CountOf("layout.incremental.verify_ok") - baselineVerifyOk).Should().Be(2);
        (metrics.CountOf("layout.incremental.divergent") - baselineDivergent).Should().Be(0);
        (metrics.CountOf("layout.incremental.relayout") - baselineRelayout).Should().Be(2);
    }

    // ---- form-control value: the todo-input typing case ---------------------

    [TestMethod]
    public void Input_value_change_relays_the_synthesized_label_incrementally()
    {
        // Typing into a text field sets Element.InputValue; the box tree's label
        // text (a synthesized TextBox) reads from it. Because incremental layout
        // is the default, the value change must record a layout mutation — without
        // it the reconciler reuses the stale, empty input box and the typed text
        // never appears.
        var doc = Parse("<body><input id=field type=text></body>");
        using var metrics = new MetricRecorder();
        var session = new LayoutSession(new StyleEngine(new CustomPropertyRegistry()), loggerFactory: NullLoggerFactory.Instance);

        var baselineFullRebuild = metrics.CountOf("layout.incremental.full_rebuild");
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        (metrics.CountOf("layout.incremental.full_rebuild") - baselineFullRebuild).Should().Be(1);

        doc.GetElementById("field")!.InputValue = "Buy milk";
        var after = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        AllText(after).Should().Contain("Buy milk",
            "the typed value must reach the synthesized input label after a relayout");
        LayoutVerifier.FindFirstDivergence(after, FullRebuild(doc)).Should().BeNull();
    }

    [SpecFact]
    [Spec("css-properties-values-api-1", "https://www.w3.org/TR/css-properties-values-api-1/#animation-behavior-of-custom-properties", "2.6")]
    public void An_animated_custom_property_relays_the_box_that_reads_it()
    {
        const string css = """
            @property --x { syntax: "<length>"; inherits: true; initial-value: 0px; }
            @keyframes grow { from { --x: 0px } to { --x: 100px } }
            section { animation: grow 1s linear }
            #d { width: var(--x); height: 10px }
            """;
        var doc = Parse("<body><section><div id=d></div></section></body>");
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        var session = new LayoutSession(style, loggerFactory: NullLoggerFactory.Instance);

        style.AnimationEngine.Tick(0);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 0);
        style.AnimationEngine.Tick(500);
        var after = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 500);

        FindById(after, "d")!.Frame.Width.Should().Be(50);
    }

    [SpecFact]
    [Spec("css-animations-1", "https://www.w3.org/TR/css-animations-1/#animation-fill-mode", "3.9")]
    [DataRow("none", 20)]
    [DataRow("forwards", 100)]
    [DataRow("backwards", 20)]
    public void An_element_that_stops_animating_between_frames_lays_out_with_its_fill(string fill, int width)
    {
        var css = $$"""
            @keyframes grow { from { width: 0px } to { width: 100px } }
            #d { width: 20px; height: 10px; animation: grow 300ms linear {{fill}} }
            #e { width: 20px; height: 10px; animation: grow 1s linear infinite }
            """;
        var doc = Parse("<body><div id=d></div><div id=e></div></body>");
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        var session = new LayoutSession(style, loggerFactory: NullLoggerFactory.Instance);

        style.AnimationEngine.Tick(0);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 0);
        style.AnimationEngine.Tick(100);
        FindById(session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 100), "d")!.Frame.Width.Should().BeApproximately(100d / 3, 0.01);
        style.AnimationEngine.Tick(500);
        var after = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 500);

        FindById(after, "d")!.Frame.Width.Should().Be(width);
        FindById(after, "e")!.Frame.Width.Should().Be(50);
    }

    [SpecFact]
    [Spec("web-animations-1", "https://www.w3.org/TR/web-animations-1/#canceling-an-animation-section", "4.4.16")]
    public void An_element_whose_animation_is_cancelled_between_frames_lays_out_with_its_own_style()
    {
        const string css = """
            #d { width: 20px; height: 10px }
            #e { width: 20px; height: 10px; animation: grow 1s linear infinite }
            @keyframes grow { from { width: 0px } to { width: 100px } }
            """;
        var doc = Parse("<body><div id=d></div><div id=e></div></body>");
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        var session = new LayoutSession(style, loggerFactory: NullLoggerFactory.Instance);
        var keyframes = KeyframeList.Create(
            [
                new KeyframeInput(null, Easing.Linear, null, [KeyframeProperty.Parse("width", "0px")]),
                new KeyframeInput(null, Easing.Linear, null, [KeyframeProperty.Parse("width", "100px")]),
            ], out _);
        var timing = EffectTiming.Default.With(new OptionalEffectTiming { Duration = new IterationDuration.Milliseconds(1000) }, out _);
        var animations = style.AnimationEngine.Document;
        var animation = new WebAnimation(animations, new KeyframeEffect(doc.GetElementById("d")!, keyframes, timing), animations.Timeline);
        animation.Play();

        style.AnimationEngine.Tick(0);
        session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 0);
        style.AnimationEngine.Tick(500);
        FindById(session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 500), "d")!.Frame.Width.Should().Be(50);
        animation.Cancel();
        style.AnimationEngine.Tick(516);
        var after = session.Layout(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: 516);

        FindById(after, "d")!.Frame.Width.Should().Be(20);
    }

    private static IEnumerable<string> AllText(Box.Box box)
    {
        if (box is Box.TextBox { Text: { Length: > 0 } t })
        {
            yield return t;
        }

        foreach (var child in box.Children)
        {
            foreach (var nested in AllText(child))
            {
                yield return nested;
            }
        }
    }

    private static Box.Box? FindById(Box.Box box, string id)
    {
        if (box.Element?.Id == id)
        {
            return box;
        }

        foreach (var child in box.Children)
        {
            if (FindById(child, id) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // A rule that targets ::before or ::after without content creates no box, so an element it matches keeps its
    // boxes when a change matches it again. The root element has no parent box to rebuild it in.
    [TestMethod]
    public void Rematch_under_a_pseudo_element_rule_without_content_keeps_the_box_tree()
    {
        const string Css = "*, ::before, ::after { box-sizing: border-box } .on p { color: rgb(0, 0, 255) }";
        var doc = Parse("<body><p>one</p><div>two</div></body>");
        var (session, _) = SessionWith(Css);
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        var root = session.Root;

        doc.DocumentElement!.SetAttribute("class", "on");
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        session.Root.Should().BeSameAs(root);
        session.FrameRebuilds.Should().Be(1, "only the first frame builds every box");
        LayoutVerifier.FindFirstDivergence(session.Root!, FullRebuildWith(doc, Css)).Should().BeNull();
    }

    // The root element's box takes a paint or layout style in place, like any other element's box.
    [TestMethod]
    [DataRow(".on { color: rgb(0, 0, 255) }")]
    [DataRow(".on { font-size: 20px }")]
    public void Restyle_of_the_root_element_keeps_the_box_tree(string css)
    {
        var doc = Parse("<body><p>one</p><div>two</div></body>");
        var (session, _) = SessionWith(css);
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        var root = session.Root;

        doc.DocumentElement!.SetAttribute("class", "on");
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);

        session.Root.Should().BeSameAs(root);
        session.FrameRebuilds.Should().Be(1, "only the first frame builds every box");
        LayoutVerifier.FindFirstDivergence(session.Root!, FullRebuildWith(doc, css)).Should().BeNull();
    }

    // A sheet of any kind restyles the elements whose styles it changes and rebuilds their boxes, and the boxes that
    // hold generated content, whose rules no element style shows. Other boxes stay.
    [TestMethod]
    [Spec("cssom-1", "https://www.w3.org/TR/cssom-1/#add-a-css-style-sheet", section: "6.2.4")]
    [DataRow(".b { margin-top: 10px } .b::before { content: 'x' }")]
    [DataRow(".b { margin-top: 10px } @keyframes k { to { color: red } }")]
    [DataRow("@layer a; @layer a { .b { margin-top: 10px } }")]
    [DataRow("@layer z, a; @layer z { p { color: rgb(255, 0, 0) } } .b { margin-top: 10px }")]
    [DataRow("@property --m { syntax: '<length>'; inherits: false; initial-value: 10px } .b { margin-top: var(--m) }")]
    [DataRow("@counter-style star { system: cyclic; symbols: '*'; suffix: ' ' } .b { margin-top: 10px }")]
    [DataRow("@font-face { font-family: f; src: url(f.woff) } .b { margin-top: 10px; font-family: f }")]
    [DataRow("@container (min-width: 1px) { .b { color: rgb(0, 128, 0) } } .b { margin-top: 10px }")]
    [DataRow("@media (min-width: 1px) { .b { margin-top: 10px } } @supports (display: grid) { .b { padding-left: 2px } }")]
    public void Adding_and_removing_a_sheet_keeps_the_boxes_it_does_not_change(string added)
    {
        const string Css = "@layer a; p { color: rgb(0, 0, 255) } li { list-style-type: star }";
        var doc = Parse("<head></head><body><p class=b id=p>one</p><div id=d>two</div><ul><li id=li>x</li></ul></body>");
        var (session, _) = SessionWith(Css);
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        var unchanged = FindById(session.Root!, "d");

        var element = doc.CreateElement("style");
        element.TextContent = added;
        doc.Head!.AppendChild(element);
        session.Style.AddStyleSheet(CssParser.ParseStyleSheet(added));
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        FindById(session.Root!, "p")!.Style!.Get(Starling.Css.Properties.PropertyId.MarginTop).ToString().Should().Be("10px");
        // A layout of the document itself would take its style change log from the session.
        var reference = FullRebuildWith(HtmlParser.Parse(HtmlSerializer.SerializeNode(doc.DocumentElement!)), Css + added);
        LayoutVerifier.FindFirstDivergence(session.Root!, reference).Should().BeNull();
        MarkerText(session.Root!).Should().Be(MarkerText(reference));

        doc.Head.RemoveChild(element);
        session.Style.ClearAuthorStyleSheets();
        session.Style.AddStyleSheet(CssParser.ParseStyleSheet(Css));
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        session.FrameRebuilds.Should().Be(1, "only the first frame builds every box");
        var after = FullRebuildWith(doc, Css);
        LayoutVerifier.FindFirstDivergence(session.Root!, after).Should().BeNull();
        MarkerText(session.Root!).Should().Be(MarkerText(after));

        FindById(session.Root!, "d").Should().BeSameAs(unchanged);

        static string? MarkerText(Box.Box root)
            => FindById(root, "li")!.Children.SelectMany(child => child.Children.Prepend(child)).OfType<MarkerBox>()
                .Select(marker => marker.Content.ToString()).SingleOrDefault();
    }

    // A sheet change that leaves the rules alone, such as a link whose sheet never loaded, keeps every box. New font
    // faces reach layout as another measurer, which measures every text run again.
    [TestMethod]
    public void A_sheet_change_without_new_rules_keeps_the_box_tree_until_the_measurer_changes()
    {
        const string Css = "p { color: rgb(0, 0, 255) }";
        var doc = Parse("<head></head><body><p>one</p><div>two</div></body>");
        var (session, _) = SessionWith(Css);
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        var root = session.Root;

        var link = doc.CreateElement("link");
        link.SetAttribute("rel", "stylesheet");
        doc.Head!.AppendChild(link);
        doc.Head.RemoveChild(link);
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        session.Root.Should().BeSameAs(root);
        session.FrameRebuilds.Should().Be(1);

        var tall = new TallLineMeasurer();
        session.LayoutFrame(doc, Viewport, tall, nowMs: null);
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(Css));
        LayoutVerifier.FindFirstDivergence(session.Root!, new LayoutEngine(style, tall).LayoutDocument(doc, Viewport)).Should().BeNull();
    }

    // Only the boxes of elements whose image changed read the new images. A CSS image reaches only image markers.
    [TestMethod]
    public void An_image_arriving_rebuilds_only_the_boxes_that_show_it()
    {
        const string Css = "img { display: block }";
        var doc = Parse("<body><img id=a alt=A><img id=b alt=B><p id=p>text</p><ul><li id=li style='list-style-image: url(m.png)'>x</li><li id=plain>y</li></ul></body>");
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(Css));
        var images = new ElementImages();
        var session = new LayoutSession(style, images, NullLoggerFactory.Instance);
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        var paragraph = FindById(session.Root!, "p");
        var other = FindById(session.Root!, "b");
        var plain = FindById(session.Root!, "plain");

        images.Load(doc.GetElementById("a")!, 40, 30);
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        FindById(session.Root!, "a").Should().BeOfType<ImageBox>().Which.Frame.Height.Should().Be(30);

        images.LoadCss("m.png");
        session.LayoutFrame(doc, Viewport, DefaultTextMeasurer.Instance, nowMs: null);
        FindById(session.Root!, "li")!.Children.SelectMany(child => child.Children.Prepend(child)).OfType<MarkerBox>().Single()
            .Content.Should().BeOfType<MarkerContent.Image>();

        session.FrameRebuilds.Should().Be(1, "only the first frame builds every box");
        FindById(session.Root!, "p").Should().BeSameAs(paragraph);
        FindById(session.Root!, "b").Should().BeSameAs(other);
        FindById(session.Root!, "plain").Should().BeSameAs(plain);
        LayoutVerifier.FindFirstDivergence(session.Root!, new LayoutEngine(style, images: images).LayoutDocument(doc, Viewport)).Should().BeNull();
    }

    private sealed class ElementImages : IImageResolver
    {
        private readonly DecodedImage _image = DecodedImage.CreatePooled(1, 1, span => span.Fill(0xff));
        private readonly Dictionary<Element, (double Width, double Height)> _sizes = [];

        public int Version { get; private set; }

        public void Load(Element element, double width, double height)
        {
            _sizes[element] = (width, height);
            Version++;
        }

        private readonly HashSet<string> _urls = [];

        public void LoadCss(string url)
        {
            _urls.Add(url);
            Version++;
        }

        public bool TryResolve(Element element, out ResolvedImage image)
        {
            if (_sizes.TryGetValue(element, out var size))
            {
                image = new ResolvedImage(NaturalSize.Of(size.Width, size.Height), _image);
                return true;
            }

            image = default;
            return false;
        }

        public bool TryResolveUrl(string url, out ImageSource image)
        {
            image = _image;
            return _urls.Contains(url);
        }
    }

    private sealed class TallLineMeasurer : ITextMeasurer
    {
        private readonly DefaultTextMeasurer _inner = DefaultTextMeasurer.Instance;

        public double MeasureWidth(string text, double fontSize, FontSpec spec) => _inner.MeasureWidth(text, fontSize, spec);

        public ShapedRun Shape(string text, double fontSize, FontSpec spec) => _inner.Shape(text, fontSize, spec);

        public double NormalLineHeight(double fontSize, FontSpec spec) => 3 * _inner.NormalLineHeight(fontSize, spec);

        public double Baseline(double fontSize, FontSpec spec) => _inner.Baseline(fontSize, spec);

        public double XHeight(double fontSize, FontSpec spec) => _inner.XHeight(fontSize, spec);

        public CharWidths? CharWidths(double fontSize, FontSpec spec) => _inner.CharWidths(fontSize, spec);
    }

    private sealed class MetricRecorder : IDisposable
    {
        private readonly MeterListener _l = new();
        private readonly ConcurrentDictionary<string, double> _v = new();

        public MetricRecorder()
        {
            _l.InstrumentPublished = (inst, lst) =>
            {
                if (inst.Meter.Name == StarlingTelemetry.SourceName)
                {
                    lst.EnableMeasurementEvents(inst);
                }
            };
            _l.SetMeasurementEventCallback<double>((inst, m, t, s) => Add(inst.Name, m));
            _l.SetMeasurementEventCallback<long>((inst, m, t, s) => Add(inst.Name, m));
            _l.Start();
        }

        private void Add(string n, double m) => _v.AddOrUpdate(n, m, (_, p) => p + m);
        public double CountOf(string name) => _v.TryGetValue(name, out var x) ? x : 0d;
        public void Dispose() => _l.Dispose();
    }
}
