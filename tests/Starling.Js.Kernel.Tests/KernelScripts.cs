// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;

namespace Starling.Js.Kernel.Tests;

/// <summary>
/// Scripts for the kernel interpreter with the value Node.js v26.14.0 returns
/// for each. The first ten are the scripts of <c>JsCallBench</c> with fewer
/// iterations. The others each reach one check that the interpreter makes.
/// </summary>
internal static class KernelScripts
{
    public static readonly FrozenDictionary<string, (string Source, double Expected)> All =
        new Dictionary<string, (string Source, double Expected)>
        {
            ["calls"] = ("""
                (function () {
                  function mix(x, k) { var s = 0x9e3779b9 * k | 0; return 255 & ((x >>> 3) ^ (s ^ (x << 4))); }
                  var acc = 0;
                  for (var i = 0; i < 3000; i++) { acc = (acc + mix(i, i & 7)) | 0; }
                  return acc;
                })()
                """, 381796),
            ["challenge"] = ("""
                (function () {
                  var call = (function () {}).call;
                  function disp(op, f, a, b) { switch (59352 ^ (14002 ^ 14525) ^ op) { case 1: return f(a, b); case 2: return f(b, a); default: return f(a, b); } }
                  function mix(x, k) { var s = 0x9e3779b9 * k | 0; return 255 & (x >>> 3 ^ (s ^ (x << 4))); }
                  function bits(n) { var c = 0, m = n & 0xff; for (; m; m--) { c++ } return c; }
                  var buf = [], acc = 0;
                  for (var i = 0; i < 1500; i++) {
                    acc = (acc + call.call(disp, null, i & 3, mix, i, acc)) | 0;
                    acc ^= bits(i);
                    buf.push(acc & 255);
                    if (buf.length > 100) buf = [];
                  }
                  return acc + buf.length;
                })()
                """, 187166),
            ["closures"] = ("""
                (function () {
                  function makeCounter(step) { var n = 0; return function () { n += step; return n; }; }
                  var fs = [], acc = 0;
                  for (var k = 0; k < 8; k++) fs.push(makeCounter(k + 1));
                  for (var i = 0; i < 2000; i++) { acc = (acc + fs[i & 7]()) | 0; }
                  return acc;
                })()
                """, 1129500),
            ["fib"] = ("""
                (function () {
                  function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }
                  return fib(13);
                })()
                """, 233),
            ["objects"] = ("""
                (function () {
                  class Vec {
                    constructor(x, y) { this.x = x; this.y = y; }
                    add(o) { return new Vec(this.x + o.x, this.y + o.y); }
                    scale(k) { return new Vec(this.x * k, this.y * k); }
                    dot(o) { return this.x * o.x + this.y * o.y; }
                  }
                  var p = new Vec(1, 2), v = new Vec(0.5, -0.25), sum = 0;
                  for (var i = 0; i < 400; i++) {
                    p = p.add(v.scale(0.001));
                    sum += p.dot(v);
                  }
                  return Math.round(sum * 1000);
                })()
                """, 25062),
            ["sieve"] = ("""
                (function () {
                  var total = 0;
                  for (var r = 0; r < 3; r++) {
                    var n = 600, flags = new Array(n + 1), count = 0;
                    for (var i = 2; i <= n; i++) flags[i] = true;
                    for (var i = 2; i <= n; i++) {
                      if (flags[i]) { count++; for (var j = i + i; j <= n; j += i) flags[j] = false; }
                    }
                    total += count;
                  }
                  return total;
                })()
                """, 327),
            ["forof"] = ("""
                (function () {
                  var a = [];
                  for (var i = 0; i < 40; i++) a.push(i * 3);
                  var s = 0;
                  for (var r = 0; r < 20; r++) { for (var x of a) s = (s + x) | 0; }
                  return s;
                })()
                """, 46800),
            ["globals"] = ("""
                var K = 7, M = 1000003;
                function step(s, i) { return (s + i * K) ^ M; }
                (function () { var s = 0; for (var i = 0; i < 2000; i++) s = step(s, i); return s; })()
                """, 17600296),
            ["literals"] = ("""
                (function () {
                  var s = 0, last = null;
                  for (var i = 0; i < 1500; i++) {
                    var o = { x: i, y: 1, z: 2 };
                    var p = [o.x, o.z];
                    s = (s + p[0] + p[1] + o.y) | 0;
                    last = o;
                  }
                  return s + last.z;
                })()
                """, 1128752),
            ["trycatch"] = ("""
                (function () {
                  function guarded(x, k) { try { return (x ^ k) & 255; } catch (e) { return -1; } }
                  var acc = 0;
                  for (var i = 0; i < 2000; i++) { acc = (acc + guarded(i, i & 7)) | 0; }
                  return acc;
                })()
                """, 243008),
            ["array_holes"] = ("""
                (function () {
                  var a = new Array(4), u;
                  a[1] = 5;
                  var b = [];
                  b[3] = 7;
                  var n = 0;
                  for (var x of b) { if (x === u) n++; }
                  return (a[0] === u ? 1 : 0) + a[1] + (a[3] === u ? 10 : 0) + a.length * 100 + b.length * 1000 + n * 10000 + b[3] * 100000;
                })()
                """, 734416),
            ["array_index_guard"] = ("""
                (function () {
                  var a = [1, 2, 3], u, big = 1073741824;
                  return (a[3] === u ? 1 : 0) + (a[-1] === u ? 2 : 0) + (a[big * 4] === u ? 4 : 0) + (a[1.5] === u ? 8 : 0) + (a[big * 2] === u ? 16 : 0) + a[2] * 100;
                })()
                """, 331),
            ["tdz_upvalue"] = ("""
                (function () {
                  function read() { return v; }
                  var r = 0;
                  try { read(); } catch (e) { r = 7; }
                  let v = 30;
                  return r + read();
                })()
                """, 37),
            ["tdz_class"] = ("""
                (function () {
                  var r = 0;
                  try { new C(); } catch (e) { r = 3; }
                  class C { m() { return C; } }
                  return r + (new C().m() === C ? 10 : 0);
                })()
                """, 13),
            ["prototype_change"] = ("""
                (function () {
                  function P() {}
                  function Q() {}
                  P.prototype.v = 1;
                  Q.prototype = new P();
                  var o = new Q(), s = 0;
                  function get(x) { return x.v; }
                  for (var i = 0; i < 12; i++) {
                    s = (s * 3 + get(o)) | 0;
                    if (i === 2) P.prototype.v = 2;
                    if (i === 5) Q.prototype.v = 4;
                    if (i === 8) o.v = 5;
                  }
                  return s;
                })()
                """, 276302),
            ["shape_change"] = ("""
                (function () {
                  function get(o) { return o.b; }
                  var x = { a: 1, b: 2 }, y = { b: 3, a: 4 }, z = { a: 5, b: 6, c: 7 }, s = 0;
                  for (var i = 0; i < 12; i++) {
                    var k = i & 3;
                    s = (s * 7 + get(k === 0 ? x : k === 1 ? y : z)) | 0;
                  }
                  return s;
                })()
                """, 785938547),
            ["many_properties"] = ("""
                (function () {
                  class T {
                    constructor(i) { this.a = i; this.b = i + 1; this.c = i + 2; this.d = i + 3; this.e = i + 4; this.f = i + 5; this.g = i + 6; }
                    self() { return T; }
                  }
                  var s = 0;
                  for (var i = 0; i < 60; i++) { var t = new T(i); t.g = t.g + 1; s = (s + t.a + t.f * 3 + t.e + t.g) | 0; }
                  return s;
                })()
                """, 12180),
            ["accessor_on_prototype"] = ("""
                (function () {
                  class A {
                    constructor() { this.n = 2; }
                    get twice() { return this.n * 2; }
                    set twice(v) { this.n = v; }
                    self() { return A; }
                  }
                  var a = new A(), s = 0;
                  for (var i = 0; i < 6; i++) { s = (s * 5 + a.twice) | 0; if (i === 2) a.twice = 7; }
                  return s;
                })()
                """, 15934),
            ["int32_overflow"] = ("""
                (function () {
                  var m = 2147483647, n = -2147483647 - 1;
                  var a = m + 1, b = n - 1, c = m * m, d = -n, e = m, f = n;
                  e++;
                  f--;
                  return (a === 2147483648 ? 1 : 0) + (b === -2147483649 ? 2 : 0) + (c === 4611686014132420609 ? 4 : 0)
                    + (d === 2147483648 ? 8 : 0) + (e === 2147483648 ? 16 : 0) + (f === -2147483649 ? 32 : 0)
                    + ((a | 0) === n ? 64 : 0) + ((1 << 31) === n ? 128 : 0) + ((n >>> 0) === 2147483648 ? 256 : 0)
                    + ((m * 3 | 0) === 2147483645 ? 512 : 0);
                })()
                """, 1023),
            ["recursion_caught"] = ("""
                function r(n) { return r(n + 1) + 1; }
                (function () { try { return r(0); } catch (e) { return 5; } })()
                """, 5),
            ["class_without_new"] = ("""
                (function () { class A { self() { return A; } } try { A(); } catch (e) { return 6; } return 0; })()
                """, 6),
            ["method_with_new"] = ("""
                (function () { class A { m() { return A; } } var a = new A(); try { new a.m(); } catch (e) { return 4; } return 0; })()
                """, 4),
            ["call_of_non_function"] = ("""
                (function () { var o = { x: 1 }; try { o.x(); } catch (e) { return 8; } return 0; })()
                """, 8),
            ["property_of_null"] = ("""
                (function () { var n = null; try { return n.x; } catch (e) { return 2; } })()
                """, 2),
            ["finally_runs_on_return"] = ("""
                (function () {
                  var s = 0;
                  function f(a) { try { return a + 1; } finally { s = s + 10; } }
                  return f(1) + f(2) + s;
                })()
                """, 25),
            ["survivors"] = ("""
                (function () {
                  var keep = [], s = 0;
                  for (var i = 0; i < 400; i++) {
                    var o = { i: i, a: [i, i + 1, i + 2], f: null };
                    if ((i & 15) === 0) keep.push(o);
                    s = (s + o.a[2]) | 0;
                  }
                  for (var k of keep) { s = (s + k.i + k.a.length) | 0; }
                  return s;
                })()
                """, 85475),
            ["setter_recursion_caught"] = ("""
                (function () {
                  class A { set x(v) { this.x = v + 1; } self() { return A; } }
                  var a = new A();
                  try { a.x = 1; } catch (e) { return 5; }
                  return 0;
                })()
                """, 5),
            ["getter_recursion_caught"] = ("""
                (function () {
                  class A { get x() { return this.x + 1; } self() { return A; } }
                  var a = new A();
                  try { return a.x; } catch (e) { return 6; }
                })()
                """, 6),
            ["forof_early_return"] = ("""
                (function () {
                  function first(a, limit) { for (var x of a) { if (x > limit) return x; } return -1; }
                  var a = [1, 5, 9, 13];
                  return first(a, 6) * 100 + first(a, 20) + first(a, 0) * 10000;
                })()
                """, 10899),
        }.ToFrozenDictionary();

    public static IEnumerable<object[]> Names => All.Keys.Order(StringComparer.Ordinal).Select(name => new object[] { name });
}
