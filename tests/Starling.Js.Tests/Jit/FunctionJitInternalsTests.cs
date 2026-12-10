// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Jit;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Jit;

/// <summary>
/// Internals of the function JIT: compiled calls, deoptimization, the
/// frame-record stack and its limits. Each script runs with the JIT off and
/// eager where results matter, and reads <see cref="JsVm.FunctionJitCountersOnThread"/>
/// to prove that compiled functions ran.
/// </summary>
[TestClass]
public class FunctionJitInternalsTests
{
    private sealed record Outcome(string Result, FunctionJitCounters Activity, JsVm Vm);

    private static Outcome Run(string source, JitMode mode, CancellationToken abort = default)
    {
        var chunk = JsCompiler.CompileForEval(new JsParser(source).ParseProgram(), "case.js");
        var vm = new JsVm(new JsRuntime { AbortToken = abort }) { JitMode = mode };
        var before = JsVm.FunctionJitCountersOnThread;
        string result;
        try
        {
            result = JsValue.ToStringValue(vm.Run(chunk));
        }
        catch (JsThrow ex)
        {
            result = "uncaught " + JsValue.ToStringValue(ex.Value.AsObject.Get("stack"));
        }

        var after = JsVm.FunctionJitCountersOnThread;
        return new Outcome(result,
            new FunctionJitCounters(after.CompiledCalls - before.CompiledCalls, after.Compilations - before.Compilations, after.Deopts - before.Deopts),
            vm);
    }

