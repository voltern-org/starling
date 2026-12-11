using AwesomeAssertions;
using Starling.Js.Bytecode;
using Starling.Js.Modules;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Modules;

/// <summary>
/// wp:M3-70 — module-code conformance: top-level await on the module-goal parse
/// path, §16.2.1.6.2 module early errors, and import-binding semantics
/// (immutability + TDZ). These exercise the same paths the Test262
/// <c>language/module-code</c> cluster does, but as focused in-memory unit tests.
/// </summary>
[TestClass]
public class ModuleConformanceTests
{
    /// <summary>In-memory module host (identity resolution over a flat map),
    /// mirroring <see cref="JsModuleTests"/>'s harness.</summary>
    private sealed class MapHost(Dictionary<string, string> modules) : IModuleHost
    {
        public string? Resolve(string specifier, string? referrer) =>
            modules.ContainsKey(specifier) ? specifier : null;

        public Task<string?> FetchSourceAsync(string resolvedUrl, ModuleType type, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(modules.TryGetValue(resolvedUrl, out var src) ? src : null);
    }

    /// <summary>A host that resolves <c>./name</c> only against a referrer in a directory.</summary>
    private sealed class RelativeHost(Dictionary<string, string> modules) : IModuleHost
    {
        public string? Resolve(string specifier, string? referrer)
        {
            var slash = referrer?.LastIndexOf('/') ?? -1;
            if (!specifier.StartsWith("./", StringComparison.Ordinal) || slash < 0)
            {
                return modules.ContainsKey(specifier) ? specifier : null;
            }

            var url = referrer![..(slash + 1)] + specifier[2..];
            return modules.ContainsKey(url) ? url : null;
        }

        public Task<string?> FetchSourceAsync(string resolvedUrl, ModuleType type, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(modules.TryGetValue(resolvedUrl, out var src) ? src : null);
    }

    /// <summary>A host that also serves raw bytes, for <c>bytes</c> modules.</summary>
    private sealed class BytesHost(Dictionary<string, string> modules, Dictionary<string, byte[]> bytes) : IModuleHost
    {
        public string? Resolve(string specifier, string? referrer) =>
            modules.ContainsKey(specifier) || bytes.ContainsKey(specifier) ? specifier : null;

