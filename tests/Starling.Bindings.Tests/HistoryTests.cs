using AwesomeAssertions;
using Starling.Dom;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
namespace Starling.Bindings.Tests;

[TestClass]
public sealed class HistoryTests
{
    [TestMethod]
    [Starling.Spec.Spec("html", "https://html.spec.whatwg.org/multipage/structured-data.html#structuredserializeinternal", "2.7.4")]
    public void Pushed_state_reads_initial_enumerable_keys_that_are_still_own_properties()
    {
        var (runtime, _) = BuildEnv("https://example.com/");
        Eval(runtime, """
            var source = { get first() {
                delete this.removed;
                this.added = 8;
                Object.defineProperty(this, 'kept', { enumerable: false });
                return this.kept + 1;
            }, removed: 4, kept: 6 };
            Object.setPrototypeOf(source, { removed: 5 });
            history.pushState(source, '');
            var saved = history.state;
            result = [Object.keys(saved).join(','), saved.first, saved.kept].join(':');
            """).AsString.Should().Be("first,kept:7:6");
    }

    [TestMethod]
    [DataRow("history.pushState(source, '', '/other')")]
    [DataRow("history.replaceState(source, '', '/other')")]
    [DataRow("structuredClone(source)")]
    [Starling.Spec.Spec("html", "https://html.spec.whatwg.org/multipage/structured-data.html#structuredserializeinternal", "2.7.4")]
    public void Throwing_getter_preserves_exception_and_history(string operation)
    {
        var (runtime, _) = BuildEnv("https://example.com/start");
        Eval(runtime, $$"""
            history.replaceState({ n: 1 }, '');
            var previous = history.state;
            var sentinel = {}, caught, source = { get n() { throw sentinel; } };
            try { {{operation}}; } catch (e) { caught = e; }
            result = [caught === sentinel, history.state === previous, history.length, location.pathname].join(':');
            """).AsString.Should().Be("true:true:1:/start");
    }

    [TestMethod]
    [Starling.Spec.Spec("html", "https://html.spec.whatwg.org/multipage/structured-data.html#structuredserializeinternal", "2.7.4")]
    public void Structured_clone_snapshots_collection_entries_before_reading_nested_getters()
    {
        var (runtime, _) = BuildEnv("https://example.com/");
        Eval(runtime, """
            var map = new Map(), set = new Set();
            var key = { get n() { map.clear(); return 7; } };
            var item = { get n() { set.clear(); return 9; } };
            map.set(key, key); map.set('last', 2);
            set.add(item); set.add('last');
            var copy = structuredClone({ map, set, key, item });
            result = [copy.key.n, copy.map.get(copy.key) === copy.key, copy.map.get('last'),
                copy.item.n, copy.set.has(copy.item), copy.set.has('last')].join(':');
            """).AsString.Should().Be("7:true:2:9:true:true");
    }

