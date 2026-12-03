using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Runtime;

/// <summary>
/// The `for` header's [NoIn] grammar restriction (which disambiguates
/// `for (x in y)` from `for (expr;;)`) must NOT propagate into nested function /
/// arrow bodies inside a for-initializer expression — those are [+In]. Minified
/// bundles (mcmaster.com / jQuery) emit `for(!function(){ … "k" in o … }(); …)`.
/// </summary>
[TestClass]
public class JsForHeaderNoInTests
{
    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-for-statement", "14.7.4 The for Statement")]
    public void In_operator_is_allowed_inside_a_function_body_in_a_for_initializer()
        => Eval("var r=''; for(!function(){ var a={x:1}; if('x' in a) r='Y'; }(); false; ){} r")
            .AsString.Should().Be("Y");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-for-statement", "14.7.4 The for Statement")]
    public void In_operator_in_an_arrow_concise_body_in_a_for_initializer_needs_parentheses()
    {
        // §15.3 — ConciseBody[?In] keeps the header's [~In]; a block body or a
        // parenthesized expression lifts it.
        Eval("var r=false; for(var f=()=>('x' in {x:1}); !r; r=true){ r = f(); } r").AsBool.Should().BeTrue();
        Eval("var r=false; for(var f=()=>{ return 'x' in {x:1}; }; !r; r=true){ r = f(); } r").AsBool.Should().BeTrue();
        var bare = () => new JsParser("for(var f=()=>'x' in {x:1}; ;) break;").ParseProgram();
        bare.Should().Throw<JsParseException>();
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-for-statement", "14.7.4 The for Statement")]
    public void In_operator_is_allowed_where_the_grammar_says_plus_In_in_a_for_initializer()
    {
        // Arguments, object property values, and parameter and binding-element
        // initializers are [+In] even inside a for header or a concise body.
        string[] sources =
        [
            "for (var f = () => g('x' in {}); false;) ;",
            "for (var f = () => (a = 'x' in {}) => a; false;) ;",
            "for (var f = () => 0 || {a: 'x' in {}}; false;) ;",
            "for (var f = () => function (a = 'x' in {}) {}; false;) ;",
            "for (var f = () => new G(...['x' in {}], 'x' in {}); false;) ;",
            "for (var f = () => ({a = 'x' in {}} = {}); false;) ;",
            "for (var x = g('x' in {}); false;) ;",
            "for (var x = {...'x' in {}, a: 'x' in {}}; false;) ;",
            "for (var [a = 'x' in {}] = []; false;) ;",
            "for (var {a = 'x' in {}, b: c = 'x' in {}} = {}; false;) ;",
            "for (var f = () => class { x = 'x' in {}; static y = 'x' in {}; #z = 'x' in {}; }; false;) ;",
            "for (var f = () => class { accessor x = 'x' in {}; }; false;) ;",
            "class C extends Object { m() { for (var f = () => super['x' in {}]; false;) ; } }",
        ];
        foreach (var source in sources)
        {
            var parse = () => new JsParser(source).ParseProgram();
            parse.Should().NotThrow(source);
        }

        // Controls: an `in` outside those boundaries still ends the initializer.
        string[] controls =
        [
            "for (var f = () => class { x = 0 }.x in {}; false;) ;",
            "for (var f = () => g('x') in {}; false;) ;",
            "for (var f = () => c ? 0 : 'x' in {}; false;) ;",
        ];
        foreach (var source in controls)
        {
            var parse = () => new JsParser(source).ParseProgram();
            parse.Should().Throw<JsParseException>(source);
        }

        Eval("var r; for (var o = {v: 'x' in {x: 1}}; r === undefined;) { r = o.v; } r").AsBool.Should().BeTrue();
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-for-statement", "14.7.4 The for Statement")]
    public void For_in_loop_still_parses_after_the_fix()
        => Eval("var s=''; for(var k in {a:1,b:2}) s+=k; s").AsString.Should().Be("ab");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-for-statement", "14.7.4 The for Statement")]
    public void Plain_for_with_no_in_in_init_still_parses()
        => Eval("var n=0; for(var i=0; i<3; i++) n++; n").AsNumber.Should().Be(3);

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
