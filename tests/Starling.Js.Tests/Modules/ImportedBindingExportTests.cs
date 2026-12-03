// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Modules;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Modules;

/// <summary>
/// A local <c>export { x }</c> whose <c>x</c> is an imported binding re-exports
/// that binding. three.js <c>three.module.js</c> uses this form.
/// </summary>
[TestClass]
public class ImportedBindingExportTests
{
    private sealed class MapHost(Dictionary<string, string> modules) : IModuleHost
    {
        public string? Resolve(string specifier, string? referrer) =>
            modules.ContainsKey(specifier) ? specifier : null;

        public string? FetchSource(string resolvedUrl) =>
            modules.TryGetValue(resolvedUrl, out var src) ? src : null;
    }

    private static string Run(Dictionary<string, string> modules)
    {
        var runtime = new JsRuntime();
        var captured = JsValue.Undefined;
        runtime.RegisterGlobal("report", args =>
        {
            captured = args.Length > 0 ? args[0] : JsValue.Undefined;
            return JsValue.Undefined;
        });
        var loader = new ModuleLoader(runtime, new MapHost(modules));
        runtime.WithActiveVm(() => loader.LoadAndEvaluate("main"));
        return captured.AsString;
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-parsemodule", "16.2.1.7.1 ParseModule step 10")]
    [SpecFact]
    public void Export_of_imported_bindings_reaches_the_namespace()
    {
        var modules = new Dictionary<string, string>
        {
            ["a"] = "export class Vector3 {} export let count = 1; export function bump() { count++; }",
            ["b"] = "import { Vector3, count as n, bump } from 'a'; import * as A from 'a'; class Local {} export { Vector3, n as count, bump, Local, A };",
            ["main"] = "import * as T from 'b'; import { count, bump, A } from 'b'; bump();"
                + " report(JSON.stringify([Object.keys(T), typeof T.Vector3, T.Vector3 === A.Vector3, count, T.count]));",
        };

        Run(modules).Should().Be("[[\"A\",\"Local\",\"Vector3\",\"bump\",\"count\"],\"function\",true,2,2]");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-exports-static-semantics-exportentries", "16.2.3.3 ExportEntries")]
    [SpecFact]
    public void Export_specifier_as_default_is_a_live_binding()
    {
        var modules = new Dictionary<string, string>
        {
            ["a"] = "let d = 1; export { d as default }; export function set(v) { d = v; }",
            ["main"] = "import value, { set } from 'a'; import * as A from 'a'; const before = value; set(5);"
                + " report(JSON.stringify([before, value, A.default]));",
        };

        Run(modules).Should().Be("[1,5,5]");
    }
}
