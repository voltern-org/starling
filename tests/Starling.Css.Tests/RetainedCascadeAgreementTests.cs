// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Css.Cascade;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.PropertiesValues;
using Starling.Css.Selectors;
using Starling.Dom;
using Starling.Spec;

namespace Starling.Css.Tests;

/// <summary>After every change, the styles a retained cascade cache brings up
/// to date equal the styles a new engine computes from scratch, and the cache
/// reports each element whose style values changed.</summary>
[TestClass]
public sealed class RetainedCascadeAgreementTests
{
    private const int Rounds = 120;

    private static readonly (PropertyId Id, string Name)[] Properties =
        [.. PropertyRegistry.All.Select(static id => (id, PropertyRegistry.Name(id)))];

    private static readonly string[] Tags = ["div", "span", "p", "section", "li", "input", "details"];

    private static readonly (string Name, string[] Values)[] FormAttributes =
    [
        ("type", ["checkbox", "text", "email", "CHECKBOX"]),
        ("checked", [""]),
        ("disabled", [""]),
        ("required", [""]),
        ("readonly", [""]),
        ("placeholder", ["p"]),
        ("value", ["", "x", "a@b"]),
    ];
    private static readonly string[] Classes = ["a", "b", "c", "d"];

    private static readonly string[] Simples =
    [
        ".a", ".b", ".c", ".d", "#i3", "#i7", "[id]", "[id='i7']", "[data-x]", "[data-x='1']", ":hover", ":focus", ":focus-visible",
        ":active", ":focus-within", ":target", ":empty", ":first-child", ":last-child", ":only-child",
        ":nth-child(2n+1)", ":nth-of-type(2)", ":nth-last-child(2)", ":not(.b)", ":is(.c, .d)", ":is(.c .d)",
        ":has(> .a)", ":has(.b)", ":has(+ .c)", ":has(~ [data-x])", ":has(:hover)", ":defined", ":nth-child(odd of .a)",
        ":lang(fr)", ":dir(rtl)", "[dir=rtl]", ":checked", ":disabled", ":enabled", ":required", ":invalid",
        ":placeholder-shown", ":read-only", ":host", "[part]", ":open", ":scope", "[type=checkbox]", "[type=checkbox s]",
        ":host(.a)", ":host-context(.b)",
    ];

    private static readonly string[] Combinators = [" ", " > ", " + ", " ~ "];

    private const string SvgNamespace = "http://www.w3.org/2000/svg";

    private static readonly (string Name, string[] Values)[] PresentationAttributes =
    [
        ("fill", ["rgb(255, 0, 0)", "rgb(0, 0, 255)"]),
        ("stop-color", ["rgb(0, 128, 0)", "rgb(1, 2, 3)"]),
        ("stroke-width", ["2", "5px"]),
        ("opacity", ["0.5", "1"]),
        ("display", ["none", "inline"]),
    ];

    private static readonly string[] Declarations =
    [
        "color: rgb(200, 10, 10)", "background-color: rgb(10, 200, 10)", "margin-left: 7px", "font-size: 1.25em",
        "--v: 9px", "width: var(--v, 3px)", "padding-left: var(--r)", "--r: 4px", "outline: 2px solid",
        "display: none", "line-height: 2", "text-decoration-line: underline", "--w: attr(data-x)",
        "margin-right: attr(data-x px, 1px)", "padding-bottom: 1cqw",
    ];

    private const string FixedRules = """
        @property --r { syntax: '<length>'; inherits: true; initial-value: 1px; }
        @layer base, top;
        @layer top { .b { margin-top: 5px } }
        @layer base { .b { margin-top: 3px; color: rgb(1, 1, 1) } }
        @media (min-width: 600px) { .a { color: rgb(9, 9, 9) } span { padding-top: 2px } }
        @media (min-resolution: 2dppx) { .d { color: rgb(7, 7, 7) } p { border-left: 1px solid } }
        @supports (display: grid) { p { margin-left: 1px } }
        @supports not (display: grid) { p { margin-left: 2px } }
        @container (min-width: 300px) { span { margin-bottom: 3px } .c { color: rgb(2, 2, 2) } }
        div { padding-right: 1em; container-type: inline-size }
        #host::part(x) { color: rgb(0, 99, 0) }
        """;

    private const string HasRules = """
        .a:has(+ .c) { margin-bottom: 4px }
        :has(~ [data-x='1']) { border-top: 2px solid }
        li:has(+ * .b) { --v: 11px }
        """;

    private const string ExtraSheet = ".c { padding-top: 4px } :hover > .d { border-left: 3px solid }";

    private const string ShadowSheet = """
        :host { margin-right: 2px } :host(.b) { padding-left: 3px } .a { color: rgb(3, 4, 5) } span:hover { padding-bottom: 6px }
        :host-context(.c) { margin-top: 1px } :host-context(section.a) span { padding-top: 2px } :host(.d) .a { margin-bottom: 3px }
        ::slotted(.c) { margin-left: 5px } ::slotted(*) { line-height: 3 } slot[name=s] { color: rgb(5, 0, 5) }
        """;

