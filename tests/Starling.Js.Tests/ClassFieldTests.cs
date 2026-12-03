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

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
