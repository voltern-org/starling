using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.JsEngineBench;

/// <summary>
/// Starling-authored microbenchmarks, one per engine optimization, run through
/// the SAME harness as <see cref="ScriptSuiteBench"/> (cold + prepared). Where
/// the vendored dromaeo suite conflates many things, each case here isolates
/// one piece of work so its cost is visible and trackable on its own:
/// <list type="bullet">
/// <item>calls — call-argument and frame-stack pooling.</item>
/// <item>prop-read-mono — monomorphic own-property read inline cache.</item>
/// <item>proto-method — one-hop prototype-chain read IC (method dispatch) + own-read IC.</item>
/// <item>prop-write-add — write IC add-transition + shape sharing (constructor fields).</item>
/// <item>prop-write-existing — existing-slot write inline cache.</item>
/// <item>obj-literal — hidden-class shape sharing across object literals.</item>
/// <item>regex-exec — regex backend (System.Text vs Pike VM, per STARLING_REGEX_ENGINE).</item>
/// <item>regex-split — regex per-match marshaling via the lean @@split path.</item>
/// <item>regex-replace — regex @@replace path (the known remaining regex gap).</item>
/// <item>wide-object — dictionary mode for objects used as hash maps.</item>
/// <item>string-append — linear <c>s += x</c> through concatenation nodes.</item>
/// <item>indexed-access — numeric-key fast path for dense arrays and string code units.</item>
/// <item>bootstrap — realm bootstrap (lazy intrinsics + precomputed-shape core install).</item>
/// <item>arr-push / arr-shift / arr-unshift / arr-splice — dense Array mutators that move the backing store.</item>
/// <item>arr-sort — Array.prototype.sort with a JS comparator.</item>
/// <item>spread-args — call spread of a plain array (no iterator objects).</item>
/// </list>
/// Each script ends in a numeric checksum so the loop body cannot be elided and
/// the returned value is consumed by BenchmarkDotNet. Run just these with
/// <c>--filter '*StarlingFeatureBench*'</c>; set <c>STARLING_REGEX_ENGINE</c> to
/// compare regex backends.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class StarlingFeatureBench
{
    // Strict-mode parity with ScriptSuiteBench's prelude (no dromaeo stubs
    // needed — these scripts are self-contained).
    private const string Prelude = "\"use strict\";\n";

    private static readonly Dictionary<string, string> Scripts = new(StringComparer.Ordinal)
    {
        // Call overhead: many tiny calls per iteration exercise the pooled
        // argument arrays and the pooled per-frame operand stack.
        ["calls"] =
            "function add(a, b) { return a + b; }\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 300000; i++) { s = add(s, i) + add(i, 1); }\n" +
            "s;",

        // Monomorphic own-property reads on a fixed-shape object — the read IC's
        // core case (reference-equal shape -> direct slot read, no dict lookup).
        ["prop-read-mono"] =
            "function Pt(x, y) { this.x = x; this.y = y; }\n" +
            "var o = new Pt(1, 2);\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 500000; i++) { s += o.x + o.y; }\n" +
            "s;",

        // Inherited method dispatch: v.get resolves one hop up the prototype
        // (proto-read IC), and this.x inside is an own-read IC.
        ["proto-method"] =
            "function V(x) { this.x = x; }\n" +
            "V.prototype.get = function () { return this.x; };\n" +
            "var v = new V(7);\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 400000; i++) { s += v.get(); }\n" +
            "s;",

        // Constructor field initialization: each `new P(...)` adds the same
        // properties in the same order, exercising the add-transition write IC
        // and shared-shape construction.
        ["prop-write-add"] =
            "function P(a, b, c) { this.a = a; this.b = b; this.c = c; }\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 300000; i++) { var p = new P(i, i + 1, i + 2); s += p.a + p.c; }\n" +
            "s;",

        // Reassigning an existing own writable slot — the existing-slot write IC
        // (shape match -> direct slot write).
        ["prop-write-existing"] =
            "var o = { x: 0 };\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 500000; i++) { o.x = i; s += o.x; }\n" +
            "s;",

        // Object-literal construction: many literals of the same shape should
        // share one hidden class (slot array, not a per-object dictionary).
        ["obj-literal"] =
            "var s = 0;\n" +
            "for (var i = 0; i < 300000; i++) { var o = { a: i, b: i + 1, c: i + 2, d: i + 3 }; s += o.a + o.d; }\n" +
            "s;",

        // Regex exec with captures on a translatable pattern: exercises the
        // selected regex backend (System.Text by default, Pike VM under
        // STARLING_REGEX_ENGINE=starling).
        ["regex-exec"] =
            "var re = /(\\w+)@(\\w+)\\.(\\w+)/;\n" +
            "var str = 'user@example.com';\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 100000; i++) { var m = re.exec(str); if (m) s += m[1].length + m[3].length; }\n" +
            "s;",

        // Regex split: the lean @@split per-match marshaling path.
        ["regex-split"] =
            "var str = 'a,b,c,d,e,f,g,h,i,j';\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 100000; i++) { s += str.split(/,/).length; }\n" +
            "s;",

        // Regex global replace: the @@replace path (the known remaining regex
        // gap — tracks the next regex lever).
        ["regex-replace"] =
            "var str = 'the quick brown fox jumps over';\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 100000; i++) { s += str.replace(/o/g, '0').length; }\n" +
            "s;",

        // An object used as a hash map: 10k distinct keys added, then read back
        // with for-in. Tracks the switch from shapes to dictionary mode for
        // wide objects (quadratic before it).
        ["wide-object"] =
            "var o = {};\n" +
            "for (var i = 0; i < 10000; i++) { o['k' + i] = i; }\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 10000; i++) { s += o['k' + i]; }\n" +
            "s;",

        // Building a long string with +=: concatenation nodes keep this linear
        // (each append copied the whole prefix before them).
        ["string-append"] =
            "var str = '';\n" +
            "for (var i = 0; i < 50000; i++) { str += 'ab'; }\n" +
            "str.length + str.charCodeAt(99999);",

        // Integer-keyed reads and writes on a dense array and reads of string
        // code units: the numeric fast path in LoadComputed / StoreComputed.
        ["indexed-access"] =
            "var a = [];\n" +
            "for (var i = 0; i < 1000; i++) { a.push(i); }\n" +
            "var str = 'abcdefghij'.repeat(100);\n" +
            "var s = 0;\n" +
            "for (var k = 0; k < 100; k++) {\n" +
            "  for (var i = 0; i < 1000; i++) { a[i] = a[i] + 1; if (str[i] === 'c') { s++; } }\n" +
            "}\n" +
            "s + a[999];",

        // Realm bootstrap: a fresh runtime is built per op, so a trivial script
        // measures lazy-intrinsic + precomputed-shape startup cost almost in
        // isolation.
        ["bootstrap"] = "1 + 1;",

        // Dense Array mutators: push appends without a prototype walk; shift,
        // unshift, and splice move the backing store instead of per-element
        // [[Get]]/[[Set]] with string keys.
        ["arr-push"] =
            "var a = [];\n" +
            "for (var i = 0; i < 1000000; i++) { a.push(i); }\n" +
            "a.length;",

        ["arr-shift"] =
            "var a = [];\n" +
            "for (var i = 0; i < 50000; i++) a.push(i);\n" +
            "var s = 0;\n" +
            "while (a.length) s += a.shift();\n" +
            "s;",

        ["arr-unshift"] =
            "var a = [];\n" +
            "for (var i = 0; i < 20000; i++) a.unshift(i);\n" +
            "a.length;",

        ["arr-splice"] =
            "var a = [];\n" +
            "for (var i = 0; i < 20000; i++) a.push(i);\n" +
            "for (var i = 0; i < 10000; i++) a.splice(5, 1);\n" +
            "a.length;",

        // Sort with a JS comparator: allocation is the per-call cost of the
        // comparator, not per-comparison argument arrays.
        ["arr-sort"] =
            "var a = [];\n" +
            "for (var i = 0; i < 100000; i++) a.push((i * 7919) % 100003);\n" +
            "a.sort(function (x, y) { return x - y; });\n" +
            "a[5];",

        // Isolate argument counting and spread from the combined workload.
        ["arguments-length"] =
            "function f() { return arguments.length; }\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 200000; i++) { s += f(1, 2, 3, 4); }\n" +
            "s;",

        ["spread-only"] =
            "function f() { return 4; }\n" +
            "var a = [1, 2, 3, 4];\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 200000; i++) { s += f(...a); }\n" +
            "s;",

        ["spread-args"] =
            "function f() { return arguments.length; }\n" +
            "var a = [1, 2, 3, 4];\n" +
            "var s = 0;\n" +
            "for (var i = 0; i < 200000; i++) { s += f(...a); }\n" +
            "s;",
    };

    [ParamsSource(nameof(Cases))]
    public string Case = "";

    public static IEnumerable<string> Cases => Scripts.Keys;

    private string _src = "";
    private Chunk? _chunk;

    [GlobalSetup]
    public void Setup()
    {
        _src = Prelude + Scripts[Case];
        _chunk = JsCompiler.CompileForEval(new JsParser(_src).ParseProgram());

        // Fail fast if a case throws, so a broken script never masquerades as a
        // (mis)measured benchmark.
        RunCold();
    }

    [Benchmark(Baseline = true)]
    public JsValue Starling() => RunCold();

    [Benchmark]
    public JsValue Starling_Prepared() =>
        new JsVm(new JsRuntime()).Run(_chunk!);

    private JsValue RunCold() =>
        new JsVm(new JsRuntime()).Run(JsCompiler.CompileForEval(new JsParser(_src).ParseProgram()));
}
