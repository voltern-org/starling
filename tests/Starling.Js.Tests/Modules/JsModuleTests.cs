using AwesomeAssertions;
using Starling.Js.Modules;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Modules;

/// <summary>
/// ES2024 §16.2 module compile + load + run coverage: named / default /
/// namespace imports, live bindings, re-exports, and cyclic imports. Modules
/// are supplied through an in-memory <see cref="IModuleHost"/> so the graph is
/// self-contained.
/// </summary>
[TestClass]
public class JsModuleTests
{
    /// <summary>In-memory module host: a flat map of bare specifiers to source.
    /// Resolution is identity (relative resolution is exercised by the engine
    /// file:// tests); fetching reads the map.</summary>
    private sealed class MapHost(Dictionary<string, string> modules) : IModuleHost
    {
        public string? Resolve(string specifier, string? referrer) =>
            modules.ContainsKey(specifier) ? specifier : null;

        public string? FetchSource(string resolvedUrl) =>
            modules.TryGetValue(resolvedUrl, out var src) ? src : null;
    }

    /// <summary>Run the entry module and return the value of a global the entry
    /// module wrote, so tests can observe cross-module results.</summary>
    private static JsValue RunGraph(Dictionary<string, string> modules, string entry, string resultGlobal)
    {
        var runtime = new JsRuntime();
        JsValue captured = JsValue.Undefined;
        runtime.RegisterGlobal("report", args =>
        {
            captured = args.Length > 0 ? args[0] : JsValue.Undefined;
            return JsValue.Undefined;
        });
        var loader = new ModuleLoader(runtime, new MapHost(modules));
        runtime.WithActiveVm(() => loader.LoadAndEvaluate(entry));
        // resultGlobal lets a test alternatively read a global the entry set.
        return resultGlobal.Length == 0 ? captured : runtime.GetGlobal(resultGlobal);
    }

