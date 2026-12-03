// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Dom;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary>
/// Members that tools/Starling.IdlGen emits with no per-member code: reflected
/// attributes, event handler attributes and constants. Each test checks the
/// behavior and the object the member is on.
/// </summary>
[TestClass]
[Spec("html", "https://html.spec.whatwg.org/multipage/common-dom-interfaces.html#reflecting-content-attributes-in-idl-attributes", "2.6.1")]
public sealed class DeclarativeMembersTests
{
    [TestMethod]
    public void Reflected_attribute_is_on_the_interface_the_IDL_names()
    {
        Eval("""
            var has = Object.prototype.hasOwnProperty;
            result = [
                has.call(HTMLInputElement.prototype, 'maxLength'),
                has.call(HTMLTableCellElement.prototype, 'colSpan'),
                has.call(HTMLElement.prototype, 'title'),
                has.call(Element.prototype, 'ariaLabel'),
                'colSpan' in document.createElement('div'),
                'maxLength' in document.createElement('td')
            ].join();
        """).AsString.Should().Be("true,true,true,true,false,false");
    }

    [TestMethod]
    public void String_and_boolean_attributes_reflect_both_ways()
    {
        Eval("""
            var a = document.createElement('a');
            a.target = '_blank';
            var input = document.createElement('input');
            input.required = 1;
            var wasRequired = input.hasAttribute('required');
            input.required = 0;
            var label = document.createElement('label');
            label.htmlFor = 'x';
            var div = document.createElement('div');
            div.ariaLabel = 'name';
            var hadLabel = div.getAttribute('aria-label');
            div.ariaLabel = null;
            result = [
                a.getAttribute('target'), wasRequired, input.hasAttribute('required'),
                label.getAttribute('for'), hadLabel, div.hasAttribute('aria-label'), div.ariaLabel
            ].join();
        """).AsString.Should().Be("_blank,true,false,x,name,false,");
    }

