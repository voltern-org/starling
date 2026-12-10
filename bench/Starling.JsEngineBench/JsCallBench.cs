// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Globalization;
using BenchmarkDotNet.Attributes;
using Starling.Js.Bytecode;
using Starling.Js.Jit;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.JsEngineBench;

/// <summary>
/// Call-heavy scripts, compiled once and run on a fresh runtime per
/// invocation. <see cref="Jit"/> false runs the same scripts in the
/// interpreter only. <c>trycatch</c> is a control: a hot loop that calls a
/// function containing <c>try</c>/<c>catch</c>. <c>forof</c>, <c>globals</c>
/// and <c>literals</c> are loops over an array with for-of, calls to a function
/// that reads global variables, and object and array literals built in a loop.
/// Each run must return the value Node.js returns for the script.
/// </summary>
[MemoryDiagnoser]
public class JsCallBench
{
    private sealed record Script(string Source, double Expected);

    private static readonly FrozenDictionary<string, Script> Scripts = new Dictionary<string, Script>
    {
        ["calls"] = new("""
            (function () {
              function mix(x, k) { var s = 0x9e3779b9 * k | 0; return 255 & ((x >>> 3) ^ (s ^ (x << 4))); }
              var acc = 0;
              for (var i = 0; i < 3000000; i++) { acc = (acc + mix(i, i & 7)) | 0; }
              return acc;
            })()
            """, 382497440),
        ["challenge"] = new("""
            (function () {
              var call = (function () {}).call;
              function disp(op, f, a, b) { switch (59352 ^ (14002 ^ 14525) ^ op) { case 1: return f(a, b); case 2: return f(b, a); default: return f(a, b); } }
              function mix(x, k) { var s = 0x9e3779b9 * k | 0; return 255 & (x >>> 3 ^ (s ^ (x << 4))); }
              function bits(n) { var c = 0, m = n & 0xff; for (; m; m--) { c++ } return c; }
              var buf = [], acc = 0;
              for (var i = 0; i < 300000; i++) {
                acc = (acc + call.call(disp, null, i & 3, mix, i, acc)) | 0;
                acc ^= bits(i);
                buf.push(acc & 255);
                if (buf.length > 4096) buf = [];
              }
              return acc;
            })()
            """, 37442187),
        ["closures"] = new("""
            (function () {
              function makeCounter(step) { var n = 0; return function () { n += step; return n; }; }
              var fs = [], acc = 0;
              for (var k = 0; k < 8; k++) fs.push(makeCounter(k + 1));
              for (var i = 0; i < 1000000; i++) { acc = (acc + fs[i & 7]()) | 0; }
              return acc;
            })()
            """, 2079375760),
        ["fib"] = new("""
            (function () {
              function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }
              return fib(27);
            })()
            """, 196418),
        ["objects"] = new("""
            (function () {
              class Vec {
                constructor(x, y) { this.x = x; this.y = y; }
                add(o) { return new Vec(this.x + o.x, this.y + o.y); }
                scale(k) { return new Vec(this.x * k, this.y * k); }
                dot(o) { return this.x * o.x + this.y * o.y; }
              }
              var p = new Vec(1, 2), v = new Vec(0.5, -0.25), sum = 0;
              for (var i = 0; i < 300000; i++) {
                p = p.add(v.scale(0.001));
                sum += p.dot(v);
              }
              return Math.round(sum);
            })()
            """, 14062547),
        ["sieve"] = new("""
            (function () {
              var total = 0;
              for (var r = 0; r < 20; r++) {
                var n = 100000, flags = new Array(n + 1), count = 0;
                for (var i = 2; i <= n; i++) flags[i] = true;
                for (var i = 2; i <= n; i++) {
                  if (flags[i]) { count++; for (var j = i + i; j <= n; j += i) flags[j] = false; }
                }
                total += count;
              }
              return total;
            })()
            """, 191840),
        ["forof"] = new("""
            (function () {
              var a = [];
              for (var i = 0; i < 1000; i++) a.push(i * 3);
              var s = 0;
              for (var r = 0; r < 1000; r++) { for (var x of a) s = (s + x) | 0; }
              return s;
            })()
            """, 1498500000),
        ["globals"] = new("""
            var K = 7, M = 1000003;
            function step(s, i) { return (s + i * K) ^ M; }
            (function () { var s = 0; for (var i = 0; i < 3000000; i++) s = step(s, i); return s; })()
            """, 224799456),
        ["literals"] = new("""
            (function () {
              var s = 0, last = null;
              for (var i = 0; i < 1000000; i++) {
                var o = { x: i, y: 1, z: 2 };
                var p = [o.x, o.z];
                s = (s + p[0] + p[1] + o.y) | 0;
                last = o;
              }
              return s + last.z;
            })()
            """, 1786293666),
        ["trycatch"] = new("""
            (function () {
              function guarded(x, k) { try { return (x ^ k) & 255; } catch (e) { return -1; } }
              var acc = 0;
              for (var i = 0; i < 1000000; i++) { acc = (acc + guarded(i, i & 7)) | 0; }
              return acc;
            })()
            """, 123993856),
    }.ToFrozenDictionary();

    [Params("calls", "challenge", "closures", "fib", "forof", "globals", "literals", "objects", "sieve", "trycatch")]
    public string Name = "";

    [Params(true, false)]
    public bool Jit;

    private Chunk _chunk = null!;

    private double _expected;

    [GlobalSetup]
    public void Setup()
    {
        var script = Scripts[Name];
        _chunk = JsCompiler.CompileForEval(new JsParser(script.Source).ParseProgram());
        _expected = script.Expected;
    }

    [Benchmark]
    public JsValue Run()
    {
        var result = new JsVm(new JsRuntime()) { JitMode = Jit ? JitMode.Tiered : JitMode.Off }.Run(_chunk);
        if (!result.IsNumber || result.AsNumber != _expected)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"{Name} returned {JsValue.ToStringValue(result)}, expected {_expected}."));
        }

        return result;
    }
}