        public Task<string?> FetchSourceAsync(string resolvedUrl, ModuleType type, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(modules.TryGetValue(resolvedUrl, out var src) ? src : null);

        public Task<byte[]?> FetchBytesAsync(string resolvedUrl, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(bytes.TryGetValue(resolvedUrl, out var data) ? data : null);
    }

    /// <summary>Evaluate the entry module and return the single value passed to
    /// the last <c>report(...)</c> call.</summary>
    private static JsValue RunGraph(IModuleHost host, string entry)
    {
        JsValue captured = JsValue.Undefined;
        var runtime = new JsRuntime();
        runtime.RegisterGlobal("report", args =>
        {
            captured = args.Length > 0 ? args[0] : JsValue.Undefined;
            return JsValue.Undefined;
        });
        var loader = new ModuleLoader(runtime, host);
        runtime.WithActiveVm(() => loader.LoadAndEvaluate(entry));
        return captured;
    }

    private static JsValue RunSingle(string source) =>
        RunGraph(new MapHost(new Dictionary<string, string> { ["main"] = source }), "main");

    /// <summary>Parse + compile a module the way the loader does — under the
    /// Module goal (<see cref="JsParser.ParseModule"/>) then
    /// <see cref="JsCompiler.CompileModule"/> — so an early SyntaxError surfaces.</summary>
    private static void ParseAndCompileModule(string source) =>
        JsCompiler.CompileModule(new JsParser(source).ParseModule(), "<test>");

    // -----------------------------------------------------------------------
    // 1) Top-level await on the module-goal parse path.
    // -----------------------------------------------------------------------

    [TestMethod]
    public void Module_top_level_await_parses_and_runs()
    {
        // A bare top-level `await` (no enclosing async function) is valid module
        // syntax and evaluates: the awaited value binds for a later statement.
        RunSingle("const v = await Promise.resolve(7); report(v);")
            .AsNumber.Should().Be(7);
    }

    [TestMethod]
    public void Top_level_await_in_class_heritage_marks_module_async()
    {
        // The `extends` heritage clause is evaluated in the module's top-level
        // [+Await] context, so a top-level await there is valid and the class
        // builds against the awaited base.
        var modules = new Dictionary<string, string>
        {
            ["main"] = @"
                const Base = await Promise.resolve(class { tag() { return 'base'; } });
                class C extends Base {}
                report(new C().tag());",
        };
        RunGraph(new MapHost(modules), "main").AsString.Should().Be("base");
    }

    [TestMethod]
    public void Await_in_a_nested_non_async_function_in_a_module_is_a_syntax_error()
    {
        // `await` does not propagate into a nested non-async function body: it is
        // reserved in module code, so `await 0` there is an early SyntaxError.
        var act = () => ParseAndCompileModule("function f() { await 0; }");
        act.Should().Throw<JsParseException>();
    }

    [TestMethod]
    public void Top_level_await_is_rejected_in_a_classic_script()
    {
        // In a classic script `await` is an identifier, so `await expr` is an
        // early SyntaxError and nothing runs.
        var runtime = new JsRuntime();
        var vm = new JsVm(runtime);
        var act = () =>
        {
            var chunk = JsCompiler.Compile(
                new JsParser("globalThis.ran = true; await Promise.resolve(1);").ParseProgram(), "<script>");
            vm.Run(chunk);
        };
        act.Should().Throw<JsParseException>();
        runtime.GetGlobal("ran").IsUndefined.Should().BeTrue();
    }

    // -----------------------------------------------------------------------
    // 2) Module early errors (§16.2.1.6.2).
    // -----------------------------------------------------------------------

    [TestMethod]
    public void Duplicate_export_name_is_a_syntax_error()
    {
        var act = () => ParseAndCompileModule("var x; export { x }; export { x };");
        act.Should().Throw<JsParseException>();
    }

    [TestMethod]
    public void Exporting_an_undeclared_binding_is_a_syntax_error()
    {
        var act = () => ParseAndCompileModule("export { undeclared };");
        act.Should().Throw<JsParseException>();
    }

    [TestMethod]
    public void Duplicate_top_level_function_is_a_syntax_error_in_a_module()
    {
        // At the Module top level a FunctionDeclaration is a LexicallyDeclaredName,
        // so two same-named top-level functions collide (unlike a classic script).
        var act = () => ParseAndCompileModule("function x() {} function x() {}");
        act.Should().Throw<JsParseException>();
    }

    [TestMethod]
    public void Escaped_from_keyword_in_import_is_a_syntax_error()
    {
        var act = () => ParseAndCompileModule("import a fr\\u006fm 'x';");
        act.Should().Throw<JsParseException>();
    }

    [TestMethod]
    public void Importing_eval_as_a_binding_is_a_syntax_error()
    {
        // Module code is strict: `eval`/`arguments` may not be a binding name.
        var act = () => ParseAndCompileModule("import { x as eval } from 'm';");
        act.Should().Throw<JsParseException>();
    }

    [TestMethod]
    public void Top_level_return_is_a_syntax_error_in_a_module()
    {
        var act = () => ParseAndCompileModule("return;");
        act.Should().Throw<JsParseException>();
    }

    // -----------------------------------------------------------------------
    // 3) Import-binding semantics: immutability + TDZ.
    // -----------------------------------------------------------------------

    [TestMethod]
    public void Assigning_to_an_imported_binding_throws_TypeError()
    {
        // §16.2.1.6.2 — imported bindings are immutable; the assignment runs
        // inside a function so it is a runtime TypeError (not a static error).
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const value = 1;",
            ["main"] = @"
                import { value } from 'lib';
                let threw = '';
                try { (function(){ value = 2; })(); }
                catch (e) { threw = e.name; }
                report(threw);",
        };
        RunGraph(new MapHost(modules), "main").AsString.Should().Be("TypeError");
    }