    [TestMethod]
    [Starling.Spec.Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-history-state", "7.2.3")]
    public void Pushed_state_is_a_snapshot_with_stable_identity_until_traversal()
    {
        var (runtime, _) = BuildEnv("https://example.com/");
        Eval(runtime, """
            var buf = new ArrayBuffer(12);
            var input = { a: 1, map: new Map(), set: new Set(), date: new Date(123), big: 12345678901234567890n,
                view: new Uint16Array(buf, 2, 3), bytes: new DataView(buf, 4, 2) };
            input.self = input; input.map.set(input, input.set); input.set.add(input);
            history.pushState(input, ''); input.a = 2;
            var saved = history.state;
            result = saved !== input && saved.a === 1 && saved.self === saved && history.state === saved
                && saved.map.get(saved) === saved.set && saved.set.has(saved) && saved.date.getTime() === 123
                && saved.big === input.big && saved.view instanceof Uint16Array && saved.view.byteOffset === 2
                && saved.bytes.buffer === saved.view.buffer && saved.bytes.buffer !== buf;
            """).AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void History_starts_with_one_entry_and_null_state()
    {
        var (runtime, _) = BuildEnv("https://example.com/start");
        Eval(runtime, "result = history.length;").AsNumber.Should().Be(1);
        Eval(runtime, "result = history.state;").IsNull.Should().BeTrue();
    }

    [TestMethod]
    public void PushState_appends_entry_and_updates_state()
    {
        var (runtime, _) = BuildEnv("https://example.com/start");
        Eval(runtime, "history.pushState({ a: 1 }, '', '/next'); result = history.length;")
            .AsNumber.Should().Be(2);
        Eval(runtime, "result = history.state.a;").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void PushState_updates_location_href()
    {
        var (runtime, _) = BuildEnv("https://example.com/start");
        Eval(runtime, "history.pushState(null, '', '/foo?q=1'); result = window.location.href;")
            .AsString.Should().Be("https://example.com/foo?q=1");
        Eval(runtime, "result = window.location.pathname;").AsString.Should().Be("/foo");
        Eval(runtime, "result = window.location.search;").AsString.Should().Be("?q=1");
    }

    [TestMethod]
    public void ReplaceState_does_not_change_length()
    {
        var (runtime, _) = BuildEnv("https://example.com/start");
        Eval(runtime, "history.replaceState({ x: 9 }, '', '/replaced'); result = history.length;")
            .AsNumber.Should().Be(1);
        Eval(runtime, "result = history.state.x;").AsNumber.Should().Be(9);
        Eval(runtime, "result = window.location.pathname;").AsString.Should().Be("/replaced");
    }

    [TestMethod]
    public void Back_returns_to_previous_state_and_fires_popstate()
    {
        var (runtime, _) = BuildEnv("https://example.com/a");
        Eval(runtime, """
            var captured = null;
            window.addEventListener('popstate', function (e) { captured = e.state; });
            history.pushState({ tag: 'second' }, '', '/b');
            history.back();
            result = captured && captured === null ? 'null' : (captured ? 'has' : 'missing');
        """);
        // After back(): currentState is the initial null entry, popstate sees null.
        runtime.GetGlobal("captured").IsNull.Should().BeTrue();
        Eval(runtime, "result = window.location.pathname;").AsString.Should().Be("/a");
        Eval(runtime, "result = history.length;").AsNumber.Should().Be(2);
    }

    [TestMethod]
    public void Forward_after_back_restores_pushed_state()
    {
        var (runtime, _) = BuildEnv("https://example.com/a");
        Eval(runtime, """
            history.pushState({ n: 7 }, '', '/b');
            history.back();
            history.forward();
            result = history.state.n;
        """).AsNumber.Should().Be(7);
        Eval(runtime, "result = window.location.pathname;").AsString.Should().Be("/b");
    }

    [TestMethod]
    public void Popstate_event_exposes_entry_state()
    {
        var (runtime, _) = BuildEnv("https://example.com/a");
        Eval(runtime, """
            var captured = null;
            window.addEventListener('popstate', function (e) { captured = e.state; });
            history.pushState({ tag: 'second' }, '', '/b');
            history.back();
            history.forward();
            result = captured.tag;
        """).AsString.Should().Be("second");
    }

    [TestMethod]
    public void PushState_after_back_truncates_forward_entries()
    {
        var (runtime, _) = BuildEnv("https://example.com/a");
        Eval(runtime, """
            history.pushState(null, '', '/b');
            history.pushState(null, '', '/c');
            history.back();
            history.pushState(null, '', '/d');
            result = history.length;
        """).AsNumber.Should().Be(3);
        Eval(runtime, "result = window.location.pathname;").AsString.Should().Be("/d");
    }

    [TestMethod]
    public void Go_with_negative_delta_traverses_multiple_entries()
    {
        var (runtime, _) = BuildEnv("https://example.com/a");
        Eval(runtime, """
            history.pushState(null, '', '/b');
            history.pushState(null, '', '/c');
            history.go(-2);
            result = window.location.pathname;
        """).AsString.Should().Be("/a");
    }

    [TestMethod]
    public void Back_at_first_entry_is_noop()
    {
        var (runtime, _) = BuildEnv("https://example.com/a");
        Eval(runtime, """
            var fired = 0;
            window.addEventListener('popstate', function () { fired = fired + 1; });
            history.back();
            result = fired;
        """).AsNumber.Should().Be(0);
    }

    [TestMethod]
    public void Fragment_only_url_resolves_against_current()
    {
        var (runtime, _) = BuildEnv("https://example.com/page");
        Eval(runtime, "history.pushState(null, '', '#section'); result = window.location.href;")
            .AsString.Should().Be("https://example.com/page#section");
        Eval(runtime, "result = window.location.hash;").AsString.Should().Be("#section");
    }

    [TestMethod]
    public void ScrollRestoration_round_trips_only_known_values()
    {
        var (runtime, _) = BuildEnv("https://example.com/");
        Eval(runtime, "result = history.scrollRestoration;").AsString.Should().Be("auto");
        Eval(runtime, "history.scrollRestoration = 'manual'; result = history.scrollRestoration;")
            .AsString.Should().Be("manual");
        Eval(runtime, "history.scrollRestoration = 'bogus'; result = history.scrollRestoration;")
            .AsString.Should().Be("manual");
    }

    [TestMethod]
    public void Location_hash_assignment_adds_same_document_history_entry()
    {
        var (runtime, _) = BuildEnv("https://example.com/page");
        Eval(runtime, """
            var hashes = 0;
            window.addEventListener('hashchange', function () { hashes = hashes + 1; });
            location.hash = 'section';
            result = location.href + '|' + history.length + '|' + hashes;
        """).AsString.Should().Be("https://example.com/page#section|2|1");
    }

    [TestMethod]
    public void Iframe_contentWindow_knows_parent_top_and_frameElement()
    {
        var (runtime, _) = BuildEnv("https://example.com/page");
        Eval(runtime, """
            var frame = document.createElement('iframe');
            document.body.appendChild(frame);
            var child = frame.contentWindow;
            sessionStorage.setItem('frame-key', 'shared');
            result = child.parent === window
                && child.top === window
                && child.frameElement === frame
                && child.sessionStorage.getItem('frame-key') === 'shared'
                && window.frameElement === null;
        """).AsBool.Should().BeTrue();
    }

    private static (JsRuntime, Document) BuildEnv(string url)
    {
        var doc = BuildDocument();
        var runtime = new JsRuntime();
        WindowBinding.Install(runtime, doc, Js.Hosting.WindowState.Create(url));
        return (runtime, doc);
    }

    private static Document BuildDocument()
    {
        var doc = new Document();
        var html = doc.CreateElement("html");
        var body = doc.CreateElement("body");
        doc.AppendChild(html);
        html.AppendChild(body);
        return doc;
    }

    private static JsValue Eval(JsRuntime runtime, string source)
    {
        var program = new JsParser(source).ParseProgram();
        var chunk = JsCompiler.Compile(program);
        new JsVm(runtime).Run(chunk);
        return runtime.GetGlobal("result");
    }
}
