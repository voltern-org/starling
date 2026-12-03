using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Intrinsics;

/// <summary>End-to-end coverage for <c>WeakMap</c> (B3-3).</summary>
[TestClass]
public class WeakMapTests
{
    [TestMethod]
    public void WeakMap_constructor_wired()
    {
        var rt = new JsRuntime();
        rt.GetGlobal("WeakMap").IsObject.Should().BeTrue();
        rt.Realm.WeakMapConstructor.Should().NotBeNull();
    }

    [TestMethod]
    public void WeakMap_called_without_new_throws()
    {
        Eval(@"
            var ok = false;
            try {
                var m = new WeakMap();
                WeakMap.call(m, []);
            } catch (e) {
                ok = e instanceof TypeError && e.message === ""Constructor WeakMap requires 'new'"";
            }
            ok;").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Set_get_with_object_key()
    {
        Eval(@"
            var m = new WeakMap();
            var k = {};
            m.set(k, 7);
            m.get(k);").AsNumber.Should().Be(7);
    }

    [TestMethod]
    public void Constructor_iterable_initialization_calls_observable_set_method()
    {
        var r = Eval(@"
            var key = {};
            var calls = [];
            class W extends WeakMap {
                set(k, v) {
                    calls.push(v);
                    return WeakMap.prototype.set.call(this, k, v);
                }
            }
            var w = new W([[key, 7]]);
            calls.join('|') + ';' + w.get(key);");

        r.AsString.Should().Be("7;7");
    }

    [TestMethod]
    public void Constructor_closes_iterator_when_set_method_throws()
    {
        var r = Eval(@"
            var key = {};
            var closed = false;
            var index = 0;
            var iterable = {
                [Symbol.iterator]: function() {
                    return {
                        next: function() {
                            index++;
                            return index === 1
                                ? { done: false, value: [key, 7] }
                                : { done: true };
                        },
                        return: function() {
                            closed = true;
                            return {};
                        }
                    };
                }
            };
            class W extends WeakMap {
                set() { throw new TypeError('stop'); }
            }
            try { new W(iterable); } catch (e) {}
            closed;");

        r.AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Primitive_key_on_set_throws_TypeError()
    {
        Eval(@"
            var ok = false;
            try { new WeakMap().set(1, 'x'); }
            catch (e) { ok = e instanceof TypeError; }
            ok;").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Has_and_delete()
    {
        var r = Eval(@"
            var m = new WeakMap();
            var k = {};
            m.set(k, 1);
            var out = m.has(k);
            m.delete(k);
            out + ',' + m.has(k);");
        r.AsString.Should().Be("true,false");
    }

    [TestMethod]
    public void No_size_and_no_symbol_iterator()
    {
        // Spec: WeakMap.prototype has no `size` and no @@iterator. Plain
        // member access returns undefined.
        Eval("typeof (new WeakMap()).size;").AsString.Should().Be("undefined");
        Eval("typeof (new WeakMap())[Symbol.iterator];").AsString.Should().Be("undefined");
    }

    [TestMethod]
    [Timeout(5_000)]
    public void A_deep_chain_of_entries_survives_a_full_collection()
    {
        // Each value is the next key. Stored in a ConditionalWeakTable, one
        // collection of this chain runs for minutes and stops every thread.
        var runtime = new JsRuntime();
        var vm = new JsVm(runtime);
        vm.Run(JsCompiler.Compile(new JsParser("""
            var m = new WeakMap(), head = {};
            for (var key = head, i = 0; i < 8000; i++, key = m.get(key)) { m.set(key, {}); }
            """).ParseProgram(), "<chain>"));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        vm.Run(JsCompiler.CompileForEval(new JsParser("""
            var n = 0;
            for (var k = head; m.has(k); k = m.get(k)) { n++; }
            n;
            """).ParseProgram())).AsNumber.Should().Be(8000);
    }

    [TestMethod]
    public void An_entry_does_not_keep_its_value_alive_after_the_key_dies()
    {
        var runtime = new JsRuntime();
        var map = new JsWeakMap(runtime.Realm);
        var value = SetEntryWithUnreachableKey(runtime.Realm, map);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        value.TryGetTarget(out _).Should().BeFalse();
        GC.KeepAlive(map);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-weakmap.prototype.set", "WeakMap.prototype.set")]
    public void Agents_on_two_threads_keep_their_own_entries_for_a_well_known_symbol_key()
    {
        const string Script = """
            var maps = [];
            for (var k = 0; k < 32; k++) { maps.push(new WeakMap()); }
            var result = 'ok';
            for (var i = 0; i < 20000 && result === 'ok'; i++) {
              var m = maps[i % 32];
              m.set(Symbol.iterator, i);
              if (m.get(Symbol.iterator) !== i) { result = 'lost ' + i; }
              if (i % 7 === 0) {
                m.delete(Symbol.iterator);
                if (m.has(Symbol.iterator)) { result = 'kept after delete ' + i; }
              }
            }
            result;
            """;
        var results = new string?[2];
        var start = new Barrier(2);
        var threads = new Thread[2];
        for (var t = 0; t < 2; t++)
        {
            var index = t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    var vm = new JsVm(new JsRuntime());
                    var chunk = JsCompiler.CompileForEval(new JsParser(Script).ParseProgram());
                    start.SignalAndWait();
                    results[index] = vm.Run(chunk).AsString;
                }
                catch (Exception e)
                {
                    results[index] = e.GetType().Name + ": " + e.Message;
                }
            })
            { IsBackground = true };
            threads[t].Start();
        }

        foreach (var thread in threads)
        {
            thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
        }

        results.Should().Equal("ok", "ok");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference<JsObject> SetEntryWithUnreachableKey(JsRealm realm, JsWeakMap map)
    {
        var key = realm.NewOrdinaryObject();
        var value = realm.NewOrdinaryObject();
        WeakKey.TryCreate(realm, JsValue.Object(key), out var weakKey).Should().BeTrue();
        map.Set(weakKey, JsValue.Object(value));
        return new WeakReference<JsObject>(value);
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
