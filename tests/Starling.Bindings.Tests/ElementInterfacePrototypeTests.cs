using AwesomeAssertions;
using Starling.Dom;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary>
/// Every element wrapper must carry its real per-interface prototype chain
/// (HTMLDivElement.prototype → HTMLElement.prototype → Element.prototype →
/// Node.prototype → EventTarget.prototype), so idlharness-style checks —
/// Object.getPrototypeOf, .constructor identity, and native instanceof — hold
/// structurally rather than through a faked @@hasInstance.
/// </summary>
[TestClass]
[Spec("html", "https://html.spec.whatwg.org/multipage/dom.html#htmlelement", "4")]
public sealed class ElementInterfacePrototypeTests
{
    [TestMethod]
    public void Div_prototype_is_HTMLDivElement_prototype()
    {
        Eval("""
            var d = document.createElement('div');
            result = Object.getPrototypeOf(d) === HTMLDivElement.prototype;
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Div_prototype_chain_reaches_EventTarget()
    {
        Eval("""
            var d = document.createElement('div');
            var p = Object.getPrototypeOf(d);
            result =
                p === HTMLDivElement.prototype &&
                (p = Object.getPrototypeOf(p)) === HTMLElement.prototype &&
                (p = Object.getPrototypeOf(p)) === Element.prototype &&
                (p = Object.getPrototypeOf(p)) === Node.prototype &&
                (p = Object.getPrototypeOf(p)) === EventTarget.prototype;
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Div_constructor_is_HTMLDivElement()
    {
        Eval("""
            var d = document.createElement('div');
            result = d.constructor === HTMLDivElement;
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Div_is_instanceof_whole_chain()
    {
        Eval("""
            var d = document.createElement('div');
            result =
                (d instanceof HTMLDivElement) &&
                (d instanceof HTMLElement) &&
                (d instanceof Element) &&
                (d instanceof Node) &&
                (d instanceof EventTarget);
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    [DataRow("a", "HTMLAnchorElement")]
    [DataRow("input", "HTMLInputElement")]
    [DataRow("span", "HTMLSpanElement")]
    [DataRow("br", "HTMLBRElement")]
    public void Known_tags_map_to_their_interface(string tag, string ctorName)
    {
        Eval($$"""
            var e = document.createElement('{{tag}}');
            result =
                Object.getPrototypeOf(e) === {{ctorName}}.prototype &&
                (e instanceof {{ctorName}}) &&
                (e instanceof HTMLElement);
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Unknown_tag_maps_to_HTMLUnknownElement()
    {
        Eval("""
            var e = document.createElement('foobar');
            result =
                Object.getPrototypeOf(e) === HTMLUnknownElement.prototype &&
                (e instanceof HTMLUnknownElement) &&
                (e instanceof HTMLElement) &&
                !(e instanceof HTMLDivElement);
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Base_interface_tag_uses_HTMLElement_directly()
    {
        Eval("""
            var e = document.createElement('section');
            result =
                Object.getPrototypeOf(e) === HTMLElement.prototype &&
                (e instanceof HTMLElement) &&
                !(e instanceof HTMLUnknownElement);
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/dom.html#elements-in-the-dom", "3.2.2")]
    public void Obsolete_tags_use_the_interfaces_the_HTML_Standard_names()
    {
        Eval("""
            function proto(tag) { return Object.getPrototypeOf(document.createElement(tag)); }
            result = [
                proto('marquee') === HTMLMarqueeElement.prototype,
                proto('font') === HTMLFontElement.prototype,
                proto('frameset') === HTMLFrameSetElement.prototype,
                proto('frame') === HTMLFrameElement.prototype,
                proto('dir') === HTMLDirectoryElement.prototype,
                proto('listing') === HTMLPreElement.prototype,
                proto('xmp') === HTMLPreElement.prototype,
                proto('acronym') === HTMLElement.prototype,
                proto('center') === HTMLElement.prototype,
                proto('tt') === HTMLElement.prototype,
                proto('applet') === HTMLUnknownElement.prototype,
                proto('blink') === HTMLUnknownElement.prototype,
                proto('keygen') === HTMLUnknownElement.prototype
            ].join();
        """).AsString.Should().Be(string.Join(",", Enumerable.Repeat("true", 13)));
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/grouping-content.html#the-search-element", "4.4.15")]
    public void Search_and_selectedcontent_have_their_interfaces()
    {
        Eval("""
            result =
                Object.getPrototypeOf(document.createElement('search')) === HTMLElement.prototype &&
                Object.getPrototypeOf(document.createElement('selectedcontent')) === HTMLSelectedContentElement.prototype;
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Every_HTML_element_interface_inherits_from_HTMLElement()
    {
        Eval("""
            var names = Object.getOwnPropertyNames(globalThis).filter(function (n) {
                return /^HTML.*Element$/.test(n) && n !== 'HTMLElement';
            });
            var bad = names.filter(function (n) {
                var parent = Object.getPrototypeOf(globalThis[n]);
                return !(globalThis[n].prototype instanceof HTMLElement)
                    || Object.getPrototypeOf(globalThis[n].prototype) !== parent.prototype;
            });
            result = (names.length >= 71) + ":" + bad.join();
        """).AsString.Should().Be("true:");
    }

    [TestMethod]
    public void Element_prototype_member_reachable_from_div()
    {
        Eval("""
            var d = document.createElement('div');
            result =
                typeof d.getAttribute === 'function' &&
                d.getAttribute === Element.prototype.getAttribute;
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Media_hierarchy_chains_through_HTMLMediaElement()
    {
        Eval("""
            var a = document.createElement('audio');
            var v = document.createElement('video');
            result =
                Object.getPrototypeOf(a) === HTMLAudioElement.prototype &&
                (a instanceof HTMLAudioElement) &&
                (a instanceof HTMLMediaElement) &&
                Object.getPrototypeOf(v) === HTMLVideoElement.prototype &&
                (v instanceof HTMLVideoElement) &&
                (v instanceof HTMLMediaElement) &&
                Object.getPrototypeOf(HTMLAudioElement.prototype) === HTMLMediaElement.prototype;
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    [Spec("svg", "https://www.w3.org/TR/SVG2/types.html#InterfaceSVGElement", "SVGElement")]
    [Spec("mathml-core", "https://w3c.github.io/mathml-core/#dom-and-javascript", "MathMLElement")]
    [Spec("dom", "https://dom.spec.whatwg.org/#interface-shadowroot", "4.8")]
    public void Svg_and_MathML_elements_use_their_namespace_interfaces()
    {
        // Vue's mount runs `el instanceof SVGElement` on every root and its
        // v-model runs `root instanceof ShadowRoot`; a missing interface object
        // throws "Right-hand side of 'instanceof' is not an object".
        Eval("""
            var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
            var math = document.createElementNS('http://www.w3.org/1998/Math/MathML', 'math');
            var div = document.createElement('div');
            result =
                Object.getPrototypeOf(svg) === SVGElement.prototype &&
                (svg instanceof Element) && !(svg instanceof HTMLElement) &&
                Object.getPrototypeOf(math) === MathMLElement.prototype &&
                (math instanceof Element) && !(math instanceof SVGElement) &&
                !(div instanceof SVGElement) &&
                Object.getPrototypeOf(SVGElement.prototype) === Element.prototype &&
                Object.getPrototypeOf(ShadowRoot.prototype) === DocumentFragment.prototype &&
                !(document instanceof ShadowRoot);
        """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Same_node_keeps_wrapper_identity_and_prototype()
    {
        Eval("""
            document.body.appendChild(document.createElement('div'));
            var first = document.body.firstChild;
            var again = document.body.firstChild;
            result = first === again && Object.getPrototypeOf(first) === HTMLDivElement.prototype;
        """).AsBool.Should().BeTrue();
    }

    // ---- Helpers ------------------------------------------------------------

    private static JsValue Eval(string source)
    {
        var doc = new Document();
        var html = doc.CreateElement("html");
        var body = doc.CreateElement("body");
        doc.AppendChild(html);
        html.AppendChild(body);
        var runtime = new JsRuntime();
        WindowBinding.Install(runtime, doc, Js.Hosting.WindowState.Create("about:blank"));
        var program = new JsParser(source).ParseProgram();
        var chunk = JsCompiler.Compile(program);
        new JsVm(runtime).Run(chunk);
        return runtime.GetGlobal("result");
    }
}
