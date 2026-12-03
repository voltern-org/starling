// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Modules;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Modules;

/// <summary>A <c>var</c> nested in a module's top-level statements is a
/// module binding (VarDeclaredNames), shared by the body, closures and
/// importers.</summary>
[TestClass]
public class NestedVarExportTests
{
    private sealed class MapHost(Dictionary<string, string> modules) : IModuleHost
    {
        public string? Resolve(string specifier, string? referrer) =>
            modules.ContainsKey(specifier) ? specifier : null;

        public string? FetchSource(string resolvedUrl) =>
            modules.TryGetValue(resolvedUrl, out var src) ? src : null;
    }

    private static string Run(string lib, string main)
    {
        var runtime = new JsRuntime();
        var captured = "not reported";
        runtime.RegisterGlobal("report", args =>
        {
            captured = args[0].AsString;
            return JsValue.Undefined;
        });
        var loader = new ModuleLoader(runtime, new MapHost(new() { ["lib"] = lib, ["main"] = main }));
        runtime.WithActiveVm(() => loader.LoadAndEvaluate("main"));
        return captured;
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-source-text-module-record-initialize-environment", "16.2.1.6.4 InitializeEnvironment")]
    [SpecFact]
    public void An_exported_nested_var_is_one_binding()
    {
        Run("{ var x = 1; } if (true) var y = 2; for (var z = 3; false;) {} for (var k in { a: 1 }) {}"
                + " for (var [v] of [[4]]) {} { var { w } = { w: 5 }; }"
                + " export { x, y, z, k, v, w }; export function get() { return [x, y, z, k, v, w].join(); }",
            "import { x, y, z, k, v, w, get } from 'lib'; report([x, y, z, k, v, w].join() + '|' + get());")
            .Should().Be("1,2,3,a,4,5|1,2,3,a,4,5");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-source-text-module-record-initialize-environment", "16.2.1.6.4 InitializeEnvironment")]
    [SpecFact]
    public void A_closure_reads_a_nested_var_written_later()
    {
        Run("export const f = () => x; if (true) var x = 1;",
            "import { f } from 'lib'; report(String(f()));")
            .Should().Be("1");
    }
}
