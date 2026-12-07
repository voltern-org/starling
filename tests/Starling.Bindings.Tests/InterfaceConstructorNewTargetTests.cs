// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Dom;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary>
/// An interface object's [[Construct]] gives the new object the prototype of
/// NewTarget, so a script class that extends a platform interface gets
/// instances of the subclass that still work as the platform object.
/// </summary>
[TestClass]
[Spec("webidl", "https://webidl.spec.whatwg.org/#interface-object", "3.7.1")]
[Spec("webidl", "https://webidl.spec.whatwg.org/#internally-create-a-new-object-implementing-the-interface")]
public sealed class InterfaceConstructorNewTargetTests
{
    private const string WasmModuleBytes = "new Uint8Array([0, 97, 115, 109, 1, 0, 0, 0])";

    // Every constructible interface that Window exposes, with constructor
    // arguments as a JavaScript argument list.
    private static readonly (string Name, string Arguments)[] Constructible =
    [
        ("AbortController", ""),
        ("AnimationEvent", "'x'"),
        ("AnimationPlaybackEvent", "'x'"),
        ("Blob", "['a']"),
        ("CSSStyleSheet", ""),
        ("CommandEvent", "'x'"),
        ("Comment", "'c'"),
        ("CompositionEvent", "'x'"),
        ("ContentVisibilityAutoStateChangeEvent", "'x'"),
        ("CustomEvent", "'x'"),
        ("DOMException", "'m', 'NotFoundError'"),
        ("Document", ""),
        ("DocumentFragment", ""),
        ("DragEvent", "'x'"),
        ("Event", "'x'"),
        ("EventTarget", ""),
        ("File", "['a'], 'f.txt'"),
        ("FocusEvent", "'x'"),
        ("FontFace", "'F', 'url(x.woff)'"),
        ("FormData", ""),
        ("HashChangeEvent", "'x'"),
        ("Headers", ""),
        ("Image", ""),
        ("InputEvent", "'x'"),
        ("IntersectionObserver", "() => {}"),
        ("KeyboardEvent", "'x'"),
        ("MessageEvent", "'x'"),
        ("MouseEvent", "'x'"),
        ("MutationObserver", "() => {}"),
        ("PageRevealEvent", "'x'"),
        ("PageSwapEvent", "'x'"),
        ("PageTransitionEvent", "'x'"),
        ("PointerEvent", "'x'"),
        ("PopStateEvent", "'x'"),
        ("ProgressEvent", "'x'"),
        ("Range", ""),
        ("Request", "'https://example.test/'"),
        ("ResizeObserver", "() => {}"),
        ("Response", "'body'"),
        ("StaticRange", "{ startContainer: document.body, startOffset: 0, endContainer: document.body, endOffset: 0 }"),
        ("StorageEvent", "'x'"),
        ("Text", "'t'"),
        ("TextDecoder", ""),
        ("TextEncoder", ""),
        ("ToggleEvent", "'x'"),
        ("Touch", "{ identifier: 1, target: document }"),
        ("TouchEvent", "'x'"),
        ("TransitionEvent", "'x'"),
        ("UIEvent", "'x'"),
        ("URL", "'https://a.example/c'"),
        ("URLSearchParams", "'a=1'"),
        ("WheelEvent", "'x'"),
        ("XMLHttpRequest", ""),
        ("WebAssembly.Instance", $"new WebAssembly.Module({WasmModuleBytes})"),
        ("WebAssembly.Memory", "{ initial: 1 }"),
        ("WebAssembly.Module", WasmModuleBytes),
        ("WebAssembly.Table", "{ element: 'anyfunc', initial: 1 }"),
        ("WebAssembly.Tag", "{ parameters: ['i32'] }"),
        ("WebAssembly.Exception", "new WebAssembly.Tag({ parameters: [] }), []"),
    ];

    public static IEnumerable<object[]> ConstructibleInterfaces =>
        Constructible.Select(row => new object[] { row.Name, row.Arguments });

    [SpecFact]
    [DynamicData(nameof(ConstructibleInterfaces))]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getprototypefromconstructor", "10.1.14")]
    public void Constructor_gives_the_instance_the_prototype_of_new_target(string name, string arguments)
    {
        Eval($$"""
            var G = {{name}};
            class X extends G { f() { return 1; } }
            var x = new X({{arguments}});
            function Target() {}
            var reflected = Reflect.construct(G, [{{arguments}}], Target);
            function Primitive() {}
            Primitive.prototype = 1;
            var fallback = Reflect.construct(G, [{{arguments}}], Primitive);
            result = [
                typeof x.f, x instanceof X, x instanceof G, Object.getPrototypeOf(x) === X.prototype,
                Object.getPrototypeOf(reflected) === Target.prototype,
                Object.getPrototypeOf(fallback) === G.prototype,
                Object.getPrototypeOf(new G({{arguments}})) === G.prototype
            ].join();
            """).AsString.Should().Be("function,true,true,true,true,true,true");
    }

