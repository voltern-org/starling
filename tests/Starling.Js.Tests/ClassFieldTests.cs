// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests;

/// <summary>Class field definition (ECMA-262 §7.3.6, §15.7.10).</summary>
[TestClass]
public class ClassFieldTests
{
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-createdatapropertyorthrow", "7.3.6 CreateDataPropertyOrThrow")]
    [SpecFact]
    public void Field_on_a_non_extensible_target_throws_TypeError()
    {
        Eval(@"
            class Frozen { constructor() { return Object.preventExtensions({}); } }
            var cases = [
                () => { class C { static { Object.preventExtensions(C); } static b; } },
                () => { class C { static { Object.preventExtensions(C); } static b = 1; } },
                () => { class C { static { Object.preventExtensions(C); } static ['b'] = 1; } },
                () => { class C extends Frozen { f; } new C(); },
                () => { class C extends Frozen { f = 1; } new C(); },
                () => { class C extends Frozen { ['f'] = 1; } new C(); },
            ];
            cases.map(run => { try { run(); return 'none'; } catch (e) { return e.constructor.name; } }).join();
        ").AsString.Should().Be("TypeError,TypeError,TypeError,TypeError,TypeError,TypeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ecmascript-function-objects-construct-argumentslist-newtarget", "10.2.2 [[Construct]]")]
    [SpecFact]
    public void Base_constructor_initializes_fields_before_parameter_defaults()
    {
        Eval(@"
            var out = [];
            class A { #x = 'hello' + (out.push('field'), ''); constructor(o = (out.push('default'), this.#x)) { this.v = o; } }
            out.push(new A().v);
            class B { f = (() => { throw 10; })(); constructor(o = (() => { throw 20; })()) {} }
            try { new B(); } catch (e) { out.push(e); }
            out.join();
        ").AsString.Should().Be("field,default,hello,10");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-static-semantics-propname", "8.6.5 Static Semantics: PropName")]
    [SpecFact]
    public void String_literal_constructor_key_is_the_class_constructor()
    {
        Eval(@"
            class A { 'constructor'() { return {}; } }
            class B extends class {} { ""constructor""() { return {}; } }
            class C { ['constructor']() { return 1; } }
            [new A() instanceof A, new B() instanceof B, new C().constructor() === 1].join();
        ").AsString.Should().Be("false,false,true");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-function.prototype.tostring", "20.2.3.5 Function.prototype.toString")]
    [SpecFact]
    public void Class_toString_returns_the_class_source_text()
    {
        Eval(@"
            class D extends Object { m() {} }
            [(class {}).toString(), ((class   X {})).toString(), D.toString(), (class { constructor(a) {} }).toString()].join('|');
        ").AsString.Should().Be("class {}|class   X {}|class D extends Object { m() {} }|class { constructor(a) {} }");
    }

    [Spec("tc39-decorators", "https://github.com/tc39/proposal-decorators", "Class auto-accessors")]
    [SpecFact]
    public void Accessor_initializer_function_takes_the_element_name()
    {
        Eval(@"
            class C {
                accessor x = function () {};
                accessor #y = () => 0;
                static accessor 'z' = class {};
                accessor 1 = function () {};
                accessor ['w'] = function () {};
                static accessor [Symbol('s')] = () => 0;
                ['v'] = function () {};
                getY() { return this.#y; }
            }
            var c = new C();
            [c.x.name, c.getY().name, C.z.name, c[1].name, c.w.name,
                C[Object.getOwnPropertySymbols(C)[0]].name, c.v.name].join();
        ").AsString.Should().Be("x,#y,z,1,w,[s],v");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-instantiatearrowfunctionexpression", "15.3.4 InstantiateArrowFunctionExpression")]
    [SpecFact]
    public void Function_that_captures_nothing_resolves_private_names_of_its_class()
        => Eval(@"
            class A {
                #x = 1;
                m() { return (o => o.#x)(this); }
                n() { return (function (o) { return o.#x; })(this); }
                k() { return (o => #x in o)(this); }
            }
            [new A().m(), new A().n(), new A().k()].join();
        ").AsString.Should().Be("1,1,true");

    [Spec("ecma262", "https://tc39.es/ecma262/#prod-FieldDefinition", "15.7 FieldDefinition")]
    [SpecFact]
    public void Field_initializer_in_async_function_reads_await_as_identifier()
        => Eval(@"
            var await = 1, C, D;
            async function f() { C = class { x = await; s = await + 1; m = await * 3; p = await++; q = await--; }; }
            async function* g() { D = class { y = () => await; }; }
            f(); g().next();
            var c = new C();
            var r = [c.x, c.s, c.m, c.p, c.q, await, new D().y()];
            for (var src of ['async () => class { x = await 1 }', 'async () => class { [await] = 1 }',
                             'function* h() { class K { x = yield; } }'])
            {
                try { eval(src); r.push('none'); } catch (e) { r.push(e.constructor.name); }
            }
            r.join();
        ").AsString.Should().Be("1,2,3,1,2,1,1,SyntaxError,SyntaxError,SyntaxError");

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
