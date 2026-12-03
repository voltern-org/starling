using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Runtime;

/// <summary>
/// End-to-end (parse → compile → run) tests for B1b-1's modern syntax slice:
/// template literals and arrow functions.
/// </summary>
[TestClass]
public class JsModernSyntaxTests
{
    // ----------------------------------------------------- Template literals

    [TestMethod]
    public void Template_no_substitution_yields_string()
    {
        Eval("`hello world`;").AsString.Should().Be("hello world");
    }

    [TestMethod]
    public void Template_single_substitution()
    {
        Eval("var n = 7; `n is ${n}!`;").AsString.Should().Be("n is 7!");
    }

    [TestMethod]
    public void Template_multiple_substitutions_with_middle()
    {
        Eval("var a = 1, b = 2; `${a}+${b}=${a+b}`;").AsString.Should().Be("1+2=3");
    }

    [TestMethod]
    public void Template_with_arithmetic_substitution()
    {
        Eval("`sum: ${1 + 2 * 3}`;").AsString.Should().Be("sum: 7");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-template-literals-runtime-semantics-evaluation", "13.2.8.6 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void Template_substitution_converts_objects_with_the_string_hint()
    {
        // `${o}` is ToString(o), so toString wins over valueOf, and each
        // substitution converts before the next one is evaluated.
        Eval("""
            var log = [];
            function mk(n) { return { toString() { log.push('s' + n); return 'S' + n; }, valueOf() { log.push('v' + n); return 'V'; } }; }
            `${mk(1)}-${(log.push('e2'), mk(2))}` + '|' + log.join(',');
            """).AsString.Should().Be("S1-S2|s1,e2,s2");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-template-literals-runtime-semantics-evaluation", "13.2.8.6 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void Template_substitution_of_a_symbol_throws_type_error()
    {
        Eval("""
            try { `${Symbol('s')}`; 'no throw'; } catch (e) { e.constructor.name; }
            """).AsString.Should().Be("TypeError");
    }

    [TestMethod]
    public void Template_preserves_literal_newlines()
    {
        Eval("`one\ntwo`;").AsString.Should().Be("one\ntwo");
    }

    [TestMethod]
    public void Unicode_escape_in_identifier_resolves_same_binding()
    {
        Eval(@"const hello = 123; hell\u{6F};").AsNumber.Should().Be(123);
    }

    // -------------------------------------------------------- Arrow functions

    [TestMethod]
    public void Arrow_concise_body_single_param_no_parens()
    {
        // x => x * 2
        Eval("var dbl = x => x * 2; dbl(21);").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Arrow_concise_body_parenthesized_params()
    {
        Eval("var add = (a, b) => a + b; add(3, 4);").AsNumber.Should().Be(7);
    }

    [TestMethod]
    public void Arrow_block_body_with_return()
    {
        Eval("var f = (x) => { return x + 1; }; f(10);").AsNumber.Should().Be(11);
    }

    [TestMethod]
    public void Arrow_with_zero_params()
    {
        Eval("var nul = () => 42; nul();").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Arrow_inside_call_argument()
    {
        Eval(@"
            function apply(fn, x) { return fn(x); }
            apply(n => n * n, 5);
        ").AsNumber.Should().Be(25);
    }

    // -------------------------------------------------- Object literal extras

    [TestMethod]
    public void Object_method_shorthand_callable_on_receiver()
    {
        var v = Eval(@"
            var o = {
                x: 7,
                add(n) { return this.x + n; }
            };
            o.add(3);
        ");
        v.AsNumber.Should().Be(10);
    }

    [TestMethod]
    public void Object_shorthand_property_uses_outer_binding()
    {
        Eval(@"
            var name = 'starling';
            var version = 1;
            var pkg = { name, version };
            pkg.name + '-' + pkg.version;
        ").AsString.Should().Be("starling-1");
    }

    [TestMethod]
    public void Object_spread_copies_enumerable_own_props()
    {
        Eval(@"
            var a = { x: 1, y: 2 };
            var b = { ...a, y: 99, z: 3 };
            b.x + ',' + b.y + ',' + b.z;
        ").AsString.Should().Be("1,99,3");
    }

    [TestMethod]
    public void Computed_object_key_resolves_dynamically()
    {
        Eval(@"
            var k = 'dyn';
            var o = { [k + 'Key']: 42 };
            o.dynKey;
        ").AsNumber.Should().Be(42);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-async-arrow-function-definitions", "15.9 Async Arrow Function Definitions")]
    [SpecFact]
    public void Async_before_a_line_terminator_is_an_identifier()
    {
        Eval("var async = 'a', x = 'b'; var r = async\nx => x; r").AsString.Should().Be("a");
        Eval("var async = 'a'; var g = async\nfunction h() {} typeof h + ':' + g")
            .AsString.Should().Be("function:a");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-left-hand-side-expressions", "13.3 Left-Hand-Side Expressions")]
    [SpecFact]
    public void New_with_a_tagged_template_calls_the_tag_then_constructs()
        => Eval("function tag(s) { return function C() { this.v = s[0]; }; } (new tag`x`).v")
            .AsString.Should().Be("x");

    // ----------------------------------------------------- Helpers

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
