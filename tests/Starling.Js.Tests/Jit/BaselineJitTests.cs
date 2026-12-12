// SPDX-License-Identifier: Apache-2.0

using System.Text;
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Jit;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Jit;

/// <summary>
/// Runs each script with the interpreter only and with the baseline JIT
/// compiling every loop at its first back-edge, and requires the same result.
/// Scripts leave their result in the global <c>result</c>. Each eager run must
/// enter a compiled loop or call a compiled function at least once, or the
/// comparison would prove nothing.
/// </summary>
[TestClass]
public class BaselineJitTests
{
    private sealed record Outcome(string Result, int CompiledEntries);

    private static Outcome Run(string source, JitMode mode)
    {
        var chunk = JsCompiler.Compile(new JsParser(source).ParseProgram());
        var vm = new JsVm(new JsRuntime()) { JitMode = mode };
        var callsBefore = JsVm.FunctionJitCountersOnThread.CompiledCalls;
        string result;
        try
        {
            vm.Run(chunk);
            result = JsValue.ToStringValue(vm.Realm.GlobalObject.Get("result"));
        }
        catch (JsThrow ex)
        {
            result = "uncaught " + Describe(ex.Value) + " at " + ex.Location;
        }

        var compiledCalls = JsVm.FunctionJitCountersOnThread.CompiledCalls - callsBefore;
        return new Outcome(result, CompiledEntries(chunk) + compiledCalls);
    }

    private static string Describe(JsValue value)
        => value.IsObject
            ? JsValue.ToStringValue(value.AsObject.Get("name")) + ": " + JsValue.ToStringValue(value.AsObject.Get("message"))
            : JsValue.ToStringValue(value);

    private static int CompiledEntries(Chunk chunk)
    {
        var entries = 0;
        if (chunk.JitState is { } state)
        {
            foreach (var region in state.Regions)
            {
                entries += region.Entries;
            }
        }

        foreach (var constant in chunk.Constants)
        {
            if (constant is JsFunction function)
            {
                entries += CompiledEntries(function.Body);
            }
        }

        return entries;
    }

    private static string AssertSameUnderJit(string source)
    {
        var interpreted = Run(source, JitMode.Off);
        var compiled = Run(source, JitMode.Eager);
        compiled.Result.Should().Be(interpreted.Result);
        interpreted.CompiledEntries.Should().Be(0);
        compiled.CompiledEntries.Should().BePositive("the eager run must execute compiled code");
        return compiled.Result;
    }

    private static readonly string[] BinaryOperators =
        ["+", "-", "*", "/", "%", "**", "|", "&", "^", "<<", ">>", ">>>", "<", "<=", ">", ">=", "===", "!==", "==", "!="];

    private static readonly string[] UnaryOperators = ["-a", "+a", "~a", "!a", "a++", "a--", "++a", "--a"];

