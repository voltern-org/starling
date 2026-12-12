// SPDX-License-Identifier: Apache-2.0

using System.Runtime.ExceptionServices;
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Jit;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Jit;

/// <summary>
/// Differential tests for calls between script functions. Each script runs
/// with the interpreter only and with <see cref="JitMode.Eager"/>, and both
/// runs must leave the same string in the global <c>result</c>. Throwing cases
/// record the error name, message and <c>e.stack</c> in that string, so the
/// stack trace must also be identical in both modes.
/// </summary>
[TestClass]
public class FunctionJitTests
{
    private const int OneMegabyte = 1024 * 1024;

    // Collects values from a hot loop as distinct keys with their counts, so a
    // loop of thousands of calls produces a short, exact result. -0 is kept
    // apart from 0.
    private const string Tally = """
        var seen = Object.create(null), order = [];
        function note(v) {
          var k = typeof v === 'number' && v === 0 && 1 / v < 0 ? '-0' : typeof v + ':' + String(v);
          if (seen[k] === undefined) { seen[k] = 0; order.push(k); }
          seen[k]++;
        }
        function tally() { var out = []; for (var t = 0; t < order.length; t++) { out.push(order[t] + '=' + seen[order[t]]); } return out.join(';'); }

        """;

    private static string Run(string source, JitMode mode)
    {
        var chunk = JsCompiler.Compile(new JsParser(source).ParseProgram());
        var vm = new JsVm(new JsRuntime()) { JitMode = mode };
        try
        {
            vm.Run(chunk);
            return JsValue.ToStringValue(vm.Realm.GlobalObject.Get("result"));
        }
        catch (JsThrow ex)
        {
            var value = ex.Value;
            var described = value.IsObject
                ? JsValue.ToStringValue(value.AsObject.Get("name")) + ": " + JsValue.ToStringValue(value.AsObject.Get("message"))
                : JsValue.ToStringValue(value);
            return "uncaught " + described + " at " + ex.Location;
        }
    }

    /// <summary>Runs <paramref name="source"/> in both modes, on a thread with
    /// <paramref name="stackBytes"/> of stack when it is not zero, and returns
    /// the shared result.</summary>
    private static string AssertSameUnderJit(string source, int stackBytes = 0)
    {
        var interpreted = OnThread(stackBytes, () => Run(source, JitMode.Off));
        var compiled = OnThread(stackBytes, () => Run(source, JitMode.Eager));
        compiled.Should().Be(interpreted);
        return compiled;
    }