    [SpecFact]
    [DynamicData(nameof(ConstructibleInterfaces))]
    public void Constructor_called_without_new_throws_a_TypeError(string name, string arguments)
    {
        Eval($$"""
            var G = {{name}};
            result = 'returned';
            try { G({{arguments}}); } catch (e) { result = e instanceof TypeError ? 'TypeError' : String(e); }
            """).AsString.Should().Be("TypeError");
    }

    [SpecFact]
    public void Every_global_that_constructs_gives_the_instance_the_prototype_of_new_target()
    {
        var arguments = new StringBuilder();
        foreach (var (name, argumentList) in Constructible)
        {
            arguments.Append($"'{name}': () => [{argumentList}], ");
        }

        Eval($$"""
            var known = { {{arguments}} };
            var broken = [];
            function check(name, G) {
                var args = known[name] || (() => []);
                try { new G(...args()); } catch (e) { return; }
                function Target() {}
                if (Object.getPrototypeOf(Reflect.construct(G, args(), Target)) !== Target.prototype) { broken.push(name); }
            }
            function checkAll(owner, prefix) {
                for (var name of Object.getOwnPropertyNames(owner)) {
                    var d = Object.getOwnPropertyDescriptor(owner, name);
                    if (/^[A-Z]/.test(name) && typeof d.value === 'function' && name !== 'Proxy') { check(prefix + name, d.value); }
                }
            }
            checkAll(globalThis, '');
            checkAll(WebAssembly, 'WebAssembly.');
            result = broken.join();
            """).AsString.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#interface-eventtarget", "2.7")]
    public void EventTarget_subclass_instance_dispatches_to_its_listeners()
    {
        Eval("""
            class Store extends EventTarget {
                constructor() { super(); this.state = 0; }
                setState(value) { this.state = value; this.dispatchEvent(new Event('change')); }
            }
            var store = new Store(), seen = [];
            store.addEventListener('change', e => seen.push(e.type, e.target === store, store.state));
            store.setState(7);
            result = [seen.join(), store instanceof Store, store instanceof EventTarget, new Store() !== store].join('|');
            """).AsString.Should().Be("change,true,7|true|true|true");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#concept-event-dispatch", "2.9")]
    public void Listener_of_a_script_constructed_target_sees_that_object_as_target_and_this()
    {
        Eval("""
            class Store extends EventTarget { setState() { return 'set'; } }
            var store = new Store(), plain = new EventTarget(), controller = new AbortController(), seen = [];
            store.addEventListener('x', function (e) {
                seen.push(this === store, e.target === store, e.currentTarget === store, e.target.setState());
            });
            plain.addEventListener('x', function (e) { seen.push(this === plain, e.target === plain); });
            controller.signal.addEventListener('abort', function (e) {
                seen.push(this === controller.signal, e.target === controller.signal);
            });
            store.dispatchEvent(new Event('x'));
            plain.dispatchEvent(new Event('x'));
            controller.abort();
            result = seen.join();
            """).AsString.Should().Be("true,true,true,set,true,true,true,true");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#interface-event", "2.2")]
    public void Event_subclass_instance_dispatches_as_the_same_object()
    {
        Eval("""
            class Ping extends Event {
                constructor(type, init) { super(type, init); this.extra = 'kept'; }
                describe() { return this.type + ':' + this.bubbles; }
            }
            var ping = new Ping('ping', { bubbles: true, cancelable: true }), seen = [];
            document.body.addEventListener('ping', e => {
                seen.push(e === ping, e instanceof Ping, e.describe(), e.extra, e.target === document.body);
                e.preventDefault();
            });
            var notCanceled = document.body.dispatchEvent(ping);
            result = [seen.join(), notCanceled, ping.defaultPrevented, ping instanceof Event].join('|');
            """).AsString.Should().Be("true,true,ping:true,kept,true|false|true|true");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#interface-customevent", "2.4")]
    public void CustomEvent_subclass_instance_keeps_detail()
    {
        Eval("""
            class Note extends CustomEvent { double() { return this.detail * 2; } }
            var note = new Note('note', { detail: 21 }), seen = [];
            var target = new EventTarget();
            target.addEventListener('note', e => seen.push(e === note, e.detail, e.double()));
            target.dispatchEvent(note);
            result = [seen.join(), note instanceof Note, note instanceof CustomEvent, note instanceof Event].join('|');
            """).AsString.Should().Be("true,21,42|true|true|true");
    }

    [SpecFact]
    [Spec("uievents", "https://w3c.github.io/uievents/#interface-mouseevent", "3.4.1")]
    public void UI_event_subclass_instances_keep_their_init_members()
    {
        Eval("""
            class Click extends MouseEvent { where() { return this.clientX + ',' + this.clientY; } }
            class Key extends KeyboardEvent { which() { return this.key; } }
            var click = new Click('click', { clientX: 3, clientY: 4 }), key = new Key('keydown', { key: 'a' });
            result = [click.where(), key.which(), click instanceof UIEvent, key instanceof Key, key instanceof Event].join('|');
            """).AsString.Should().Be("3,4|a|true|true|true");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#interface-abortcontroller", "3.1")]
    public void AbortController_subclass_instance_aborts_its_signal()
    {
        Eval("""
            class Cancel extends AbortController { cancel() { this.abort('stop'); } }
            var cancel = new Cancel(), seen = [];
            cancel.signal.addEventListener('abort', e => seen.push(e.type));
            cancel.cancel();
            result = [seen.join(), cancel.signal.aborted, cancel.signal.reason,
                cancel instanceof Cancel, cancel instanceof AbortController].join('|');
            """).AsString.Should().Be("abort|true|stop|true|true");
    }

    [SpecFact]
    [Spec("webidl", "https://webidl.spec.whatwg.org/#idl-DOMException", "2.8.1")]
    public void DOMException_subclass_instance_has_name_message_and_code()
    {
        Eval("""
            class Missing extends DOMException { describe() { return this.name + '/' + this.message + '/' + this.code; } }
            var missing = new Missing('gone', 'NotFoundError');
            result = [missing.describe(), missing instanceof Missing, missing instanceof DOMException].join('|');
            """).AsString.Should().Be("NotFoundError/gone/8|true|true");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#interface-text", "4.11")]
    [Spec("dom", "https://dom.spec.whatwg.org/#interface-documentfragment", "4.7")]
    public void Node_subclass_instances_are_the_wrappers_of_their_nodes()
    {
        Eval("""
            class Label extends Text { shout() { return this.data.toUpperCase(); } }
            class Remark extends Comment { length2() { return this.data.length; } }
            class Batch extends DocumentFragment { count() { return this.childNodes.length; } }
            class Sheet extends Document { make() { return this.createElement('p').localName; } }
            var label = new Label('hi'), remark = new Remark('abc'), batch = new Batch();
            batch.appendChild(label);
            batch.appendChild(remark);
            var before = [batch.count(), batch.firstChild === label, batch.lastChild === remark, label.parentNode === batch];
            document.body.appendChild(batch);
            result = [before.join(), document.body.firstChild === label, document.body.firstChild.shout(), remark.length2(),
                batch.count(), new Sheet().make(),
                label instanceof Label, label instanceof Text, label instanceof Node, batch instanceof DocumentFragment].join('|');
            """).AsString.Should().Be("2,true,true,true|true|HI|3|0|p|true|true|true|true");
    }

    [SpecFact]
    [Spec("css-font-loading-3", "https://drafts.csswg.org/css-font-loading-3/#fontface-interface", "2")]
    public void FontFace_instances_inherit_from_the_interface_prototype()
    {
        Eval("""
            class Face extends FontFace { label() { return this.family + '/' + this.status; } }
            var face = new Face('Probe', 'url(probe.woff)');
            document.fonts.add(face);
            var listed;
            document.fonts.forEach(f => { listed = f; });
            result = [face.label(), face instanceof Face, face instanceof FontFace, listed === face,
                new FontFace('Other', 'url(o.woff)') instanceof FontFace, FontFace.prototype.constructor === FontFace].join('|');
            """).AsString.Should().Be("Probe/unloaded|true|true|true|true|true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/embedded-content.html#dom-image", "4.8.3")]
    [Spec("webidl", "https://webidl.spec.whatwg.org/#legacy-factory-functions", "3.7.2")]
    public void Image_is_a_legacy_factory_function_of_HTMLImageElement()
    {
        Eval("""
            class Sprite extends Image { area() { return this.getAttribute('width') * this.getAttribute('height'); } }
            var plain = new Image(), sized = new Image(10, 20), sprite = new Sprite(3, 4);
            document.body.appendChild(sprite);
            result = [
                Image.prototype === HTMLImageElement.prototype, Image.name, Image.length,
                plain instanceof HTMLImageElement, Object.getPrototypeOf(plain) === HTMLImageElement.prototype,
                plain.localName, plain.ownerDocument === document, plain.hasAttribute('width'),
                sized.getAttribute('width'), sized.getAttribute('height'),
                sprite.area(), sprite instanceof Sprite, sprite instanceof HTMLImageElement, sprite instanceof Image,
                document.body.lastChild === sprite, document.querySelector('img') === sprite
            ].join('|');
            """).AsString.Should().Be("true|Image|0|true|true|img|true|false|10|20|12|true|true|true|true|true");
    }

    private static JsValue Eval(string source)
    {
        var document = new Document();
        var html = document.CreateElement("html");
        document.AppendChild(html);
        html.AppendChild(document.CreateElement("body"));
        var runtime = new JsRuntime();
        using var http = new Net.StarlingHttpClient();
        WindowBinding.Install(runtime, document, Js.Hosting.WindowState.Create("https://example.test/"),
            new WindowInstallOptions(HttpClient: http));
        new JsVm(runtime).Run(JsCompiler.Compile(new JsParser(source).ParseProgram()));
        return runtime.GetGlobal("result");
    }
}
