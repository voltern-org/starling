using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests;

/// <summary>
/// wp:M3-72 — direct eval caller-scope read/write access and the §19.2.1.3
/// EvalDeclarationInstantiation early errors. A direct eval(...) call resolves
/// free identifiers against the calling function's live variable environment
/// (params / let / const / var) and rejects a var/function declaration in the
/// eval'd code that would collide with one of the caller's lexical bindings.
/// Indirect eval stays global-scoped (no caller access).
/// </summary>
[TestClass]
public class DirectEvalCallerScopeTests
{
    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }

    /// <summary>Run source expecting a JsThrow whose error object has the given
    /// constructor name (SyntaxError / ReferenceError / ...).</summary>
    private static void EvalThrows(string src, string expectedName)
    {
        try
        {
            Eval(src);
        }
        catch (JsThrow jt)
        {
            var actual = jt.Value.IsObject
                ? JsValue.ToStringValue(AbstractOperations.Get(new JsVm(new JsRuntime()), jt.Value.AsObject, "name"))
                : JsValue.ToStringValue(jt.Value);
            actual.Should().Be(expectedName);
            return;
        }
        Assert.Fail("Expected a " + expectedName + " from `" + src + "`, but no exception was thrown.");
    }

    // ---- Script-top direct eval (no enclosing function) ---------------------

    [TestMethod]
    public void Direct_eval_at_script_top_reads_global_var()
        // At script top-level a `var` binds on the global object; a direct eval
        // there must still see it (through the global fallback, since script-top
        // bindings are not function locals).
        => Eval("var g = 5; eval('g + 100');").AsNumber.Should().Be(105);

    [TestMethod]
    public void Direct_eval_at_script_top_does_not_crash_on_toplevel_let()
        // Regression: the scope descriptor must not mis-address a script-top
        // let/const as a function local slot (they live on the global object).
        => Eval("let tl = 9; eval('1 + 1');").AsNumber.Should().Be(2);

    // ---- Caller-local READ access -------------------------------------------

    [TestMethod]
    public void Direct_eval_reads_caller_var()
        => Eval("(function(){ var x = 42; return eval('x'); })();")
            .AsNumber.Should().Be(42);

    [TestMethod]
    public void Direct_eval_reads_caller_let()
        => Eval("(function(){ let x = 7; return eval('x + 1'); })();")
            .AsNumber.Should().Be(8);

    [TestMethod]
    public void Direct_eval_reads_caller_const()
        => Eval("(function(){ const k = 5; return eval('k * 2'); })();")
            .AsNumber.Should().Be(10);

    [TestMethod]
    public void Direct_eval_assignment_to_caller_const_throws_TypeError()
        => EvalThrows("(function(){ const k = 5; eval('k = 6'); })();", "TypeError");

    [TestMethod]
    public void Direct_eval_reads_caller_param()
        => Eval("(function(p){ return eval('p * 2'); })(21);")
            .AsNumber.Should().Be(42);

    [TestMethod]
    public void Direct_eval_writes_caller_var_live()
        => Eval("(function(){ var x = 1; eval('x = 99'); return x; })();")
            .AsNumber.Should().Be(99);

    [TestMethod]
    [DataRow("function f(){var x=1; eval(\"eval('var x=5')\"); return x} f()", "5")]
    [DataRow("function f(){let x; try{eval(\"eval('var x')\"); return 'none'}catch(e){return e.name}} f()", "SyntaxError")]
    [DataRow("function f(){eval(\"eval('var fresh=9')\"); return fresh} f()", "9")]
    [DataRow("function f(){var get=()=>fresh; eval(\"eval('var fresh=9')\"); return get()} f()", "9")]
    [DataRow("function f(){var x=1; eval(\"eval('function x(){return 7}')\"); return x()} f()", "7")]
    [DataRow("function f(){var x=1; eval(\"'use strict'; eval('var x=5')\"); return x} f()", "1")]
    [DataRow("function f(){var x=1; eval(\"(function(){eval('var x=5')})()\"); return x} f()", "1")]
    [DataRow("function f(){eval(\"(function(){eval('var fresh=9')})()\"); return typeof fresh} f()", "undefined")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "EvalDeclarationInstantiation")]
    public void Nested_eval_respects_the_callers_variable_environment(string script, string expected)
        => JsValue.ToStringValue(Eval(script)).Should().Be(expected);

    [TestMethod]
    public void Direct_eval_reads_captured_caller_local()
        // x is captured by an inner closure (Cell storage); direct eval must
        // read through the same live cell.
        => Eval("(function(){ var x = 3; var f = () => x; eval('x = 8'); return f(); })();")
            .AsNumber.Should().Be(8);

    // ---- EvalDeclarationInstantiation early errors --------------------------

    [TestMethod]
    public void Direct_eval_var_colliding_with_caller_let_throws_SyntaxError()
        => EvalThrows("(function(){ { let x; { eval('var x;'); } } })();", "SyntaxError");

    [TestMethod]
    public void Direct_eval_var_arguments_colliding_with_caller_let_arguments_throws()
        => EvalThrows("(function f(p){ let arguments; eval('var arguments'); })(1);", "SyntaxError");

    [TestMethod]
    public void Strict_direct_eval_var_does_not_collide_with_caller_let()
        // A strict direct eval gets its OWN variable environment, so its var x
        // does not collide with the caller's lexical x.
        => Eval("(function(){ { let x; { return eval('\"use strict\"; var x; 1'); } } })();")
            .AsNumber.Should().Be(1);

    [TestMethod]
    public void Strict_direct_eval_var_eval_throws_SyntaxError()
        => EvalThrows("(function(){ eval('\"use strict\"; var eval;'); })();", "SyntaxError");

    // ---- Indirect eval stays global-scoped ----------------------------------

    [TestMethod]
    public void Indirect_eval_cannot_see_caller_param()
        // (0, eval) / aliased eval is indirect: caller's p is invisible, so
        // `typeof p` is "undefined" (no caller-scope access).
        => Eval("(function(p){ var g = eval; return g('typeof p'); })(5);")
            .AsString.Should().Be("undefined");

    [TestMethod]
    public void Indirect_eval_reading_caller_local_throws_ReferenceError()
        => EvalThrows("(function(p){ var g = eval; return g('p'); })(5);", "ReferenceError");

    // ---- wp:M3-73 — eval injects its OWN var/function into the caller ----------

    [TestMethod]
    public void Direct_eval_var_is_readable_in_caller_after()
        // §19.2.1.3 — a non-strict direct eval's top-level `var x` binds in the
        // CALLER's var-environment, so the caller sees it after eval returns.
        => Eval("(function(){ eval('var x = 1;'); return x; })();")
            .AsNumber.Should().Be(1);

    [TestMethod]
    public void Direct_eval_function_is_callable_in_caller_after()
        // A non-strict direct eval's top-level function declaration binds in the
        // caller and is callable after eval returns.
        => Eval("(function(){ eval('function f(){ return 33; }'); return f(); })();")
            .AsNumber.Should().Be(33);

    [TestMethod]
    public void Direct_eval_function_hoists_callable_inside_eval()
        // The injected function hoists to the top of the eval body, callable
        // before its textual position (var-env-func-init-local-new shape).
        => Eval("(function(){ var t; eval('t = f(); function f(){ return 7; }'); return t; })();")
            .AsNumber.Should().Be(7);

    [TestMethod]
    public void Direct_eval_var_new_binding_seeds_undefined_before_init()
        // var-env-var-init-local-new shape: `initial = x` reads the hoisted
        // (undefined) binding, then `x = 4` mutates it.
        => Eval("(function(){ var initial, post; eval('initial = x; x = 4; post = x; var x;'); return (initial === undefined && post === 4) ? 1 : 0; })();")
            .AsNumber.Should().Be(1);

    [TestMethod]
    public void Direct_eval_function_updates_existing_caller_var()
        // var-env-func-init-local-update shape: caller `var f = 88`; the eval's
        // `function f(){}` updates the EXISTING caller binding.
        => Eval("(function(){ var f = 88; var initial; eval('initial = f; function f(){ return 33; }'); return initial(); })();")
            .AsNumber.Should().Be(33);

    [TestMethod]
    public void Direct_eval_var_redeclaration_is_idempotent()
        // var-env-var-init-local-exstng shape: caller `var x = 44443`; the eval's
        // bare `var x;` re-declaration has no effect.
        => Eval("(function(){ var x = 44443; var initial; eval('initial = x; var x;'); return initial; })();")
            .AsNumber.Should().Be(44443);

    [TestMethod]
    public void Strict_direct_eval_does_not_leak_var_into_caller()
        // var-env-var-strict-source shape: a strict direct eval keeps its OWN
        // var-environment, so its `var x = 1` does not touch the caller's `x`.
        => Eval("(function(){ var x = 0; (function(){ eval('\"use strict\"; var x = 1;'); })(); return x; })();")
            .AsNumber.Should().Be(0);

    [TestMethod]
    public void Strict_direct_eval_var_does_not_leak_to_caller_or_global()
        => Eval("""
            (function(){
              var inside = eval('"use strict"; var sx = 1; sx;');
              return inside + ':' + typeof sx;
            })() + ':' + typeof sx;
            """).AsString.Should().Be("1:undefined:undefined");

    [TestMethod]
    public void Strict_direct_eval_function_is_local_to_eval_body()
        => Eval("""
            (function(){
              var inside = eval('"use strict"; function sf(){ return 2; } typeof sf;');
              return inside + ':' + typeof sf;
            })() + ':' + typeof sf;
            """).AsString.Should().Be("function:undefined:undefined");

    [TestMethod]
    public void Direct_eval_lexical_declarations_are_local_to_eval_body()
        => Eval("""
            (function(){
              var inside = eval('let lx = 3; const ly = 4; lx + ly;');
              return inside + ':' + typeof lx + ':' + typeof ly;
            })();
            """).AsString.Should().Be("7:undefined:undefined");

    [TestMethod]
    public void Indirect_eval_var_binds_globally()
        // An indirect eval's `var x` binds on the GLOBAL object (not the caller),
        // so it is visible globally after the call.
        => Eval("(function(){ var g = eval; g('var giev2 = 9;'); })(); giev2;")
            .AsNumber.Should().Be(9);

    [TestMethod]
    public void Direct_eval_var_not_leaked_to_global()
        // The injected caller var must NOT also become a global.
        => Eval("(function(){ eval('var dlocal = 1;'); })(); typeof dlocal;")
            .AsString.Should().Be("undefined");

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-evaldeclarationinstantiation", "EvalDeclarationInstantiation")]
    public void Direct_eval_var_pattern_and_for_of_head_write_the_caller_var()
        => Eval("""
            (function () {
              var a = 0, b = 0, c = 0, r = '';
              eval('var [a] = [1]; var { x: b } = { x: 2 }; for (var c of [3, 4]) { r += c; }');
              return [a, b, c, r].join();
            })();
            """).AsString.Should().Be("1,2,4,34");

    // A direct eval sees the bindings of every enclosing function, also the
    // ones its own function does not name outside the eval.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1")]
    [SpecFact]
    public void Direct_eval_in_inner_function_reads_and_writes_outer_function_bindings()
        => Eval("""
            function outer(a){
              var x = 1;
              let y = 2;
              function inner(){ return eval('x + y + a'); }
              var arrow = () => eval('x = 10; y');
              function deep(){ return function(){ return eval('typeof x + typeof inner'); }(); }
              return [inner(), arrow(), x, deep()].join();
            }
            outer(3);
            """).AsString.Should().Be("6,2,10,numberfunction");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1")]
    [SpecFact]
    public void Direct_eval_in_inner_function_reads_strict_outer_lexicals()
        => Eval("""
            function outer(){
              'use strict';
              const k = 4;
              { let b = 5; return (function(){ return eval('k * b'); })(); }
            }
            outer();
            """).AsNumber.Should().Be(20);

    // A function that direct eval code creates closes over the eval caller's
    // bindings, live, like any other nested function.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1")]
    [SpecFact]
    public void Function_created_by_direct_eval_closes_over_caller_bindings()
        => Eval("""
            function outer(){
              var x = 1;
              let y = 2;
              var get = eval('(function(){ return function(){ return x + y; }; })')();
              var set = eval('() => { y = 20; }');
              x = 10;
              set();
              return get() + ',' + y;
            }
            var r = [outer()];
            for (let a = 0; a < 2; a++) { r.push(eval('(function(){ return a; })')()); }
            r.join();
            """).AsString.Should().Be("30,20,0,1");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1")]
    [SpecFact]
    public void Nested_direct_eval_sees_the_outer_eval_caller_bindings()
        => Eval("""
            function outer(){
              var g = 'outer';
              return eval("var g = 'eval'; eval('g') + ',' + eval('(function(){ return eval(\\'g\\'); })()')");
            }
            outer();
            """).AsString.Should().Be("eval,eval");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Function_created_by_direct_eval_reads_and_loses_an_eval_var()
        => Eval("""
            var read, before;
            (function(){ eval('read = function(){ return x; }; var x = 5; before = read(); delete x;'); })();
            var after;
            try { after = read(); } catch (e) { after = e.name; }
            before + ',' + after;
            """).AsString.Should().Be("5,ReferenceError");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function-calls-runtime-semantics-evaluation", "13.3.6.1")]
    [SpecFact]
    public void Direct_eval_with_spread_arguments_reads_the_caller_scope()
        => Eval("""
            (function(){ var x = 'local'; return eval(...['x']) + ',' + eval(...[], 'x', 1); })();
            """).AsString.Should().Be("local,local");

    // A spread or long argument list keeps a direct-eval candidate in tail
    // position a tail call when the callee is not the eval intrinsic.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-preparefortailcall", "15.10.3 PrepareForTailCall")]
    [SpecFact]
    public void Spread_eval_candidate_in_tail_position_is_a_tail_call()
        => Eval("""
            var spread = function (n) { 'use strict'; return n === 0 ? 'spread' : eval(...[n - 1]); };
            var many = new Function('n', "'use strict'; return n === 0 ? 'many' : eval(n - 1, " + Array(300).fill(0).join(',') + ");");
            var r = [];
            eval = spread; r.push(eval(20000));
            eval = many; r.push(eval(20000));
            r.join();
            """).AsString.Should().Be("spread,many");

    // A direct-eval candidate that is not the eval intrinsic and cannot replace
    // its frame (inside try, or not in tail position) is an ordinary call and
    // has the same call depth.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function-calls-runtime-semantics-evaluation", "13.3.6.1")]
    [SpecFact]
    public void Eval_candidate_that_is_not_eval_has_ordinary_call_depth()
        => Eval("""
            var r = [];
            eval = function (n) { 'use strict'; try { return n === 0 ? 'try' : eval(...[n - 1]); } catch (e) { return e.name; } };
            r.push(eval(2000));
            eval = function (n) { 'use strict'; if (n === 0) { return 'spread'; } var v = eval(...[n - 1]); return v; };
            r.push(eval(2000));
            eval = function (n) { 'use strict'; try { return n === 0 ? 'plain' : eval(n - 1); } catch (e) { return e.name; } };
            r.push(eval(2000));
            r.join();
            """).AsString.Should().Be("try,spread,plain");

    // A call through the name `eval` is a direct eval whether the name is a
    // parameter, a local or a with-object property, and eval code inside a
    // `with` starts in that object environment.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function-calls-runtime-semantics-evaluation", "13.3.6.1")]
    [SpecFact]
    public void Eval_through_a_local_or_a_with_binding_is_direct()
        => Eval("""
            var a = 9, t = 'global';
            function viaArg(eval, s) { var a = 1; return eval(s); }
            function viaVar(f, s) { var eval = f; var a = 1; return eval(s); }
            function viaWith(obj, s) { var f; with (obj) { f = function () { var a = 1; return eval(s); }; } return f(); }
            function inWith() { var t = 'local'; with ({}) return eval('t'); }
            function withObject() { var o = { k: 1, x: 'o' }, x = 'l'; with (o) { eval('k = 5'); return eval('x') + o.k; } }
            function closure() { var y = 2; with ({}) { return eval('(function(){ return y; })')(); } }
            [viaArg(eval, 'a+1'), viaVar(eval, 'a+1'), viaWith(this, 'a+1'), viaWith({ eval: eval, a: -1000 }, 'a+1'),
              inWith(), withObject(), closure()].join();
            """).AsString.Should().Be("2,2,2,2,local,o5,2");

    // A `with` entered by eval code shadows the caller's bindings for reads,
    // writes and closures; only the object environments the caller function
    // captured from outside it are skipped for its own bindings.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getidentifierreference", "9.1.2.1")]
    [SpecFact]
    public void With_entered_by_eval_code_shadows_caller_bindings()
        => Eval("""
            var a = 9;
            function viaWith(obj, s) { var f; with (obj) { f = function () { var a = 1; return eval(s); }; } return f(); }
            var o = { a: -1000, eval: eval };
            [(function(){ var x = 1, p = { x: 2 }; eval('with (p) { x = 3 }'); return x + ':' + p.x; })(),
              (function(){ var x = 1; return eval('with ({ x: 2 }) x'); })(),
              (function(){ var x = 1; return eval('with ({ x: 2 }) (() => x)')(); })(),
              viaWith(o, 'with ({ a: 5 }) a'), viaWith(o, 'with ({}) a'), viaWith(o, '(() => a)()')].join();
            """).AsString.Should().Be("1:3,2,2,5,1,1");

    // §19.2.1.1 step 6 — new.target is valid in eval code only inside function
    // code, so an arrow outside any function cannot pass it to eval.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1")]
    [SpecFact]
    public void Direct_eval_of_new_target_in_top_level_arrow_is_a_SyntaxError()
        => EvalThrows("var f = () => eval('new.target'); f();", "SyntaxError");

    // The eval var lands in the inner function's variable environment and
    // shadows the outer binding there; the outer binding keeps its value.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_in_inner_function_shadows_outer_binding()
        => Eval("""
            function outer(){
              var x = 0;
              let y = 0;
              function inner(){
                eval('var x = 1; var y = 2;');
                return [x, y, (() => x)(), eval('y')].join();
              }
              return inner() + ':' + x + y;
            }
            outer();
            """).AsString.Should().Be("1,2,1,2:00");

    // §19.2.1.4 — the same holds for an outer function-expression name: the
    // inner function's eval var shadows it, and the outer name keeps the function.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Eval_var_in_inner_function_shadows_outer_function_expression_name()
        => Eval("""
            (function e(){
              var r = (function(){ eval('var e = 1'); return e; })();
              var s = (() => { eval('var e = 2'); return e; })();
              return [r, s, typeof e].join();
            })();
            """).AsString.Should().Be("1,2,function");

    // §9.1.2.1 — the nearest binding wins, whether it is declared or an eval var.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getidentifierreference", "9.1.2.1")]
    [SpecFact]
    public void Eval_var_of_an_outer_function_does_not_shadow_a_nearer_declared_var()
        => Eval("""
            function outer(){
              eval('var x = 1');
              return (function mid(){ var x = 2; return (function inner(){ return x; })(); })();
            }
            outer();
            """).AsNumber.Should().Be(2);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getidentifierreference", "9.1.2.1")]
    [SpecFact]
    public void Block_binding_of_the_caller_beats_the_callers_eval_var()
        => Eval("""
            function f(){ eval('var x = 1'); { let x = 2; return eval('x'); } }
            f();
            """).AsNumber.Should().Be(2);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-getidentifierreference", "9.1.2.1")]
    [SpecFact]
    public void Eval_var_of_a_middle_function_beats_an_outer_declared_var()
        => Eval("""
            function outer(){
              var x = 'outer';
              function mid(){
                eval("var x = 'mid'");
                function inner(){ return eval('x'); }
                return inner();
              }
              return mid();
            }
            outer();
            """).AsString.Should().Be("mid");

    // §13.15.2 step 1.c — a parenthesized target gets no NamedEvaluation.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-assignment-operators-runtime-semantics-evaluation", "13.15.2")]
    [SpecFact]
    public void Parenthesized_target_in_a_function_with_eval_skips_named_evaluation()
        => Eval("""
            function f(){ var x; eval(''); (function(){ (x) = function(){}; })(); return x.name; }
            f();
            """).AsString.Should().Be("");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-assignment-operators-runtime-semantics-evaluation", "13.15.2")]
    [SpecFact]
    public void Logical_assignment_writes_an_eval_var_over_an_upvalue()
        => Eval("""
            function f(){
              var x = 1;
              return (function(){ eval('var x = 0'); x ||= 5; return x; })() + ':' + x;
            }
            f();
            """).AsString.Should().Be("5:1");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-delete-operator-runtime-semantics-evaluation", "13.5.1.2")]
    [SpecFact]
    public void Delete_removes_an_eval_var_over_an_upvalue()
        => Eval("""
            function f(){
              var x = 1;
              return (function(){ eval('var x = 0'); var d = delete x; return d + ':' + x; })();
            }
            f();
            """).AsString.Should().Be("true:1");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1")]
    [SpecFact]
    public void Direct_eval_of_new_target_in_global_code_is_a_SyntaxError()
        => Eval("""
            var r = [];
            try { eval('new.target'); r.push('no error'); } catch (e) { r.push(e.name); }
            try { eval("eval('new.target')"); r.push('no error'); } catch (e) { r.push(e.name); }
            r.join();
            """).AsString.Should().Be("SyntaxError,SyntaxError");

    // §19.2.1.4 — an eval var injected into the caller does not change how a
    // same-named block lexical inside the eval code is captured.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.4")]
    [SpecFact]
    public void Block_let_in_eval_code_keeps_its_cell_beside_an_injected_var()
        => Eval("""
            [
              (function(){ return eval("var x; { let x = 1; let get = () => x; x = 2; get(); }"); })(),
              (function(){ return eval("var x; { let x = 1; let get = () => ++x; get(); get(); }"); })(),
            ].join();
            """).AsString.Should().Be("2,3");

    // §9.1.1.1.5 step 1 — a sloppy write through a Reference whose eval var
    // was deleted after it resolved recreates the binding in the same
    // environment; the outer binding is not written.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-declarative-environment-records-setmutablebinding-n-v-s", "9.1.1.1.5")]
    [SpecFact]
    public void Write_after_deleting_the_resolved_eval_var_recreates_it()
        => Eval("""
            [
              (function(){ var x = 1; return (function(){ eval('var x = 2'); x = (delete x, 3); return x; })() + ':' + x; })(),
              (function(){ var x = 1; return (function(){ eval('var x = 0'); x ||= (delete x, 3); return x; })() + ':' + x; })(),
              (function(){ var x = 1; return (function(){ eval('var x = 2'); x += (delete x, 3); return x; })() + ':' + x; })(),
              (function(){ var x = 1; return (function(){ eval('var x = 2'); x = (x = (delete x, eval('var x = 0'), 3), 4); return x; })() + ':' + x; })(),
              (function(){ var x = 1; return (function(){ eval('var x = 0'); x ||= (x ||= (delete x, eval('var x = 0'), 3), 4); return x; })() + ':' + x; })(),
            ].join();
            """).AsString.Should().Be("3:1,3:1,5:1,4:1,4:1");

    // §9.1.1.1.5 step 1.b — a strict write through a Reference whose eval var
    // was deleted after it resolved throws instead of recreating the binding.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-declarative-environment-records-setmutablebinding-n-v-s", "9.1.1.1.5")]
    [SpecFact]
    public void Strict_write_after_deleting_the_resolved_eval_var_throws()
        => EvalThrows("""
            (function(){
              var x = 1;
              (function(){
                eval('var x = 0');
                var h = function(){ delete x; };
                (function(){ 'use strict'; x = (h(), 2); })();
              })();
            })();
            """, "ReferenceError");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-classdefinitionevaluation", "15.7.14 ClassDefinitionEvaluation")]
    [SpecFact]
    public void Class_created_by_eval_code_sees_the_caller_and_eval_bindings()
        => Eval("""
            (function () {
              var v = "v";
              return eval(`
                var w = "w";
                class B {}
                class D extends B {
                  constructor() { super(); this.c = v + w; }
                  m() { return v + w; }
                  static s() { return v + w; }
                  f = v + w;
                  static g = v + w;
                  static { D.b = v + w; }
                }
                var d = new D();
                [d.c, d.m(), D.s(), d.f, D.g, D.b].join();
              `);
            })();
            """).AsString.Should().Be("vw,vw,vw,vw,vw,vw");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-declarative-environment-records-setmutablebinding-n-v-s", "9.1.1.1.5 SetMutableBinding")]
    [SpecFact]
    public void Strict_write_to_an_eval_var_deleted_by_the_right_side_throws()
        => Eval("""
            function g1() {
              eval('var x = 1');
              function h() {
                eval('var x = 10');
                function del() { return delete x; }
                var f = function () { 'use strict'; x = (del(), 5); };
                try { f(); } catch (e) { return e.constructor.name + '|g=' + x; }
                return 'ok|g=' + x;
              }
              return h();
            }
            g1();
            """).AsString.Should().Be("ReferenceError|g=1");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-web-compat-functiondeclarationinstantiation", "B.3.2.1 Changes to FunctionDeclarationInstantiation")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-variablestatements-in-catch-blocks", "B.3.4 VariableStatements in Catch Blocks")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaldeclarationinstantiation", "19.2.1.3 EvalDeclarationInstantiation")]
    [SpecFact]
    public void Eval_and_block_function_bindings_land_in_the_variable_environment()
        // A block function named arguments replaces the arguments object, is
        // a var in an arrow, and is no candidate beside a parameter of that
        // name. An eval var beside a catch parameter is a function var; a
        // closure's eval deletes its creator's eval var; a global eval's
        // closure reads the global var. Expected values come from Node.js.
        => Eval("""
            var x = 'global-x', log = [];
            function block() { var a = typeof arguments; { function arguments() {} } return a + ':' + typeof arguments; }
            function param(arguments) { { function arguments() {} } return typeof arguments; }
            var arrow = () => { { function arguments() {} } return typeof arguments; };
            function withEval(s) { eval(s); { function arguments() { return 1; } } return typeof arguments; }
            function inCatch() { var r = ''; try { throw 8; } catch (x) { eval('var x = 42;'); r += x; } x = 'local'; return r + ':' + x; }
            function deleter() {
              var f = eval("var y = 5; function act(v) { if (v === 'del') { return eval('delete y'); } if (v !== undefined) { y = v; } return typeof y; } act;");
              return [f(2), f('del'), f(), typeof y].join(':');
            }
            var g = eval("var gv = 3; function readGv() { return gv; } readGv;");
            log.push(block(), param(5), arrow(), withEval('0'), inCatch(), x, deleter(), g());
            log.join('|');
            """).AsString.Should().Be("object:function|number|function|function|42:local|global-x|number:true:undefined:undefined|3");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-declarative-environment-records-setmutablebinding-n-v-s", "9.1.1.1.5 SetMutableBinding")]
    [SpecFact]
    public void Sloppy_write_to_an_eval_var_deleted_by_the_right_side_recreates_it()
        => Eval("""
            function g1() {
              eval('var x = 1');
              function h() {
                eval('var x = 10');
                function del() { return delete x; }
                var f = function () { x = (del(), 5); };
                f();
                return x;
              }
              return h() + '|' + x;
            }
            g1();
            """).AsString.Should().Be("5|1");
}
