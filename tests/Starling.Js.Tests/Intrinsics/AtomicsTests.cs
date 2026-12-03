// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class AtomicsTests
{
    private const string SharedInt32 = "var i32 = new Int32Array(new SharedArrayBuffer(8));";

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-dowait", "DoWait")]
    public void Wait_throws_TypeError_because_the_only_agent_cannot_suspend()
    {
        const string Probe = "try { {0}; 'none'; } catch (e) { e instanceof TypeError ? 'TypeError' : String(e); }";
        Eval(SharedInt32 + Probe.Replace("{0}", "Atomics.wait(i32, 0, 0, 0)", StringComparison.Ordinal)).AsString.Should().Be("TypeError");
        Eval(SharedInt32 + Probe.Replace("{0}", "Atomics.wait(i32, 0, 1)", StringComparison.Ordinal)).AsString.Should().Be("TypeError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-dowait", "DoWait")]
    public void WaitAsync_with_a_finite_timeout_leaves_the_promise_pending()
    {
        var vm = new JsVm(new JsRuntime());
        Run(vm, SharedInt32 + "var state = 'pending'; var r = Atomics.waitAsync(i32, 0, 0, 1000); r.value.then(function (v) { state = v; });");

        Run(vm, "r.async + ':' + state").AsString.Should().Be("true:pending");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-atomics.notify", "Atomics.notify")]
    public void Notify_resolves_a_waiter_of_this_agent_before_later_jobs()
    {
        var vm = new JsVm(new JsRuntime());
        Run(vm, SharedInt32 + "var log = []; Atomics.waitAsync(i32, 0, 0).value.then(function (v) { log.push(v); });" +
            "var woken = Atomics.notify(i32, 0); Promise.resolve().then(function () { log.push('later'); });");

        Run(vm, "woken + ':' + log.join()").AsString.Should().Be("1:ok,later");
    }

    private static JsValue Eval(string src) => Run(new JsVm(new JsRuntime()), src);

    private static JsValue Run(JsVm vm, string src) => vm.Run(JsCompiler.CompileForEval(new JsParser(src).ParseProgram()));
}