    [TestMethod]
    public void Enumerated_attributes_return_canonical_values_and_preserve_the_written_spelling()
    {
        Eval("""
            var input = document.createElement('input');
            var img = document.createElement('img');
            var track = document.createElement('track');
            var form = document.createElement('form');
            var missing = track.kind;
            track.kind = ' chapters ';
            input.formMethod = 'DIALOG';
            input.type = 'unsupported';
            form.encoding = 'TEXT/PLAIN';
            img.crossOrigin = '';
            var anonymous = img.crossOrigin;
            img.crossOrigin = undefined;
            result = [missing, track.kind, input.formMethod, input.type, form.enctype,
                form.getAttribute('enctype'), anonymous, img.crossOrigin === null,
                img.hasAttribute('crossorigin')].join();
        """).AsString.Should().Be("subtitles,metadata,dialog,text,text/plain,TEXT/PLAIN,anonymous,true,false");
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#determine-the-target-of-an-event-handler", "8.1.8.1")]
    public void Body_and_frameset_share_the_active_documents_window_handlers()
    {
        Eval("""
            var body = document.createElement('body');
            var frameset = document.createElement('frameset');
            var inactive = document.implementation.createHTMLDocument('').body;
            var frame = document.createElement('iframe');
            document.body.appendChild(frame);
            var count = 0;
            function handle() { if (this === window) { count++; } }
            body.onhashchange = handle;
            frameset.onload = handle;
            inactive.onload = null;
            frame.contentDocument.body.onscroll = handle;
            window.dispatchEvent(new Event('hashchange'));
            window.dispatchEvent(new Event('load'));
            var shared = [window.onload === handle, body.onload === handle, frameset.onhashchange === handle];
            window.onload = null;
            frameset.onclick = handle;
            result = [count, shared.join(), frameset.onload === null, inactive.onload === null,
                window.onclick === null, Object.hasOwn(HTMLFrameSetElement.prototype, 'onhashchange'),
                Object.hasOwn(HTMLElement.prototype, 'onload'), frame.contentWindow.onscroll === handle,
                window.onscroll === null].join();
        """).AsString.Should().Be("2,true,true,true,true,true,true,true,true,true,true");
    }

    [TestMethod]
    public void Long_attributes_follow_the_limits_of_the_IDL()
    {
        // maxLength is limited to non-negative numbers with default -1.
        // colSpan is clamped to 1..1000 with default 1. rows is limited to
        // positive numbers with fallback and default 2. width on pre is a long.
        Eval("""
            var input = document.createElement('input');
            var before = input.maxLength;
            input.setAttribute('maxlength', '-5');
            var negative = input.maxLength;
            var threw = '';
            try { input.maxLength = -1; } catch (e) { threw = e.name; }
            input.maxLength = 7.9;
            var td = document.createElement('td');
            td.setAttribute('colspan', '5000');
            var clamped = td.colSpan;
            td.setAttribute('colspan', '0');
            var low = td.colSpan;
            td.setAttribute('colspan', ' +12abc');
            var area = document.createElement('textarea');
            area.rows = 0;
            var pre = document.createElement('pre');
            pre.setAttribute('width', '-3');
            result = [
                before, negative, threw, input.getAttribute('maxlength'),
                clamped, low, td.colSpan, area.rows, area.getAttribute('rows'), pre.width
            ].join();
        """).AsString.Should().Be("-1,-1,IndexSizeError,7,1000,1,12,2,2,-3");
    }

    [TestMethod]
    public void Url_attribute_resolves_against_the_document_base()
    {
        Eval("""
            var base = document.createElement('base');
            base.setAttribute('href', 'https://example.test/dir/');
            document.documentElement.appendChild(base);
            var link = document.createElement('link');
            var empty = link.href;
            link.href = 'a.css';
            result = [empty, link.href, link.getAttribute('href')].join();
        """).AsString.Should().Be(",https://example.test/dir/a.css,a.css");
    }

    [TestMethod]
    public void Token_list_attribute_is_the_same_object_and_forwards_a_string()
    {
        Eval("""
            var a = document.createElement('a');
            var list = a.relList;
            a.relList = 'noopener nofollow';
            list.add('external');
            result = [list === a.relList, list.length, a.getAttribute('rel'),
                'relList' in document.createElement('div')].join();
        """).AsString.Should().Be("true,3,noopener nofollow external,false");
    }

    [TestMethod]
    public void Element_attribute_finds_by_ID_and_keeps_an_explicit_element()
    {
        Eval("""
            var owner = document.createElement('div');
            var byId = document.createElement('span');
            byId.id = 'target';
            var explicit = document.createElement('p');
            document.body.appendChild(owner);
            document.body.appendChild(byId);
            document.body.appendChild(explicit);
            owner.setAttribute('aria-activedescendant', 'target');
            var first = owner.ariaActiveDescendantElement === byId;
            owner.ariaActiveDescendantElement = explicit;
            var second = owner.ariaActiveDescendantElement === explicit;
            var attr = owner.getAttribute('aria-activedescendant');
            explicit.remove();
            var third = owner.ariaActiveDescendantElement;
            owner.ariaActiveDescendantElement = null;
            result = [first, second, attr, third, owner.hasAttribute('aria-activedescendant')].join();
        """).AsString.Should().Be("true,true,,,false");
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#event-handler-idl-attributes", "8.1.8.2")]
    public void Event_handler_attributes_are_on_the_objects_that_include_the_mixins()
    {
        Eval("""
            var has = Object.prototype.hasOwnProperty;
            result = [
                has.call(HTMLElement.prototype, 'onclick'),
                has.call(SVGElement.prototype, 'onclick'),
                has.call(MathMLElement.prototype, 'onclick'),
                has.call(Document.prototype, 'onclick'),
                has.call(globalThis, 'onclick'),
                has.call(globalThis, 'onhashchange'),
                has.call(Element.prototype, 'onclick'),
                has.call(Element.prototype, 'onfullscreenchange'),
                has.call(HTMLElement.prototype, 'onhashchange')
            ].join();
        """).AsString.Should().Be("true,true,true,true,true,true,false,true,false");
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#event-handler-idl-attributes", "8.1.8.2")]
    public void Window_and_document_event_handlers_run()
    {
        Eval("""
            var log = [];
            window.onhashchange = function (e) {
                log.push('window:' + e.type + ':' + (this === window) + ':' + (e.currentTarget === window));
            };
            document.onclick = function (e) { log.push('document:' + e.type); };
            window.dispatchEvent(new Event('hashchange'));
            document.body.dispatchEvent(new Event('click', { bubbles: true }));
            window.onhashchange = null;
            window.dispatchEvent(new Event('hashchange'));
            result = log.join() + '|' + window.onhashchange;
        """).AsString.Should().Be("window:hashchange:true:true,document:click|null");
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#report-an-exception", "8.1.4.6")]
    public void An_exception_in_a_listener_reaches_window_onerror()
    {
        Eval("""
            var calls = [];
            window.onerror = function (message, source, line, column, error) { calls.push(typeof message + '|' + (error instanceof RangeError)); };
            var div = document.createElement('div');
            div.addEventListener('click', function () { throw new RangeError('boom'); });
            div.dispatchEvent(new Event('click'));
            result = calls.join();
        """).AsString.Should().Be("string|true");
    }

    [TestMethod]
    [Spec("touch-events", "https://w3c.github.io/touch-events/#conditionally-exposing-legacy-touch-event-apis", "9")]
    public void Legacy_touch_handlers_are_not_exposed_without_touch_input()
    {
        Eval("""
            result = ['ontouchstart' in window, 'ontouchstart' in document,
                'ontouchstart' in document.documentElement, 'onpointerdown' in window].join();
        """).AsString.Should().Be("false,false,false,true");
    }

    [TestMethod]
    public void Constants_are_on_the_interface_object_and_its_prototype()
    {
        Eval("""
            var d = Object.getOwnPropertyDescriptor(HTMLMediaElement, 'HAVE_ENOUGH_DATA');
            result = [
                d.value, d.writable, d.enumerable, d.configurable,
                HTMLMediaElement.prototype.NETWORK_NO_SOURCE,
                document.createElement('video').HAVE_METADATA,
                KeyboardEvent.DOM_KEY_LOCATION_NUMPAD, WheelEvent.DOM_DELTA_PAGE,
                HTMLTrackElement.ERROR
            ].join();
        """).AsString.Should().Be("4,false,true,false,3,1,3,2,3");
    }

    private static JsValue Eval(string source)
    {
        var doc = new Document();
        var html = doc.CreateElement("html");
        var body = doc.CreateElement("body");
        doc.AppendChild(html);
        html.AppendChild(body);
        var runtime = new JsRuntime();
        WindowBinding.Install(runtime, doc, new WindowInstallOptions());
        var program = new JsParser(source).ParseProgram();
        var chunk = JsCompiler.Compile(program);
        new JsVm(runtime).Run(chunk);
        return runtime.GetGlobal("result");
    }
}