    [TestMethod]
    public void Assigning_to_a_module_const_throws_TypeError()
    {
        var source = @"
            const c = 1;
            let threw = '';
            try { (function(){ c = 2; })(); } catch (e) { threw = e.name; }
            report(threw);";
        RunSingle(source).AsString.Should().Be("TypeError");
    }

    [TestMethod]
    public void Importing_a_binding_in_its_TDZ_throws_ReferenceError()
    {
        // 'main' reads the imported binding before the exporting module has
        // initialized it (the dependency reads back into the importer during its
        // own evaluation, observing the not-yet-initialized lexical binding).
        var modules = new Dictionary<string, string>
        {
            // dep, evaluated first, reaches back into main for `late` before main's
            // body has initialized it — a read of an imported binding in its TDZ.
            ["dep"] = @"
                import { late } from 'main';
                export function probe() { return late; }
                export let threw = '';
                try { probe(); } catch (e) { threw = e.name; }",
            ["main"] = @"
                import { threw } from 'dep';
                export let late = 'ready';
                report(threw);",
        };
        RunGraph(new MapHost(modules), "main").AsString.Should().Be("ReferenceError");
    }

    [TestMethod]
    public void Local_lexical_binding_is_in_TDZ_before_its_declaration()
    {
        // A module-top `const`/`let` is in the Temporal Dead Zone until its
        // initializer runs: a read before the declaration throws ReferenceError.
        var source = @"
            let threw = '';
            try { x; } catch (e) { threw = e.name; }
            const x = 1;
            report(threw + ':' + x);";
        RunSingle(source).AsString.Should().Be("ReferenceError:1");
    }