    [TestMethod]
    public void Named_export_and_import_across_modules()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const answer = 42; export function greet(){ return 'hi'; }",
            ["main"] = "import { answer, greet } from 'lib'; report(answer + ':' + greet());",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("42:hi");
    }

    [TestMethod]
    public void Default_export_and_import()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export default function(x){ return x * 2; }",
            ["main"] = "import dbl from 'lib'; report(dbl(21));",
        };
        RunGraph(modules, "main", "").AsNumber.Should().Be(42);
    }

    // An anonymous `export default function` is a HoistableDeclaration: its
    // binding is initialized when the module environment is created, so the
    // module's own code can call it through a self-import before the export.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-source-text-module-record-initialize-environment", "16.2.1.6.4 InitializeEnvironment")]
    [SpecFact]
    public void Anonymous_default_function_export_is_hoisted()
    {
        var modules = new Dictionary<string, string>
        {
            ["main"] = "import f from 'main'; report(f() + ':' + f.name); export default function() { return 23; }",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("23:default");
    }

    // A parenthesized function is an AssignmentExpression, not a declaration,
    // so its default binding stays in the TDZ until the export statement runs.
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-exports-runtime-semantics-evaluation", "16.2.3.7 Runtime Semantics: Evaluation")]
    [SpecFact]
    public void Parenthesized_default_function_export_is_not_hoisted()
    {
        var modules = new Dictionary<string, string>
        {
            ["main"] = "import f from 'main'; var r; try { f(); r = 'hoisted'; } catch (e) { r = e.constructor.name; } report(r); export default (function() { return 23; });",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("ReferenceError");
    }

    [TestMethod]
    public void Default_and_named_combined()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const name = 'lib'; export default 7;",
            ["main"] = "import val, { name } from 'lib'; report(name + '=' + val);",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("lib=7");
    }

    [TestMethod]
    public void Namespace_import_exposes_all_exports()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1; export const b = 2;",
            ["main"] = "import * as ns from 'lib'; report(ns.a + ns.b);",
        };
        RunGraph(modules, "main", "").AsNumber.Should().Be(3);
    }

    [TestMethod]
    public void Live_binding_reflects_exporter_mutation()
    {
        // count starts at 0; tick() increments the module-local binding. The
        // importer must observe the post-mutation value (live binding), not a
        // snapshot taken at import time.
        var modules = new Dictionary<string, string>
        {
            ["counter"] = "export let count = 0; export function tick(){ count = count + 1; }",
            ["main"] = "import { count, tick } from 'counter'; tick(); tick(); report(count);",
        };
        RunGraph(modules, "main", "").AsNumber.Should().Be(2);
    }

    [TestMethod]
    public void Indirect_reexport_forwards_named_binding()
    {
        var modules = new Dictionary<string, string>
        {
            ["base"] = "export const value = 99;",
            ["mid"] = "export { value } from 'base';",
            ["main"] = "import { value } from 'mid'; report(value);",
        };
        RunGraph(modules, "main", "").AsNumber.Should().Be(99);
    }

    [TestMethod]
    public void Star_reexport_forwards_all_names()
    {
        var modules = new Dictionary<string, string>
        {
            ["base"] = "export const x = 5; export const y = 6;",
            ["mid"] = "export * from 'base';",
            ["main"] = "import { x, y } from 'mid'; report(x + y);",
        };
        RunGraph(modules, "main", "").AsNumber.Should().Be(11);
    }

    [TestMethod]
    public void Multiple_star_reexports_forward_names_from_each_dependency()
    {
        var modules = new Dictionary<string, string>
        {
            ["import1"] = "export const value1 = 1;",
            ["import2"] = "export const value2 = 2;",
            ["barrel"] = "export * from 'import1'; export * from 'import2';",
            ["main"] = "import { value1, value2 } from 'barrel'; report(`${value1} ${value2}`);",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("1 2");
    }

    [TestMethod]
    public void Named_star_export_exposes_dependency_namespace()
    {
        var modules = new Dictionary<string, string>
        {
            ["dep"] = "export const value1 = 5;",
            ["barrel"] = "export * as ns from 'dep';",
            ["main"] = "import { ns } from 'barrel'; report(ns.value1);",
        };
        RunGraph(modules, "main", "").AsNumber.Should().Be(5);
    }

    [TestMethod]
    public void Cyclic_import_evaluates_without_deadlock()
    {
        // a imports from b and b imports from a. Per spec, the function
        // declarations are hoisted/instantiated so the cross-references resolve
        // even though evaluation order is a→b (a is entry). a calls b.fromB()
        // which calls a.fromA(); the live bindings make both visible.
        var modules = new Dictionary<string, string>
        {
            ["a"] = "import { fromB } from 'b'; export function fromA(){ return 'A'; } report(fromB());",
            ["b"] = "import { fromA } from 'a'; export function fromB(){ return 'B+' + fromA(); }",
        };
        RunGraph(modules, "a", "").AsString.Should().Be("B+A");
    }

    [TestMethod]
    public void Side_effect_import_runs_dependency_once()
    {
        var modules = new Dictionary<string, string>
        {
            ["dep"] = "globalThis.sideEffect = (globalThis.sideEffect || 0) + 1;",
            ["main"] = "import 'dep'; import 'dep'; report(globalThis.sideEffect);",
        };
        RunGraph(modules, "main", "").AsNumber.Should().Be(1);
    }

    [TestMethod]
    public void Imported_class_default_export()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export default class { hello(){ return 'world'; } }",
            ["main"] = "import C from 'lib'; const c = new C(); report(c.hello());",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("world");
    }

    // =====================================================================
    // §10.4.6 Module Namespace Exotic Object behaviour.
    // =====================================================================

    [TestMethod]
    public void Namespace_toStringTag_is_Module()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["main"] = "import * as ns from 'lib'; " +
                       "report(ns[Symbol.toStringTag] + '/' + Object.prototype.toString.call(ns));",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("Module/[object Module]");
    }

    [TestMethod]
    public void Namespace_is_not_extensible()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["main"] = "import * as ns from 'lib'; report(Object.isExtensible(ns));",
        };
        RunGraph(modules, "main", "").AsBool.Should().BeFalse();
    }

    [TestMethod]
    public void Namespace_prototype_is_null()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["main"] = "import * as ns from 'lib'; report(Object.getPrototypeOf(ns) === null);",
        };
        RunGraph(modules, "main", "").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Namespace_keys_are_sorted_exports_without_toStringTag()
    {
        // Declared out of code-unit order; [[OwnPropertyKeys]] must sort them.
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const c = 3; export const a = 1; export const b = 2;",
            ["main"] = "import * as ns from 'lib'; report(Object.keys(ns).join(','));",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("a,b,c");
    }

    [TestMethod]
    public void Namespace_ownPropertyNames_sorted_then_default_excludes_symbol()
    {
        // getOwnPropertyNames returns only string keys (sorted); the
        // @@toStringTag symbol is not among them.
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const z = 1; export const a = 2;",
            ["main"] = "import * as ns from 'lib'; report(Object.getOwnPropertyNames(ns).join(','));",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("a,z");
    }

    [TestMethod]
    public void Namespace_reflect_own_keys_is_sorted_strings_then_toStringTag()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const b = 1; export const a = 2;",
            ["main"] = "import * as ns from 'lib'; const ks = Reflect.ownKeys(ns); " +
                       "report(ks.length + '|' + ks[0] + '|' + ks[1] + '|' + (ks[2] === Symbol.toStringTag));",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("3|a|b|true");
    }

    [TestMethod]
    public void Namespace_getOwnPropertySymbols_is_toStringTag_only()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["main"] = "import * as ns from 'lib'; const syms = Object.getOwnPropertySymbols(ns); " +
                       "report(syms.length + '|' + (syms[0] === Symbol.toStringTag));",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("1|true");
    }

    [TestMethod]
    public void Namespace_live_binding_value_updates_through_namespace()
    {
        // The namespace must reflect a later mutation of the exporting binding.
        var modules = new Dictionary<string, string>
        {
            ["counter"] = "export let count = 0; export function tick(){ count = count + 1; }",
            ["main"] = "import * as ns from 'counter'; const before = ns.count; " +
                       "ns.tick(); ns.tick(); report(before + '->' + ns.count);",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("0->2");
    }

    [TestMethod]
    public void Namespace_get_own_property_descriptor_is_live_data_descriptor()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 42;",
            ["main"] = "import * as ns from 'lib'; " +
                       "const d = Object.getOwnPropertyDescriptor(ns, 'a'); " +
                       "report(d.value + '/' + d.writable + '/' + d.enumerable + '/' + d.configurable);",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("42/true/true/false");
    }

    [TestMethod]
    public void Namespace_get_missing_export_is_undefined()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["main"] = "import * as ns from 'lib'; report(typeof ns.nope);",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("undefined");
    }

    [TestMethod]
    public void Namespace_has_reports_exports_and_toStringTag_only()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["main"] = "import * as ns from 'lib'; " +
                       "report(('a' in ns) + ',' + ('b' in ns) + ',' + (Symbol.toStringTag in ns) + ',' + (Symbol.iterator in ns));",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("true,false,true,false");
    }

    [TestMethod]
    public void Namespace_strict_assignment_throws()
    {
        // Module code is always strict, so [[Set]] returning false throws.
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["main"] = "import * as ns from 'lib'; " +
                       "let threw = false; try { ns.a = 5; } catch (e) { threw = e instanceof TypeError; } " +
                       "report(threw + '/' + ns.a);",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("true/1");
    }

    [TestMethod]
    public void Namespace_defineProperty_throws_on_change()
    {
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["main"] = "import * as ns from 'lib'; " +
                       "let threw = false; " +
                       "try { Object.defineProperty(ns, 'a', { value: 9 }); } catch (e) { threw = e instanceof TypeError; } " +
                       "report(threw + '/' + ns.a);",
        };
        RunGraph(modules, "main", "").AsString.Should().Be("true/1");
    }

    [TestMethod]
    public void Namespace_defineProperty_succeeds_on_exact_match()
    {
        // Redefining with the exact current descriptor is allowed (returns true).
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["main"] = "import * as ns from 'lib'; " +
                       "let ok = true; " +
                       "try { Object.defineProperty(ns, 'a', " +
                       "  { value: 1, writable: true, enumerable: true, configurable: false }); } " +
                       "catch (e) { ok = false; } report(ok);",
        };
        RunGraph(modules, "main", "").AsBool.Should().BeTrue();
    }

    [TestMethod]
    public void Namespace_delete_existing_export_fails_unknown_succeeds()
    {
        // delete returns false for an existing export (and @@toStringTag) and
        // true for any other key. In sloppy-eval'd report we just observe the
        // results; the delete on the export is a strict-mode TypeError, so we
        // probe via the boolean result inside a try.
        var modules = new Dictionary<string, string>
        {
            ["lib"] = "export const a = 1;",
            ["main"] = "import * as ns from 'lib'; " +
                       "let delA = false; try { delA = delete ns.a; } catch (e) { delA = 'threw'; } " +
                       "const delB = delete ns.nope; " +
                       "report(delA + '/' + delB);",
        };
        // `delete ns.a` in strict module code: the binding exists and is
        // non-configurable, so [[Delete]] returns false → strict delete throws.
        RunGraph(modules, "main", "").AsString.Should().Be("threw/true");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-runtime-semantics-classdefinitionevaluation", "15.7.14 ClassDefinitionEvaluation")]
    public void Module_top_level_class_bodies_see_the_class_inner_name()
    {
        // Angular's `var Ae=class e{static \u0275prov=D({token:e,...})}` at module
        // top level: the class's inner binding must be visible to static fields,
        // methods and the constructor. A declaration's static field must see it
        // too, before the outer module binding leaves its TDZ.
        var modules = new Dictionary<string, string>
        {
            ["main"] = """
                var A = class e { static p = e; m() { return e; } constructor() { this.c = e; } };
                class B { static p = B; }
                report([A.p === A, new A().m() === A, new A().c === A, B.p === B].join());
                """,
        };
        RunGraph(modules, "main", "").AsString.Should().Be("true,true,true,true");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-blockdeclarationinstantiation", "14.2.3 BlockDeclarationInstantiation")]
    public void Module_block_lexicals_captured_by_closures_are_shared_bindings()
    {
        // A closure over a block-scoped `let` in module code must observe later
        // writes, and a hoisted block function must see the `let` once initialized.
        var modules = new Dictionary<string, string>
        {
            ["main"] = """
                { let x = 1; var f = () => x; x = 2; }
                { function h() { return k; } let k = 5; var g = h; }
                report(f() + ',' + g());
                """,
        };
        RunGraph(modules, "main", "").AsString.Should().Be("2,5");
    }

    [TestMethod]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-blockdeclarationinstantiation", "14.2.3 BlockDeclarationInstantiation")]
    public void Module_block_lexical_shadowing_a_top_level_binding_is_shared_with_closures()
    {
        // Module capture analysis drops top-level names because they live in
        // module cells. A block-level let that shadows one still needs its own
        // shared cell, or closures snapshot it and closure writes fail.
        var modules = new Dictionary<string, string>
        {
            ["main"] = """
                const e = 'top'; let inc, get;
                { let e = 1; inc = () => { e++; }; get = () => e; }
                inc();
                const t = 'top'; const out = [];
                for (const k of [1, 2]) { let t = k; out.push(() => t); t += 10; }
                report(get() + ':' + e + '|' + out.map(f => f()).join() + t);
                """,
        };
        RunGraph(modules, "main", "").AsString.Should().Be("2:top|11,12top");
    }
}
