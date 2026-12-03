using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Runtime;

/// <summary>
/// Function declarations nested inside a function *expression*, arrow, or IIFE
/// must be hoisted and bound as locals of that function — exactly as for a
/// function-declaration body (§14.1.18 / §10.2.11 FunctionDeclarationInstantiation).
/// Regression for the bug where such declarations were never bound, so calls to
/// them compiled to (undefined) global lookups — breaking all IIFE/webpack code.
/// </summary>
[TestClass]
public class JsFunctionHoistingTests
{
    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    public void Decl_inside_function_expression_is_callable()
        => Eval("var f=function(){function g(x){return x+1;}return g(41);}; f()").AsNumber.Should().Be(42);

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    public void Decl_inside_iife_is_callable()
        => Eval("(function(){function g(x){return x+1;}return g(41);})()").AsNumber.Should().Be(42);

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    public void Decl_inside_arrow_body_is_callable()
        => Eval("(()=>{function g(x){return x+1;}return g(41);})()").AsNumber.Should().Be(42);

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    public void Decl_in_expression_is_hoisted_before_its_textual_position()
        => Eval("(function(){var a=g(41);function g(x){return x+1;}return a;})()").AsNumber.Should().Be(42);

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    public void Decl_in_expression_closes_over_outer_var()
        => Eval("(function(){var x=0;function set(){x=5;}set();return x;})()").AsNumber.Should().Be(5);

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    public void Webpack_shape_require_passed_into_module_via_call()
        => Eval(@"(function(mods){
                    function req(i){var m={exports:{}};mods[i].call(m.exports,m,m.exports,req);return m.exports;}
                    return req(0);
                  })([function(module,exports,req){exports.v=42;}]).v").AsNumber.Should().Be(42);

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    public void Sibling_function_can_call_a_later_defined_sibling_inside_a_function_scope()
        // Forward reference between sibling function declarations: `a` calls `b`
        // which is declared AFTER it. All sibling names must be hoisted before
        // any body is compiled, else `b` compiles to an (undefined) global.
        // (Real-world: Google Analytics' gtag.js does exactly this.)
        => Eval("(function(){ function a(){ return b(); } function b(){ return 9; } return a(); })()")
            .AsNumber.Should().Be(9);

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    public void Multiple_siblings_forward_reference_a_last_defined_sibling()
        => Eval("(function(){ function m(){return n();} function o(){return n();} function n(){return 5;} return m()+o(); })()")
            .AsNumber.Should().Be(10);

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-block-level-function-declarations-web-legacy-compatibility-semantics", "B.3.2.1 Changes to FunctionDeclarationInstantiation")]
    public void Sloppy_block_function_is_undefined_before_its_block_and_set_after()
        => Eval("(function () { var before = typeof f; { function f() {} } return before + ':' + typeof f; })()")
            .AsString.Should().Be("undefined:function");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-block-level-function-declarations-web-legacy-compatibility-semantics", "B.3.2.1 Changes to FunctionDeclarationInstantiation")]
    public void Sloppy_block_function_in_a_block_that_does_not_run_stays_undefined()
        => Eval("(function () { if (false) { function f() {} } return typeof f; })()")
            .AsString.Should().Be("undefined");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-block-level-function-declarations-web-legacy-compatibility-semantics", "B.3.2.1 Changes to FunctionDeclarationInstantiation")]
    public void Let_between_the_block_and_the_function_scope_suppresses_the_var()
        => Eval("(function () { { let f = 1; { function f() {} } } return typeof f; })()")
            .AsString.Should().Be("undefined");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-variablestatements-in-catch-blocks", "B.3.4 VariableStatements in Catch Blocks")]
    public void Block_function_inside_a_catch_with_the_same_parameter_name_writes_the_var()
        => Eval("(function () { try { throw 0; } catch (f) { { function f() {} } } return typeof f; })()")
            .AsString.Should().Be("function");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarations-in-ifstatement-statement-clauses", "B.3.3 FunctionDeclarations in IfStatement Statement Clauses")]
    public void Function_declaration_as_an_if_clause_binds_the_var_when_the_clause_runs()
        => Eval("(function () { if (true) function f() {} if (false) function g() {} return typeof f + ':' + typeof g; })()")
            .AsString.Should().Be("function:undefined");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-block-level-function-declarations-web-legacy-compatibility-semantics", "B.3.2.1 Changes to FunctionDeclarationInstantiation")]
    public void Strict_block_function_stays_in_its_block()
        => Eval("(function () { 'use strict'; { function f() {} } return typeof f; })()")
            .AsString.Should().Be("undefined");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-block-duplicates-allowed-static-semantics", "B.3.2.4 Changes to Block Static Semantics: Early Errors")]
    public void Sloppy_duplicate_block_functions_keep_the_last()
    {
        Eval("(function () { { function f() { return 1; } function f() { return 2; } } return f(); })()")
            .AsNumber.Should().Be(2);
        Eval("(function () { switch (1) { case 1: function f() { return 1; } default: function f() { return 2; } } return f(); })()")
            .AsNumber.Should().Be(2);
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-block-level-function-declarations-web-legacy-compatibility-semantics", "B.3.2.1 Changes to FunctionDeclarationInstantiation")]
    public void Block_function_named_like_a_parameter_does_not_replace_it()
        => Eval("(function (f) { { function f() {} } return typeof f; })(1)").AsString.Should().Be("number");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-labelled-function-declarations", "B.3.1 Labelled Function Declarations")]
    public void Labelled_function_binds_in_the_enclosing_scope()
        => Eval("(function () { a: b: function f() { return 3; } return f(); })()").AsNumber.Should().Be(3);

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-variablestatements-in-catch-blocks", "B.3.4 VariableStatements in Catch Blocks")]
    public void Script_top_var_in_a_catch_with_the_same_name_writes_the_parameter()
        => Eval("try { throw 1; } catch (x) { var x = 2; } typeof x").AsString.Should().Be("undefined");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.3 EvalDeclarationInstantiation")]
    public void Global_direct_eval_var_captured_by_a_function_is_a_global_property()
        => Eval("eval('var x = 1; function g() { return x; }'); typeof x").AsString.Should().Be("number");

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-web-compat-globaldeclarationinstantiation", "B.3.2.2 Changes to GlobalDeclarationInstantiation")]
    public void Block_function_in_a_with_body_binds_the_var_not_the_with_object()
    {
        Eval("""
            var o = { f: 'o' }, before;
            with (o) { before = typeof Object.getOwnPropertyDescriptor(globalThis, 'f'); { function f() { return 'fn'; } } }
            [before, o.f, f()].join()
            """).AsString.Should().Be("object,o,fn");
        Eval("(function () { var o = {}; with (o) { function g() {} } return typeof g + ':' + ('g' in o); })()")
            .AsString.Should().Be("function:false");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-web-compat-functiondeclarationinstantiation", "B.3.2.1 Changes to FunctionDeclarationInstantiation")]
    public void Block_function_is_copied_to_the_var_when_its_declaration_runs()
    {
        Eval("(function () { var r = []; { r.push(typeof f); function f() {} r.push(typeof f); } return r.join() + ':' + typeof f; })()")
            .AsString.Should().Be("function,function:function");
        Eval("(function () { var r = [typeof f]; { r.push(typeof f); f = 1; function f() {} } return r.join() + ':' + f; })()")
            .AsString.Should().Be("undefined,function:1");
        Eval("var r = [typeof g]; { r.push(String(Object.getOwnPropertyDescriptor(globalThis, 'g').value)); function g() {} } r.push(typeof g); r.join()")
            .AsString.Should().Be("undefined,undefined,function");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-web-compat-evaldeclarationinstantiation", "B.3.2.3 Changes to EvalDeclarationInstantiation")]
    public void Eval_block_function_leaves_a_caller_block_binding_unchanged()
    {
        // A caller binding between the eval and the function's variable
        // environment suppresses the var copy without an error.
        Eval("(function () { const f = 1; eval('with ({}) { function f() {} }'); return typeof f; })()")
            .AsString.Should().Be("number");
        Eval("(function () { let f = 1; eval('{ function f() {} }'); return typeof f; })()")
            .AsString.Should().Be("number");
        Eval("(function () { try { throw 1; } catch (e) { let f = 1; eval('{ function f() {} }'); return typeof f; } })()")
            .AsString.Should().Be("number");
        Eval("(function () { var r; { const f = 1; eval('{ function f() {} }'); r = typeof f; } return r + ':' + typeof f; })()")
            .AsString.Should().Be("number:undefined");
        Eval("{ let g = 1; eval('{ function g() {} }'); } typeof g").AsString.Should().Be("undefined");
        // A catch parameter does not hide an outer blocking let of the same name.
        Eval("{ let f = 1; try { throw 2; } catch (f) { eval('with ({}) { function f() {} }'); } } typeof f")
            .AsString.Should().Be("undefined");
        Eval("(function () { let f = 1; try { throw 2; } catch (f) { eval('{ function f() {} }'); } return typeof f; })()")
            .AsString.Should().Be("number");
        // Controls: a var or parameter of the caller receives the function.
        Eval("(function () { var f = 1; eval('with ({}) { function f() {} }'); return typeof f; })()")
            .AsString.Should().Be("function");
        Eval("(function (f) { eval('{ function f() {} }'); return typeof f; })(1)")
            .AsString.Should().Be("function");
        Eval("(function (f = 1) { eval('{ function f() {} }'); return typeof f; })()")
            .AsString.Should().Be("function");
        // §B.3.4 — a catch parameter does not suppress the var.
        Eval("try { throw 1; } catch (f) { eval('{ function f() {} }'); } typeof f")
            .AsString.Should().Be("function");
        // A function created by eval code has its own variable environment.
        Eval("(function () { const f = 1; return eval(\"(function (f) { eval('{ function f() {} }'); return typeof f; })(2)\"); })()")
            .AsString.Should().Be("function");
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
