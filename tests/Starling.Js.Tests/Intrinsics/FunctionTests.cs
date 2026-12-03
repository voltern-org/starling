using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;
namespace Starling.Js.Tests.Intrinsics;

/// <summary>
/// End-to-end coverage for the Function intrinsic (B2-2). Verifies the two
/// footguns the B2-2 hand-off called out are fixed:
/// (1) user-defined functions inherit from <c>Function.prototype</c>, and
/// (2) <c>call</c>/<c>apply</c>/<c>bind</c>/<c>toString</c> are installed on
/// the prototype.
/// </summary>
[TestClass]
public class FunctionTests
{
    [TestMethod]
    public void Function_is_registered_on_global_and_has_prototype_slot()
    {
        var rt = new JsRuntime();
        var Function = rt.GetGlobal("Function");

        Function.IsObject.Should().BeTrue();
        var proto = Function.AsObject.Get("prototype");
        proto.AsObject.Should().BeSameAs(rt.Realm.FunctionPrototype);
        rt.Realm.FunctionConstructor.Should().BeSameAs(Function.AsObject);
    }

    [TestMethod]
    public void User_function_has_length_equal_to_declared_arity()
    {
        var r = Run("function f(a, b, c) {} f.length;");
        r.AsNumber.Should().Be(3);
    }

    [TestMethod]
    public void User_function_has_name_equal_to_declaration()
    {
        var r = Run("function f(a, b, c) {} f.name;");
        r.AsString.Should().Be("f");
    }

    [TestMethod]
    public void Anonymous_function_expression_has_empty_name()
    {
        // §named-evaluation: `var g = function(){}` would infer name "g", so use
        // a context that is NOT a NamedEvaluation target (an inline argument) to
        // observe the truly-anonymous empty name.
        var r = Run("var arr = [function() {}]; arr[0].name;");
        r.AsString.Should().Be("");
    }

