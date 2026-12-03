// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Modules;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Modules;

/// <summary>The options argument of <c>import()</c> and JSON modules.</summary>
[TestClass]
public class DynamicImportOptionsTests
{
    private sealed class MapHost(Dictionary<string, string> modules) : IModuleHost
    {
        public string? Resolve(string specifier, string? referrer) =>
            modules.ContainsKey(specifier) ? specifier : null;

        public string? FetchSource(string resolvedUrl) =>
            modules.TryGetValue(resolvedUrl, out var src) ? src : null;
    }

    private static string Run(string main, string prelude = "")
    {
        var runtime = new JsRuntime();
        var captured = "not reported";
        runtime.RegisterGlobal("report", args =>
        {
            captured = args[0].AsString;
            return JsValue.Undefined;
        });
        new JsVm(runtime).Run(JsCompiler.CompileForEval(new JsParser(prelude).ParseProgram()));
        var modules = new Dictionary<string, string>
        {
            ["data"] = "{\"answer\": 42}",
            ["bad"] = "{answer: 42}",
            ["a"] = "import 'b'; globalThis.order = (globalThis.order ?? '') + 'a'; export const value = 1;",
            ["b"] = "globalThis.order = (globalThis.order ?? '') + 'b';",
            ["main"] = main,
        };
        var loader = new ModuleLoader(runtime, new MapHost(modules));
        runtime.WithActiveVm(() => loader.LoadAndEvaluate("main"));
        return captured;
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaluate-import-call", "13.3.10.2 EvaluateImportCall")]
    [SpecFact]
    public void A_specifier_with_a_nul_character_names_no_module_type()
    {
        Run("import('data\\0json').then(ns => report('loaded'), e => report(e.name));")
            .Should().Be("TypeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaluate-import-call", "13.3.10.2 EvaluateImportCall")]
    [SpecFact]
    public void Every_attribute_is_read_before_any_value_is_checked()
    {
        Run("import('data', { with: { a: 1, get b() { throw new RangeError(); } } })"
            + ".then(() => report('loaded'), e => report(e.name));")
            .Should().Be("RangeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-create-default-export-synthetic-module", "16.2.1.8.4 CreateDefaultExportSyntheticModule")]
    [SpecFact]
    public void A_json_module_parses_with_the_intrinsic_after_the_global_is_replaced()
    {
        Run("import('data', { with: { type: 'json' } }).then(ns => report(String(ns.default.answer)), e => report(e.name));",
            "globalThis.JSON = undefined;")
            .Should().Be("42");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaluate-import-call", "13.3.10.2 EvaluateImportCall")]
    [SpecFact]
    public void An_unsupported_attribute_key_rejects_with_TypeError()
    {
        Run("import('data', { with: { a: 'x' } }).then(() => report('loaded'), e => report(e.name));")
            .Should().Be("TypeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-evaluate-import-call", "13.3.10.2 EvaluateImportCall")]
    [SpecFact]
    public void An_unsupported_module_type_rejects_with_TypeError()
    {
        Run("import('data', { with: { type: 'css' } }).then(() => report('loaded'), e => report(e.name));")
            .Should().Be("TypeError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-parse-json-module", "16.2.1.8.5 ParseJSONModule")]
    [SpecFact]
    public void Invalid_json_module_text_rejects_with_SyntaxError()
    {
        Run("import('bad', { with: { type: 'json' } }).then(() => report('loaded'), e => report(e.name));")
            .Should().Be("SyntaxError");
    }

    [Spec("tc39-source-phase-imports", "https://tc39.es/proposal-source-phase-imports/", "GetModuleSource")]
    [SpecFact]
    public void A_module_first_requested_in_the_source_phase_later_loads_its_dependencies()
    {
        Run("let first; import.source('a').then(() => 'loaded', e => e.name)"
            + ".then(name => { first = name; return import('a'); })"
            + ".then(ns => report(first + ':' + ns.value + ':' + globalThis.order), e => report('rejected:' + e.message));")
            .Should().Be("SyntaxError:1:ba");
    }
}