    [Spec("css-cascade-5", "https://www.w3.org/TR/css-cascade-5/#cascading", section: "6")]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#relational", section: "14.1")]
    [SpecFact]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(8)]
    public void Retained_styles_match_a_cascade_from_scratch_after_each_change(int seed)
    {
        var random = new Random(seed);
        // Half the corpora leave out :has(), whose anchors would also restyle what other paths must.
        var world = new World(random, withHas: seed % 2 == 1);
        world.Restyle();

        for (var round = 0; round < Rounds; round++)
        {
            var before = world.Snapshot();
            var change = world.Mutate();
            world.Restyle();
            world.CheckAgainstScratch(change);
            world.CheckReport(before, change);
        }

        world.Engine.WorkCounts.Cascaded.Should().BeGreaterThan(0);
    }

    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#relational", section: "14.1")]
    [SpecFact]
    public void An_insertion_inside_a_later_sibling_restyles_the_has_anchor_before_it()
    {
        var document = new Document();
        var list = document.CreateElement("ul");
        var first = document.CreateElement("li");
        var second = document.CreateElement("li");
        var inner = document.CreateElement("div");
        document.AppendChild(list);
        list.AppendChild(first);
        list.AppendChild(second);
        second.AppendChild(inner);
        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet("li:has(+ li .b) { color: rgb(255, 0, 0) }"));
        var cache = new CascadeCache();
        document.TryDrainStyleChanges(out _);
        engine.PrecomputeTree(list, cache);
        var inputs = engine.CaptureRuleInputs();

        var hot = document.CreateElement("span");
        hot.SetAttribute("class", "b");
        inner.AppendChild(hot);
        var complete = document.TryDrainStyleChanges(out var changes);
        engine.InvalidateSince(cache, document, inputs, complete, changes);
        engine.PrecomputeTree(list, cache);

        engine.Compute(first, context: null, cache).GetPropertyValue("color").Should().Be("rgb(255, 0, 0)");
    }

    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#id-selectors", section: "6.7")]
    [TestMethod]
    [DataRow("#x span { color: rgb(255, 0, 0) }", null, "x", true)]
    [DataRow("#x span { color: rgb(255, 0, 0) }", "x", null, false)]
    [DataRow("#x span { color: rgb(255, 0, 0) }", "x", "y", false)]
    [DataRow("#x ~ p span { color: rgb(255, 0, 0) }", null, "x", true)]
    [DataRow("#x ~ p span { color: rgb(255, 0, 0) }", "x", null, false)]
    [DataRow("[id=x] span { color: rgb(255, 0, 0) }", "y", "x", true)]
    [DataRow("[id] span { color: rgb(255, 0, 0) }", null, "z", true)]
    [DataRow("p:has(~ #x) span { color: rgb(255, 0, 0) }", null, "x", true)]
    [DataRow("p:has(~ #x) span { color: rgb(255, 0, 0) }", "x", "y", false)]
    public void An_id_write_restyles_a_retained_cascade(string rule, string? before, string? after, bool red)
    {
        // <section><p><span/></p><div><span/></div><p><span/></p></section>
        var document = new Document();
        var parent = document.CreateElement("section");
        document.AppendChild(parent);
        var target = document.CreateElement("div");
        foreach (var child in (Element[])[document.CreateElement("p"), target, document.CreateElement("p")])
        {
            parent.AppendChild(child);
            child.AppendChild(document.CreateElement("span"));
        }

        if (before is not null)
        {
            target.SetAttribute("id", before);
        }

        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet(rule));
        var cache = new CascadeCache();
        document.TryDrainStyleChanges(out _);
        engine.PrecomputeTree(parent, cache);
        var inputs = engine.CaptureRuleInputs();

        if (after is null)
        {
            target.RemoveAttribute("id");
        }
        else
        {
            target.SetAttribute("id", after);
        }

        var complete = document.TryDrainStyleChanges(out var changes);
        engine.InvalidateSince(cache, document, inputs, complete, changes);
        engine.PrecomputeTree(parent, cache);

        var fresh = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        fresh.AddStyleSheet(CssParser.ParseStyleSheet(rule));
        var reds = 0;
        foreach (var span in parent.DescendantElements().Where(e => e.LocalName == "span"))
        {
            var retained = engine.Compute(span, context: null, cache).GetPropertyValue("color");
            retained.Should().Be(fresh.Compute(span, context: null).GetPropertyValue("color"));
            reds += retained == "rgb(255, 0, 0)" ? 1 : 0;
        }

        (reds > 0).Should().Be(red);
    }

    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-focus-pseudo", section: "9.2")]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-focus-within-pseudo", section: "9.4")]
    [TestMethod]
    [DataRow("#host:focus { color: rgb(255, 0, 0) }", "inner", "host")]
    [DataRow("slot:focus-within { color: rgb(255, 0, 0) }", "light", "slot")]
    [DataRow("p:focus-within { color: rgb(255, 0, 0) }", "light", "wrapper")]
    public void Focus_moving_through_a_shadow_tree_restyles_what_it_reaches(string rule, string focus, string styled)
    {
        // <div id=host>#shadow(<p><slot/></p><span/>)<em/></div>
        var document = new Document();
        var body = document.CreateElement("body");
        document.AppendChild(body);
        var host = document.CreateElement("div");
        host.SetAttribute("id", "host");
        body.AppendChild(host);
        var light = document.CreateElement("em");
        host.AppendChild(light);
        var shadow = host.AttachShadow(new ShadowRootInit
        {
            Mode = ShadowRootMode.Open,
            DelegatesFocus = false,
            SlotAssignment = SlotAssignmentMode.Named,
            Clonable = false,
            Serializable = false,
        });
        var wrapper = document.CreateElement("p");
        var slot = document.CreateElement("slot");
        wrapper.AppendChild(slot);
        shadow.AppendChild(wrapper);
        var inner = document.CreateElement("span");
        shadow.AppendChild(inner);
        var elements = new Dictionary<string, Element> { ["host"] = host, ["light"] = light, ["slot"] = slot, ["wrapper"] = wrapper, ["inner"] = inner };

        var sheet = CssParser.ParseStyleSheet(rule);
        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(sheet);
        engine.AddStyleSheet(sheet, shadow);
        var cache = new CascadeCache();
        engine.PrecomputeTree(body, cache);
        engine.Compute(elements[styled], new SelectorMatchContext(), cache).GetPropertyValue("color").Should().NotBe("rgb(255, 0, 0)");

        var focused = new SelectorMatchContext { FocusedElement = elements[focus] };
        engine.PrecomputeTree(body, cache, focused);

        engine.Compute(elements[styled], focused, cache).GetPropertyValue("color").Should().Be("rgb(255, 0, 0)");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics-other.html#selector-invalid", section: "4.16.3")]
    [TestMethod]
    public void A_form_id_write_restyles_the_form_a_control_names()
    {
        var document = new Document();
        var body = document.CreateElement("body");
        document.AppendChild(body);
        var form = document.CreateElement("form");
        form.SetAttribute("id", "f");
        var input = document.CreateElement("input");
        input.SetAttribute("form", "g");
        input.SetAttribute("required", "");
        body.AppendChild(form);
        body.AppendChild(input);
        var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
        engine.AddStyleSheet(CssParser.ParseStyleSheet("form:invalid { color: rgb(255, 0, 0) }"));
        var cache = new CascadeCache();
        document.TryDrainStyleChanges(out _);
        engine.PrecomputeTree(body, cache);
        var inputs = engine.CaptureRuleInputs();
        engine.Compute(form, context: null, cache).GetPropertyValue("color").Should().NotBe("rgb(255, 0, 0)");

        form.SetAttribute("id", "g");
        var complete = document.TryDrainStyleChanges(out var changes);
        engine.InvalidateSince(cache, document, inputs, complete, changes);
        engine.PrecomputeTree(body, cache);

        engine.Compute(form, context: null, cache).GetPropertyValue("color").Should().Be("rgb(255, 0, 0)");
    }

    // <body><section id=s class=k><details id=d><p id=dp/></details>
    //   <div id=h class=x>#shadow(<span id=sa class=a part=p exportparts=q/><slot id=sl/><slot id=sn name=n/>
    //     <article id=nh>#shadow(<i id=ni part=q/>)</article>)<em id=e1/><em id=e2 slot=n/></div></section></body>
    [Spec("css-cascade-5", "https://www.w3.org/TR/css-cascade-5/#cascading", section: "6")]
    [TestMethod]
    [DataRow(":open > p { color: rgb(255, 0, 0) }", "", "d", "open", "", "dp")]
    [DataRow("details:open { color: rgb(255, 0, 0) }", "", "d", "open", "", "d")]
    [DataRow("", ":host(.y) span { color: rgb(255, 0, 0) }", "h", "class", "x y", "sa")]
    [DataRow("", ":host-context(.z) { color: rgb(255, 0, 0) }", "s", "class", "z", "h")]
    [DataRow("", ":host-context(section.z) span { color: rgb(255, 0, 0) }", "s", "class", "k z", "sa")]
    [DataRow("@scope (section.z) { p { color: rgb(255, 0, 0) } }", "", "s", "class", "k z", "dp")]
    [DataRow("p { color: rgb(255, 0, 0) } @scope (section) to (.z) { p { color: rgb(0, 0, 0) } }", "", "d", "class", "z", "dp")]
    [DataRow("", "@scope (span.z) { :scope { color: rgb(255, 0, 0) } }", "sa", "class", "a z", "sa")]
    [DataRow("", "", "f", "color", "red", "f")]
    [DataRow("#h::part(z) { color: rgb(255, 0, 0) }", "", "sa", "part", "p z", "sa")]
    [DataRow("#h.y::part(p) { color: rgb(255, 0, 0) }", "", "h", "class", "x y", "sa")]
    [DataRow("section.z #h::part(p) { color: rgb(255, 0, 0) }", "", "s", "class", "z", "sa")]
    [DataRow("#h::part(r) { color: rgb(255, 0, 0) }", "", "nh", "exportparts", "q:r", "ni")]
    [DataRow("", "::slotted(.c) { color: rgb(255, 0, 0) }", "e1", "class", "c", "e1")]
    [DataRow("", "slot.on::slotted(*) { color: rgb(255, 0, 0) }", "sl", "class", "on", "e1")]
    [DataRow("", ":host(.y) slot::slotted(em) { color: rgb(255, 0, 0) }", "h", "class", "x y", "e1")]
    [DataRow("", "#sn::slotted(*) { color: rgb(255, 0, 0) }", "e1", "slot", "n", "e1")]
    [DataRow("", "#sl::slotted(*) { color: rgb(255, 0, 0) }", "sl", "name", "n", "e2")]
    public void An_attribute_write_restyles_a_retained_cascade_like_a_fresh_one(
        string documentRules, string shadowRules, string target, string name, string? value, string red)
    {
        var document = new Document();
        var body = document.CreateElement("body");
        document.AppendChild(body);
        var section = Add(body, "section", "s");
        section.SetAttribute("class", "k");
        Add(Add(section, "details", "d"), "p", "dp");
        Add(Add(Add(Add(section, "table", "t"), "tbody", "tb"), "tr", "tr"), "td", "tc");
        Add(section, "font", "f");
        var host = Add(section, "div", "h");
        host.SetAttribute("class", "x");
        var shadow = host.AttachShadow(new ShadowRootInit
        {
            Mode = ShadowRootMode.Open,
            DelegatesFocus = false,
            SlotAssignment = SlotAssignmentMode.Named,
            Clonable = false,
            Serializable = false,
        });
        var span = Add(shadow, "span", "sa");
        span.SetAttribute("class", "a");
        span.SetAttribute("part", "p");
        Add(shadow, "slot", "sl");
        Add(shadow, "slot", "sn").SetAttribute("name", "n");
        var nestedHost = Add(shadow, "article", "nh");
        nestedHost.SetAttribute("exportparts", "q");
        var nestedShadow = nestedHost.AttachShadow(new ShadowRootInit
        {
            Mode = ShadowRootMode.Open,
            DelegatesFocus = false,
            SlotAssignment = SlotAssignmentMode.Named,
            Clonable = false,
            Serializable = false,
        });
        Add(nestedShadow, "i", "ni").SetAttribute("part", "q");
        Add(host, "em", "e1");
        Add(host, "em", "e2").SetAttribute("slot", "n");

        var documentSheet = CssParser.ParseStyleSheet(documentRules);
        var shadowSheet = CssParser.ParseStyleSheet(shadowRules);
        StyleEngine NewEngine()
        {
            var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
            engine.AddStyleSheet(documentSheet);
            engine.AddStyleSheet(shadowSheet, shadow);
            return engine;
        }

        var retained = NewEngine();
        var cache = new CascadeCache();
        document.TryDrainStyleChanges(out _);
        retained.PrecomputeTree(body, cache);
        var inputs = retained.CaptureRuleInputs();
        var all = ShadowIncludingElements(body).ToList();
        retained.Compute(all.Single(e => e.Id == red), context: null, cache).GetPropertyValue("color")
            .Should().NotBe("rgb(255, 0, 0)");

        var element = all.Single(e => e.Id == target);
        if (value is null)
        {
            element.RemoveAttribute(name);
        }
        else
        {
            element.SetAttribute(name, value);
        }

        var complete = document.TryDrainStyleChanges(out var changes);
        retained.InvalidateSince(cache, document, inputs, complete, changes);
        retained.PrecomputeTree(body, cache);

        var fresh = NewEngine();
        foreach (var each in all)
        {
            retained.Compute(each, context: null, cache).GetPropertyValue("color")
                .Should().Be(fresh.Compute(each, context: null).GetPropertyValue("color"), each.Id);
        }

        fresh.Compute(all.Single(e => e.Id == red), context: null).GetPropertyValue("color").Should().Be("rgb(255, 0, 0)");
    }

    // <div id=h>#shadow(<span id=sa/>)<em id=e1/><em id=e2 slot=n/></div>: a slot entering or leaving the shadow
    // tree reassigns the host's children, which the log records as a change to the host's flat tree.
    [Spec("css-scoping-1", "https://www.w3.org/TR/css-scoping-1/#slotted-pseudo", section: "3.2.2")]
    [TestMethod]
    public void A_slot_moving_in_a_shadow_tree_restyles_a_retained_cascade_like_a_fresh_one()
    {
        var document = new Document();
        var body = document.CreateElement("body");
        document.AppendChild(body);
        var host = Add(body, "div", "h");
        var shadow = host.AttachShadow(new ShadowRootInit
        {
            Mode = ShadowRootMode.Open,
            DelegatesFocus = false,
            SlotAssignment = SlotAssignmentMode.Named,
            Clonable = false,
            Serializable = false,
        });
        Add(shadow, "span", "sa");
        Add(host, "em", "e1");
        Add(host, "em", "e2").SetAttribute("slot", "n");

        var shadowSheet = CssParser.ParseStyleSheet("slot { color: rgb(0, 0, 255) } ::slotted(*) { margin-left: 5px }");
        StyleEngine NewEngine()
        {
            var engine = new StyleEngine(new CustomPropertyRegistry(), includeUserAgentStyleSheet: false);
            engine.AddStyleSheet(shadowSheet, shadow);
            return engine;
        }

        var retained = NewEngine();
        var cache = new CascadeCache();
        document.TryDrainStyleChanges(out _);
        retained.PrecomputeTree(body, cache);
        var inputs = retained.CaptureRuleInputs();

        var slot = document.CreateElement("slot");
        slot.SetAttribute("name", "n");
        var span = shadow.FirstElementChild!;
        span.AppendChild(slot);
        Agree("inserted");
        var e2 = host.Children.Single(e => e.Id == "e2");
        retained.Compute(e2, context: null, cache).GetPropertyValue("color").Should().Be("rgb(0, 0, 255)");

        span.RemoveChild(slot);
        Agree("removed");
        retained.Compute(e2, context: null, cache).GetPropertyValue("color").Should().NotBe("rgb(0, 0, 255)");

        void Agree(string step)
        {
            document.TryDrainStyleChanges(out var changes).Should().BeTrue(step);
            retained.InvalidateSince(cache, document, inputs, changesComplete: true, changes);
            retained.PrecomputeTree(body, cache);
            var fresh = NewEngine();
            foreach (var each in ShadowIncludingElements(body))
            {
                retained.Compute(each, context: null, cache).GetPropertyValue("margin-left")
                    .Should().Be(fresh.Compute(each, context: null).GetPropertyValue("margin-left"), $"{step} {each.Id}");
                retained.Compute(each, context: null, cache).GetPropertyValue("color")
                    .Should().Be(fresh.Compute(each, context: null).GetPropertyValue("color"), $"{step} {each.Id}");
            }
        }
    }

    private static Element Add(Node parent, string tag, string id)
    {
        var element = (parent.OwnerDocument ?? (Document)parent).CreateElement(tag);
        element.SetAttribute("id", id);
        parent.AppendChild(element);
        return element;
    }

    private static IEnumerable<Element> ShadowIncludingElements(Element root)
    {
        yield return root;
        if (root.ShadowRoot is { } shadow)
        {
            foreach (var child in shadow.ChildNodes.OfType<Element>())
            {
                foreach (var each in ShadowIncludingElements(child))
                {
                    yield return each;
                }
            }
        }

        foreach (var child in root.ChildNodes.OfType<Element>())
        {
            foreach (var each in ShadowIncludingElements(child))
            {
                yield return each;
            }
        }
    }

    private sealed class World
    {
        private readonly Random _random;
        private readonly string[] _simples;
        private readonly StyleSheet _main;
        private readonly StyleSheet _extra = CssParser.ParseStyleSheet(ExtraSheet);
        private readonly StyleSheet _shadow = CssParser.ParseStyleSheet(ShadowSheet);
        private readonly ShadowRoot _shadowRoot;
        private readonly List<ShadowRoot> _attached = [];
        private readonly Dictionary<Element, double> _containers = new(ReferenceEqualityComparer.Instance);
        private readonly Element _body;
        private bool _extraAttached;
        private StyleEngine.RuleInputs? _inputs;
        private readonly HashSet<Element> _moved = new(ReferenceEqualityComparer.Instance);
        private int _ids;

        public World(Random random, bool withHas)
        {
            _random = random;
            _simples = withHas ? Simples : [.. Simples.Where(simple => !simple.Contains(":has", StringComparison.Ordinal))];
            _main = CssParser.ParseStyleSheet(FixedRules + (withHas ? HasRules : "") + RandomRules());
            Document = new Document();
            var html = Document.CreateElement("html");
            _body = Document.CreateElement("body");
            Document.AppendChild(html);
            html.AppendChild(_body);
            for (var i = 0; i < 45; i++)
            {
                Parent().AppendChild(NewElement());
            }

            var host = Document.CreateElement("div");
            host.SetAttribute("id", "host");
            _body.AppendChild(host);
            host.AppendChild(NewElement());
            _shadowRoot = host.AttachShadow(new ShadowRootInit
            {
                Mode = ShadowRootMode.Open,
                DelegatesFocus = false,
                SlotAssignment = SlotAssignmentMode.Named,
                Clonable = false,
                Serializable = false,
            });
            var inner = Document.CreateElement("span");
            inner.SetAttribute("class", "a");
            inner.AppendChild(Document.CreateElement("slot"));
            _shadowRoot.AppendChild(inner);
            _shadowRoot.AppendChild(Document.CreateElement("p"));
            var named = Document.CreateElement("slot");
            named.SetAttribute("name", "s");
            _shadowRoot.AppendChild(named);
            host.AppendChild(NewElement());

            var svg = Document.CreateElementNS(SvgNamespace, "svg");
            _body.AppendChild(svg);
            for (var i = 0; i < 3; i++)
            {
                var group = Document.CreateElementNS(SvgNamespace, "g");
                svg.AppendChild(group);
                group.AppendChild(Document.CreateElementNS(SvgNamespace, "rect"));
                group.AppendChild(Document.CreateElementNS(SvgNamespace, "stop"));
            }

            Engine = NewEngine();
            Engine.MediaContext = new MediaContext(ViewportWidthPx: 800);
            Engine.InteractionContext = new SelectorMatchContext();
            Document.TryDrainStyleChanges(out _);
        }

        public Document Document { get; }

        public StyleEngine Engine { get; }

        public CascadeCache Cache { get; } = new();

        public void Restyle()
        {
            var complete = Document.TryDrainStyleChanges(out var changes);
            if (_inputs is { } inputs)
            {
                Engine.InvalidateSince(Cache, Document, inputs, complete, changes);
            }

            Engine.PrecomputeTree(Document.DocumentElement!, Cache);
            _inputs = Engine.CaptureRuleInputs();
        }

        public Dictionary<Element, ComputedStyle> Snapshot()
        {
            Cache.TakeRestyled();
            var styles = new Dictionary<Element, ComputedStyle>(ReferenceEqualityComparer.Instance);
            foreach (var element in Elements())
            {
                styles[element] = Engine.Compute(element, context: null, Cache);
            }

            return styles;
        }

        public string Mutate()
        {
            _moved.Clear();
            var element = RandomElement();
            switch (_random.Next(25))
            {
                case 0:
                case 1:
                    var token = Classes[_random.Next(Classes.Length)];
                    var tokens = (element.GetAttribute("class") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
                    if (!tokens.Remove(token))
                    {
                        tokens.Add(token);
                    }

                    element.SetAttribute("class", string.Join(' ', tokens));
                    return $"class of {Name(element)} to '{element.GetAttribute("class")}'";
                case 2:
                    if (_random.Next(3) == 0)
                    {
                        element.RemoveAttribute("data-x");
                    }
                    else
                    {
                        element.SetAttribute("data-x", _random.Next(2).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }

                    return $"data-x of {Name(element)}";
                case 3:
                    if (_random.Next(4) == 0)
                    {
                        element.RemoveAttribute("id");
                        return $"id of {Name(element)} removed";
                    }

                    var id = $"i{_random.Next(10)}";
                    element.SetAttribute("id", id);
                    return $"id of an element to {id}";
                case 4:
                    Engine.InteractionContext = With(hovered: Maybe());
                    return $"hover to {Name(Engine.InteractionContext.HoveredElement)}";
                case 5:
                    Engine.InteractionContext = With(focused: Maybe(), focusVisible: _random.Next(2) == 0);
                    return $"focus to {Name(Engine.InteractionContext.FocusedElement)}";
                case 6:
                    Engine.InteractionContext = With(active: Maybe());
                    return $"active to {Name(Engine.InteractionContext.ActiveElement)}";
                case 7:
                    Engine.InteractionContext = With(target: Maybe());
                    return $"target to {Name(Engine.InteractionContext.TargetElement)}";
                case 8:
                    var inserted = NewElement();
                    var parent = Parent();
                    var children = parent.ChildNodes.ToList();
                    parent.InsertBefore(inserted, children.Count == 0 ? null : children[_random.Next(children.Count)]);
                    MarkMoved(inserted);
                    return $"insert {Name(inserted)} into {Name(parent)}";
                case 9:
                    if (element.ParentNode is { } from && element != _body && element.ShadowRoot is null && from != _shadowRoot)
                    {
                        from.RemoveChild(element);
                        return $"remove {Name(element)}";
                    }

                    return "nothing";
                case 10:
                    var to = Parent();
                    if (element != _body && element.ShadowRoot is null && !element.Contains(to) && element.ParentNode != _shadowRoot)
                    {
                        to.AppendChild(element);
                        MarkMoved(element);
                        return $"move {Name(element)} under {Name(to)}";
                    }

                    return "nothing";
                case 11:
                    var holders = Elements().Where(e => e.FirstChild is Text).ToList();
                    if (holders.Count != 0 && _random.Next(3) != 0)
                    {
                        element = holders[_random.Next(holders.Count)];
                    }

                    if (element.FirstChild is Text text)
                    {
                        text.Data = text.Data.Length == 0 ? "x" : "";
                    }
                    else
                    {
                        element.InsertBefore(Document.CreateTextNode("t"), element.FirstChild);
                    }

                    return $"text of {Name(element)}";
                case 12:
                    if (_random.Next(3) == 0)
                    {
                        element.RemoveAttribute("style");
                    }
                    else
                    {
                        element.SetAttribute("style", $"color: rgb({_random.Next(255)}, 0, 0); --v: {_random.Next(20)}px");
                    }

                    return $"inline style of {Name(element)}";
                case 13:
                    _extraAttached = !_extraAttached;
                    if (_extraAttached)
                    {
                        Engine.AddStyleSheet(_extra);
                    }
                    else
                    {
                        Engine.RemoveStyleSheet(_extra);
                    }

                    return $"extra sheet attached: {_extraAttached}";
                case 14:
                    var painted = Elements().Where(e => e.Namespace == SvgNamespace).ToList();
                    if (painted.Count == 0)
                    {
                        return "nothing";
                    }

                    var target = painted[_random.Next(painted.Count)];
                    var attribute = PresentationAttributes[_random.Next(PresentationAttributes.Length)];
                    if (_random.Next(4) == 0)
                    {
                        target.RemoveAttribute(attribute.Name);
                    }
                    else
                    {
                        target.SetAttribute(attribute.Name, attribute.Values[_random.Next(attribute.Values.Length)]);
                    }

                    return $"{attribute.Name} of {Name(target)}";
                case 15:
                    Engine.MediaContext = Engine.MediaContext with { ViewportWidthPx = Engine.MediaContext.ViewportWidthPx > 600 ? 500 : 800 };
                    return $"viewport width {Engine.MediaContext.ViewportWidthPx}";
                case 16:
                    Engine.MediaContext = Engine.MediaContext with { Resolution = Engine.MediaContext.Resolution > 1 ? 1 : 2 };
                    return $"device scale {Engine.MediaContext.Resolution}";
                case 17:
                    return Toggle(element, _random.Next(2) == 0 ? "lang" : "dir", _random.Next(2) == 0 ? ["fr", "en"] : ["rtl", "ltr", "auto"]);
                case 18:
                    var inputs = Elements().Where(e => e.LocalName == "input").ToList();
                    if (inputs.Count == 0)
                    {
                        return "nothing";
                    }

                    var input = inputs[_random.Next(inputs.Count)];
                    var state = FormAttributes[_random.Next(FormAttributes.Length)];
                    return Toggle(input, state.Name, state.Values);
                case 19:
                    var light = _shadowRoot.Host.ChildNodes.OfType<Element>().ToList();
                    return light.Count == 0 ? "nothing" : Toggle(light[_random.Next(light.Count)], "slot", ["s", "t"]);
                case 20:
                    var parts = Elements().Where(e => e.GetRootNode(default) is ShadowRoot).ToList();
                    return Toggle(parts[_random.Next(parts.Count)], "part", ["x", "y"]);
                case 21:
                    if (element.ShadowRoot is not null || element.LocalName is not ("div" or "span" or "p" or "section"))
                    {
                        return "nothing";
                    }

                    var attached = element.AttachShadow(new ShadowRootInit
                    {
                        Mode = ShadowRootMode.Open,
                        DelegatesFocus = false,
                        SlotAssignment = SlotAssignmentMode.Named,
                        Clonable = false,
                        Serializable = false,
                    });
                    var holder = Document.CreateElement("span");
                    holder.SetAttribute("class", "a");
                    holder.AppendChild(Document.CreateElement("slot"));
                    attached.AppendChild(holder);
                    _attached.Add(attached);
                    Engine.AddStyleSheet(_shadow, attached);
                    return $"shadow root attached to {Name(element)}";
                case 22:
                    var divs = Elements().Where(e => e.LocalName == "div").ToList();
                    if (divs.Count == 0)
                    {
                        return "nothing";
                    }

                    var container = divs[_random.Next(divs.Count)];
                    _containers[container] = _random.Next(2) == 0 ? 200 : 400;

                    // Layout restyles what a container's new size reaches; the cascade alone cannot see it.
                    Engine.InvalidateSubtrees(Cache, [container]);
                    return $"container {Name(container)} width {_containers[container]}";
                case 23:
                    return Toggle(element, "open", [""]);
                default:
                    return Toggle(element, "data-x", ["1", "7"]);
            }
        }

        public void CheckAgainstScratch(string change)
        {
            var scratch = NewEngine();
            if (_extraAttached)
            {
                scratch.AddStyleSheet(_extra);
            }

            scratch.MediaContext = Engine.MediaContext;
            scratch.InteractionContext = Engine.InteractionContext;
            // Reuse ancestors only within this round. Clear matched styles between
            // elements so a wrong share on the retained side cannot mask a failure.
            var fresh = new CascadeCache();
            foreach (var element in Elements())
            {
                var retained = Engine.Compute(element, context: null, Cache);
                fresh.ClearShared();
                var expected = scratch.Compute(element, context: null, fresh);
                Difference(retained, expected).Should().BeNull($"{Name(element)} after {change}");
            }
        }

        public void CheckReport(Dictionary<Element, ComputedStyle> before, string change)
        {
            var report = new Dictionary<Element, PropertyChange>(ReferenceEqualityComparer.Instance);
            foreach (var restyled in Cache.TakeRestyled())
            {
                report[restyled.Element] = restyled.Change;
            }

            foreach (var element in Elements())
            {
                if (!before.TryGetValue(element, out var old) || _moved.Contains(element))
                {
                    continue;
                }

                var now = Engine.Compute(element, context: null, Cache);
                if (ReferenceEquals(old, now))
                {
                    continue;
                }

                var expected = PropertyChange.Unknown;
                foreach (var (property, name) in Properties)
                {
                    if (PropertyRegistry.ChangeOf(property) > expected && !SameSerialization(old, now, property, name))
                    {
                        expected = PropertyRegistry.ChangeOf(property);
                    }
                }

                if (expected == PropertyChange.Unknown && old.ValuesEqual(now))
                {
                    continue;
                }

                report.Should().ContainKey(element, $"{Name(element)} changed after {change}");
                ((int)report[element]).Should().BeGreaterThanOrEqualTo((int)expected, $"{Name(element)} after {change}");
            }
        }

        private StyleEngine NewEngine()
        {
            var engine = new StyleEngine(new CustomPropertyRegistry());
            engine.AddStyleSheet(_main);
            engine.AddStyleSheet(_shadow, _shadowRoot);
            foreach (var root in _attached)
            {
                engine.AddStyleSheet(_shadow, root);
            }

            engine.ContainerSizeLookup = element => _containers.TryGetValue(element, out var width)
                ? new QueryContainer(width, null)
                : null;
            return engine;
        }

        private string Toggle(Element element, string name, string[] values)
        {
            if (_random.Next(3) == 0)
            {
                element.RemoveAttribute(name);
                return $"{name} of {Name(element)} removed";
            }

            var value = values[_random.Next(values.Length)];
            element.SetAttribute(name, value);
            return $"{name} of {Name(element)} to {value}";
        }

        private IEnumerable<Element> Elements()
        {
            var stack = new Stack<Node>();
            stack.Push(Document.DocumentElement!);
            while (stack.TryPop(out var node))
            {
                if (node is Element element)
                {
                    yield return element;
                    if (element.ShadowRoot is { } shadow)
                    {
                        stack.Push(shadow);
                    }
                }

                for (var child = node.FirstChild; child is not null; child = child.NextSibling)
                {
                    if (child is Element)
                    {
                        stack.Push(child);
                    }
                }
            }
        }

        // The moved element and its shadow-including descendants, which a
        // cascade styles as new.
        private void MarkMoved(Element root)
        {
            var pending = new Stack<Node>();
            pending.Push(root);
            while (pending.TryPop(out var node))
            {
                if (node is Element element)
                {
                    _moved.Add(element);
                    if (element.ShadowRoot is { } shadow)
                    {
                        pending.Push(shadow);
                    }
                }

                for (var child = node.FirstChild; child is not null; child = child.NextSibling)
                {
                    pending.Push(child);
                }
            }
        }

        private SelectorMatchContext With(
            Element? hovered = null, Element? focused = null, bool? focusVisible = null, Element? active = null, Element? target = null)
        {
            var current = Engine.InteractionContext!;
            return new SelectorMatchContext
            {
                HoveredElement = hovered ?? current.HoveredElement,
                FocusedElement = focused ?? current.FocusedElement,
                FocusVisible = focusVisible ?? current.FocusVisible,
                ActiveElement = active ?? current.ActiveElement,
                TargetElement = target ?? current.TargetElement,
            };
        }

        private Element? Maybe() => _random.Next(4) == 0 ? null : RandomElement();

        private Element RandomElement()
        {
            var all = Elements().Where(e => e.LocalName != "html").ToList();
            return all[_random.Next(all.Count)];
        }

        private Node Parent()
        {
            var candidates = Elements().Where(e => e.LocalName is not ("html" or "slot") && e.ShadowRoot is null).Cast<Node>().ToList();
            return candidates[_random.Next(candidates.Count)];
        }

        private Element NewElement()
        {
            var element = Document.CreateElement(Tags[_random.Next(Tags.Length)]);
            if (_random.Next(2) == 0)
            {
                element.SetAttribute("class", Classes[_random.Next(Classes.Length)]);
            }

            if (_random.Next(4) == 0)
            {
                element.SetAttribute("id", $"i{_ids++ % 10}");
            }

            if (_random.Next(5) == 0)
            {
                element.SetAttribute("data-x", "1");
            }

            return element;
        }

        private string RandomRules()
        {
            var css = new StringBuilder();
            for (var i = 0; i < 40; i++)
            {
                var parts = _random.Next(1, 4);
                for (var p = 0; p < parts; p++)
                {
                    if (p > 0)
                    {
                        css.Append(Combinators[_random.Next(Combinators.Length)]);
                    }

                    if (_random.Next(3) == 0)
                    {
                        css.Append(Tags[_random.Next(Tags.Length)]);
                    }

                    css.Append(_simples[_random.Next(_simples.Length)]);
                }

                css.Append(" { ").Append(Declarations[_random.Next(Declarations.Length)]).Append(" }\n");
            }

            return css.ToString();
        }

        private static string Name(Node? node) => node switch
        {
            Element element => $"{element.LocalName}#{element.Id}.{element.GetAttribute("class")}",
            null => "none",
            _ => node.NodeName,
        };

        private static bool SameSerialization(ComputedStyle a, ComputedStyle b, PropertyId property, string name)
        {
            // Logical properties can resolve to different sides in the two styles.
            var physical = StyleEngine.PhysicalProperty(a, property);
            return (physical == StyleEngine.PhysicalProperty(b, property) && ReferenceEquals(a.Get(physical), b.Get(physical)))
                || a.GetPropertyValue(name) == b.GetPropertyValue(name);
        }

        // The first property or custom property whose value differs, or null.
        private static string? Difference(ComputedStyle actual, ComputedStyle expected)
        {
            foreach (var (property, name) in Properties)
            {
                if (!SameSerialization(actual, expected, property, name))
                {
                    return $"{name}: {actual.GetPropertyValue(name)} instead of {expected.GetPropertyValue(name)}";
                }
            }

            if (!actual.ValuesEqual(expected))
            {
                return "a property value that serializes the same";
            }

            var names = actual.CustomProperties.Keys.Union(expected.CustomProperties.Keys, StringComparer.Ordinal);
            foreach (var name in names)
            {
                var a = actual.CustomProperties.TryGetValue(name, out var x) ? ComputedStyle.SerializeCustomProperty(x) : "(none)";
                var b = expected.CustomProperties.TryGetValue(name, out var y) ? ComputedStyle.SerializeCustomProperty(y) : "(none)";
                if (a != b)
                {
                    return $"{name}: {a} instead of {b}";
                }
            }

            return null;
        }
    }
}