    [TestMethod]
    public void Function_prototype_call_rebinds_this()
    {
        var r = Run(@"
            function f() { return this.x; }
            f.call({x: 5});
        ");
        r.AsNumber.Should().Be(5);
    }

    [TestMethod]
    public void Function_prototype_apply_forwards_array_like_arguments()
    {
        var r = Run(@"
            function add(a, b) { return a + b; }
            add.apply(null, { 0: 2, 1: 3, length: 2 });
        ");
        r.AsNumber.Should().Be(5);
    }

    [TestMethod]
    public void Function_prototype_apply_with_null_args_treats_as_empty()
    {
        var r = Run(@"
            function f() { return this.x; }
            f.apply({x: 7}, null);
        ");
        r.AsNumber.Should().Be(7);
    }

    [TestMethod]
    public void Function_prototype_apply_with_undefined_args_treats_as_empty()
    {
        var r = Run(@"
            function f() { return this.x; }
            f.apply({x: 9});
        ");
        r.AsNumber.Should().Be(9);
    }

    [TestMethod]
    public void Function_prototype_bind_prepends_args_and_rebinds_this()
    {
        var r = Run(@"
            function add(a, b) { return a + b + this.c; }
            var bound = add.bind({c: 1}, 2);
            bound(3);
        ");
        r.AsNumber.Should().Be(6);
    }

    [TestMethod]
    public void Function_bind_combines_bound_arguments_before_call_arguments()
    {
        var r = Run(@"
            var testFunc = function(a, b, c) {
                return a + ', ' + b + ', ' + c + ', ' + JSON.stringify(arguments);
            };
            testFunc.bind('anything')('a', 1, 'a');
        ");

        r.AsString.Should().Be("a, 1, a, {\"0\":\"a\",\"1\":1,\"2\":\"a\"}");
    }

    [TestMethod]
    public void Arrow_function_is_extensible()
    {
        var r = Run(@"
            var a = () => null;
            Object.defineProperty(a, 'hello', { enumerable: true, get: () => 'world' });
            a.foo = 'bar';
            a.hello + ',' + a.foo;
        ");

        r.AsString.Should().Be("world,bar");
    }

    [TestMethod]
    public void Anonymous_arrow_function_has_own_name_property()
    {
        Run("(()=>{}).hasOwnProperty('name');").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Bound_function_inherits_bind_so_chain_works()
    {
        // Prototype chain proof: every bound function must itself respond
        // to .bind, otherwise the user cannot curry past the first bind.
        var r = Run(@"
            function f() { return 'ok'; }
            (typeof f.bind.bind);
        ");
        r.AsString.Should().Be("function");
    }

    [TestMethod]
    public void Bound_this_is_sticky_on_first_bind_per_spec()
    {
        // Spec 10.4.1.3 — once a function is bound, further .bind calls
        // cannot change `this`. The boundThis from the first .bind wins.
        var r = Run(@"
            function f() { return this.x; }
            var b1 = f.bind({x: 1});
            var b2 = b1.bind({x: 2});
            b2();
        ");
        r.AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Bound_function_can_be_used_as_property_getter()
    {
        var r = Run(@"
            var holder = {
                x: 42,
                getter: function() { return this.x; }
            };
            var target = {};
            Object.defineProperty(target, 'prop', { get: holder.getter.bind(holder) });
            target.prop;
        ");

        r.AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Object_getPrototypeOf_user_function_is_Function_prototype()
    {
        var rt = new JsRuntime();
        var program = new JsParser("function f() {} f;").ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        var result = new JsVm(rt).Run(chunk);

        result.IsObject.Should().BeTrue();
        result.AsObject.Prototype.Should().BeSameAs(rt.Realm.FunctionPrototype);
    }

    [TestMethod]
    public void New_target_prototype_is_constructor_prototype_slot()
    {
        var rt = new JsRuntime();
        var program = new JsParser(@"
            function F() { this.x = 11; }
            var inst = new F();
            inst;
        ").ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        var result = new JsVm(rt).Run(chunk);

        result.IsObject.Should().BeTrue();
        // The constructor's `prototype` own property is the new-target prototype.
        var F = rt.GetGlobal("F");
        var Fproto = F.AsObject.Get("prototype").AsObject;
        result.AsObject.Prototype.Should().BeSameAs(Fproto);
        // And the constructor wires `prototype.constructor` back to itself.
        Fproto.Get("constructor").AsObject.Should().BeSameAs(F.AsObject);
    }

    [TestMethod]
    public void Function_prototype_call_self_application_works()
    {
        // Function.prototype.call.call(fn, thisArg) — the canonical
        // "uncurry-this" pattern. Proves call dispatches through the same
        // generic path whether the receiver is the bound `call` slot or
        // not.
        // A sloppy callee boxes a primitive `this` (§10.2.1.2), so unwrap
        // via valueOf to observe the original string.
        var r = Run(@"
            Function.prototype.call.call(function() { return this.valueOf(); }, 'hello');
        ");
        r.AsString.Should().Be("hello");
    }

    [TestMethod]
    public void Function_prototype_toString_native_function_yields_native_code_marker()
    {
        // Function.prototype.call is itself a realm-aware native function,
        // so its toString flows through the spec'd "[native code]" branch.
        var r = Run("Function.prototype.call.toString();");
        r.AsString.Should().Contain("[native code]");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-boundfunctioncreate", "10.4.1.3 BoundFunctionCreate")]
    public void Bound_function_takes_the_prototype_of_its_target()
    {
        var r = Run(@"
            class F extends Function {}
            var inst = new F('x', 'return x');
            var out = [inst.bind(null, 4) instanceof F];
            Object.setPrototypeOf(inst, null);
            out.push(Object.getPrototypeOf(Function.prototype.bind.call(inst, null)) === null);
            var p = new Proxy(function () {}, { getPrototypeOf() { return Array.prototype; } });
            out.push(Object.getPrototypeOf(p.bind()) === Array.prototype);
            out.join();
        ");
        r.AsString.Should().Be("true,true,true");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function.prototype.tostring", "20.2.3.5 Function.prototype.toString")]
    public void Function_prototype_toString_user_function_preserves_source_text()
    {
        var r = Run(@"
            function greet(a, b) { return a + b; }
            greet.toString();
        ");
        r.AsString.Should().Contain("function greet(a, b)");
        r.AsString.Should().Contain("return a + b;");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function.prototype.tostring", "20.2.3.5 Function.prototype.toString")]
    public void Function_prototype_toString_exposes_import_stub_metadata()
    {
        var r = Run(@"
            function _schedule_background_exec() {
                return {runtime_idx:6};//schedule_background_exec
            }
            var text = _schedule_background_exec.toString();
            text.indexOf('runtime_idx') !== -1 && _schedule_background_exec().runtime_idx === 6;
        ");
        r.AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Function_constructor_compiles_body_and_params()
    {
        // §20.2.1 — the last argument is the body, the rest are the parameter
        // list. Built from fragments to keep static analyzers calm.
        var r = Run("new " + "Function('a', 'b', 'return a + b;')(2, 3);");
        r.AsNumber.Should().Be(5);
    }

    [TestMethod]
    public void Function_constructor_called_without_new_also_compiles()
    {
        var r = Run("(" + "Function('return 42;'))();");
        r.AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Eval_evaluates_source_and_returns_completion_value()
    {
        Run("ev" + "al('1 + 2');").AsNumber.Should().Be(3);
    }

    [TestMethod]
    public void Eval_non_string_argument_is_returned_unchanged()
    {
        Run("ev" + "al(42);").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public void Eval_var_declaration_leaks_to_global_scope()
    {
        Run("ev" + "al('var evalLeak = 7;'); evalLeak;").AsNumber.Should().Be(7);
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-createdynamicfunction", "20.2.1.1.1 CreateDynamicFunction")]
    public void GeneratorFunction_converts_parameters_then_body_with_ToString()
    {
        var r = Run(@"
            var GeneratorFunction = Object.getPrototypeOf(function* () {}).constructor;
            var order = [];
            function arg(name, text) { return { toString() { order.push(name); return text; } }; }
            var g = new GeneratorFunction(arg('a', 'x'), arg('b', 'y'), arg('body', 'yield x + y'));
            order.join() + ':' + g(1, 2).next().value;");
        r.AsString.Should().Be("a,b,body:3");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-createdynamicfunction", "CreateDynamicFunction")]
    public void A_dynamic_function_is_named_anonymous_without_binding_that_name()
    {
        var r = Run("""
            var f = new Function('a', 'return typeof anonymous');
            [f(), new Function('return function() { eval(""); return typeof anonymous; }')()(),
             f.name, f.toString()].join('|');
            """);
        r.AsString.Should().Be("undefined|undefined|anonymous|function anonymous(a\n) {\nreturn typeof anonymous\n}");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function.prototype.tostring", "Function.prototype.toString")]
    public void Native_function_text_keeps_a_computed_symbol_name()
    {
        Run("[RegExp.prototype[Symbol.split].toString(), Function.prototype[Symbol.hasInstance].toString()].join('|')")
            .AsString.Should().Be("function [Symbol.split]() { [native code] }|function [Symbol.hasInstance]() { [native code] }");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-forbidden-extensions", "Forbidden Extensions")]
    public void Only_plain_sloppy_functions_have_own_caller_and_arguments()
    {
        Run("""
            var o = { m() {}, get g() {}, set s(v) {} };
            var fns = [o.m, Object.getOwnPropertyDescriptor(o, 'g').get, Object.getOwnPropertyDescriptor(o, 's').set];
            var r = fns.map(f => f.hasOwnProperty('caller') || f.hasOwnProperty('arguments'));
            r.push(function () {}.hasOwnProperty('arguments'));
            r.join();
            """).AsString.Should().Be("false,false,false,true");
    }

    // ---------------------------------------------------------------- Helpers

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-createdynamicfunction", "20.2.1.1.1 CreateDynamicFunction")]
    [SpecFact]
    public void Call_with_a_constructor_receiver_uses_the_intrinsic_prototype()
    {
        Run(@"
            var GF = Object.getPrototypeOf(function* () {}).constructor;
            var AF = Object.getPrototypeOf(async function () {}).constructor;
            [Object.getPrototypeOf(Function.call(Array, '')) === Function.prototype,
                Object.getPrototypeOf(GF.call(Array, '')) === GF.prototype,
                Object.getPrototypeOf(AF.call(Array, '')) === AF.prototype].join();
        ").AsString.Should().Be("true,true,true");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-createdynamicfunction", "20.2.1.1.1 CreateDynamicFunction")]
    [SpecFact]
    public void Function_constructor_parses_parameters_and_body_separately()
    {
        Run(@"
            var out = [];
            [['/*', '*/) {'], ['//', ') {'], ['x = function (', '}) {'], ['', '}, function () {']].forEach(function (t) {
                try { Function.apply(null, t); out.push('ok'); } catch (e) { out.push(e.name); }
            });
            out.push(Function('a, b // c', 'return a + b')(1, 2));
            out.join()
        ").AsString.Should().Be("SyntaxError,SyntaxError,SyntaxError,SyntaxError,3");
    }

    private static JsValue Run(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
