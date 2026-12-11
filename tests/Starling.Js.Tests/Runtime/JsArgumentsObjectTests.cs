using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Jit;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Runtime;

/// <summary>
/// The <c>arguments</c> exotic object (§10.4.4 — Starling builds the unmapped
/// form, §10.4.4.6 CreateUnmappedArgumentsObject). Inside a non-arrow function
/// body, the identifier <c>arguments</c> resolves to an array-like object
/// carrying every received argument plus a <c>length</c>.
///
/// Reproduces the mcmaster.com / YUI 2.6 blocker: <c>YAHOO.namespace</c> reads
/// <c>arguments.length</c> in a loop to create <c>YAHOO.util</c>; before this
/// support, <c>arguments</c> resolved to the (undefined) global, the loop never
/// ran, and <c>YAHOO.util.CustomEvent</c> was never installed — surfacing later
/// as <c>not a constructor: undefined (new hint: 'CustomEvent')</c>.
/// </summary>
[TestClass]
public class JsArgumentsObjectTests
{
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Arguments_length_reflects_actual_argument_count()
        => Eval("function f(){ return arguments.length; } f(1,2,3)").AsNumber.Should().Be(3);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Arguments_indexed_access_returns_passed_values()
        => Eval("function f(){ return arguments[0]+':'+arguments[1]+':'+arguments[2]; } f('a','b','c')")
            .AsString.Should().Be("a:b:c");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Arguments_length_is_zero_when_no_args()
        => Eval("function f(){ return arguments.length; } f()").AsNumber.Should().Be(0);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Arguments_extra_args_beyond_named_params_are_visible()
        => Eval("function f(a){ return arguments.length + ',' + arguments[2]; } f(10,20,30)")
            .AsString.Should().Be("3,30");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Arguments_out_of_range_index_is_undefined()
        => Eval("function f(){ return typeof arguments[5]; } f(1)").AsString.Should().Be("undefined");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Arguments_is_iterable_via_spread()
        // @@iterator aliases Array.prototype.values, so spread collects the args.
        => Eval("function f(){ return [...arguments].join('-'); } f('x','y','z')")
            .AsString.Should().Be("x-y-z");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Arguments_works_with_Array_prototype_slice_call()
        => Eval(@"
            function f(){ return Array.prototype.slice.call(arguments).join(','); }
            f(1,2,3)
        ").AsString.Should().Be("1,2,3");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Arguments_loop_over_length_creates_namespace_chain()
    {
        // Direct reduction of YAHOO.namespace: iterate arguments.length and
        // build nested objects from each dotted name.
        var src = @"
            var Y = {};
            Y.ns = function(){
                var e,t,n,r=arguments,i=null;
                for(e=0;e<r.length;e+=1)
                    for(n=r[e].split('.'),i=Y,t='Y'==n[0]?1:0;t<n.length;t+=1)
                        i[n[t]]=i[n[t]]||{},i=i[n[t]];
                return i
            };
            Y.ns('util','widget','example');
            typeof Y.util + ',' + typeof Y.widget + ',' + typeof Y.example
        ";
        Eval(src).AsString.Should().Be("object,object,object");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arrow-function-definitions-runtime-semantics-evaluation", "15.3 Arrow Function Definitions")]
    [SpecFact]
    public void Arrow_inherits_enclosing_arguments_lexically()
        // The arrow has no own `arguments`; it reads the enclosing function's.
        => Eval(@"
            function f(){ var g = () => arguments[0] + arguments.length; return g(); }
            f(7, 8)
        ").AsNumber.Should().Be(9);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    [SpecFact]
    public void Explicit_arguments_parameter_shadows_implicit_object()
        // A parameter named `arguments` wins over the synthesized object.
        => Eval("function f(arguments){ return arguments; } f(42)").AsNumber.Should().Be(42);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    [SpecFact]
    public void Explicit_arguments_var_shadows_implicit_object()
        => Eval("function f(){ var arguments = 99; return arguments; } f(1,2,3)")
            .AsNumber.Should().Be(99);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Nested_function_has_its_own_arguments()
        => Eval(@"
            function outer(){
                function inner(){ return arguments.length; }
                return inner(1,2) + ',' + arguments.length;
            }
            outer('a','b','c')
        ").AsString.Should().Be("2,3");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Arguments_object_is_not_an_array()
        // Unmapped arguments inherits Object.prototype, not Array.prototype.
        => Eval("function f(){ return Array.isArray(arguments); } f(1,2)")
            .AsBool.Should().BeFalse();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Arguments_in_class_method()
        => Eval(@"
            class C { m(){ return arguments.length + ':' + arguments[0]; } }
            new C().m('z', 'y')
        ").AsString.Should().Be("2:z");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-arguments-exotic-objects", "10.4.4 Arguments Exotic Objects")]
    [SpecFact]
    public void Function_expression_arguments()
        => Eval("var f = function(){ return arguments.length; }; f(1,2,3,4)")
            .AsNumber.Should().Be(4);

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-generator-function-definitions", "27.5 GeneratorFunction Objects")]
    [SpecFact]
    public void Generator_arguments_are_not_reused_between_functions()
        => Eval(@"
            function *method() {
              return arguments[0] + ':' + String(arguments[1]);
            }

            function *other() {
              return arguments[0] + ':' + String(arguments[1]);
            }

            var generator1 = method(42, undefined);
            var generator2 = other(10, undefined);
            generator1.next().value + '|' + generator2.next().value;
        ").AsString.Should().Be("42:undefined|10:undefined");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-generator-function-definitions", "27.5 GeneratorFunction Objects")]
    [SpecFact]
    public void Generator_named_arguments_are_not_reused_between_functions()
        => Eval(@"
            function *method(a, b) {
              return a + ':' + String(b);
            }

            function *other(a, b) {
              return a + ':' + String(b);
            }

            var generator1 = method(42, undefined);
            var generator2 = other(10, undefined);
            generator1.next().value + '|' + generator2.next().value;
        ").AsString.Should().Be("42:undefined|10:undefined");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function.prototype.bind", "20.2.3.2 Function.prototype.bind")]
    [SpecFact]
    public void Bound_generator_arguments_are_not_reused_between_functions()
        => Eval(@"
            function *method() {
              return arguments[0] + ':' + String(arguments[1]);
            }

            function *other() {
              return arguments[0] + ':' + String(arguments[1]);
            }

            var methodWithBind = method.bind({});
            var otherWithBind = other.bind({});
            var generator1 = methodWithBind(42, undefined);
            var generator2 = otherWithBind(10, undefined);
            generator1.next().value + '|' + generator2.next().value;
        ").AsString.Should().Be("42:undefined|10:undefined");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    [SpecFact]
    public void Parameter_default_and_body_see_one_arguments_object()
        => Eval("function f(a = arguments) { return a === arguments; } f()").AsBool.Should().BeTrue();

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    [SpecFact]
    public void Var_named_arguments_starts_as_the_arguments_object()
        => Eval("function f() { var arguments; return typeof arguments + ':' + arguments.length; } f(1, 2)")
            .AsString.Should().Be("object:2");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    [SpecFact]
    public void Body_var_arguments_is_apart_from_the_one_parameter_closures_see()
        => Eval(@"
            function f(h = () => arguments) {
                var arguments;
                var same = h() === arguments;
                arguments = 0;
                return same + ':' + (h() === 0) + ':' + typeof h();
            }
            f()").AsString.Should().Be("true:false:object");

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    [SpecFact]
    public void Body_var_starts_with_the_parameter_value_and_then_is_apart_from_it()
        => Eval(@"
            function f(a, h = () => a) { var a; var r = a + ',' + h(); a = 2; return r + ',' + a + ',' + h(); }
            [f(1),
             (function (a, h = () => a) { var a = 2; return h(); })(1),
             ((a, h = () => a) => { var a = 2; return h(); })(1),
             ({ m(a, h = () => a) { var a = 2; return h(); } }).m(1),
             new (class { constructor(a, h = () => a) { var a = 2; this.r = h(); } })(1).r].join('|')")
            .AsString.Should().Be("1,1,2,1|1|1|1|1");

    // The arguments binding exists for a function whose only use of it is
    // inside a direct eval, in sloppy and strict code and through an arrow.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-functiondeclarationinstantiation", "10.2.11 FunctionDeclarationInstantiation")]
    [SpecFact]
    public void Direct_eval_reads_the_arguments_object()
        => Eval("""
            function f() { return eval('arguments').length; }
            function s(a) { 'use strict'; eval('a = 9'); return eval('arguments[0]'); }
            function m(a) { eval('a = 9'); return eval('arguments[0]'); }
            function g() { return (() => eval('arguments[1]'))(); }
            [f(1, 2, 3), s(1), m(1), g('a', 'b')].join();
            """).AsString.Should().Be("3,1,9,b");

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-forbidden-extensions", "17.1 Forbidden Extensions")]
    [Spec("es-legacy-function-reflection", "https://github.com/claudepache/es-legacy-function-reflection", "GetFunctionCaller")]
    public void Legacy_caller_and_arguments_read_the_running_activation(bool compiled)
    {
        // A sloppy function's caller skips direct eval code and is null for
        // script code and for strict, generator and async callers. Each round
        // runs again after the eager JIT compiled the functions. Expected
        // values follow the legacy function reflection proposal, as
        // SpiderMonkey does; Node.js exposes generator and async callers.
        var program = new JsParser("""
            var log = [];
            function inner() { return inner.caller; }
            function outer() { return inner(); }
            function viaEval() { return eval('inner()'); }
            function strictCaller() { 'use strict'; return inner(); }
            function* genCaller() { yield inner(); }
            var fromAsync;
            async function asyncCaller() { fromAsync = inner(); }
            function args(a, b) { return args.arguments; }
            function noArgs() { return noArgs.arguments.length; }
            for (var k = 0; k < 3; k++) {
              var a = args(1, 'x', 3);
              asyncCaller();
              log.push([outer() === outer, viaEval() === viaEval, strictCaller(), genCaller().next().value, fromAsync, inner(), a.length + ':' + a[1], noArgs(), args.arguments, args.caller].map(String).join('/'));
            }
            log.join(' ');
            """).ParseProgram();
        var result = new JsVm(new JsRuntime()) { JitMode = compiled ? JitMode.Eager : JitMode.Off }.Run(JsCompiler.CompileForEval(program));

        result.AsString.Should().Be(string.Join(' ', Enumerable.Repeat("true/true/null/null/null/null/3:x/0/null/null", 3)));
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
