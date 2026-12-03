// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class TypedArrayOwnKeysTests
{
    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-typedarray-ownpropertykeys", "10.4.5.7 [[OwnPropertyKeys]]")]
    public void Own_keys_list_each_index_once_then_the_other_keys()
    {
        Eval("Object.keys(new Uint8Array(2)).join();").AsString.Should().Be("0,1");
        Eval("var a = new Int16Array(3); a.foo = 1; Reflect.ownKeys(a).join();").AsString.Should().Be("0,1,2,foo");
        Eval("Object.getOwnPropertyNames(new Float64Array(2)).join();").AsString.Should().Be("0,1");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-typedarray-ownpropertykeys", "10.4.5.7 [[OwnPropertyKeys]]")]
    public void Own_keys_of_a_length_tracking_view_follow_the_buffer_length()
    {
        Eval("var b = new ArrayBuffer(2, { maxByteLength: 4 }); var a = new Uint8Array(b); b.resize(3); Object.keys(a).join();")
            .AsString.Should().Be("0,1,2");
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
