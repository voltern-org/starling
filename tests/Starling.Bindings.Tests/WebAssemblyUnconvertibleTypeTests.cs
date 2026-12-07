// SPDX-License-Identifier: Apache-2.0

using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary>Modules whose functions, tags, tables or globals use a value type that has no
/// script form in Starling: exnref, and the GC and typed function references.</summary>
[TestClass]
public sealed class WebAssemblyUnconvertibleTypeTests
{
    private const string WasmJsApi = "wasm-js-api";
    private const string CallExportedFunctionUrl = "https://webassembly.github.io/spec/js-api/#call-an-exported-function";
    private const string RunHostFunctionUrl = "https://webassembly.github.io/spec/js-api/#run-a-host-function";
    private const string CreateHostFunctionUrl = "https://webassembly.github.io/spec/js-api/#create-a-host-function";
    private const string ExportsObjectUrl = "https://webassembly.github.io/spec/js-api/#create-an-exports-object";
    private const string TableGetUrl = "https://webassembly.github.io/spec/js-api/#dom-table-get";
    private const string TableSetUrl = "https://webassembly.github.io/spec/js-api/#dom-table-set";
    private const string ExceptionsUrl = "https://webassembly.github.io/spec/js-api/#exceptions";
    private const string ReadImportsUrl = "https://webassembly.github.io/spec/js-api/#read-the-imports";

    private const string Instantiate = """
        const module = new WebAssembly.Module(new Uint8Array([MODULE]));
        const calls = [];
        const e = new WebAssembly.Instance(module, { env: {
            takesExn() { calls.push('takesExn'); },
            returnsExn() { calls.push('returnsExn'); },
            takesAny() { calls.push('takesAny'); },
            takesTyped() { calls.push('takesTyped'); },
        } }).exports;
        const kind = f => { try { f(); return 'none'; } catch (x) { return x instanceof WebAssembly.Exception ? 'Exception' : x.constructor.name; } };
        """;

    [SpecFact]
    [Spec(WasmJsApi, ExportsObjectUrl, "create an exports object")]
    [Spec(WasmJsApi, CallExportedFunctionUrl, "call an Exported Function")]
    public void Function_with_an_exnref_or_GC_reference_exports_and_each_call_is_a_TypeError()
    {
        Eval("""
            result = [
                typeof e.takesExnExport, e.takesExnExport.length, typeof e.returnsExnExport, typeof e.takesAnyExport,
                kind(() => e.takesExnExport(null)), kind(() => e.returnsExnExport()), kind(() => e.takesAnyExport(null)),
                kind(() => e.takesExnExport(null))
            ].join();
            """).Should().Be("function,1,function,function,TypeError,TypeError,TypeError,TypeError");
    }

    [SpecFact]
    [Spec(WasmJsApi, RunHostFunctionUrl, "run a host function")]
    [Spec(WasmJsApi, CreateHostFunctionUrl, "create a host function")]
    public void Import_with_an_exnref_or_GC_reference_links_and_throws_a_TypeError_into_wasm()
    {
        Eval("""
            let uncaught;
            try { e.callTakesExnUncaught(); uncaught = 'none'; } catch (x) { uncaught = x.constructor === TypeError; }
            result = [
                e.callTakesExn(), e.callReturnsExn(), e.callTakesAny(), e.callTakesTyped(), uncaught, calls.length
            ].join();
            """).Should().Be("1,1,1,1,true,0");
    }

    [SpecFact]
    [Spec(WasmJsApi, CallExportedFunctionUrl, "call an Exported Function")]
    public void Wasm_passes_an_exnref_through_a_function_that_script_cannot_call()
    {
        Eval("""
            result = [e.roundTrip(41), e.roundTrip(-7)].join();
            """).Should().Be("41,-7");
    }

    [SpecFact]
    [Spec(WasmJsApi, ExceptionsUrl, "Exceptions")]
    [Spec(WasmJsApi, TableGetUrl, "get(index)")]
    [Spec(WasmJsApi, TableSetUrl, "set(index, value)")]
    public void Tag_and_table_of_exnref_type_export_without_a_script_form_and_the_global_stays_out()
    {
        Eval("""
            let thrown;
            try { e.throwExnTag(); } catch (x) { thrown = x; }
            result = [
                e.exnTag instanceof WebAssembly.Tag,
                kind(() => new WebAssembly.Exception(e.exnTag, [null])),
                thrown instanceof WebAssembly.Exception, thrown.is(e.exnTag), kind(() => thrown.getArg(e.exnTag, 0)),
                e.exnTable instanceof WebAssembly.Table, e.exnTable.length,
                kind(() => e.exnTable.get(0)), kind(() => e.exnTable.set(0, null)),
                'g' in e
            ].join();
            """).Should().Be("true,TypeError,true,true,TypeError,true,1,TypeError,TypeError,false");
    }