    private static T OnThread<T>(int stackBytes, Func<T> body)
    {
        if (stackBytes == 0)
        {
            return body();
        }

        T result = default!;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = body();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }, stackBytes);
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }

    // ---- Argument counts and the this value ----------------------------------

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    public void Argument_count_survives_variable_arity_and_observable_length_changes()
    {
        AssertSameUnderJit("""
            'use strict';
            function count(a, b) { return arguments.length; }
            function change() { var before = arguments.length; arguments.length = 9; return before + ':' + arguments.length; }
            function indirect() { eval('arguments.length = 7'); return arguments.length; }
            function captured() { (() => { arguments.length = 8; })(); return arguments.length; }
            var result = [count(), count(1), count(1,2,3,4,5), change(1,2), indirect(), captured()].join(',');
            """).Should().Be("0,1,5,2:9,7,8");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-argument-lists-runtime-semantics-argumentlistevaluation", "13.3.8.1 ArgumentListEvaluation")]
    public void Spread_method_calls_preserve_receiver_and_observe_replaced_iteration_once()
    {
        AssertSameUnderJit("""
            'use strict';
            var obj = { k: 3, f(a, b) { return this.k + a * 10 + b + arguments.length; } };
            var args = [1, 2], calls = 0, total = 0;
            function* other() { calls++; yield 4; yield 6; }
            for (var i = 0; i < 2000; i++) {
              if (i === 1998) args[Symbol.iterator] = other;
              total += obj.f(...args);
            }
            var result = total + ':' + calls;
            """).Should().Be("34068:2");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinarycallbindthis", "10.2.1.2 OrdinaryCallBindThis")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    public void Calls_with_zero_to_five_arguments_missing_and_extra_arguments_match()
    {
        var result = AssertSameUnderJit(Tally + """
            function a0() { return 'a0'; }
            function a1(x) { return x; }
            function a2(x, y) { return x + ':' + y; }
            function a3(x, y, z) { return x + ':' + y + ':' + z; }
            function a4(w, x, y, z) { return w * 1000 + x * 100 + y * 10 + z; }
            function a5(a, b, c, d, e) { return [a, b, c, d, e].map(String).join(','); }
            function count() { return arguments.length + ':' + arguments[arguments.length - 1]; }
            function defaults(x, y = x + 1) { return x + y; }
            function rest(x, ...more) { return x + '/' + more.length; }
            function run() {
              for (var i = 0; i < 2000; i++) {
                var k = i & 3;
                note(a0());
                note(a0(i, i));
                note(a1(k));
                note(a1());
                note(a2(k));
                note(a2(k, k, k));
                note(a3(k, 1));
                note(a4(k, 1, 2, 3));
                note(a4(k));
                note(a5(k, 1, 2, 3, 4));
                note(a5(k, 1));
                note(a5(k, 1, 2, 3, 4, 5, 6));
                note(count(k, 1, 2));
                note(count());
                note(defaults(k));
                note(rest(k, 1, 2, 3));
              }
            }
            run();
            var result = tally();
            """);
        result.Should().Contain("string:a0=4000;");
        result.Should().Contain("string:3:1:undefined=500;");
        result.Should().Contain("string:3,1,undefined,undefined,undefined=500;");
        result.Should().Contain("number:NaN=2000;");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinarycallbindthis", "10.2.1.2 OrdinaryCallBindThis")]
    public void Sloppy_and_strict_this_with_primitive_and_nullish_receivers_match()
    {
        var result = AssertSameUnderJit(Tally + """
            function sloppy() { return typeof this + ':' + (this === globalThis) + ':' + (this instanceof Object); }
            function strict() { 'use strict'; return typeof this + ':' + String(this); }
            Number.prototype.sloppyM = sloppy;
            Number.prototype.strictM = strict;
            String.prototype.sloppyM = sloppy;
            String.prototype.strictM = strict;
            var receivers = [undefined, null, 5, 'str', true, Symbol.iterator, 7n, {}];
            function run() {
              for (var i = 0; i < 2000; i++) {
                var r = receivers[i & 7];
                note('plain ' + sloppy() + ' ' + strict());
                note('call ' + sloppy.call(r) + ' ' + strict.call(r));
                note('apply ' + sloppy.apply(r, []) + ' ' + strict.apply(r));
                note('method ' + (i & 1 ? (5).sloppyM() + (5).strictM() : 's'.sloppyM() + 's'.strictM()));
                var o = { sloppy: sloppy, strict: strict };
                note('object ' + o.sloppy() + ' ' + o.strict());
                var detached = o.strict;
                note('detached ' + detached());
              }
            }
            run();
            var result = tally();
            """);
        result.Should().Contain("string:plain object:true:true undefined:undefined=2000;");
        result.Should().Contain("string:call object:true:true object:null=250;");
        result.Should().Contain("string:call object:false:true number:5=250;");
        result.Should().Contain("string:call object:false:true bigint:7=250;");
    }

    // ---- Call forms --------------------------------------------------------

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function.prototype.call", "20.2.3.3 Function.prototype.call")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function.prototype.apply", "20.2.3.1 Function.prototype.apply")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-bound-function-exotic-objects", "10.4.1 Bound Function Exotic Objects")]
    public void Call_apply_natives_bound_functions_closures_methods_and_getters_match()
    {
        var result = AssertSameUnderJit(Tally + """
            function add(a, b) { return a + b; }
            var call = Function.prototype.call;
            var bound = add.bind(null, 10);
            var boundTwice = bound.bind(null, 5);
            var boundThis = function () { return this.base; }.bind({ base: 'bound' });
            function counter() {
              var n = 0;
              return { inc: function (k) { n += k; return n; }, set: function (v) { n = v; }, read: function () { return n; } };
            }
            var c = counter();
            var shared = 0;
            function bumpShared() { shared++; return shared; }
            var obj = {
              base: 3,
              scale: function (x) { return this.base * x; },
              get twice() { return add(this.base, this.base); },
              set base2(v) { this.base = add(v, 0); },
            };
            class Point {
              constructor(x) { this.x = x; }
              get doubled() { return add(this.x, this.x); }
              plus(o) { return new Point(add(this.x, o.x)); }
              static of(x) { return new Point(x); }
            }
            function run() {
              var local = 0;
              var inner = function (d) { local += d; return local; };
              for (var i = 0; i < 2000; i++) {
                var k = i & 3;
                note('call ' + add.call(null, k, 1));
                note('apply ' + add.apply(null, [k, 2]));
                note('callcall ' + call.call(add, null, k, 3));
                note('native ' + Math.max(k, 2) + Math.max.call(null, k, 1) + Math.min.apply(Math, [k, 1]));
                note('bound ' + bound(k) + ' ' + boundTwice() + ' ' + boundThis());
                note('closure ' + (c.inc(1) - i));
                note('inner ' + (inner(1) - i));
                bumpShared();
                note('method ' + obj.scale(k));
                note('getter ' + obj.twice);
                obj.base2 = k;
                note('class ' + Point.of(k).plus(new Point(1)).doubled);
                note('map ' + [k, 1].map(add).join());
              }
              c.set(-1);
              return local;
            }
            var local = run();
            var result = tally() + '|' + c.read() + '|' + shared + '|' + local;
            """);
        result.Should().EndWith("|-1|2000|2000");
        result.Should().Contain("string:callcall 3=500;");
        result.Should().Contain("string:bound 10 15 bound=500;");
    }

    // ---- Callees that change what the caller uses (R5) ---------------------

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-global-environment-records", "9.1.1.4 Global Environment Records")]
    public void Callee_that_redefines_globals_or_its_own_binding_mid_loop_matches()
    {
        var result = AssertSameUnderJit(Tally + """
            var g = 1;
            globalThis.h = 'h';
            function mutate(i) {
              if (i === 300) g = 'str';
              if (i === 600) globalThis.g = 2.5;
              if (i === 900) delete globalThis.h;
              if (i === 1200) globalThis.h = 'back';
              if (i === 1500) Object.defineProperty(globalThis, 'h', { get: function () { return 'getter' + i; }, configurable: true });
              return i;
            }
            var callee = function (x) { return x + 1; };
            function swapCallee(i) {
              if (i === 700) callee = function (x) { return x * 2; };
              if (i === 1400) callee = 42;
            }
            function self(x) {
              if (x === 800) self = function (y) { return -y; };
              return x;
            }
            var proto = { m: function () { return 'm1'; } };
            var inst = Object.create(proto);
            function patchProto(i) {
              if (i === 1000) proto.m = function () { return 'm2'; };
              if (i === 1700) inst.m = function () { return 'own'; };
            }
            function inFunction() {
              var sum = 0, errors = 0;
              for (var i = 0; i < 2000; i++) {
                mutate(i);
                note('g ' + typeof g + ' ' + (typeof h === 'undefined' ? 'missing' : h.slice(0, 6)));
                try { sum += callee(i); } catch (e) { errors++; note(e.name + ' ' + e.message); }
                swapCallee(i);
                sum += self(i);
                patchProto(i);
                note(inst.m());
              }
              return sum + ':' + errors;
            }
            var first = inFunction();
            g = 1; globalThis.h = 'h'; callee = function (x) { return x + 1; };
            var globalSum = 0;
            for (var i = 0; i < 2000; i++) { mutate(i); globalSum += typeof g === 'number' ? g : 0; note('global ' + typeof g); try { globalSum += callee(i); } catch (e) { note(e.name); } swapCallee(i); }
            var result = tally() + '|' + first + '|' + globalSum;
            """);
        result.Should().Contain("string:m1=1000;").And.Contain("string:m2=700;").And.Contain("string:own=300;");
        result.Should().Contain("string:g number missing=300;");
        result.Should().Contain("string:TypeError not a function: 42 (callee hint: 'callee') (at 38:18)=599;");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-global-environment-records-getbindingvalue-n-s", "9.1.1.4.6 GetBindingValue ( N, S )")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-createdatapropertyorthrow", "7.3.6 CreateDataPropertyOrThrow")]
    public void Compiled_callees_read_globals_replaced_by_getters_and_build_literals_like_the_interpreter()
    {
        var result = AssertSameUnderJit(Tally + """
            globalThis.g = 1;
            const c = 10;
            let l = 0;
            function readGlobals() { return g + c + l; }
            function typeofMissing() { return typeof notDeclaredAnywhere; }
            function callGlobal() { return nf(); }
            function readLater() { return later; }
            function make(i) { return { x: i, y: c, z: [i, , l] }; }
            var early = [];
            for (var e = 0; e < 3; e++) { try { early.push(readLater()); } catch (err) { early.push(err.name); } }
            let later = 'ok';
            globalThis.nf = 3;
            function run() {
              for (var i = 0; i < 2000; i++) {
                if (i === 300) { Object.defineProperty(globalThis, 'g', { get: function () { return 'getter'; }, configurable: true }); }
                if (i === 600) { Object.defineProperty(globalThis, 'g', { value: 'data', writable: true, configurable: true }); }
                if (i === 900) { delete globalThis.g; }
                if (i === 1200) { globalThis.g = 5; }
                if (i === 1300) { l = 'L'; }
                if (i === 1400) { Object.defineProperty(Object.prototype, 'y', { set: function (v) { throw new Error('setter ran'); }, configurable: true }); }
                if (i === 1500) { Object.freeze(Object.prototype); }
                if (i === 1600) { globalThis.nf = function () { return 'called'; }; }
                try { note(readGlobals()); } catch (err) { note(err.name + ' ' + err.message); }
                note(typeofMissing() + readLater());
                try { note(callGlobal()); } catch (err) { note(err.name + ' ' + err.message); }
                var m = make(i);
                note(Object.keys(m).join('') + m.y + m.z.length + (1 in m.z) + m.z[2]);
              }
            }
            run();
            var result = early.join(',') + '|' + tally();
            """);
        result.Should().StartWith("ReferenceError,ReferenceError,ReferenceError|number:11=300;string:undefinedok=2000;");
        result.Should().Contain(";string:xyz103false0=1300;string:getter100=300;string:data100=300;");
        result.Should().Contain("=300;number:15=100;string:15L=700;string:xyz103falseL=700;string:called=400");
    }

    // ---- Numbers inside a called function (R8) -----------------------------

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-toint32", "7.1.6 ToInt32")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-touint32", "7.1.7 ToUint32")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-numeric-types-number-multiply", "6.1.6.1.4 Number::multiply")]
    public void Numeric_edge_cases_inside_a_called_function_match()
    {
        var result = AssertSameUnderJit("""
            function show(v) { return v === 0 && 1 / v < 0 ? '-0' : String(v); }
            function ops(x, y) {
              return [x | 0, x >>> 0, x >> 1, x << 1, x ^ y, x & y, ~x, x + y, x - y, x * y, x / y, x % y, -x, x * 0, Math.round(x)]
                .map(show).join(',');
            }
            function mix(x, k) { var s = 0x9e3779b9 * k | 0; return 255 & ((x >>> 3) ^ (s ^ (x << 4))); }
            function negZero(x) { return show(-x) + show(x * -1) + show(0 * -x) + show(x % 1) + show(Math.min(0, -0)); }
            function overflow(x) { var a = x + 1, b = x * 2, c = x - 1; return show(a) + ',' + show(b) + ',' + show(c) + ',' + show(a | 0) + ',' + show(b | 0); }
            var vals = [0, -0, 1, -1, 0.5, -0.5, 2147483647, 2147483648, -2147483648, -2147483649, 4294967295, 4294967296, 4294967297,
              2 ** 31, 2 ** 32, 2 ** 32 + 5, 2 ** 53, 2 ** 53 - 1, 2 ** 53 + 2, -(2 ** 53), 2 ** 63, -(2 ** 63), 2 ** 64, 2 ** 64 + 2 ** 12,
              1e21, -1e21, 1.5e300, NaN, Infinity, -Infinity, 0x9e3779b9, 0x9e3779b9 * 7];
            var lines = [];
            for (var round = 0; round < 40; round++) {
              for (var i = 0; i < vals.length; i++) {
                var line = ops(vals[i], vals[(i + round) % vals.length]) + '|' + negZero(vals[i]) + '|' + overflow(vals[i]) + '|' + mix(i * round, round & 7);
                if (round < 2 || round === 39) { lines.push(line); }
              }
            }
            var acc = 0;
            for (var j = 0; j < 20000; j++) { acc = (acc + mix(j, j & 7)) | 0; }
            var wide = [2 ** 31, 2 ** 32 + 5, 2 ** 53 - 1, 2 ** 63, -(2 ** 63), 2 ** 64 + 2 ** 12, NaN, Infinity, -Infinity, -0].map(function (v) { return show(v | 0) + '/' + show(v >>> 0); });
            var result = lines.join('\n') + '|' + acc + '|' + wide.join(',');
            """);
        result.Should().EndWith("|-2147483648/2147483648,5/5,-1/4294967295,0/0,0/0,4096/4096,0/0,0/0,0/0,0/0");
    }

    // ---- Recursion depth and tail calls ------------------------------------

    [TestMethod]
    [DataRow(0, DisplayName = "default thread")]
    [DataRow(OneMegabyte, DisplayName = "1 MB thread")]
    public void Recursion_9990_deep_returns(int stackBytes)
    {
        AssertSameUnderJit("""
            function depth(n) { return n === 0 ? 0 : 1 + depth(n - 1); }
            for (var w = 0; w < 50; w++) { depth(20); }
            var result = depth(9990);
            """, stackBytes).Should().Be("9990");
    }

    [TestMethod]
    [DataRow(0, DisplayName = "default thread")]
    [DataRow(OneMegabyte, DisplayName = "1 MB thread")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-execution-contexts", "9.4 Execution Contexts")]
    public void Recursion_10010_deep_throws_a_RangeError_that_script_catches(int stackBytes)
    {
        AssertSameUnderJit("""
            function depth(n) { return n === 0 ? 0 : 1 + depth(n - 1); }
            for (var w = 0; w < 50; w++) { depth(20); }
            var result;
            try { result = 'returned ' + depth(10010); } catch (e) { result = (e instanceof RangeError) + ' ' + e.name + ': ' + e.message; }
            result += ' | after ' + depth(9990);
            """, stackBytes).Should().Be("true RangeError: Maximum call stack size exceeded | after 9990");
    }

    [TestMethod]
    [DataRow(0, DisplayName = "default thread")]
    [DataRow(OneMegabyte, DisplayName = "1 MB thread")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-tail-position-calls", "15.10 Tail Position Calls")]
    public void Strict_tail_recursion_200000_deep_returns(int stackBytes)
    {
        AssertSameUnderJit("""
            'use strict';
            function loop(n, acc) { if (n === 0) { return acc; } return loop(n - 1, acc + 2); }
            function even(n) { return n === 0 ? 'even' : odd(n - 1); }
            function odd(n) { return n === 0 ? 'odd' : even(n - 1); }
            var result = loop(200000, 0) + ' ' + even(200001);
            """, stackBytes).Should().Be("400000 odd");
    }

    [TestMethod]
    [DataRow(0, DisplayName = "default thread")]
    [DataRow(OneMegabyte, DisplayName = "1 MB thread")]
    public void Mutual_recursion_9990_deep_through_a_function_with_try_catch_returns(int stackBytes)
    {
        AssertSameUnderJit("""
            function guarded(n) {
              if (n === 0) { return 0; }
              try { return 1 + plain(n - 1); } catch (e) { throw e; }
            }
            function plain(n) { return n === 0 ? 0 : 1 + guarded(n - 1); }
            for (var w = 0; w < 50; w++) { guarded(20); }
            var deep = guarded(9990);
            var tooDeep;
            try { tooDeep = guarded(10010); } catch (e) { tooDeep = e.name; }
            function catchesAt(n) {
              if (n === 0) { return 'bottom'; }
              try { return mutual(n - 1); } catch (e) { return e.name + ' caught'; }
            }
            function mutual(n) { return n === 0 ? 'bottom' : catchesAt(n - 1); }
            var result = deep + ' ' + tooDeep + ' ' + catchesAt(10010);
            """, stackBytes).Should().Be("9990 RangeError RangeError caught");
    }

    // ---- Throws and stack traces (R1, R2) ----------------------------------

    [TestMethod]
    public void Thrown_TypeError_stack_lists_g_f_and_the_script_with_line_and_column()
    {
        var result = AssertSameUnderJit("""
            function g(x) {
              return x.missing.prop;
            }
            function f(x) {
              return g(x) + 1;
            }
            var ok = 0;
            for (var i = 0; i < 2000; i++) { ok += f({ missing: { prop: i } }); }
            var result;
            try {
              f({});
            } catch (e) {
              result = ok + '\n' + e.name + '\n' + e.message + '\n' + e.stack;
            }
            function makes() { return new Error('made'); }
            function viaMaker() { return makes(); }
            result += '\n--\n' + viaMaker().stack;
            """);
        var lines = result.Split('\n');
        lines[1].Should().Be("TypeError");
        lines.Should().Contain(line => line.TrimStart().StartsWith("at g (", StringComparison.Ordinal) && line.EndsWith(":2:10)", StringComparison.Ordinal));
        lines.Should().Contain(line => line.TrimStart().StartsWith("at f (", StringComparison.Ordinal) && line.EndsWith(":5:10)", StringComparison.Ordinal));
        lines.Should().Contain("    at <anonymous> (<script>:11:3)");
    }

    [TestMethod]
    public void Twenty_thousand_throws_through_nested_calls_are_caught_and_leave_the_depth_intact()
    {
        var result = AssertSameUnderJit("""
            function thrower(i) { if (i % 3 === 0) { throw new TypeError('t' + i); } if (i % 3 === 1) { null.x; } throw i; }
            function mid(i) { return thrower(i) + 1; }
            function outer(i) { return mid(i) * 2; }
            var caught = 0, names = Object.create(null), last = '';
            for (var i = 0; i < 20000; i++) {
              try { outer(i); } catch (e) {
                caught++;
                var name = typeof e === 'number' ? 'number' : e.name;
                names[name] = (names[name] || 0) + 1;
                if (i >= 19997) { last += (typeof e === 'number' ? e : e.message + '\n' + e.stack) + '\n'; }
              }
            }
            function depth(n) { return n === 0 ? 0 : 1 + depth(n - 1); }
            var result = caught + ' ' + JSON.stringify(names) + ' ' + depth(9990) + '\n' + last;
            """);
        result.Should().StartWith("20000 {\"TypeError\":13334,\"number\":6666} 9990\n");
    }

    [TestMethod]
    public void Throws_caught_around_a_native_forEach_callback_match()
    {
        var result = AssertSameUnderJit("""
            function thrower(i) { throw new RangeError('r' + i); }
            function mid(i) { return thrower(i); }
            var caught = 0, lastStack = '';
            for (var i = 0; i < 20000; i++) {
              try { [i].forEach(mid); } catch (e) { caught++; if (i === 19999) { lastStack = e.stack; } }
            }
            var inside = 0;
            [1, 2, 3, 4, 5, 6, 7, 8].forEach(function (v) {
              for (var j = 0; j < 500; j++) { try { mid(v); } catch (e) { inside++; } }
            });
            var once;
            try { [1, 2, 3].forEach(function (v) { if (v === 2) { mid(v); } }); } catch (e) { once = e.name + ': ' + e.message + '\n' + e.stack; }
            function depth(n) { return n === 0 ? 0 : 1 + depth(n - 1); }
            var result = caught + ' ' + inside + ' ' + depth(9990) + '\n' + lastStack + '\n' + once;
            """);
        result.Should().StartWith("20000 4000 9990\n");
        result.Should().Contain("RangeError: r2");
    }

    // ---- Cancellation (R11) -------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public void Abort_token_stops_a_long_recursive_computation()
    {
        string[] sources =
        [
            "function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); } var result = fib(40);",
            "'use strict'; function spin(n) { return n < 0 ? n : spin(n + 1); } var result = spin(0);",
        ];
        foreach (var source in sources)
        {
            foreach (var mode in new[] { JitMode.Off, JitMode.Eager })
            {
                using var abort = new CancellationTokenSource();
                var chunk = JsCompiler.Compile(new JsParser(source).ParseProgram());
                var vm = new JsVm(new JsRuntime { AbortToken = abort.Token }) { JitMode = mode };
                abort.CancelAfter(TimeSpan.FromMilliseconds(100));

                var run = () => vm.Run(chunk);

                run.Should().Throw<OperationCanceledException>($"{mode} must stop {source}");
            }
        }
    }

    // ---- Function kinds (R7) -----------------------------------------------

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ecmascript-function-objects-call-thisargument-argumentslist", "10.2.1 [[Call]] ( thisArgument, argumentsList )")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-generator-objects", "27.5 Generator Objects")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-async-function-objects", "27.7 AsyncFunction Objects")]
    public void Class_constructors_generators_and_async_functions_called_from_a_hot_loop_match()
    {
        var result = AssertSameUnderJit(Tally + """
            class K { constructor(v) { this.v = v; } }
            class D extends K { constructor(v) { super(v * 2); } }
            function* gen(n) { for (var j = 0; j < n; j++) { yield j * n; } return 'done' + n; }
            async function twice(x) { return x * 2; }
            async function awaits(x) { var y = await twice(x); return y + 1; }
            async function rejects(x) { await null; throw new TypeError('no ' + x); }
            var asyncSum = 0, rejected = 0, settled = 0;
            for (var i = 0; i < 2000; i++) {
              var k = i & 3;
              try { K(k); note('called'); } catch (e) { note(e.name + ': ' + e.message); }
              try { D.call({}, k); note('called'); } catch (e) { note(e.name + ': ' + e.message); }
              note(new D(k).v);
              var g = gen(k);
              var parts = [];
              for (var step = g.next(); !step.done; step = g.next()) { parts.push(step.value); }
              note(parts.join() + '/' + g.next().done);
              note([...gen(2)].length);
              awaits(k).then(function (v) { asyncSum += v; settle(); });
              rejects(k).catch(function (e) { rejected++; settle(); });
            }
            // The run drains every job before the test reads the result.
            var result = 'pending';
            function settle() { settled++; result = tally() + '|' + asyncSum + '|' + rejected + '|' + settled; }
            """);
        result.Should().EndWith("|8000|2000|4000");
        result.Should().Contain("TypeError: ");
    }

    // ---- Constructs, closures and try statements ---------------------------

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinaryset", "10.1.9 [[Set]]")]
    public void Constructor_field_stores_observe_new_inherited_setters_and_keep_argument_identity()
    {
        AssertSameUnderJit("""
            class Pair { constructor(a, b) { this.a = a; this.b = b; } }
            function make(a, b) { return new Pair(a, b); }
            var marker = {}, first = make(marker, 2), second = make(3, marker);
            var seen = [];
            Object.defineProperty(Pair.prototype, 'b', {
              set(v) { seen.push(this.a, v); this.c = v; }
            });
            var third = make(5, 7);
            var result = [first.a === marker, second.b === marker, first.b, third.c,
                          Object.hasOwn(third, 'b'), seen.join(':')].join(',');
            """).Should().Be("true,true,2,7,false,5:7");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ecmascript-function-objects-construct-argumentslist", "10.2.2 [[Construct]] ( argumentsList, newTarget )")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-super-keyword-runtime-semantics-evaluation", "13.3.7.1 Runtime Semantics: Evaluation")]
    public void Constructs_of_functions_base_and_derived_classes_match()
    {
        var result = AssertSameUnderJit(Tally + """
            class A { constructor(x) { this.x = x; } }
            class B extends A { constructor(x, y) { super(x); this.y = y; } }
            class C extends A { }
            class D extends B { z = 5; #p = 3; constructor(a) { super(a, a + 1); this.w = this.#p + this.z; } }
            function F(a, b) { this.a = a; this.b = b; this.nt = new.target === F; }
            function G() { return { g: 1 }; }
            function H() { this.h = 1; return 5; }
            class R extends A { constructor() { return { r: 1 }; } }
            class Bad extends A { constructor() { return 5; } }
            class NoSuper extends A { constructor() { } }
            class Twice extends A { constructor() { super(1); super(2); } }
            class Early extends A { constructor() { this.q = 1; super(1); } }
            class NT { constructor() { this.t = new.target === NT; } }
            class NT2 extends NT { }
            function run() {
              for (var i = 0; i < 2000; i++) {
                var k = i & 3, b = new B(k, 2), d = new D(k), f = new F(k, 'q');
                note('b ' + (b.x + b.y) + ' ' + (Object.getPrototypeOf(b) === B.prototype) + ' ' + (b instanceof A));
                note('c ' + new C(k).x + ' d ' + d.w + ':' + d.x + ':' + d.y + ' f ' + f.a + f.b + f.nt);
                note('g ' + new G().g + ' h ' + new H().h + ' r ' + new R().r + ' nt ' + new NT().t + new NT2().t);
                try { new Bad(); } catch (e) { note(e.name + ': ' + e.message); }
                try { new NoSuper(); } catch (e) { note(e.name + ': ' + e.message); }
                try { new Twice(); } catch (e) { note(e.name + ': ' + e.message); }
                try { new Early(); } catch (e) { note(e.name + ': ' + e.message); }
                try { new k(); } catch (e) { note(e.name); }
                try { new b.constructor.prototype.constructor.apply(); } catch (e) { note(e.name); }
              }
            }
            run();
            var result = tally();
            """);
        result.Should().Contain("string:b 2 true true=500;");
        result.Should().Contain("string:g 1 h 1 r 1 nt truefalse=2000;");
        result.Should().Contain("string:ReferenceError: Super constructor may only be called once=2000;");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5 InstantiateOrdinaryFunctionExpression")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arrow-function-definitions-runtime-semantics-evaluation", "15.3.4 Runtime Semantics: InstantiateArrowFunctionExpression")]
    public void Closures_created_by_compiled_functions_share_their_bindings()
    {
        var result = AssertSameUnderJit(Tally + """
            function makeCounter(step) { var n = 0; return function () { n += step; return n; }; }
            function adders(k) { var fs = []; for (let i = 0; i < 3; i++) { fs.push(() => i + k); } return fs.map(f => f()).join(''); }
            function thisArrow() { return (() => this && this.v)(); }
            function ntArrow() { return (() => new.target === ntArrow)(); }
            function named(x) { return function self(y) { return y > 0 ? self(y - 1) + x : 0; }(3); }
            function capParam(a, b) { var g = function () { a++; return a + b; }; g(); return g() + ':' + a; }
            function tdz(x) { try { return (() => z)(); let z = x; } catch (e) { return e.name; } }
            function obj(x) { return { a: x, ['c' + x]: 1, get g() { return x; } }; }
            function arr(x) { return [x, x + 1, ...[x + 2]].join('-'); }
            var c3 = makeCounter(3), last = 0;
            for (var i = 0; i < 2000; i++) {
              var k = i & 3, o = obj(k);
              last = c3();
              note(makeCounter(k)() + ' ' + adders(k) + ' ' + thisArrow.call({ v: k }) + ' ' + ntArrow() + ' ' + (new ntArrow() instanceof ntArrow));
              note(named(k) + ' ' + capParam(k, 1) + ' ' + tdz(k) + ' ' + (o.a + o['c' + k] + o.g) + ' ' + arr(k));
            }
            var result = tally() + '|' + last;
            """);
        result.Should().EndWith("|6000");
        result.Should().Contain("string:3 345 3 false true=500;");
        result.Should().Contain("string:6 5:4 ReferenceError 5 2-3-4=500;");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5 InstantiateOrdinaryFunctionExpression")]
    public void Named_function_expression_name_captured_by_an_arrow_matches()
    {
        AssertSameUnderJit("""
            var same = 0, errors = '';
            for (var i = 0; i < 50; i++) {
              var ref = function self() { (() => { try { self = 1; } catch (e) { errors = e.name; } })(); return self; };
              if (ref() === ref) { same++; }
            }
            var result = same + ':' + errors;
            """).Should().Be("50:");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-try-statement-runtime-semantics-evaluation", "14.15.3 Runtime Semantics: Evaluation")]
    public void Try_catch_finally_completions_and_stacks_match()
    {
        var result = AssertSameUnderJit(Tally + """
            var log = '';
            function a(x) { try { if (x & 1) throw x; return 'r' + x; } catch (e) { return 'c' + e; } finally { log += 'f'; } }
            function nest(x) { try { try { throw x; } finally { x = x + 1; } } catch (q) { return q + ':' + x; } }
            function over(x) { try { return x; } finally { if (x > 1) return 'override'; } }
            function inner(x) { if (x % 3 === 0) null.p; return x; }
            function viaCatch(x) { try { return inner(x); } catch (e) { return e.message + '|' + e.stack; } }
            function rethrow(x) { try { throw x; } catch (e) { throw e + 'b'; } finally { log += 'r'; } }
            function outer(x) { try { return rethrow(x); } catch (e) { return e; } }
            function loopBreak(x) { for (var i = 0; i < 3; i++) { try { if (i === x) break; continue; } finally { x++; } } return x; }
            function overflow(a) { var s = 0; try { s = a + 2147483600; if (a > 2) throw s; } catch (e) { s = e + 1; } finally { s += 1; } return s; }
            for (var i = 0; i < 2000; i++) {
              var k = i & 3;
              note(a(k) + ' ' + nest(k) + ' ' + over(k) + ' ' + outer(k) + ' ' + loopBreak(k) + ' ' + overflow(k));
              note(viaCatch(k));
            }
            var result = tally() + '|' + log.length;
            """);
        result.Should().EndWith("|4000");
        result.Should().Contain("at inner (<script>:");
        result.Should().Contain("string:c1 1:2 1 1b 4 2147483602=500;");
    }

    [TestMethod]
    [DataRow(0, DisplayName = "default thread")]
    [DataRow(OneMegabyte, DisplayName = "1 MB thread")]
    public void Recursive_constructs_and_finally_blocks_hit_the_same_limit(int stackBytes)
    {
        AssertSameUnderJit("""
            class Node1 { constructor(n) { this.next = n > 0 ? new Node1(n - 1) : null; } }
            function length(o) { var d = 0; while (o) { d++; o = o.next; } return d; }
            function guard(n) { try { return n === 0 ? 0 : guard(n - 1) + 1; } finally { } }
            function catcher(n) { try { return n === 0 ? 0 : catcher(n - 1) + 1; } catch (e) { return e.name; } }
            var r = [];
            for (var k = 0; k < 3; k++) { r.push(length(new Node1(k === 2 ? 9989 : 5)), guard(k === 2 ? 9990 : 5)); }
            try { new Node1(10010); r.push('none'); } catch (e) { r.push(e.name); }
            try { guard(10010); r.push('none'); } catch (e) { r.push(e.name); }
            r.push(String(catcher(10010)).slice(0, 10));
            var result = r.join(',');
            """, stackBytes).Should().Be("6,5,6,5,9990,9990,RangeError,RangeError,RangeError");
    }
}
