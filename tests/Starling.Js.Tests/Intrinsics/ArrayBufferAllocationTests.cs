// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class ArrayBufferAllocationTests
{
    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/2026/#sec-createbytedatablock", "6.2.9.1 CreateByteDataBlock")]
    [DataRow("new ArrayBuffer(2147483647)")]
    [DataRow("new ArrayBuffer(8, { maxByteLength: 2147483647 }).resize(2147483647)")]
    [DataRow("new ArrayBuffer(8).transfer(2147483647)")]
    [DataRow("new Uint8Array(2147483647)")]
    public void A_block_too_large_to_allocate_is_a_RangeError(string expression)
    {
        var result = Eval("try { " + expression + "; 'no error' } catch (e) { e instanceof RangeError ? 'RangeError' : String(e) }");

        result.AsString.Should().Be("RangeError");
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