    [TestMethod]
    public void Live_binding_update_is_observed_through_an_import()
    {
        // Regression: after the immutability/TDZ changes a mutable (`let`) export
        // is still a live binding — an importer sees the exporter's later update.
        var modules = new Dictionary<string, string>
        {
            ["lib"] = @"
                export let n = 1;
                export function bump() { n = n + 1; }",
            ["main"] = @"
                import { n, bump } from 'lib';
                bump();
                bump();
                report(n);",
        };
        RunGraph(new MapHost(modules), "main").AsNumber.Should().Be(3);
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-parse-json-module", "16.2.1.8.3 ParseJSONModule")]
    [SpecFact]
    public void A_json_import_binds_the_parsed_value()
    {
        var modules = new Dictionary<string, string>
        {
            ["data"] = "{ \"a\": [1, 2] }",
            ["main"] = "import d from 'data' with { type: 'json' }; report(d.a[1]);",
        };
        RunGraph(new MapHost(modules), "main").AsNumber.Should().Be(2);
    }

    [Spec("proposal-import-text", "https://tc39.es/proposal-import-text/", "CreateTextModule")]
    [Spec("proposal-import-bytes", "https://tc39.es/proposal-import-bytes/", "CreateBytesModule")]
    [SpecFact]
    public void Text_and_bytes_imports_bind_the_source_and_an_immutable_Uint8Array_of_it()
    {
        var modules = new Dictionary<string, string>
        {
            ["data"] = "export default 'js';",
            ["main"] = """
                import js from 'data';
                import text from 'data' with { type: 'text' };
                import bytes from 'data' with { type: 'bytes' };
                const dyn = await import('data', { with: { type: 'bytes' } });
                report([js, text, bytes instanceof Uint8Array, bytes.length, bytes[0], bytes.buffer.immutable,
                    Object.getPrototypeOf(bytes) === Uint8Array.prototype, dyn.default === bytes].join('|'));
                """,
        };
        var host = new BytesHost(modules, new() { ["data"] = "export default 'js';"u8.ToArray() });
        RunGraph(host, "main").AsString.Should().Be("js|export default 'js';|true|20|101|true|true|true");
    }

    [Spec("proposal-import-bytes", "https://tc39.es/proposal-import-bytes/", "CreateBytesModule")]
    [SpecFact]
    public void A_bytes_import_keeps_a_byte_order_mark_and_bytes_that_are_not_UTF_8()
    {
        var host = new BytesHost(
            new() { ["main"] = "import b from 'bin' with { type: 'bytes' }; report(Array.from(b).join());" },
            new() { ["bin"] = [0xEF, 0xBB, 0xBF, 0x41, 0xFF, 0x00, 0xC3] });
        RunGraph(host, "main").AsString.Should().Be("239,187,191,65,255,0,195");
    }

    [Spec("proposal-import-bytes", "https://tc39.es/proposal-import-bytes/", "CreateBytesModule")]
    [SpecFact]
    public void A_bytes_import_from_a_host_that_serves_only_text_is_a_TypeError()
    {
        var modules = new Dictionary<string, string>
        {
            ["data"] = "\uFEFFtext",
            ["main"] = "import b from 'data' with { type: 'bytes' }; report(b.length);",
        };
        var act = () => RunGraph(new MapHost(modules), "main");
        act.Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("TypeError");
    }

    [Spec("proposal-import-bytes", "https://tc39.es/proposal-import-bytes/", "CreateBytesModule")]
    [SpecFact]
    public void A_bytes_import_uses_the_intrinsic_Uint8Array_after_the_buffer_globals_are_deleted()
    {
        var host = new BytesHost(
            new()
            {
                ["main"] = """
                    delete globalThis.Uint8Array; delete globalThis.ArrayBuffer; delete globalThis.DataView;
                    const { default: b } = await import('bin', { with: { type: 'bytes' } });
                    report([b.constructor.name, b.length, b[1], b.buffer.immutable, typeof Uint8Array, typeof ArrayBuffer].join());
                    """,
            },
            new() { ["bin"] = [7, 8] });
        RunGraph(host, "main").AsString.Should().Be("Uint8Array,2,8,true,undefined,undefined");
    }

    [Spec("proposal-import-bytes", "https://tc39.es/proposal-import-bytes/", "CreateBytesModule")]
    [SpecFact]
    public void A_bytes_import_works_when_Uint8Array_was_replaced_by_a_non_configurable_value()
    {
        var host = new BytesHost(
            new()
            {
                ["main"] = """
                    delete globalThis.Uint8Array;
                    Object.defineProperty(globalThis, 'Uint8Array', { value: 0, configurable: false });
                    const { default: b } = await import('bin', { with: { type: 'bytes' } });
                    report([b.constructor.name, b.length, b.buffer.immutable, globalThis.Uint8Array].join());
                    """,
            },
            new() { ["bin"] = [7, 8] });
        RunGraph(host, "main").AsString.Should().Be("Uint8Array,2,true,0");
    }

    [Spec("proposal-import-bytes", "https://tc39.es/proposal-import-bytes/", "CreateBytesModule")]
    [SpecFact]
    public void A_bytes_import_works_after_the_buffer_globals_are_deleted_and_the_global_is_non_extensible()
    {
        var host = new BytesHost(
            new()
            {
                ["main"] = """
                    delete globalThis.Uint8Array; delete globalThis.ArrayBuffer; delete globalThis.DataView;
                    Object.preventExtensions(globalThis);
                    const { default: b } = await import('bin', { with: { type: 'bytes' } });
                    report([b.constructor.name, b[0], 'Uint8Array' in globalThis, 'ArrayBuffer' in globalThis].join());
                    """,
            },
            new() { ["bin"] = [7, 8] });
        RunGraph(host, "main").AsString.Should().Be("Uint8Array,7,false,false");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-HostLoadImportedModule", "16.2.1.10 HostLoadImportedModule")]
    [SpecFact]
    public void An_unsupported_attribute_key_is_a_syntax_error()
    {
        var modules = new Dictionary<string, string>
        {
            ["data"] = "export default 1;",
            ["main"] = "import d from 'data' with { kind: 'json' }; report(d);",
        };
        var act = () => RunGraph(new MapHost(modules), "main");
        act.Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("SyntaxError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-source-text-module-record-initialize-environment", "16.2.1.6.4 InitializeEnvironment")]
    [SpecFact]
    public void A_source_phase_import_of_a_javascript_module_is_a_syntax_error()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export default 1;",
            ["main"] = "import source s from 'lib'; report(s);",
        };
        var act = () => RunGraph(new MapHost(modules), "main");
        act.Should().Throw<JsThrow>()
            .Which.Value.AsObject.Get("name").AsString.Should().Be("SyntaxError");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-moduledeclarationlinking", "16.2.1.5.1 Link")]
    [SpecFact]
    public void A_second_load_after_a_link_error_throws_the_same_error()
    {
        var runtime = new JsRuntime();
        var loader = new ModuleLoader(runtime, new MapHost(new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["mid"] = "import { a } from 'lib'; export const b = a;",
            ["main"] = "import { b } from 'mid'; import { missing } from 'lib';",
        }));
        var load = () => runtime.WithActiveVm(() => loader.LoadAndEvaluate("main"));
        load.Should().Throw<JsThrow>().Which.Value.AsObject.Get("name").AsString.Should().Be("SyntaxError");
        load.Should().Throw<JsThrow>().Which.Value.AsObject.Get("name").AsString.Should().Be("SyntaxError");
    }

