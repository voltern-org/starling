// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class SharedArrayBufferTests
{
    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-allocatesharedarraybuffer", "25.2.2.1 AllocateSharedArrayBuffer")]
    public void A_block_too_large_to_allocate_throws_RangeError()
    {
        const string Probe = "try { {0}; 'none'; } catch (e) { e instanceof RangeError ? 'RangeError' : String(e); }";
        Eval(Probe.Replace("{0}", "new SharedArrayBuffer(2147483647)", StringComparison.Ordinal)).AsString.Should().Be("RangeError");
        Eval(Probe.Replace("{0}", "new SharedArrayBuffer(0, { maxByteLength: 2147483647 })", StringComparison.Ordinal)).AsString.Should().Be("RangeError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-getprototypefromconstructor", "10.1.14 GetPrototypeFromConstructor")]
    public void A_new_target_without_a_prototype_uses_its_own_realm_even_when_that_global_was_deleted()
    {
        var foreign = new JsRuntime();
        var f = new JsVm(foreign).Run(JsCompiler.CompileForEval(new JsParser(
            "delete globalThis.SharedArrayBuffer; var f = function () {}; f.prototype = null; f;").ParseProgram()));
        var host = new JsRuntime();
        host.SetGlobal("F", f);

        var result = new JsVm(host).Run(JsCompiler.CompileForEval(new JsParser(
            "var p = Object.getPrototypeOf(Reflect.construct(SharedArrayBuffer, [8], F));" +
            "p !== SharedArrayBuffer.prototype && p[Symbol.toStringTag] === 'SharedArrayBuffer';").ParseProgram()));

        result.AsBool.Should().BeTrue();
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-istypedarrayfixedlength", "10.4.5.15 IsTypedArrayFixedLength")]
    public void A_fixed_length_view_on_a_growable_shared_buffer_can_be_made_non_extensible()
    {
        Eval("var ta = new Uint8Array(new SharedArrayBuffer(8, { maxByteLength: 16 }), 0, 4); Object.preventExtensions(ta); Object.isExtensible(ta);")
            .AsBool.Should().BeFalse();
        Eval("try { Object.preventExtensions(new Uint8Array(new SharedArrayBuffer(8, { maxByteLength: 16 }))); 'none'; } catch (e) { e.constructor.name; }")
            .AsString.Should().Be("TypeError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-sharedarraybuffer.prototype.grow", "SharedArrayBuffer.prototype.grow")]
    public void Grow_lengthens_the_buffer_for_length_tracking_views_and_rejects_a_length_above_the_maximum()
    {
        Eval("var sab = new SharedArrayBuffer(4, { maxByteLength: 8 }); var ta = new Uint8Array(sab); ta[3] = 7;" +
            "sab.grow(4); sab.grow(6); [sab.byteLength, ta.length, ta[3], ta[5]].join();")
            .AsString.Should().Be("6,6,7,0");
        Eval("var sab = new SharedArrayBuffer(4, { maxByteLength: 8 }); try { sab.grow(9); 'none'; } catch (e) { e.constructor.name + ':' + sab.byteLength; }")
            .AsString.Should().Be("RangeError:4");
        Eval("var sab = new SharedArrayBuffer(4, { maxByteLength: 8 }); try { sab.grow(2); 'none'; } catch (e) { e.constructor.name + ':' + sab.byteLength; }")
            .AsString.Should().Be("RangeError:4");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-sharedarraybuffer-objects", "SharedArrayBuffer Objects")]
    public void A_buffer_shared_with_another_realm_sees_its_writes_and_growth()
    {
        var first = new JsRuntime();
        var firstVm = new JsVm(first);
        var buffer = (JsArrayBuffer)Run(firstVm, "var sab = new SharedArrayBuffer(2, { maxByteLength: 4 }); sab;").AsObject;
        var second = new JsRuntime();
        second.SetGlobal("sab", JsValue.Object(SharedArrayBufferCtor.CreateSharing(second.Realm, buffer)));

        Run(new JsVm(second), "new Uint8Array(sab)[1] = 9; sab.grow(4); new Uint8Array(sab)[3] = 7;");

        Run(firstVm, "var a = new Uint8Array(sab); [sab.byteLength, a[1], a[3], sab.constructor === SharedArrayBuffer].join();")
            .AsString.Should().Be("4,9,7,true");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-sharedarraybuffer.prototype.grow", "SharedArrayBuffer.prototype.grow")]
    public void Writes_from_another_agent_while_the_buffer_grows_are_kept()
    {
        var growing = new JsRuntime();
        var growingVm = new JsVm(growing);
        var buffer = (JsArrayBuffer)Run(growingVm, "var sab = new SharedArrayBuffer(8, { maxByteLength: 65536 }); sab;").AsObject;
        Exception? failure = null;
        double written = 0;
        var writer = new Thread(() =>
        {
            try
            {
                var agent = new JsRuntime();
                agent.SetGlobal("sab", JsValue.Object(SharedArrayBufferCtor.CreateSharing(agent.Realm, buffer)));
                written = Run(new JsVm(agent),
                    "var i32 = new Int32Array(sab, 0, 2), n = 0; while (Atomics.load(i32, 1) === 0) { Atomics.add(i32, 0, 1); n++; } n;").AsNumber;
            }
            catch (Exception e)
            {
                failure = e;
            }
        })
        { IsBackground = true };
        writer.Start();

        Run(growingVm,
            "var i32 = new Int32Array(sab, 0, 2); while (Atomics.load(i32, 0) === 0) {}" +
            "for (var len = 16; len <= 65536; len += 16) { sab.grow(len); } Atomics.store(i32, 1, 1);");
        writer.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();

        failure.Should().BeNull();
        Run(growingVm, "i32[0]").AsNumber.Should().Be(written);
    }

    private static JsValue Eval(string src) => Run(new JsVm(new JsRuntime()), src);

    private static JsValue Run(JsVm vm, string src) => vm.Run(JsCompiler.CompileForEval(new JsParser(src).ParseProgram()));
}