    private static Outcome AssertSame(string source)
    {
        var interpreted = Run(source, JitMode.Off);
        var compiled = Run(source, JitMode.Eager);
        compiled.Result.Should().Be(interpreted.Result);
        interpreted.Activity.Should().Be(new FunctionJitCounters(0, 0, 0));
        compiled.Activity.CompiledCalls.Should().BePositive("the eager run must call compiled functions");
        JitFrameStack.Current!.Depth.Should().Be(0);
        JitFrameStack.Current.Nest.Should().Be(0);
        return compiled;
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ecmascript-function-objects-call-thisargument-argumentslist", "10.2.1 [[Call]]")]
    public void A_compiled_loop_calls_compiled_functions_directly()
    {
        var compiled = AssertSame("""
            function mix(x, k) { var s = 0x9e3779b9 * k | 0; return 255 & ((x >>> 3) ^ (s ^ (x << 4))); }
            function twice(x) { return mix(x, 1) + mix(x, 2); }
            var acc = 0;
            for (var i = 0; i < 5000; i++) { acc = (acc + twice(i)) | 0; }
            acc;
            """);
        // The first iteration runs before the loop compiles.
        compiled.Activity.CompiledCalls.Should().BeGreaterThanOrEqualTo(14_997);
        compiled.Activity.Deopts.Should().Be(0);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-numeric-types-number-add", "6.1.6.1.7 Number::add")]
    public void An_int32_overflow_finishes_the_call_in_the_interpreter()
    {
        var compiled = AssertSame("""
            function add(a, b) { var t = a + b; return t * 2; }
            var out = '';
            for (var i = 0; i < 20; i++) { out += add(2147483637 + i, 3) + ','; }
            out;
            """);
        compiled.Activity.Deopts.Should().BePositive();
    }

    [TestMethod]
    public void A_chunk_that_deoptimizes_too_often_stays_interpreted()
    {
        var compiled = AssertSame("""
            function f(a) { return a * a; }
            var out = '';
            for (var i = 0; i < 400; i++) { out += String(f(i % 2 ? BigInt(i) : i)); }
            out;
            """);
        var f = (JsFunction)compiled.Vm.Realm.GlobalObject.Get("f").AsObject;
        var state = f.Body.JitState!.Function!;
        state.Disabled.Should().BeTrue("a BigInt product leaves compiled code at every typing");
        state.Deopts.Should().Be(JitFunctionState.MaxDeopts);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-promise-executor", "27.2.3.1 Promise ( executor )")]
    public void Throws_through_compiled_frames_caught_by_native_code_leave_no_records()
    {
        AssertSame("""
            function thrower(o) { return o.x; }
            function mid(o) { return thrower(o) + 1; }
            var rejected = 0;
            for (var i = 0; i < 20000; i++) {
              new Promise(function () { for (var j = 0; j < 2; j++) { if (j === 1) { mid(null); } } }).catch(function () {});
              rejected++;
            }
            function depth(n) { return n === 0 ? 0 : depth(n - 1) + 1; }
            var d = 0;
            for (var k = 0; k < 2; k++) { d = depth(9990); }
            rejected + ':' + d;
            """).Result.Should().Be("20000:9990");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-error-message", "20.5.1.1 Error ( message [ , options ] )")]
    public void Error_stacks_list_compiled_and_interpreted_frames_in_order()
    {
        var result = AssertSame("""
            function g(o) { return o.x.y; }
            function f(o) { return g(o) + 1; }
            function viaTry(o) { try { for (var k = 0; k < 2; k++) { if (k === 1) { return f(o); } } } catch (e) { throw e; } }
            function capture() { var o = {}; Error.captureStackTrace(o); return o.stack; }
            function callsCapture() { return capture(); }
            var stack = '', captured = '';
            try { for (var i = 0; i < 6; i++) { viaTry(i < 4 ? { x: { y: i } } : {}); } } catch (e) { stack = e.stack; }
            for (var j = 0; j < 3; j++) { captured = callsCapture(); }
            stack + '\n' + captured;
            """).Result;
        result.Should().Contain("at g (case.js:1:");
        result.Should().Contain("at f (case.js:2:");
        result.Should().Contain("at viaTry (case.js:3:");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-tail-position-calls", "15.10 Tail Position Calls")]
    public void Recursion_limits_hold_on_a_one_megabyte_thread()
    {
        string? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                AssertSame("""
                    function d(n) { return n === 0 ? 0 : d(n - 1) + 1; }
                    function f(n) { if (n <= 0) return 0; return g(n - 1) + 1; }
                    function g(n) { try { return f(n - 1) + 1; } catch (e) { throw e; } }
                    function t(n, acc) { 'use strict'; if (n === 0) return acc; return t(n - 1, acc + 1); }
                    var out = '';
                    for (var i = 0; i < 2; i++) { out = d(9990) + ',' + f(9990) + ',' + t(200000, 0); }
                    try { for (var j = 0; j < 2; j++) { d(j === 0 ? 1 : 10010); } out += ',none'; } catch (e) { out += ',' + e.constructor.name; }
                    try { for (var k = 0; k < 2; k++) { f(k === 0 ? 1 : 10010); } out += ',none'; } catch (e) { out += ',' + e.constructor.name; }
                    out;
                    """).Result.Should().Be("9990,9990,200000,RangeError,RangeError");
            }
            catch (Exception ex)
            {
                failure = ex.ToString();
            }
        }, 1024 * 1024);
        thread.Start();
        thread.Join();
        failure.Should().BeNull();
    }

    [TestMethod]
    public void Records_of_returned_compiled_calls_do_not_keep_their_functions_alive()
    {
        var function = RunCompiledCallsAndRelease();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        function.TryGetTarget(out _).Should().BeFalse("a popped record must not keep a navigated-away page alive");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<JsObject> RunCompiledCallsAndRelease()
    {
        var outcome = Run("""
            function inner(x) { return x + 1; }
            function outer(x) { return inner(x) * 2; }
            var acc = 0;
            for (var i = 0; i < 2000; i++) { acc = (acc + outer(i)) | 0; }
            acc;
            """, JitMode.Eager);
        outcome.Activity.CompiledCalls.Should().BePositive();
        JitFrameStack.Current!.Depth.Should().Be(0);
        return new WeakReference<JsObject>(outcome.Vm.Realm.GlobalObject.Get("inner").AsObject);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void Abort_token_cancels_a_compiled_recursion()
    {
        using var abort = new CancellationTokenSource();
        abort.CancelAfter(TimeSpan.FromMilliseconds(200));
        var before = JsVm.FunctionJitCountersOnThread;
        var run = () => Run("""
            function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }
            var r = 0;
            for (var i = 0; i < 3; i++) { r = fib(i < 1 ? 1 : 40); }
            r;
            """, JitMode.Eager, abort.Token);

        run.Should().Throw<OperationCanceledException>();
        (JsVm.FunctionJitCountersOnThread.CompiledCalls - before.CompiledCalls).Should().BeGreaterThan(1024);
        JitFrameStack.Current!.Depth.Should().Be(0);
        JitFrameStack.Current.Nest.Should().Be(0);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ecmascript-function-objects-construct-argumentslist", "10.2.2 [[Construct]] ( argumentsList, newTarget )")]
    public void Constructors_closures_and_try_statements_run_compiled()
    {
        var compiled = AssertSame("""
            class Vec {
              constructor(x, y) { this.x = x; this.y = y; }
              add(o) { return new Vec(this.x + o.x, this.y + o.y); }
            }
            class Vec3 extends Vec { constructor(x, y, z) { super(x, y); this.z = z; } }
            globalThis.Vec = Vec;
            globalThis.Vec3 = Vec3;
            function makeCounter(step) { var n = 0; return function () { n += step; return n; }; }
            function guarded(x, k) { try { return (x ^ k) & 255; } catch (e) { return -1; } finally { k++; } }
            var p = new Vec(0, 0), acc = 0;
            for (var i = 0; i < 2000; i++) {
              p = p.add(new Vec3(1, 2, i));
              acc = (acc + makeCounter(i)() + guarded(i, i & 7)) | 0;
            }
            p.x + ':' + p.y + ':' + acc;
            """);
        compiled.Result.Should().Be("2000:4000:2242008");
        compiled.Activity.Deopts.Should().Be(0);
        foreach (var name in new[] { "Vec", "Vec3", "makeCounter", "guarded" })
        {
            var fn = (JsFunction)compiled.Vm.Realm.GlobalObject.Get(name).AsObject;
            fn.Body.JitState!.Function!.Disabled.Should().BeFalse($"{name} must compile");
        }

        // add, makeCounter and guarded run as calls; Vec and Vec3 as constructs.
        compiled.Activity.CompiledCalls.Should().BeGreaterThanOrEqualTo(5 * 1999);
    }

    [TestMethod]
    public void Records_of_compiled_constructs_and_caught_throws_do_not_keep_their_functions_alive()
    {
        var function = RunCompiledConstructsAndRelease();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        function.TryGetTarget(out _).Should().BeFalse("a popped record must not keep a navigated-away page alive");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<JsObject> RunCompiledConstructsAndRelease()
    {
        var outcome = Run("""
            class P { constructor(x) { this.x = inner(x); } }
            globalThis.P = P;
            function inner(x) { if (x % 5 === 0) throw x; return x; }
            function make(x) { try { return new P(x).x; } catch (e) { return -e; } }
            var acc = 0;
            for (var i = 0; i < 2000; i++) { acc = (acc + make(i)) | 0; }
            acc;
            """, JitMode.Eager);
        outcome.Activity.CompiledCalls.Should().BePositive();
        JitFrameStack.Current!.Depth.Should().Be(0);
        return new WeakReference<JsObject>(outcome.Vm.Realm.GlobalObject.Get("P").AsObject);
    }
}