    private const string DeferSpec = "https://tc39.es/proposal-defer-import-eval/";

    /// <summary>Modules that log their evaluation to <c>globalThis.log</c>.</summary>
    private static Dictionary<string, string> DeferGraph(string main) => new()
    {
        ["setup"] = "globalThis.log = [];",
        ["dep"] = "import 'setup'; log.push('dep'); export const x = 1; export function then() { return 'then'; }",
        ["main"] = main,
    };

    [Spec("proposal-defer-import-eval", DeferSpec, "10.4.6.13 IsSymbolLikeNamespaceKey")]
    [SpecFact]
    public void A_deferred_namespace_evaluates_on_the_first_string_key()
    {
        RunGraph(new MapHost(DeferGraph(@"
                import 'setup';
                import defer * as ns from 'dep';
                ns[Symbol.iterator]; ns.then; Object.isExtensible(ns);
                const before = log.join();
                const tag = ns[Symbol.toStringTag];
                const x = ns.x;
                report([before, tag, x, log.join()].join('|'));")), "main")
            .AsString.Should().Be("|Deferred Module|1|dep");
    }

    [Spec("proposal-defer-import-eval", DeferSpec, "16.2.1.4.1 EvaluateModuleSync")]
    [SpecFact]
    public void A_deferred_module_error_is_thrown_at_each_access()
    {
        RunGraph(new MapHost(new Dictionary<string, string>
        {
            ["dep"] = "export const x = 1; throw new RangeError('boom');",
            ["main"] = @"
                import defer * as ns from 'dep';
                const errors = [];
                for (let i = 0; i < 2; i++) { try { ns.x; } catch (e) { errors.push(e); } }
                report(errors.length + ' ' + errors[0].name + ' ' + (errors[0] === errors[1]));",
        }), "main").AsString.Should().Be("2 RangeError true");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-regexp.prototype.test", "22.2.6.16 RegExp.prototype.test ( S )")]
    [SpecFact]
    public void Regexp_test_reads_only_exec_from_a_deferred_namespace_prototype()
    {
        RunGraph(new MapHost(new Dictionary<string, string>
        {
            ["dep"] = "throw new RangeError('boom');",
            ["main"] = @"
                import defer * as ns from 'dep';
                const r = /a/;
                r.exec = RegExp.prototype.exec;
                Object.setPrototypeOf(r, ns);
                report(String(RegExp.prototype.test.call(r, 'a')));",
        }), "main").AsString.Should().Be("true");
    }

    [Spec("proposal-defer-import-eval", DeferSpec, "16.2.1.4.1.2 ReadyForSyncExecution")]
    [SpecFact]
    public void A_deferred_namespace_of_an_evaluating_module_throws_a_type_error()
    {
        RunGraph(new MapHost(new Dictionary<string, string>
        {
            ["dep"] = "import defer * as self from 'dep'; let name; try { self.x; } catch (e) { name = e.name; } export const x = name;",
            ["main"] = "import { x } from 'dep'; report(x);",
        }), "main").AsString.Should().Be("TypeError");
    }

    [Spec("proposal-defer-import-eval", DeferSpec, "13.3.10.4.1 ContinueDynamicImport")]
    [SpecFact]
    public void Import_defer_fulfils_with_an_unevaluated_namespace_that_is_not_a_thenable()
    {
        RunGraph(new MapHost(DeferGraph(@"
                import 'setup';
                import.defer('dep').then(ns => {
                    const before = log.join();
                    report([before, typeof ns.then, ns.x, log.join()].join('|'));
                });")), "main")
            .AsString.Should().Be("|undefined|1|dep");
    }

    [Spec("proposal-defer-import-eval", DeferSpec, "16.2.1.5.3.2 GatherAsynchronousTransitiveDependencies")]
    [SpecFact]
    public void A_deferred_import_evaluates_its_top_level_await_dependencies_first()
    {
        RunGraph(new MapHost(new Dictionary<string, string>
        {
            ["setup"] = "globalThis.log = [];",
            ["tla"] = "import 'setup'; await 0; log.push('tla');",
            ["dep"] = "import 'tla'; log.push('dep'); export const x = 1;",
            ["main"] = @"
                import 'setup';
                import defer * as ns from 'dep';
                const before = log.join();
                ns.x;
                report(before + '|' + log.join());",
        }), "main").AsString.Should().Be("tla|tla,dep");
    }

    [Spec("proposal-defer-import-eval", DeferSpec, "16.2.1.13 GetModuleNamespace")]
    [SpecFact]
    public void A_reexported_deferred_namespace_stays_deferred_and_shared()
    {
        RunGraph(new MapHost(DeferGraph(@"
                import 'setup';
                import defer * as direct from 'dep';
                import { ns } from 'mid';
                const dynamic = await import.defer('dep');
                report([ns === direct, dynamic === direct, log.join()].join('|'));").Concat(new Dictionary<string, string>
        {
            ["mid"] = "import defer * as ns from 'dep'; export { ns };",
        }).ToDictionary()), "main").AsString.Should().Be("true|true|");
    }

    [Spec("proposal-defer-import-eval", DeferSpec, "16.2.1.13 GetModuleNamespace")]
    [SpecFact]
    public void A_deferred_namespace_does_not_list_a_then_export()
    {
        RunGraph(new MapHost(DeferGraph(@"
                import defer * as ns from 'dep';
                import * as eager from 'dep';
                report(Object.getOwnPropertyNames(ns).join() + '|' + Object.getOwnPropertyNames(eager).join());")), "main")
            .AsString.Should().Be("x|then,x");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-innermoduleevaluation", "16.2.1.6.1.3.1 InnerModuleEvaluation")]
    [SpecFact]
    public void A_deferred_read_rethrows_a_dependency_rejection_that_already_settled()
    {
        RunGraph(new MapHost(new Dictionary<string, string>
        {
            ["bad"] = "await 0; throw { tag: 42 };",
            ["wrap"] = "import 'bad'; export let x = 1;",
            ["main"] = @"
                let first;
                try { await import('bad'); } catch (e) { first = e; }
                const ns = await import.defer('wrap');
                const errors = [];
                for (let i = 0; i < 2; i++) { try { ns.x; } catch (e) { errors.push(e); } }
                report([errors.length, errors[0] === first, errors[1] === first].join());",
        }), "main").AsString.Should().Be("2,true,true");
    }

    [Spec("proposal-defer-import-eval", DeferSpec, "16.2.1.4.1.2 ReadyForSyncExecution")]
    [SpecFact]
    public void A_deferred_namespace_of_a_cycle_member_throws_while_the_cycle_evaluates()
    {
        RunGraph(new MapHost(new Dictionary<string, string>
        {
            ["b"] = "import 'main'; export const x = 1;",
            ["main"] = "import 'b'; import defer * as ns from 'b'; let r; try { r = String(ns.x); } catch (e) { r = e.name; } report(r);",
        }), "main").AsString.Should().Be("TypeError");
    }

    [Spec("proposal-defer-import-eval", DeferSpec, "13.3.10.4.1 ContinueDynamicImport")]
    [SpecFact]
    public void Import_defer_starts_every_top_level_await_branch_when_one_fails()
    {
        RunGraph(new MapHost(new Dictionary<string, string>
        {
            ["setup"] = "globalThis.log = [];",
            ["s"] = "throw new RangeError('s');",
            ["t1"] = "import 's'; await 0;",
            ["t2"] = "import 'setup'; log.push('t2'); await 0;",
            ["w"] = "import 't1'; import 't2'; export const x = 1;",
            ["main"] = @"
                import 'setup';
                let r;
                try { await import.defer('w'); r = 'fulfilled'; } catch (e) { r = e.name; }
                report(r + '|' + log.join());",
        }), "main").AsString.Should().Be("RangeError|t2");
    }

    [Spec("ecma262", "https://tc39.es/ecma262/#sec-moduleevaluation", "16.2.1.6.1.3 Evaluate")]
    [SpecFact]
    public void A_cycle_member_rejects_when_its_cycle_failed_on_a_cached_error()
    {
        RunGraph(new MapHost(new Dictionary<string, string>
        {
            ["bad"] = "await 0; throw { tag: 42 };",
            ["a"] = "import 'b'; import 'bad'; export const a = 1;",
            ["b"] = "import 'a'; export const b = 1;",
            ["main"] = @"
                const errors = [];
                for (const m of ['bad', 'a', 'b']) {
                    try { await import(m); errors.push(null); } catch (e) { errors.push(e); }
                }
                report(errors.map(e => e !== null && e === errors[0]).join());",
        }), "main").AsString.Should().Be("true,true,true");
    }

    // A string export name "*" is an ordinary name, not a namespace import or a star re-export.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-static-semantics-importentriesformodule", "16.2.2.3 ImportEntriesForModule")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-static-semantics-exportentriesformodule", "16.2.3.3 ExportEntriesForModule")]
    [SpecFact]
    public void Export_name_star_is_an_ordinary_name()
    {
        RunGraph(new MapHost(new Dictionary<string, string>
        {
            ["a"] = "var x = 'ok'; export { x as '*' };",
            ["b"] = "export { '*' as z } from 'a'; export * as ns from 'a';",
            ["main"] = "import { '*' as y } from 'a'; import { z, ns } from 'b';"
                + " report(JSON.stringify([y, z, ns['*'], Object.keys(ns)]));",
        }), "main").AsString.Should().Be("[\"ok\",\"ok\",\"ok\",[\"*\"]]");
    }

    // Eval code and dynamic functions run with the ScriptOrModule of the code that created them.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-performeval", "19.2.1.1 PerformEval")]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ordinaryfunctioncreate", "10.2.3 OrdinaryFunctionCreate")]
    [SpecFact]
    public void Import_in_eval_and_dynamic_functions_resolves_against_the_caller()
    {
        RunGraph(new RelativeHost(new Dictionary<string, string>
        {
            ["dir/dep"] = "export default 'ok';",
            ["dir/main"] = @"
                const loads = [
                    eval(""import('./dep')""),
                    (0, eval)(""import('./dep')""),
                    new Function(""return import('./dep')"")(),
                    eval(""(async () => import('./dep'))()""),
                ];
                const results = await Promise.allSettled(loads);
                report(results.map(r => r.status === 'fulfilled' ? r.value.default : r.reason.name).join());",
        }), "dir/main").AsString.Should().Be("ok,ok,ok,ok");
    }
}