    /// <summary>Every binary and unary operator over Number edge values. A
    /// result of -0 prints as <c>-0</c>.</summary>
    private static string NumericEdgeCaseScript()
    {
        var body = new StringBuilder();
        body.AppendLine("var vals = [0, -0, 1, -1, 2.5, -2.5, 7, -7, 0.5, -0.5, NaN, Infinity, -Infinity, 2147483647, 2147483648, -2147483648, -2147483649, 4294967295, 4294967296, 1e21, -1e-7, 3, '3', true, null, undefined];");
        body.AppendLine("var out = '';");
        body.AppendLine("for (var i = 0; i < vals.length; i++) {");
        body.AppendLine("  for (var j = 0; j < vals.length; j++) {");
        body.AppendLine("    var a = vals[i], b = vals[j], r;");
        foreach (var op in BinaryOperators)
        {
            body.Append("    r = a ").Append(op).AppendLine(" b; out += (r === 0 && 1 / r < 0 ? '-0' : '' + r) + ',';");
        }

        body.AppendLine("  }");
        foreach (var op in UnaryOperators)
        {
            body.Append("  a = vals[i]; r = ").Append(op).AppendLine("; out += (r === 0 && 1 / r < 0 ? '-0' : '' + r) + '/' + a + ',';");
        }

        body.AppendLine("}");
        return body.ToString();
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-numeric-types-number-remainder", "6.1.6.1.6 Number::remainder")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-toint32", "7.1.6 ToInt32")]
    public void Numeric_edge_cases_match_in_global_code()
    {
        AssertSameUnderJit(NumericEdgeCaseScript() + "var result = out;");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-numeric-types-number-remainder", "6.1.6.1.6 Number::remainder")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-toint32", "7.1.6 ToInt32")]
    public void Numeric_edge_cases_match_in_function_code()
    {
        AssertSameUnderJit("var result = (function () {\n" + NumericEdgeCaseScript() + "return out; })();");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-postfix-increment-operator", "13.4.2 Postfix Increment Operator")]
    public void Increment_and_bit_operators_past_int32_range_match()
    {
        var result = AssertSameUnderJit("""
            var out = '';
            var x = 2147483645;
            for (var n = 0; n < 6; n++) { x++; out += x + ':' + (x | 0) + ':' + (x >>> 0) + ':' + (x << 1) + ':' + (x >> 31) + ','; }
            var y = -2147483646;
            for (var n = 0; n < 6; n++) { y--; out += y + ':' + (y | 0) + ':' + ~y + ':' + (y >>> 1) + ','; }
            var z = 9007199254740990;
            for (var n = 0; n < 6; n++) { z++; out += z + ','; }
            var w = -0;
            for (var n = 0; n < 2; n++) { out += (1 / w) + ':' + (1 / (w % 5)) + ':' + (1 / (-w)) + ','; w = -w; }
            var u = '5', v, t = true, nul = null;
            for (var n = 0; n < 3; n++) { u++; v++; t--; nul++; out += u + ':' + v + ':' + t + ':' + nul + ','; }
            function fn(m) { var k = 2147483647; for (var q = 0; q < m; q++) { k += 1; k |= 0; } return k; }
            out += fn(3);
            var result = out;
            """);
        result.Should().Contain("2147483648:-2147483648:2147483648:0:-1,");
        result.Should().EndWith("-2147483646");
    }

    [TestMethod]
    public void String_concatenation_in_a_loop_matches()
    {
        var result = AssertSameUnderJit("""
            var s = '';
            for (var i = 0; i < 3000; i++) { s += i % 10; if (i % 500 === 0) s += `<${i}>`; }
            var t = '';
            for (let j = 0; j < 100; j++) { t = j + t; }
            var result = s.length + '|' + s.slice(0, 40) + '|' + s.slice(-20) + '|' + t.slice(0, 30);
            """);
        result.Should().StartWith("3032|0<0>1234");
    }

    [TestMethod]
    public void Throw_in_a_compiled_loop_is_caught_in_the_same_function()
    {
        var result = AssertSameUnderJit("""
            function sameFunction() {
              var log = [];
              var items = [{ v: 1 }, { v: 2 }, null, { v: 4 }];
              var total = 0;
              for (var round = 0; round < 3; round++) {
                try {
                  for (var i = 0; i < 1000; i++) {
                    total += items[i % 4].v * (round + 1);
                  }
                } catch (e) {
                  log.push(e.constructor.name + '@' + i + ':' + total);
                }
              }
              var n = 0;
              var o = { get v() { if (++n === 30) throw new RangeError('getter ' + n); return n; } };
              var sum = 0;
              try { for (var k = 0; k < 100; k++) { sum = sum + (k * 2 + o.v); } } catch (e) { log.push(e.message + ':' + k + ':' + sum); }
              var sym = Symbol('s');
              try { for (var m = 0; m < 10; m++) { sum += m === 4 ? sym * 1 : m; } } catch (e) { log.push(e.constructor.name + ':' + m); }
              try { for (var p = 0; p < 10; p++) { if (p === 6) p in 5; } } catch (e) { log.push(e.constructor.name + ':' + p); }
              return log.join(';');
            }
            var result = sameFunction();
            """);
        result.Should().StartWith("TypeError@2:3;TypeError@2:9;TypeError@2:18;getter 30:29:");
    }

    [TestMethod]
    public void Throw_in_a_compiled_loop_is_caught_in_a_caller()
    {
        var result = AssertSameUnderJit("""
            function inner(limit) { var acc = 0; for (var i = 0; i < limit; i++) { acc += i; if (i === 50) missingGlobalName; } return acc; }
            function tdz() { var r = ''; for (var i = 0; i < 10; i++) { r += i; if (i === 5) r += late; } let late = 1; return r; }
            function strictStore() { 'use strict'; for (var i = 0; i < 10; i++) { if (i === 3) undeclaredStrict = i; } }
            function frozen() { 'use strict'; var o = Object.freeze({ a: 1 }); for (var i = 0; i < 10; i++) { if (i === 4) o.a = i; } }
            function caller(f, arg) { try { return 'returned ' + f(arg); } catch (e) { return e.constructor.name + ': ' + e.message; } }
            var result = [caller(inner, 100), caller(inner, 10), caller(tdz), caller(strictStore), caller(frozen)].join(' | ');
            """);
        result.Should().StartWith("ReferenceError: missingGlobalName is not defined | returned 45 | ReferenceError");
    }

    [TestMethod]
    public void Uncaught_throw_from_a_compiled_loop_reports_the_same_error_and_position()
    {
        var result = AssertSameUnderJit("""
            var data = [1, 2, 3, undefined];
            var total = 0;
            for (var i = 0; i < 100; i++) {
              total += data[i % 4].toFixed(0).length;
            }
            """);
        result.Should().StartWith("uncaught TypeError: Cannot read properties of undefined (reading 'toFixed') at (");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-global-environment-records-getbindingvalue-n-s", "9.1.1.4.6 GetBindingValue ( N, S )")]
    public void Reused_loop_reads_the_current_realms_property_then_a_shadowing_lexical()
    {
        // Skip the read before the first back-edge so the interpreter cannot refresh it.
        var chunk = JsCompiler.Compile(new JsParser("""
            var result = 0;
            for (var i = 0; i < 10; i++) {
                if (i > 0) { result += x; }
            }
            """).ParseProgram());
        var first = new JsVm(new JsRuntime()) { JitMode = JitMode.Eager };
        var second = new JsVm(new JsRuntime()) { JitMode = JitMode.Eager };
        first.Run(JsCompiler.Compile(new JsParser("globalThis.x = 1;").ParseProgram()));
        second.Run(JsCompiler.Compile(new JsParser("globalThis.x = 2;").ParseProgram()));

        first.Run(chunk);
        first.Realm.GlobalObject.Get("result").AsNumber.Should().Be(9);
        second.Run(chunk);
        second.Realm.GlobalObject.Get("result").AsNumber.Should().Be(18);

        second.Run(JsCompiler.Compile(new JsParser("let x = 3;").ParseProgram()));
        second.Run(chunk);
        second.Realm.GlobalObject.Get("result").AsNumber.Should().Be(27);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-global-environment-records", "9.1.1.4 Global Environment Records")]
    public void Globals_deleted_redefined_or_backed_by_getters_mid_loop_match()
    {
        var result = AssertSameUnderJit("""
            var log = [];
            globalThis.g = 1;
            for (var i = 0; i < 120; i++) {
              if (i === 30) delete globalThis.g;
              if (i === 60) globalThis.g = 'back';
              if (i === 90) Object.defineProperty(globalThis, 'g', { get: function () { return 'getter' + i; }, configurable: true });
              log.push(typeof g === 'undefined' ? 'missing' : g);
            }
            var reads = 0;
            Object.defineProperty(globalThis, 'counter', { get: function () { reads++; return reads; }, configurable: true });
            var acc = 0;
            for (var j = 0; j < 50; j++) { acc += counter; }
            let lex = 0;
            const fixed = 1;
            for (var k = 0; k < 20; k++) { lex += k * fixed; }
            var constError = '';
            try { for (var m = 0; m < 5; m++) { if (m === 2) fixed = m; } } catch (e) { constError = e.constructor.name + m; }
            var missing = '';
            globalThis.temp = 1;
            try { for (var n = 0; n < 10; n++) { if (n === 7) delete globalThis.temp; missing += temp; } } catch (e) { missing += e.constructor.name + n; }
            const notCallable = 3;
            var hint = notCallable;
            try { for (var q = 0; q < 5; q++) { hint = acc - acc; if (q === 3) { notCallable(); } } } catch (e) { hint = e.message; }
            var result = log.join(',') + '|' + acc + '|' + reads + '|' + lex + '|' + constError + '|' + missing + '|' + hint;
            """);
        result.Should().Contain("|1275|50|190|TypeError2|1111111ReferenceError7|");
        result.Should().Contain("hint: 'notCallable'");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaluatecall", "13.3.6.2 EvaluateCall")]
    public void Numeric_calls_recheck_the_callee_and_globals_after_script_runs()
    {
        var result = Run("""
            var factor = 2, reads = 0;
            function f(n) { return n + factor; }
            var control = { get tick() {
              reads++;
              if (reads === 1101) factor = 3;
              if (reads === 1201) f = function(n) { return n - 1; };
            }};
            var result = (function(c) {
              var sum = 0;
              for (var i = 0; i < 1300; i++) {
                c.tick;
                sum = f(sum);
              }
              return sum;
            })(control) + ':' + reads;
            """, JitMode.Tiered);
        result.Result.Should().Be("2400:1300");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaluatecall", "13.3.6.2 EvaluateCall")]
    [DataRow("", "12011:7208:0:true:true")]
    [DataRow("v.x = { valueOf() { hits++; return 7; } };", "12011:7216:1:true:true")]
    [DataRow("Object.defineProperty(v, 'y', { get() { hits++; return 9; } });", "12019:7208:1:true:true")]
    [DataRow("Pair.prototype.merge = function(o) { return o; };", "6:10:0:true:true")]
    [DataRow("Object.defineProperty(Pair.prototype, 'y', { set(n) { hits++; }, get() { return 8; } });", "12009:8:2:true:true")]
    public void Nested_construction_preserves_field_order_identity_and_side_effects(string change, string expected)
    {
        var result = Run($$"""
            var result = (function() {
              class Pair {
                constructor(x, y) { this.x = x; this.y = y; }
                scale(k) { return new Pair(this.x * k, this.y * k); }
                merge(o) { return new Pair(this.x + o.y, this.y + o.x); }
              }
              var p = new Pair(1, 2), v = new Pair(3, 5), hits = 0, previous;
              function change() { {{change}} }
              for (var i = 0; i <= 1200; i++) {
                if (i === 1200) change();
                previous = p;
                p = p.merge(v.scale(2));
              }
              return [p.x, p.y, hits, p !== previous, p instanceof Pair].join(':');
            })();
            """, JitMode.Tiered);
        result.Result.Should().Be(expected);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaluatecall", "13.3.6.2 EvaluateCall")]
    public void Loop_carried_instances_preserve_aliases_and_recheck_methods_on_reentry()
    {
        const string source = """
            var result = (function() {
              class Pair {
                constructor(a, b) { this.a = a; this.b = b; }
                scale(k) { return new Pair(this.a * k, this.b * k); }
                step(o) { return new Pair(this.b + o.a, this.a - o.b); }
                score(o) { return this.b * o.a - this.a * o.b; }
              }
              function run(p, v, n) {
                var sum = 0, counter = 2147482646;
                for (var i = 0; i < n; i++) {
                  p = p.step(v.scale(i));
                  counter++;
                  sum += p.score(v);
                }
                return [p.a, p.b, sum, counter, p === v, p instanceof Pair].join(':');
              }
              var v = new Pair(2, 3), hits = 0;
              var warm = run(v, v, 1501);
              var short = run(v, v, 3);
              Pair.prototype.score = function(o) { hits++; return this.a + o.b; };
              var changed = run(v, v, 3);
              return [warm, short, changed, v.a, v.b, hits].join('|');
            })();
            """;
        Run(source, JitMode.Tiered).Result.Should().Be(
            "-560997:-564748:274768370:2147484147:false:true|4:-2:-33:2147482649:false:true|4:-2:20:2147482649:false:true|2|3|3");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaluatecall", "13.3.6.2 EvaluateCall")]
    public void Numeric_call_fallback_preserves_the_arguments_and_coerces_only_once()
    {
        var result = Run("""
            var reads = 0, offset = 7;
            function plus(a, b) { return a + b + offset; }
            var result = (function(value) {
              var arg = 0, answer;
              for (var i = 0; i <= 1200; i++) {
                if (i === 1200) arg = value;
                answer = plus(i, arg);
              }
              return answer;
            })({ valueOf() { reads++; offset = 9; return 'x'; } }) + ':' + reads;
            """, JitMode.Tiered);
        result.Result.Should().Be("1200x9:1");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-global-environment-records", "9.1.1.4 Global Environment Records")]
    public void Numeric_calls_read_each_realms_globals_and_do_not_hoist_getters()
    {
        var chunk = JsCompiler.Compile(new JsParser("""
            function step(n, i) { return (n + i * scale) ^ mask; }
            var result = (function() {
              var n = 0;
              for (var i = 0; i < 2000; i++) n = step(n, i);
              return n;
            })();
            """).ParseProgram());

        void Check(string setup, int expected, int reads)
        {
            var vm = new JsVm(new JsRuntime()) { JitMode = JitMode.Tiered };
            vm.Run(JsCompiler.Compile(new JsParser("var reads = 0, mask = 17;" + setup).ParseProgram()));
            vm.Run(chunk);
            vm.Realm.GlobalObject.Get("result").AsNumber.Should().Be(expected);
            vm.Realm.GlobalObject.Get("reads").AsNumber.Should().Be(reads);
        }

        Check("var scale = 3;", 5997032, 0);
        Check("var scale = 0.5;", 994064, 0);
        Check("let scale = -2;", -3998000, 0);
        Check("Object.defineProperty(globalThis, 'scale', {get() { reads++; return reads; }});", -1628301328, 2000);
    }

    [TestMethod]
    public void Global_variables_stay_in_step_with_script_that_helpers_run()
    {
        var result = AssertSameUnderJit("""
            var total = 0, seen = '';
            var probe = { get v() { seen += i + ':' + total + ','; total += 1000; return 1; } };
            for (var i = 0; i < 20; i++) { total += i; if (i % 5 === 0) { var got = probe.v; total = total + got; } }
            var x = 0, y = 0, w = 1, obj = { valueOf: function () { y += 100; return 2; } };
            for (var k = 0; k < 40; k++) { x = x + w; y = y + 1; if (k === 19) w = obj; }
            globalThis.g2 = 1;
            globalThis.h2 = 1;
            var out = '';
            for (var q = 0; q < 30; q++) {
              if (q === 10) Reflect.deleteProperty(globalThis, 'g2');
              if (q === 20) Object.defineProperty(globalThis, 'h2', { get: function () { return 'h' + q; }, configurable: true });
              out += (typeof g2) + h2 + ',';
            }
            globalThis.fx = 0;
            for (var r = 0; r < 30; r++) { if (r === 15) Object.defineProperty(globalThis, 'fx', { writable: false }); fx = fx + 1; }
            var notFn = 5, hint = '';
            try { for (var z = 0; z < 5; z++) { if (z === 3) notFn(); } } catch (e) { hint = e.message; }
            var result = total + '|' + seen + '|' + x + ':' + y + '|' + out + '|' + fx + '|' + hint;
            """);
        result.Should().StartWith("4194|0:0,5:1016,10:2057,15:3123,|60:2040|number1,");
        result.Should().Contain("undefinedh20,");
        result.Should().Contain("|15|");
        result.Should().Contain("(callee hint: 'notFn')");
    }

    [TestMethod]
    [Timeout(30_000)]
    public void Global_loop_counter_stays_in_step_across_dense_array_reads()
    {
        AssertSameUnderJit("""
            var a = ['z', 'y', 'x'], b = ['z', 'w', 'x'], diff = 0, last = -1;
            for (var i = 0; i < 3; i++) { if (a[i] !== b[i]) { diff++; last = i; } }
            var result = diff + ':' + last + ':' + i;
            """).Should().Be("1:1:3");
    }

    [TestMethod]
    public void Property_inline_cache_paths_match()
    {
        var result = AssertSameUnderJit("""
            var proto = { inherited: 1 };
            var obj = Object.create(proto);
            obj.own = 10;
            var sum = 0;
            for (var i = 0; i < 200; i++) {
              if (i === 50) proto.inherited = 2;
              if (i === 100) obj.inherited = 3;
              if (i === 150) delete obj.inherited;
              sum += obj.own + obj.inherited;
              obj.own = obj.own + 1;
            }
            var built = [];
            for (var j = 0; j < 50; j++) { var p = {}; p.a = j; p.b = j * 2; if (j % 2) p.c = 1; built.push(p.a + p.b + (p.c === undefined ? 0 : p.c)); }
            var seen = [];
            var base = {};
            for (var k = 0; k < 40; k++) {
              if (k === 20) Object.defineProperty(base, 'w', { set: function (v) { seen.push(v); }, configurable: true });
              var fresh = Object.create(base);
              fresh.w = k;
            }
            var shapes = [{ x: 1 }, { y: 2, x: 3 }, { x: 5, z: 0 }, [7, 8], 'str', 42];
            var poly = '';
            for (var m = 0; m < 60; m++) { var r = shapes[m % 6]; poly += r.x + ':' + r.length + ','; }
            var arr = [];
            for (var n = 0; n < 30; n++) { arr[n] = n * n; arr['k' + n] = n; }
            var csum = 0;
            for (var n2 = 0; n2 < 30; n2++) { csum += arr[n2] + arr['k' + n2]; }
            var sloppyFrozen = Object.freeze({ a: 1 });
            for (var q = 0; q < 5; q++) { sloppyFrozen.a = q; sloppyFrozen['b' + q] = q; }
            var holder = { count: 0, bump: function () { for (var t = 0; t < 10; t++) { this.count += t; } return this.count; } };
            var result = sum + '|' + built.join(',') + '|' + seen.join(',') + '|' + poly + '|' + csum + '|' + arr.length + '|'
              + sloppyFrozen.a + Object.keys(sloppyFrozen).length + '|' + holder.bump() + holder.bump();
            """);
        result.Should().Contain("|20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39|");
    }

    [TestMethod]
    public void Break_continue_labels_and_nested_loops_match()
    {
        AssertSameUnderJit("""
            var out = [];
            outer: for (var i = 0; i < 10; i++) {
              if (i === 7) break;
              inner: for (var j = 0; j < 10; j++) {
                if (j === i) continue outer;
                if ((i + j) % 4 === 0) continue;
                if (j > 6) break inner;
                out.push(i * 10 + j);
              }
            }
            var w = 0, count = 0;
            while (true) { w++; if (w % 3 === 0) continue; if (w > 50) break; count += w; }
            var d = 0, dn = 0;
            do { d += 2; if (d === 10) continue; dn++; } while (d < 40);
            var nested = 0;
            for (var a = 0; a < 20; a++) for (var b = 0; b < a; b++) for (var c = 0; c < b; c++) nested += a ^ b ^ c;
            var sw = '';
            for (var s = 0; s < 12; s++) { switch (s % 4) { case 0: sw += 'a'; break; case 1: sw += 'b'; case 2: sw += 'c'; break; default: sw += 'd'; } }
            var logic = '';
            for (var l = 0; l < 16; l++) {
              var q = l % 2 ? null : { v: l };
              logic += (((l % 3 === 0 && 'three') || (l % 5 === 0 ? 'five' : null)) ?? 'none') + (q?.v ?? -1) + (!l ? '!' : '') + ',';
            }
            function letLoops() {
              let s = 0;
              for (let i = 0; i < 30; i++) { for (let j = 0; j < i; j++) { s += i * j; } }
              const fns = [];
              for (let k = 0; k < 4; k++) { fns.push(function () { return k; }); }
              let t = 0;
              for (let k2 = 0; k2 < 10; k2++) { t += k2; if (k2 === 5) continue; t++; }
              return s + ':' + fns.map(function (f) { return f(); }).join() + ':' + t;
            }
            var result = out.join(',') + '|' + count + '|' + d + dn + '|' + nested + '|' + sw + '|' + logic + '|' + letLoops();
            """);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-for-in-and-for-of-statements", "14.7.5 The for-in, for-of, and for-await-of Statements")]
    public void For_in_and_for_of_match()
    {
        AssertSameUnderJit("""
            var total = 0, keys = '';
            var src = { a: 1, b: 2, c: 3 };
            for (var round = 0; round < 20; round++) {
              for (var k in src) { keys += k; total += src[k]; if (round === 10 && k === 'b') { src.d = 4; delete src.c; } }
            }
            var arrSum = 0;
            for (var v of [1, 2, 3, 4, 5]) { arrSum += v; if (v === 4) break; }
            var codes = 0;
            for (const ch of 'hello world') { codes += ch.charCodeAt(0); }
            var mapOut = '';
            for (const [mk, mv] of new Map([['x', 1], ['y', 2]])) { mapOut += mk + mv; }
            function* gen() { for (var i = 0; i < 5; i++) { yield i * i; } }
            var genSum = 0;
            for (var gv of gen()) { genSum += gv; }
            var asyncSum = 'pending';
            async function af() { let s = 0; for (let i = 0; i < 10; i++) { s += await i; } asyncSum = s; }
            af();
            var result = total + '|' + keys.length + '|' + arrSum + '|' + codes + '|' + mapOut + '|' + genSum;
            Promise.resolve().then(function () { return 0; }).then(function () { result += '|' + asyncSum; });
            """);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-iteratorstepvalue", "7.4.8 IteratorStepValue")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-%arrayiteratorprototype%.next", "23.1.5.2.1 %ArrayIteratorPrototype%.next ( )")]
    public void For_of_over_arrays_follows_patched_iterators_holes_and_resizes()
    {
        var result = AssertSameUnderJit("""
            var arr = [];
            for (var i = 0; i < 40; i++) { arr.push(i); }
            var ArrayIteratorPrototype = Object.getPrototypeOf([][Symbol.iterator]());
            var originalNext = ArrayIteratorPrototype.next;
            var originalIterator = Array.prototype[Symbol.iterator];
            var doubledNext = function () { var r = originalNext.call(this); if (!r.done) { r.value = r.value * 2; } return r; };
            var out = [];
            for (var round = 0; round < 8; round++) {
              if (round === 2) { Array.prototype[Symbol.iterator] = function* () { yield 'patched'; yield round; }; }
              if (round === 3) { Array.prototype[Symbol.iterator] = originalIterator; }
              if (round === 6) { ArrayIteratorPrototype.next = originalNext; }
              var sum = 0, seen = 0;
              for (var v of arr) {
                seen++;
                sum += typeof v === 'number' ? v : v.length;
                // The record holds the next it read, so the patch applies from the next loop on.
                if (round === 4 && v === 20) { ArrayIteratorPrototype.next = doubledNext; }
                if (round === 1 && v === 10) { break; }
                if (round === 7 && v === 5) { continue; }
              }
              out.push(round + ':' + seen + ':' + sum);
            }
            var holey = [1, , 3, , 5];
            var holes = '';
            for (var h of holey) { holes += h; }
            Array.prototype[3] = 'P';
            for (var h of holey) { holes += h; }
            delete Array.prototype[3];
            var growing = [1, 2, 3], grown = 0;
            for (var g of growing) { grown += g; if (growing.length < 30) { growing.push(g + 3); } }
            var shrinking = [1, 2, 3, 4, 5, 6], shrunk = '';
            for (var s of shrinking) { shrunk += s; if (s === 3) { shrinking.length = 4; } }
            var typed = new Int16Array([7, -8, 9]), typedSum = 0;
            for (var t of typed) { typedSum += t; }
            var arrayLike = { length: 3, get 0() { return 'a'; }, 1: 'b', 2: 'c' }, likeOut = '';
            for (var l of Array.prototype.values.call(arrayLike)) { likeOut += l; }
            var pairs = '';
            for (var [pk, pv] of ['x', 'y'].entries()) { pairs += pk + pv; }
            var setOut = 0;
            for (var sv of new Set([1, 2, 3, 3])) { setOut += sv; }
            Object.defineProperty(Array.prototype, 1, { get: function () { throw new Error('hole read'); }, configurable: true });
            var thrown = '', closed = 0;
            ArrayIteratorPrototype.return = function () { closed++; return {}; };
            try { for (var x of [0, , 2]) { thrown += x; } } catch (e) { thrown += e.message; }
            delete Array.prototype[1];
            delete ArrayIteratorPrototype.return;
            function firstOver(list, limit) { for (var item of list) { if (item > limit) { return item; } } return -1; }
            var found = firstOver(arr, 33) + ':' + firstOver(arr, 99);
            var result = out.join(',') + '|' + holes + '|' + grown + '|' + shrunk + '|' + typedSum + '|' + likeOut
              + '|' + pairs + '|' + setOut + '|' + thrown + ':' + closed + '|' + found;
            """);
        result.Should().Be(
            "0:40:780,1:11:55,2:2:9,3:40:780,4:40:780,5:40:1560,6:40:780,7:40:780|1undefined3undefined51undefined3P5|465|1234|8|abc|0x1y|6|0hole read:0|34:-1");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-createdatapropertyorthrow", "7.3.6 CreateDataPropertyOrThrow")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-arrayaccumulation", "13.2.4.1 ArrayAccumulation")]
    public void Literals_built_in_loops_ignore_prototype_setters_and_frozen_prototypes()
    {
        var result = AssertSameUnderJit("""
            var out = [], setterCalls = 0, made = [];
            for (var i = 0; i < 60; i++) {
              if (i === 10) {
                Object.defineProperty(Object.prototype, 'y', { set: function (v) { setterCalls++; }, get: function () { return 'proto'; }, configurable: true });
              }
              if (i === 20) { Object.defineProperty(Object.prototype, 'z', { value: 'ro', writable: false, configurable: true }); }
              if (i === 30) { Object.freeze(Object.prototype); }
              if (i === 40) { Object.setPrototypeOf(made[0], null); }
              var o = i % 3 === 0 ? { x: i, y: i * 2, z: 'z' + i } : { y: i, x: -i, z: i };
              var a = [i, , o.y, o.z];
              made.push(o);
              var d = Object.getOwnPropertyDescriptor(o, 'z');
              out.push(Object.keys(o).join('') + o.x + o.y + o.z + d.writable + d.enumerable + a.length + (1 in a) + a[3]);
            }
            var assigned = {};
            try { assigned.z = 1; } catch (e) { assigned = e.name; }
            var result = out.join(',') + '|' + setterCalls + '|' + made.length + '|' + JSON.stringify(assigned);
            """);
        result.Should().Contain(",xyz3060z30truetrue4falsez30,").And.EndWith(",yxz-595959truetrue4false59|0|60|{}");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-object-initializer", "13.2.5 Object Initializer")]
    public void Temporary_literals_preserve_initializer_order_duplicate_keys_and_nested_identity()
    {
        AssertSameUnderJit("""
            var calls = '';
            function mark(n) { calls += n; return n; }
            function read(i) {
              const p = { x: mark(i), x: mark(i + 1), child: { y: i } };
              const q = { a: p.child, b: p.child };
              q.a.y += p.x;
              return ({ ignored: mark(0), n: q.b.y }).n;
            }
            var result = '';
            for (var i = 1; i <= 4; i++) result += read(i) + ':' + calls + ';';
            """).Should().EndWith("9:120230340450;");
    }

    [TestMethod]
    public void Temporary_property_reads_preserve_the_call_error_hint()
    {
        AssertSameUnderJit("""
            function run(i) {
              var pair = { left: i, right: i + 1 };
              var f = pair.right;
              f();
            }
            var result;
            try { run(4); } catch (e) { result = e.message; }
            """).Should().Contain("callee hint: 'right'");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-object-initializer", "13.2.5 Object Initializer")]
    public void Integer_overflow_during_initialization_preserves_completed_fields_and_live_locals()
    {
        AssertSameUnderJit("""
            var calls = 0;
            function mark(i) { calls++; return i; }
            function run() {
              var sum = 0;
              for (var i = 1; i <= 4; i++) {
                const a = { n: i + 1 };
                const b = { x: mark(i), y: i * 1000000000 };
                sum += a.n + b.x + b.y;
              }
              return sum;
            }
            var result = run() + ':' + calls;
            """).Should().Be("10000000024:4");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-object-initializer", "13.2.5 Object Initializer")]
    public void Loop_exit_restores_the_last_literal_with_own_properties_in_order()
    {
        AssertSameUnderJit("""
            function run(n) {
              var total = 0;
              for (var i = 0; i < n; i++) {
                var p = { y: -i, x: i, y: i + 1 };
                total += p.x + p.y;
              }
              return total + ':' + JSON.stringify({ ...p });
            }
            var result = run(100);
            """).Should().Be("10000:{\"y\":100,\"x\":99}");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-object-initializer", "13.2.5 Object Initializer")]
    public void Escaping_objects_and_inherited_properties_keep_receiver_identity()
    {
        AssertSameUnderJit("""
            Object.defineProperty(Object.prototype, 'self', { get: function () { return this; } });
            function change(o) { o.x++; }
            function read(i) {
              var p = { x: i }, q = { x: i }, r = { x: i };
              change(p);
              q.self.x += 2;
              var get = function () { return r; };
              get().x += 3;
              return p.x + q.x + r.x;
            }
            var result = 0;
            for (var i = 0; i < 10; i++) result += read(i);
            """).Should().Be("195");
    }

    [TestMethod]
    public void Upvalues_calls_and_coercions_in_loops_match()
    {
        AssertSameUnderJit("""
            function counter() {
              let hits = 0, total = 0;
              const run = (n) => { for (let i = 0; i < n; i++) { hits++; total += i; } return total; };
              run(10); run(20);
              const late = () => { for (let i = 0; i < 3; i++) { if (i === 2) return tdzRead; } };
              let caught = '';
              try { late(); } catch (e) { caught = e.constructor.name; }
              let tdzRead = 1;
              return hits + ':' + total + ':' + caught;
            }
            function add(a) { return a + 1; }
            var bound = add.bind(null);
            var calls = 0, s = 0, chars = '';
            var o = { valueOf: function () { calls++; return 2; } };
            for (var j = 0; j < 20; j++) {
              s += o * j - o;
              s += o < j ? 1 : 0;
              s = add(s);
              s = bound(s);
              s += Math.floor(j / 3) + Math.max(j, 4);
              chars += String.fromCharCode(97 + j % 26);
            }
            var big = 3n, mod = 1000007n, one = 1n, mixed = '';
            for (var b = 0; b < 10; b++) { big = big * big % mod; }
            try { for (var k = 0; k < 5; k++) { if (k === 3) mixed = one + k; } } catch (e) { mixed = e.constructor.name + k; }
            var notCallable = '';
            try { for (var n = 0; n < 5; n++) { if (n === 2) (0)(); } } catch (e) { notCallable = e.constructor.name + n; }
            function mapped(a, b) { for (var i = 0; i < 10; i++) { arguments[0] = arguments[0] + 1; b += a; } return a + ':' + b; }
            function withEval() { var x = 0; for (var i = 0; i < 10; i++) { x += i; eval('x += 100'); } return x; }
            function withStmt() { var w = { v: 1 }; var t = 0; with (w) { for (var i = 0; i < 10; i++) { v = v + i; t += v; } } return t + ':' + w.v; }
            var types = '';
            for (var t = 0; t < 6; t++) { types += typeof [0, 's', null, undefined, {}, add][t]; }
            var result = counter() + '|' + calls + '|' + s + '|' + chars + '|' + big + '|' + mixed + '|' + notCallable + '|'
              + mapped(1, 0) + '|' + withEval() + '|' + withStmt() + '|' + types;
            """);
    }

    [TestMethod]
    public void Function_locals_keep_their_values_across_exits_and_type_changes()
    {
        AssertSameUnderJit("""
            function sum(start, n) { var acc = start; for (var i = 0; i < n; i++) { acc = acc * 1 + i; } return acc; }
            function mixed(n) { var x = 0, log = ''; for (var i = 0; i < n; i++) { x = i % 3 ? 'a' + i : i * 2; log += x; } return log; }
            function early(n) { var acc = 0; for (var i = 0; i < n; i++) { acc += i; if (i === 7) return acc + ':' + i; } return 'end'; }
            function after(n) { var acc = 0, i = 0; while (true) { acc += i++; if (acc > n) break; } return acc + ':' + i; }
            function swap(n) { var a = 1, b = 2, t; for (var i = 0; i < n; i++) { t = a; a = b; b = t + a; } return a + ':' + b + ':' + t; }
            function scale(f, n) { var acc = 0; for (var i = 0; i < n; i++) { acc += i * f; } return acc; }
            var calls = [sum(0, 10), sum('5', 10), sum(1.5, 3), mixed(7), early(20), after(100), swap(30), scale(2, 10), scale('3', 10), scale({ valueOf: function () { return 4; } }, 10), scale(2, 10)];
            for (var k = 0; k < 10; k++) { calls.push(sum(k % 2 ? 'x' : k, 4)); }
            var result = calls.join('|');
            """);
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-numeric-types-number-multiply", "6.1.6.1.4 Number::multiply")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-numeric-types-number-remainder", "6.1.6.1.6 Number::remainder")]
    public void Int32_locals_overflow_and_produce_negative_zero_as_the_interpreter_does()
    {
        var result = AssertSameUnderJit("""
            function grow(n) { var x = 2147483640; for (var i = 0; i < n; i++) { x = x + 3; } return x; }
            function shrink(n) { var x = -2147483640; for (var i = 0; i < n; i++) { x = x - 3; } return x; }
            function times(n) { var x = 1; for (var i = 0; i < n; i++) { x = x * 7; } return x; }
            function inc(n) { var x = 2147483645; for (var i = 0; i < n; i++) { x++; } return x; }
            function dec(n) { var x = -2147483645; for (var i = 0; i < n; i++) { x--; } return x; }
            function mulZero(n) { var r = '', z = 0; for (var i = 0; i < n; i++) { z = (i - 2) * 0; r += 1 / z + ','; } return r; }
            function modZero(n) { var r = '', m = 0; for (var i = 0; i < n; i++) { m = (i - 3) % 3; r += 1 / m + ','; } return r; }
            function modSigns(n) { var r = ''; for (var i = -n; i < n; i++) { r += i % 4 + ':' + i % -4 + ':' + i % 0 + ':' + 1 / (i % 4) + ','; } return r; }
            function poly(v, n) { var x = v, r = ''; for (var i = 0; i < n; i++) { x = x + 1; r += x + ','; } return r; }
            var parts = [grow(10), shrink(10), times(15), inc(10), dec(10), mulZero(5), modZero(7), modSigns(6)];
            for (var k = 0; k < 6; k++) { parts.push(poly(k === 2 ? 1.5 : k === 4 ? 'a' : k, 3)); }
            var result = parts.join('|');
            """);
        result.Should().StartWith("2147483670|-2147483670|4747561509943|2147483655|-2147483655|-Infinity,-Infinity,Infinity,Infinity,Infinity,|");
        result.Should().EndWith("|2.5,3.5,4.5,|4,5,6,|a1,a11,a111,|6,7,8,");
    }

    [TestMethod]
    public void Default_tier_compiles_a_hot_loop_with_the_same_result()
    {
        const string source = """
            var t0 = Date.now(), s = 0, o = {};
            for (var i = 0; i < 20000; i++) { s = (s + i * 7) % 1000003; if ((i & 1023) === 0) o['k' + (i & 65535)] = s; }
            var result = s + ':' + Object.keys(o).length;
            """;
        var interpreted = Run(source, JitMode.Off);
        var tiered = Run(source, JitMode.Tiered);
        tiered.Result.Should().Be(interpreted.Result);
        tiered.CompiledEntries.Should().BePositive();
    }

    [TestMethod]
    [Timeout(30_000)]
    public void Abort_token_cancels_a_compiled_infinite_loop()
    {
        foreach (var source in new[] { "while (true) {}", "(function () { var i = 0; while (true) { i++; } })();", "var n = 0; while (true) { n++; }" })
        {
            foreach (var mode in new[] { JitMode.Off, JitMode.Eager })
            {
                using var abort = new CancellationTokenSource();
                var chunk = JsCompiler.Compile(new JsParser(source).ParseProgram());
                var vm = new JsVm(new JsRuntime { AbortToken = abort.Token }) { JitMode = mode };
                abort.CancelAfter(TimeSpan.FromMilliseconds(200));
                var callsBefore = JsVm.FunctionJitCountersOnThread.CompiledCalls;

                var run = () => vm.Run(chunk);

                run.Should().Throw<OperationCanceledException>();
                if (mode == JitMode.Eager)
                {
                    // The loop runs in a compiled region, or in its whole
                    // function when the function compiled.
                    var compiledCalls = JsVm.FunctionJitCountersOnThread.CompiledCalls - callsBefore;
                    (CompiledEntries(chunk) + compiledCalls).Should().BePositive();
                }

                // The global holds the count the loop reached, not its value
                // when compiled code was entered.
                if (source.StartsWith("var n", StringComparison.Ordinal))
                {
                    vm.Realm.GlobalObject.Get("n").AsNumber.Should().BeGreaterThan(1000);
                }
            }
        }
    }
}
