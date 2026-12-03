// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class ArrayBufferSliceToImmutableTests
{
    [TestMethod]
    [Spec("immutable-arraybuffer", "https://tc39.es/proposal-immutable-arraybuffer/#sec-arraybuffer.prototype.slicetoimmutable", "ArrayBuffer.prototype.sliceToImmutable")]
    public void Start_past_a_shrunk_buffer_gives_an_empty_immutable_buffer()
    {
        var result = Eval("""
            var b = new ArrayBuffer(8, { maxByteLength: 8 });
            var s = b.sliceToImmutable(6, { valueOf() { b.resize(3); return 2; } });
            s.byteLength + ":" + s.immutable;
            """);

        result.AsString.Should().Be("0:true");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-stringtonumber", "7.1.4.1.1 StringToNumber")]
    public void Index_arguments_strip_every_StrWhiteSpaceChar()
    {
        var result = Eval("""
            var b = new ArrayBuffer(8);
            [
                b.sliceToImmutable("\uFEFF1", " 3\uFEFF").byteLength,
                b.transferToImmutable("\uFEFF5").byteLength,
                new ArrayBuffer("\uFEFF4").byteLength,
                new Uint8Array("\uFEFF6").length,
                new DataView(new ArrayBuffer(4), "\uFEFF1").byteOffset,
            ].join();
            """);

        result.AsString.Should().Be("2,5,4,6,1");
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
