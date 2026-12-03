// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics;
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
    public void Wait_throws_TypeError_in_an_agent_that_cannot_block()
    {
        const string Probe = "try { {0}; 'none'; } catch (e) { e instanceof TypeError ? 'TypeError' : String(e); }";
        Eval(SharedInt32 + Probe.Replace("{0}", "Atomics.wait(i32, 0, 0, 0)", StringComparison.Ordinal)).AsString.Should().Be("TypeError");
        Eval(SharedInt32 + Probe.Replace("{0}", "Atomics.wait(i32, 0, 1)", StringComparison.Ordinal)).AsString.Should().Be("TypeError");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-tobigint", "ToBigInt")]
    public void Operations_on_a_BigInt64Array_throw_TypeError_for_a_Number_value()
    {
        const string Probe = "try { {0}; 'none'; } catch (e) { e.constructor.name; }";
        string[] calls =
        [
            "Atomics.store(b64, 0, 1)",
            "Atomics.add(b64, 0, 1)",
            "Atomics.exchange(b64, 0, 1)",
            "Atomics.compareExchange(b64, 0, 0n, 1)",
            "Atomics.compareExchange(b64, 0, 0, 1n)",
            "Atomics.waitAsync(b64, 0, 0)",
        ];
        foreach (var call in calls)
        {
            Eval("var b64 = new BigInt64Array(new SharedArrayBuffer(8));" + Probe.Replace("{0}", call, StringComparison.Ordinal))
                .AsString.Should().Be("TypeError", call);
        }

        Eval("var b64 = new BigInt64Array(1); Atomics.store(b64, 0, 1n) + ':' + Atomics.add(b64, 0, '2') + ':' + b64[0]")
            .AsString.Should().Be("1:1:3");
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

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-dowait", "DoWait")]
    public void Wait_in_an_agent_that_can_block_returns_timed_out_or_not_equal()
    {
        var vm = new JsVm(new JsRuntime { CanBlock = true });

        Run(vm, SharedInt32 + "Atomics.wait(i32, 0, 0, 10) + ':' + Atomics.wait(i32, 0, 1);").AsString.Should().Be("timed-out:not-equal");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-atomics.notify", "Atomics.notify")]
    public void Notify_from_another_agent_wakes_a_blocked_wait()
    {
        var main = new JsRuntime();
        var mainVm = new JsVm(main);
        var mainBuffer = (JsArrayBuffer)Run(mainVm, SharedInt32 + "i32.buffer;").AsObject;
        string? result = null;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                var agent = new JsRuntime { CanBlock = true };
                agent.SetGlobal("sab", JsValue.Object(SharedArrayBufferCtor.CreateSharing(agent.Realm, mainBuffer)));
                result = Run(new JsVm(agent), "Atomics.wait(new Int32Array(sab), 0, 0, 10000);").AsString;
            }
            catch (Exception e)
            {
                failure = e;
            }
        })
        { IsBackground = true };
        worker.Start();

        var woken = Run(mainVm,
            "var deadline = Date.now() + 5000, n = 0; while (n === 0 && Date.now() < deadline) { n = Atomics.notify(i32, 0); } n;").AsNumber;
        worker.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();

        failure.Should().BeNull();
        woken.Should().Be(1);
        result.Should().Be("ok");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-atomics.notify", "Atomics.notify")]
    public void Notify_from_another_agent_settles_a_waitAsync_promise_through_that_agent_s_jobs()
    {
        var waiting = new JsRuntime();
        var waitingVm = new JsVm(waiting);
        var buffer = (JsArrayBuffer)Run(waitingVm,
            SharedInt32 + "var state = 'pending'; Atomics.waitAsync(i32, 0, 0).value.then(function (v) { state = v; }); i32.buffer;").AsObject;
        var notifier = new JsRuntime();
        notifier.SetGlobal("sab", JsValue.Object(SharedArrayBufferCtor.CreateSharing(notifier.Realm, buffer)));

        Run(new JsVm(notifier), "Atomics.notify(new Int32Array(sab), 0);").AsNumber.Should().Be(1);
        waiting.WithActiveVm(() => { });

        Run(waitingVm, "state").AsString.Should().Be("ok");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-dowait", "DoWait")]
    public void WaitAsync_times_out_when_the_host_runs_the_timeout_job()
    {
        var jobs = new List<Action>();
        var runtime = new JsRuntime { EnqueueTimeoutJob = (job, _) => jobs.Add(job) };
        var vm = new JsVm(runtime);
        Run(vm, SharedInt32 + "var state = 'pending'; Atomics.waitAsync(i32, 0, 0, 50).value.then(function (v) { state = v; });");

        jobs.Should().ContainSingle();
        runtime.WithActiveVm(jobs[0]);

        Run(vm, "state + ':' + Atomics.notify(i32, 0)").AsString.Should().Be("timed-out:0");
    }

    private static JsValue Eval(string src) => Run(new JsVm(new JsRuntime()), src);

    private static JsValue Run(JsVm vm, string src) => vm.Run(JsCompiler.CompileForEval(new JsParser(src).ParseProgram()));
}
