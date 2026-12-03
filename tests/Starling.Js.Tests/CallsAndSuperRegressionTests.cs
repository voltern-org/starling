// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests;

/// <summary>
/// Regressions in for-in, checked by running scripts.
/// </summary>
[TestClass]
public class CallsAndSuperRegressionTests
{
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-forinofheadevaluation", "14.7.5.6 ForIn/OfHeadEvaluation")]
    [SpecFact]
    public void For_in_over_string_primitive_visits_index_keys()
        => Eval("""
            function keys(s) { var r = []; for (const k in s) { r.push(k); } return r.join(','); }
            keys('ab') + '|' + keys(5) + '|' + keys(true);
            """).AsString.Should().Be("0,1||");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-forinofheadevaluation", "14.7.5.6 ForIn/OfHeadEvaluation")]
    [SpecFact]
    public void For_in_over_primitive_skips_inherited_key_deleted_during_loop()
        => Eval("""
            String.prototype.extra1 = 1;
            String.prototype.extra2 = 2;
            var r = [];
            for (var k in 'a') { r.push(k); delete String.prototype.extra2; }
            delete String.prototype.extra1;
            r.join(',');
            """).AsString.Should().Be("0,extra1");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-enumerate-object-properties", "14.7.5.9 EnumerateObjectProperties")]
    [SpecFact]
    public void For_in_over_proxy_skips_deleted_key_without_calling_has_trap()
        => Eval("""
            var t = { a: 1, b: 2 };
            var hasCalls = 0;
            var p = new Proxy(t, { has(target, k) { hasCalls++; return k in target; } });
            var r = [];
            for (var k in p) { r.push(k); delete t.b; }
            r.join(',') + '|' + hasCalls;
            """).AsString.Should().Be("a|0");

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