    [SpecFact]
    [Spec(WasmJsApi, ReadImportsUrl, "read the imports")]
    [Spec(WasmJsApi, TableSetUrl, "set(index, value)")]
    public void Memory_table_and_function_from_another_realm_are_rejected_before_they_reach_wasm()
    {
        Eval("""
            const frame = document.documentElement.appendChild(document.createElement('iframe')).contentWindow;
            const reimport = new WebAssembly.Module(new Uint8Array([REIMPORT]));
            const memory = new WebAssembly.Memory({ initial: 1 });
            const table = new WebAssembly.Table({ initial: 1, element: 'anyfunc' });
            const foreignMemory = new frame.WebAssembly.Memory({ initial: 1 });
            const foreignTable = new frame.WebAssembly.Table({ initial: 1, element: 'anyfunc' });
            const link = env => kind(() => new WebAssembly.Instance(reimport, { env }));
            result = [
                link({ m: memory, tb: table }), link({ m: foreignMemory, tb: table }), link({ m: memory, tb: foreignTable }),
                kind(() => table.set(0, e.roundTrip)), table.get(0) === e.roundTrip,
                kind(() => foreignTable.set(0, e.roundTrip)), foreignTable.get(0)
            ].join();
            """).Should().Be("none,LinkError,LinkError,none,true,TypeError,");
    }

    private static string Eval(string body)
    {
        var env = FetchTests.NewEnv("https://example.test/");
        var source = Instantiate.Replace("MODULE", ByteList(NoScriptFormModuleBytes), StringComparison.Ordinal)
            + body.Replace("REIMPORT", ByteList(ReimportModuleBytes), StringComparison.Ordinal);
        FetchTests.Eval(env.Runtime, source);
        return env.Runtime.GetGlobal("result").AsString;
    }

    private static string ByteList(byte[] bytes) =>
        string.Join(",", bytes.Select(b => "0x" + b.ToString("x2")));

