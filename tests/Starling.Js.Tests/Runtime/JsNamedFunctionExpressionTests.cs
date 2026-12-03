using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Runtime;

/// <summary>
/// §15.2.5 InstantiateOrdinaryFunctionExpression — a named function
/// <em>expression</em> binds its own name (as an immutable binding) in a
/// dedicated function environment so the body can refer to itself for recursion
/// / self-reference. Starling previously left the name unbound, so references
/// resolved to <c>undefined</c>/the global.
///
/// Reproduces the mcmaster.com / jQuery-core blocker:
/// <c>var b = function e(t,n){ return new e.fn.init(t,n); };</c> — <c>e</c> was
/// undefined inside the body, so <c>new e.fn.init(...)</c> tried to construct
/// <c>undefined</c> (<c>not a constructor: undefined (new hint: 'init')</c>).
///
/// Spec rules covered:
/// - Only NON-arrow function <em>expressions</em> with a name get this binding.
/// - The self-name is shadowed by a same-named param or body var/function
///   declaration (§10.2.11) — those win.
/// - A nested closure (incl. arrow) referencing the name captures it correctly.
/// - The binding refers to the function instance actually executing.
/// - Anonymous function expressions and function declarations are unaffected.
/// </summary>
[TestClass]
public class JsNamedFunctionExpressionTests
{
    // --- Core repro: the bug from the WP ----------------------------------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Named_function_expression_name_is_bound_inside_its_body()
        // The literal repro from the bug report: must be "function", not "undefined".
        => Eval("var f = function g(){ return typeof g; }; f();").AsString.Should().Be("function");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Named_function_expression_supports_recursion_via_own_name()
        // factorial: the body recurses through its own expression name `f`.
        => Eval("var fac = function f(n){ return n<=1 ? 1 : n*f(n-1); }; fac(5);")
            .AsNumber.Should().Be(120);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Named_function_expression_jquery_core_shape_constructs_via_own_name()
        // The jQuery-core shape: `J` (the expression name) must be usable inside
        // the body to reach `J.fn.init`. Prior to the fix this threw
        // `not a constructor: undefined (new hint: 'init')`.
        => Eval(@"
            var j = function J(s){ return new J.fn.init(s); };
            j.fn = j.prototype = { init: function(s){ this.s = s; } };
            j.fn.init.prototype = j.fn;
            j('hi').s;
        ").AsString.Should().Be("hi");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Named_function_expression_self_name_refers_to_the_executing_instance()
        // The bound name is the function value itself: `g === g.prototype.constructor`
        // and calling it through the name yields the same closure.
        => Eval("var f = function g(){ return g === f; }; f();").AsBool.Should().BeTrue();

    // --- Shadowing (§10.2.11): param / body var / inner function win ------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Parameter_named_like_the_function_shadows_the_self_name()
        // A param named `g` shadows the self-name: `typeof g` sees the (number) arg.
        => Eval("var f = function g(g){ return typeof g; }; f(42);").AsString.Should().Be("number");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Body_var_named_like_the_function_shadows_the_self_name()
        // A body `var g` shadows the self-name; once assigned, `g` is the string.
        => Eval("var f = function g(){ var g = 'shadow'; return g; }; f();")
            .AsString.Should().Be("shadow");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Inner_function_declaration_named_like_the_function_shadows_the_self_name()
        // A nested function declaration `g` shadows the self-name binding.
        => Eval("var f = function g(){ function g(){ return 7; } return g(); }; f();")
            .AsNumber.Should().Be(7);

    // --- Nested closure / arrow capture -----------------------------------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Nested_arrow_captures_the_self_name()
        // An inner arrow reads the self-name as an upvalue (Cell-backed).
        => Eval("var f = function g(){ var a = () => typeof g; return a(); }; f();")
            .AsString.Should().Be("function");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Nested_arrow_recursing_through_self_name_works()
        // The recursion runs through an inner arrow that closes over `f`.
        => Eval("var fac = function f(n){ var step = () => n<=1 ? 1 : n*f(n-1); return step(); }; fac(4);")
            .AsNumber.Should().Be(24);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Nested_ordinary_function_captures_the_self_name()
        // An inner ordinary function expression closes over the outer self-name.
        => Eval("var f = function g(){ var h = function(){ return typeof g; }; return h(); }; f();")
            .AsString.Should().Be("function");

    // --- No regression: anonymous expressions & declarations --------------

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Anonymous_function_expression_has_no_self_binding()
        // No name to bind; an unrelated free `g` still resolves to undefined.
        => Eval("var f = function(){ return typeof g; }; f();").AsString.Should().Be("undefined");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Self_name_is_not_visible_outside_the_function_expression()
        // §15.2.5: the name is scoped to the body only — invisible to the caller.
        => Eval("var f = function g(){ return 1; }; typeof g;").AsString.Should().Be("undefined");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Generator_function_expression_binds_its_own_name()
        // §15.2.5 applies to generator expressions too — `g` is bound in the body.
        => Eval("var f = function* g(){ yield typeof g; }; f().next().value;")
            .AsString.Should().Be("function");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Nested_function_declaration_sees_the_self_name()
        => Eval(@"
            (function e(t, r){
              function a(o){ if (!r[o]) { return typeof e + ':' + (e === self); } return 'x'; }
              var self = e;
              return a(0);
            })({}, []);
        ").AsString.Should().Be("function:true");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Every_nested_function_kind_sees_the_self_name()
        => Eval(@"
            var f = function e(){
              function decl(){ return e; }
              var expr = function(){ return e; };
              var arrow = () => e;
              var obj = { m(){ return e; } };
              function deep(){ return function(){ return () => e; }; }
              return [decl(), expr(), arrow(), obj.m(), deep()()()].every(function(x){ return x === f; });
            };
            f();
        ").AsBool.Should().BeTrue();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Parameter_default_closure_sees_the_self_name()
        => Eval(@"
            var probe;
            var f = function g(a = (probe = function(){ return g; })){};
            f();
            probe() === f;
        ").AsBool.Should().BeTrue();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Sloppy_eval_assignment_to_the_self_name_is_ignored()
        => Eval(@"
            var f = function g(){ eval('g = 1'); return g === f; };
            f();
        ").AsBool.Should().BeTrue();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Strict_eval_assignment_to_the_self_name_throws_TypeError()
        => Eval(@"
            var f = function g(){ 'use strict'; try { eval('g = 1'); return 'no error'; } catch (e) { return e.name; } };
            f();
        ").AsString.Should().Be("TypeError");

    // §19.2.1.4 — a sloppy eval declaration binds the name mutably in the
    // function's variable environment, which shadows the self-name.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_declaration_shadows_the_self_name()
        => Eval("(function e(){ eval('var e = 1'); return e; })();").AsNumber.Should().Be(1);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_over_the_self_name_takes_a_later_write_in_the_same_eval()
        => Eval("(function e(){ eval('var e = 1; e = 2'); return e; })();").AsNumber.Should().Be(2);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_without_initializer_over_the_self_name_takes_a_write()
        => Eval("(function e(){ eval('var e; e = 1'); return e; })();").AsNumber.Should().Be(1);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_over_the_self_name_takes_an_update()
        => Eval("(function e(){ eval('var e = 1; e++'); return e; })();").AsNumber.Should().Be(2);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_over_the_self_name_takes_a_write_from_a_later_eval()
        => Eval("(function e(){ eval('var e = 1'); eval('e = 2'); return e; })();").AsNumber.Should().Be(2);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_without_initializer_replaces_the_self_name_with_undefined()
        => Eval("(function e(){ eval('var e'); return typeof e; })();").AsString.Should().Be("undefined");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_over_the_self_name_takes_a_write_from_the_body()
        => Eval("(function e(){ eval('var e = 1'); e = 2; return e; })();").AsNumber.Should().Be(2);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_over_the_self_name_takes_a_write_from_a_nested_function()
        => Eval("(function e(){ eval('var e = 1'); (function(){ e = 3; })(); return e; })();").AsNumber.Should().Be(3);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_function_declaration_over_the_self_name_takes_a_write_from_the_body()
        => Eval("(function e(){ eval('function e(){}'); e = 2; return e; })();").AsNumber.Should().Be(2);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_over_an_outer_self_name_leaves_a_nested_same_named_function_immutable()
        => Eval("""
            (function e(){
              eval('var e = 1');
              var sloppy = (function e(){ e = 5; return typeof e; })();
              var strict = (function e(){ 'use strict'; try { e = 5; return 'no error'; } catch (x) { return x.name; } })();
              return sloppy + ',' + strict;
            })();
            """).AsString.Should().Be("function,TypeError");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_in_a_nested_function_does_not_replace_the_outer_self_name()
        => Eval("(function e(){ (function(){ e; eval('var e'); })(); return typeof e; })();")
            .AsString.Should().Be("function");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Pattern_and_loop_targets_do_not_write_the_self_name_in_sloppy_code()
        => Eval("""
            [
              (function e(){ [e] = [5]; return typeof e; })(),
              (function e(){ ({ a: e } = { a: 5 }); return typeof e; })(),
              (function e(){ for (e of [5]); return typeof e; })(),
              (function e(){ for (e in { k: 1 }); return typeof e; })(),
            ].join();
            """).AsString.Should().Be("function,function,function,function");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Pattern_and_loop_targets_throw_TypeError_on_the_self_name_in_strict_code()
        => Eval("""
            function run(f) { try { f(); return 'no error'; } catch (x) { return x.name; } }
            [
              run(function e(){ 'use strict'; [e] = [5]; }),
              run(function e(){ 'use strict'; for (e of [5]); }),
            ].join();
            """).AsString.Should().Be("TypeError,TypeError");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Pattern_target_writes_an_eval_var_over_the_self_name()
        => Eval("(function e(){ eval('var e = 1'); [e] = [5]; return e; })();")
            .AsNumber.Should().Be(5);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Delete_removes_an_eval_var_over_the_self_name_and_reveals_the_function()
        => Eval("""
            var f = function e(){
              eval('var e = 1');
              var deleted = delete e;
              e = 3;
              return [deleted, e === f, delete e].join();
            };
            f();
            """).AsString.Should().Be("true,true,false");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Logical_assignment_keeps_the_self_name_immutable()
        => Eval("""
            var f = function fn(){ fn &&= true; fn ??= 1; return fn === f; };
            var g = function fn(){ 'use strict'; try { fn &&= 1; return 'no error'; } catch (x) { return x.name; } };
            f() + ',' + g();
            """).AsString.Should().Be("true,TypeError");

    // §15.4.4 DefineMethod — a method definition has no own name binding, so
    // the name inside the method resolves to the outer binding.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-definemethod", "15.4.4")]
    [SpecFact]
    public void Object_literal_method_does_not_bind_its_own_name()
        => Eval(@"
            function clone(a){ return 'outer:' + a; }
            var o = { clone(a){ return clone(a); } };
            o.clone(1);
        ").AsString.Should().Be("outer:1");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-definemethod", "15.4.4")]
    [SpecFact]
    public void Object_literal_generator_method_does_not_bind_its_own_name()
        => Eval(@"
            function make(){
              function run(){ return 'outer'; }
              return { run(){ return run(); }, *run2(){ yield typeof run2; } };
            }
            var o = make();
            o.run() + ',' + o.run2().next().value;
        ").AsString.Should().Be("outer,undefined");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-methoddefinitionevaluation", "15.4.5")]
    [SpecFact]
    public void Object_literal_accessors_do_not_bind_their_own_names()
        => Eval(@"
            var g = 'outer-g', s = 'outer-s', seen;
            var o = { get g(){ return g; }, set s(v){ seen = s; } };
            o.s = 1;
            o.g + ',' + seen;
        ").AsString.Should().Be("outer-g,outer-s");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-instantiateordinaryfunctionexpression", "15.2.5")]
    [SpecFact]
    public void Arrow_function_has_no_own_name_binding()
        // Arrows never have an own name — a free `g` resolves to undefined.
        => Eval("var f = () => typeof g; f();").AsString.Should().Be("undefined");

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
