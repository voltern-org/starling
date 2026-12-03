// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

[TestClass]
public class DisposableStackTests
{
    [Spec("ecma262", "https://tc39.es/proposal-explicit-resource-management/#sec-%iteratorprototype%-@@dispose", "%IteratorPrototype% [ @@dispose ] ( )")]
    [SpecFact]
    public void Iterator_dispose_throws_for_nullish_and_boxes_a_primitive_receiver()
    {
        var r = Eval(
            "var dispose = Iterator.prototype[Symbol.dispose]; var out = [];" +
            "try { dispose.call(undefined); out.push('no throw'); } catch (e) { out.push(e.name); }" +
            "try { dispose.call(null); out.push('no throw'); } catch (e) { out.push(e.name); }" +
            "Object.defineProperty(Number.prototype, 'return', { value: function () { 'use strict'; out.push(typeof this); }, configurable: true });" +
            "dispose.call(5);" +
            "Object.defineProperty(Number.prototype, 'return', { get: function () { 'use strict'; out.push('get ' + typeof this); }, configurable: true });" +
            "dispose.call(5); delete Number.prototype.return; out.join();");
        r.AsString.Should().Be("TypeError,TypeError,number,get number");
    }

    private static JsValue Eval(string src)
    {
        var program = new JsParser(src).ParseProgram();
        var chunk = JsCompiler.CompileForEval(program);
        return new JsVm(new JsRuntime()).Run(chunk);
    }
}