    // (module
    //   (type $ft (func))
    //   (import "env" "takesExn" (func $takesExn (param exnref)))
    //   (import "env" "returnsExn" (func $returnsExn (result exnref)))
    //   (import "env" "takesAny" (func $takesAny (param anyref)))
    //   (import "env" "takesTyped" (func $takesTyped (param (ref null $ft))))
    //   (tag $t (export "t") (param i32))
    //   (tag $exnTag (export "exnTag") (param exnref))
    //   (table (export "exnTable") 1 exnref)
    //   (global (export "g") (mut exnref) (ref.null exn))
    //   (func (export "takesExnExport") (param exnref) (result i32) (i32.const 1))
    //   (func (export "returnsExnExport") (result exnref) (ref.null exn))
    //   (func (export "takesAnyExport") (param anyref))
    //   (func $consume (export "consume") (param exnref) (result exnref) (local.get 0))
    //   (func (export "callTakesExn") (result i32)
    //     (block $h
    //       (try_table (catch_all $h) (call $takesExn (ref.null exn)))
    //       (return (i32.const 0)))
    //     (i32.const 1))
    //   (func (export "callReturnsExn") (result i32)
    //     (block $h
    //       (try_table (catch_all $h) (call $returnsExn) (drop))
    //       (return (i32.const 0)))
    //     (i32.const 1))
    //   (func (export "callTakesAny") (result i32)
    //     (block $h
    //       (try_table (catch_all $h) (call $takesAny (ref.null any)))
    //       (return (i32.const 0)))
    //     (i32.const 1))
    //   (func (export "callTakesTyped") (result i32)
    //     (block $h
    //       (try_table (catch_all $h) (call $takesTyped (ref.null $ft)))
    //       (return (i32.const 0)))
    //     (i32.const 1))
    //   (func (export "callTakesExnUncaught") (call $takesExn (ref.null exn)))
    //   (func (export "throwExnTag") (throw $exnTag (ref.null exn)))
    //   (func (export "roundTrip") (param i32) (result i32)
    //     (block $outer (result i32)
    //       (try_table (catch $t $outer)
    //         (block $h (result i32 exnref)
    //           (try_table (catch_ref $t $h) (throw $t (local.get 0)))
    //           (unreachable))
    //         (call $consume)
    //         (throw_ref))
    //       (unreachable))))
    private static readonly byte[] NoScriptFormModuleBytes =
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x32,0x0b,0x60,0x00,0x00,0x60,0x01,
        0x69,0x00,0x60,0x00,0x01,0x69,0x60,0x01,0x63,0x6e,0x00,0x60,0x01,0x63,0x00,0x00,
        0x60,0x01,0x7f,0x00,0x60,0x01,0x69,0x01,0x7f,0x60,0x01,0x69,0x01,0x69,0x60,0x00,
        0x01,0x7f,0x60,0x01,0x7f,0x01,0x7f,0x60,0x00,0x02,0x7f,0x69,0x02,0x41,0x04,0x03,
        0x65,0x6e,0x76,0x08,0x74,0x61,0x6b,0x65,0x73,0x45,0x78,0x6e,0x00,0x01,0x03,0x65,
        0x6e,0x76,0x0a,0x72,0x65,0x74,0x75,0x72,0x6e,0x73,0x45,0x78,0x6e,0x00,0x02,0x03,
        0x65,0x6e,0x76,0x08,0x74,0x61,0x6b,0x65,0x73,0x41,0x6e,0x79,0x00,0x03,0x03,0x65,
        0x6e,0x76,0x0a,0x74,0x61,0x6b,0x65,0x73,0x54,0x79,0x70,0x65,0x64,0x00,0x04,0x03,
        0x0c,0x0b,0x06,0x02,0x03,0x07,0x08,0x08,0x08,0x08,0x00,0x00,0x09,0x04,0x04,0x01,
        0x69,0x00,0x01,0x0d,0x05,0x02,0x00,0x05,0x00,0x01,0x06,0x06,0x01,0x69,0x01,0xd0,
        0x69,0x0b,0x07,0xcd,0x01,0x0f,0x01,0x74,0x04,0x00,0x06,0x65,0x78,0x6e,0x54,0x61,
        0x67,0x04,0x01,0x08,0x65,0x78,0x6e,0x54,0x61,0x62,0x6c,0x65,0x01,0x00,0x01,0x67,
        0x03,0x00,0x0e,0x74,0x61,0x6b,0x65,0x73,0x45,0x78,0x6e,0x45,0x78,0x70,0x6f,0x72,
        0x74,0x00,0x04,0x10,0x72,0x65,0x74,0x75,0x72,0x6e,0x73,0x45,0x78,0x6e,0x45,0x78,
        0x70,0x6f,0x72,0x74,0x00,0x05,0x0e,0x74,0x61,0x6b,0x65,0x73,0x41,0x6e,0x79,0x45,
        0x78,0x70,0x6f,0x72,0x74,0x00,0x06,0x07,0x63,0x6f,0x6e,0x73,0x75,0x6d,0x65,0x00,
        0x07,0x0c,0x63,0x61,0x6c,0x6c,0x54,0x61,0x6b,0x65,0x73,0x45,0x78,0x6e,0x00,0x08,
        0x0e,0x63,0x61,0x6c,0x6c,0x52,0x65,0x74,0x75,0x72,0x6e,0x73,0x45,0x78,0x6e,0x00,
        0x09,0x0c,0x63,0x61,0x6c,0x6c,0x54,0x61,0x6b,0x65,0x73,0x41,0x6e,0x79,0x00,0x0a,
        0x0e,0x63,0x61,0x6c,0x6c,0x54,0x61,0x6b,0x65,0x73,0x54,0x79,0x70,0x65,0x64,0x00,
        0x0b,0x14,0x63,0x61,0x6c,0x6c,0x54,0x61,0x6b,0x65,0x73,0x45,0x78,0x6e,0x55,0x6e,
        0x63,0x61,0x75,0x67,0x68,0x74,0x00,0x0c,0x0b,0x74,0x68,0x72,0x6f,0x77,0x45,0x78,
        0x6e,0x54,0x61,0x67,0x00,0x0d,0x09,0x72,0x6f,0x75,0x6e,0x64,0x54,0x72,0x69,0x70,
        0x00,0x0e,0x0a,0x94,0x01,0x0b,0x04,0x00,0x41,0x01,0x0b,0x04,0x00,0xd0,0x69,0x0b,
        0x02,0x00,0x0b,0x04,0x00,0x20,0x00,0x0b,0x14,0x00,0x02,0x40,0x1f,0x40,0x01,0x02,
        0x00,0xd0,0x69,0x10,0x00,0x0b,0x41,0x00,0x0f,0x0b,0x41,0x01,0x0b,0x13,0x00,0x02,
        0x40,0x1f,0x40,0x01,0x02,0x00,0x10,0x01,0x1a,0x0b,0x41,0x00,0x0f,0x0b,0x41,0x01,
        0x0b,0x14,0x00,0x02,0x40,0x1f,0x40,0x01,0x02,0x00,0xd0,0x6e,0x10,0x02,0x0b,0x41,
        0x00,0x0f,0x0b,0x41,0x01,0x0b,0x14,0x00,0x02,0x40,0x1f,0x40,0x01,0x02,0x00,0xd0,
        0x00,0x10,0x03,0x0b,0x41,0x00,0x0f,0x0b,0x41,0x01,0x0b,0x06,0x00,0xd0,0x69,0x10,
        0x00,0x0b,0x06,0x00,0xd0,0x69,0x08,0x01,0x0b,0x1f,0x00,0x02,0x7f,0x1f,0x40,0x01,
        0x00,0x00,0x00,0x02,0x0a,0x1f,0x40,0x01,0x01,0x00,0x00,0x20,0x00,0x08,0x00,0x0b,
        0x00,0x0b,0x10,0x07,0x0a,0x0b,0x00,0x0b,0x0b,
    ];

    // (module
    //   (import "env" "m" (memory 1))
    //   (import "env" "tb" (table 1 funcref)))
    private static readonly byte[] ReimportModuleBytes =
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x02,0x15,0x02,0x03,0x65,0x6e,0x76,0x01,
        0x6d,0x02,0x00,0x01,0x03,0x65,0x6e,0x76,0x02,0x74,0x62,0x01,0x70,0x00,0x01,
    ];
}
