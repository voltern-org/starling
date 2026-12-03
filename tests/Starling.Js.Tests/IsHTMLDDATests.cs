// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests;

/// <summary>A host object with <see cref="JsObject.IsHTMLDDA"/> behaves like
/// <c>document.all</c> in scripts.</summary>
[TestClass]
public class IsHTMLDDATests
{
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-IsHTMLDDA-internal-slot", "B.3.6 The [[IsHTMLDDA]] Internal Slot")]
    [SpecFact]
    public void Host_object_reads_as_undefined_but_stays_an_object()
    {
        var runtime = new JsRuntime();
        var all = new JsObject(runtime.Realm.ObjectPrototype) { IsHTMLDDA = true };
        runtime.Realm.GlobalObject.Set("all", JsValue.Object(all));
        var program = new JsParser("""
            [typeof all, !all, all == null, all == undefined, all === undefined, all ?? 'default'].map(String).join()
            """).ParseProgram();

        var result = new JsVm(runtime).Run(JsCompiler.CompileForEval(program));

        result.AsString.Should().Be("undefined,true,true,true,false,[object Object]");
    }
}
