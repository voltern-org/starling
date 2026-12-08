// SPDX-License-Identifier: Apache-2.0

using AwesomeAssertions;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Bindings.Tests;

[TestClass]
public sealed class WebAssemblyBindingTests
{
    [TestMethod]
    public async Task Instantiate_self_contained_numeric_module()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            const bytes = new Uint8Array([
                0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
                0x01,0x07,0x01,0x60,0x02,0x7f,0x7f,0x01,0x7f,
                0x03,0x02,0x01,0x00,
                0x07,0x07,0x01,0x03,0x61,0x64,0x64,0x00,0x00,
                0x0a,0x09,0x01,0x07,0x00,0x20,0x00,0x20,0x01,0x6a,0x0b
            ]);
            globalThis.valid = WebAssembly.validate(bytes);
            globalThis.answer = null;
            globalThis.shapes = null;
            WebAssembly.instantiate(bytes).then(function (result) {
                globalThis.answer = result.instance.exports.add(40, 2);
                globalThis.shapes =
                    (result.module instanceof WebAssembly.Module) + ':' +
                    (result.instance instanceof WebAssembly.Instance);
            });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("answer").IsNumber);

        env.Runtime.GetGlobal("valid").AsBool.Should().BeTrue();
        env.Runtime.GetGlobal("answer").AsNumber.Should().Be(42);
        env.Runtime.GetGlobal("shapes").AsString.Should().Be("true:true");
    }

    [TestMethod]
    [Spec("wasm-js-api", "https://webassembly.github.io/spec/js-api/#dom-module-imports")]
    public void Module_imports_and_exports_describe_every_kind()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        // (module
        //   (import "env" "f" (func)) (import "env" "mem" (memory 1))
        //   (import "env" "tab" (table 1 funcref)) (import "env" "g" (global i32))
        //   (global i32 (i32.const 0))
        //   (export "f" (func 0)) (export "m" (memory 0)) (export "t" (table 0)) (export "g" (global 1)))
        FetchTests.Eval(env.Runtime, """
            const bytes = new Uint8Array([
                0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
                0x01,0x04,0x01,0x60,0x00,0x00,
                0x02,0x29,0x04,
                0x03,0x65,0x6e,0x76,0x01,0x66,0x00,0x00,
                0x03,0x65,0x6e,0x76,0x03,0x6d,0x65,0x6d,0x02,0x00,0x01,
                0x03,0x65,0x6e,0x76,0x03,0x74,0x61,0x62,0x01,0x70,0x00,0x01,
                0x03,0x65,0x6e,0x76,0x01,0x67,0x03,0x7f,0x00,
                0x06,0x06,0x01,0x7f,0x00,0x41,0x00,0x0b,
                0x07,0x11,0x04,0x01,0x66,0x00,0x00,0x01,0x6d,0x02,0x00,0x01,0x74,0x01,0x00,0x01,0x67,0x03,0x01
            ]);
            const module = new WebAssembly.Module(bytes);
            const show = list => list.map(d => Object.keys(d).map(k => d[k]).join('/')).join(',');
            let notModule = '';
            try { WebAssembly.Module.imports({}); } catch (err) { notModule = err.name; }
            globalThis.result = [show(WebAssembly.Module.imports(module)), show(WebAssembly.Module.exports(module)),
                Array.isArray(WebAssembly.Module.exports(module)), notModule].join(' | ');
        """);

        env.Runtime.GetGlobal("result").AsString.Should().Be(
            "env/f/function,env/mem/memory,env/tab/table,env/g/global | f/function,m/memory,t/table,g/global | true | TypeError");
    }

    [TestMethod]
    [Spec("wasm-js-api", "https://webassembly.github.io/spec/js-api/#create-a-memory-object")]
    public void A_memory_has_one_object_under_every_export_name_and_after_import()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        // own:      (module (memory 1) (export "a" (memory 0)) (export "b" (memory 0)))
        // reexport: (module (import "env" "mem" (memory 1)) (export "out" (memory 0)))
        FetchTests.Eval(env.Runtime, """
            const own = new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array([
                0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
                0x05,0x03,0x01,0x00,0x01,
                0x07,0x09,0x02,0x01,0x61,0x02,0x00,0x01,0x62,0x02,0x00]))).exports;
            const reexport = new WebAssembly.Module(new Uint8Array([
                0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
                0x02,0x0c,0x01,0x03,0x65,0x6e,0x76,0x03,0x6d,0x65,0x6d,0x02,0x00,0x01,
                0x07,0x07,0x01,0x03,0x6f,0x75,0x74,0x02,0x00]));
            const made = new WebAssembly.Memory({ initial: 1 });
            globalThis.result = [own.a === own.b,
                new WebAssembly.Instance(reexport, { env: { mem: made } }).exports.out === made,
                new WebAssembly.Instance(reexport, { env: { mem: own.a } }).exports.out === own.b].join(',');
        """);

        env.Runtime.GetGlobal("result").AsString.Should().Be("true,true,true");
    }

    [TestMethod]
    public void Module_and_instance_constructors_work()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            const bytes = new Uint8Array([
                0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
                0x01,0x07,0x01,0x60,0x02,0x7f,0x7f,0x01,0x7f,
                0x03,0x02,0x01,0x00,
                0x07,0x07,0x01,0x03,0x61,0x64,0x64,0x00,0x00,
                0x0a,0x09,0x01,0x07,0x00,0x20,0x00,0x20,0x01,0x6a,0x0b
            ]);
            const module = new WebAssembly.Module(bytes);
            const instance = new WebAssembly.Instance(module);
            globalThis.answer = instance.exports.add(7, 5);
        """);

        env.Runtime.GetGlobal("answer").AsNumber.Should().Be(12);
    }

    [TestMethod]
    public async Task Compile_decodes_buffer_source_module()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            const bytes = new Uint8Array([
                0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
                0x01,0x07,0x01,0x60,0x02,0x7f,0x7f,0x01,0x7f,
                0x03,0x02,0x01,0x00,
                0x07,0x07,0x01,0x03,0x61,0x64,0x64,0x00,0x00,
                0x0a,0x09,0x01,0x07,0x00,0x20,0x00,0x20,0x01,0x6a,0x0b
            ]);
            globalThis.answer = null;
            WebAssembly.compile(bytes).then(function (module) {
                const instance = new WebAssembly.Instance(module);
                globalThis.answer = instance.exports.add(15, 27);
            });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("answer").IsNumber);

        env.Runtime.GetGlobal("answer").AsNumber.Should().Be(42);
    }

    [TestMethod]
    public async Task Instantiate_streaming_fetches_and_instantiates_imported_function_module()
    {
        await using var server = await LocalServer.Start(ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/wasm";
            var bytes = ImportedFunctionModuleBytes();
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        });
        var env = FetchTests.NewEnv(server.BaseUrl);

        FetchTests.Eval(env.Runtime, $$"""
            globalThis.answer = null;
            WebAssembly.instantiateStreaming(fetch('{{server.BaseUrl}}/imported-function.wasm'), {
                env: {
                    hostAdd: function (a, b) { return a + b + 1; }
                }
            }).then(function (result) {
                globalThis.answer = result.instance.exports.call(10, 20);
            });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("answer").IsNumber);

        env.Runtime.GetGlobal("answer").AsNumber.Should().Be(31);
    }

    [TestMethod]
    public async Task Compile_streaming_fetches_module_for_later_instantiation()
    {
        await using var server = await LocalServer.Start(ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/wasm";
            var bytes = ImportedFunctionModuleBytes();
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        });
        var env = FetchTests.NewEnv(server.BaseUrl);

        FetchTests.Eval(env.Runtime, $$"""
            globalThis.answer = null;
            WebAssembly.compileStreaming(fetch('{{server.BaseUrl}}/imported-function.wasm'))
                .then(function (module) {
                    const instance = new WebAssembly.Instance(module, {
                        env: {
                            hostAdd: function (a, b) { return a + b + 7; }
                        }
                    });
                    globalThis.answer = instance.exports.call(2, 3);
                });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("answer").IsNumber);

        env.Runtime.GetGlobal("answer").AsNumber.Should().Be(12);
    }

    [TestMethod]
    public async Task Imported_function_can_be_called_from_wasm()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(ImportedFunctionModuleBytes())}}]);
            globalThis.answer = null;
            WebAssembly.instantiate(bytes, {
                env: {
                    hostAdd: function (a, b) { return a + b + 3; }
                }
            }).then(function (result) {
                globalThis.answer = result.instance.exports.call(4, 5);
            });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("answer").IsNumber);

        env.Runtime.GetGlobal("answer").AsNumber.Should().Be(12);
    }

    [TestMethod]
    public async Task Imported_zero_arg_module_closure_runs_scheduler_guard()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(ImportedZeroArgModuleBytes())}}]);
            let Jo;
            let calls = 0;
            const Ke = {
                safeSetTimeout(callback, delay) {
                    calls++;
                    return 7;
                }
            };
            function Ko() {}
            function schedule() {
                Jo || (Jo = Ke.safeSetTimeout(Ko, 0));
            }
            globalThis.answer = null;
            WebAssembly.instantiate(bytes, { env: { schedule } }).then(function (result) {
                result.instance.exports.call();
                globalThis.answer = calls + ':' + Jo;
            });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("answer").IsString);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("1:7");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#create-a-host-function", "create a host function")]
    public async Task Imported_function_throw_surfaces_to_export_caller()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(ImportedZeroArgModuleBytes())}}]);
            const thrown = new Error('boom');
            globalThis.answer = null;
            WebAssembly.instantiate(bytes, {
                env: {
                    schedule() { throw thrown; }
                }
            }).then(function (result) {
                try {
                    result.instance.exports.call();
                    globalThis.answer = 'unexpected';
                } catch (error) {
                    globalThis.answer = String(error === thrown);
                }
            });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("answer").IsString);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("true");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#create-a-host-function", "create a host function")]
    public void Value_thrown_by_an_import_reaches_export_table_and_start_callers_unchanged()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const thrower = thrown => ({ env: { f() { throw thrown; }, schedule() { throw thrown; } } });
            const caught = f => { try { f(); return undefined; } catch (e) { return e; } };
            const zeroArg = new WebAssembly.Module(new Uint8Array([{{ByteList(ImportedZeroArgModuleBytes())}}]));
            const table = new WebAssembly.Module(new Uint8Array([{{ByteList(TableCallsImportModuleBytes())}}]));
            const start = new WebAssembly.Module(new Uint8Array([{{ByteList(StartCallsImportModuleBytes())}}]));

            const plain = { reason: 'plain' };
            const direct = caught(() => new WebAssembly.Instance(zeroArg, thrower(plain)).exports.call());
            const viaTable = caught(() => new WebAssembly.Instance(table, thrower(plain)).exports.table.get(0)());
            const viaStart = caught(() => new WebAssembly.Instance(start, thrower(plain)));
            const primitive = caught(() => new WebAssembly.Instance(zeroArg, thrower(42)).exports.call());

            const tag = new WebAssembly.Tag({ parameters: ['i32'] });
            const exn = new WebAssembly.Exception(tag, [7]);
            const inner = new WebAssembly.Instance(zeroArg, thrower(exn));
            const outer = new WebAssembly.Instance(zeroArg, { env: { schedule() { inner.exports.call(); } } });
            const nested = caught(() => outer.exports.call());

            const isException = nested instanceof WebAssembly.Exception;
            globalThis.answer = [
                direct === plain, viaTable === plain, viaStart === plain, String(primitive),
                nested === exn, isException && nested.is(tag), isException && nested.getArg(tag, 0)
            ].join();
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("true,true,true,42,true,true,7");
    }

    [TestMethod]
    public void Canceled_script_in_an_import_stops_the_export_caller_without_a_catchable_error()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        using var abort = new CancellationTokenSource();
        env.Runtime.AbortToken = abort.Token;
        env.Runtime.RegisterGlobal("cancelHost", _ =>
        {
            abort.Cancel();
            return JsValue.Undefined;
        });

        var call = () => FetchTests.Eval(env.Runtime, $$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(ImportedZeroArgModuleBytes())}}]));
            const exports = new WebAssembly.Instance(module, { env: { schedule() { cancelHost(); while (true) {} } } }).exports;
            globalThis.caught = 'none';
            try { exports.call(); } catch (e) { globalThis.caught = String(e); }
        """);

        call.Should().Throw<OperationCanceledException>();
        env.Runtime.GetGlobal("caught").AsString.Should().Be("none");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#run-a-host-function", "run a host function")]
    public void Multi_value_import_that_returns_a_non_object_throws_TypeError_to_the_caller()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const pair = new WebAssembly.Module(new Uint8Array([{{ByteList(ImportedPairModuleBytes())}}]));
            let caught;
            try { new WebAssembly.Instance(pair, { env: { pair: () => 5 } }).exports.call(); } catch (e) { caught = e; }
            globalThis.answer = String(caught instanceof TypeError);
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("true");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#dom-webassembly-instantiate-moduleobject-importobject", "instantiate")]
    public async Task Start_function_throw_rejects_instantiate_with_the_thrown_value()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(StartCallsImportModuleBytes())}}]);
            const thrown = { reason: 'start' };
            globalThis.answer = null;
            WebAssembly.instantiate(bytes, { env: { f() { throw thrown; } } }).then(
                function () { globalThis.answer = 'unexpected'; },
                function (reason) { globalThis.answer = String(reason === thrown); });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("answer").IsString);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("true");
    }

    [SpecFact]
    [Spec(WasmJsApi, ToWebAssemblyValueUrl, "ToWebAssemblyValue")]
    public void Export_arguments_convert_through_ToWebAssemblyValue()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(ValueConversionModuleBytes())}}]));
            const e = new WebAssembly.Instance(module, { env: { i32: () => 0, i64: () => 0n, pair: () => [0, 0n] } }).exports;
            const call = (f, ...args) => { try { return String(f(...args)); } catch (x) { return x.constructor.name; } };
            globalThis.answer = [
                call(e.id32, 4294967297), call(e.id32, { valueOf() { return 7; } }), call(e.id32, -1.9), call(e.id32, NaN),
                call(e.id64, 5), call(e.id64), call(e.id64, 2n ** 64n + 5n), call(e.id64, 2n ** 63n),
                e.idf32(0.1) === Math.fround(0.1), call(e.idf32, { valueOf() { return 2.5; } }),
                call(e.idf64, { [Symbol.toPrimitive]() { return 1.5; } })
            ].join('|');
        """);

        env.Runtime.GetGlobal("answer").AsString.Should()
            .Be("1|7|-1|0|TypeError|TypeError|5|-9223372036854775808|true|2.5|1.5");
    }

    [SpecFact]
    [Spec(WasmJsApi, ToWebAssemblyValueUrl, "ToWebAssemblyValue")]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#run-a-host-function", "run a host function")]
    public void Import_results_convert_through_ToWebAssemblyValue()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(ValueConversionModuleBytes())}}]));
            let next;
            const e = new WebAssembly.Instance(module, { env: { i32: () => next, i64: () => next, pair: () => next } }).exports;
            const returning = (f, value) => { next = value; try { return String(f()); } catch (x) { return x.constructor.name; } };
            globalThis.answer = [
                returning(e.import32, 4294967297), returning(e.import32, { valueOf() { return 7; } }),
                returning(e.import64, 5), returning(e.import64, 2n ** 64n + 5n),
                returning(e.importPair, [4294967297, 2n ** 64n + 5n]),
                returning(e.importPair, [{ valueOf() { return 7; } }, 5])
            ].join('|');
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("1|7|TypeError|5|1,5|TypeError");
    }

    [SpecFact]
    [Spec("webidl", "https://webidl.spec.whatwg.org/#dfn-class-string", "3.7.3")]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#webassembly-namespace", "WebAssembly namespace")]
    public void Namespace_and_interface_objects_report_their_class_string()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(ValueConversionModuleBytes())}}]));
            const tag = new WebAssembly.Tag({ parameters: [] });
            const objects = [
                WebAssembly, module, new WebAssembly.Instance(module, { env: { i32() {}, i64() {}, pair() {} } }),
                new WebAssembly.Memory({ initial: 1 }), new WebAssembly.Table({ element: 'anyfunc', initial: 0 }),
                tag, new WebAssembly.Exception(tag, []), WebAssembly.JSTag
            ];
            const owners = [WebAssembly, ...['Module', 'Instance', 'Memory', 'Table', 'Tag', 'Exception'].map(n => WebAssembly[n].prototype)];
            const shape = o => {
                const p = Object.getOwnPropertyDescriptor(o, Symbol.toStringTag);
                return p ? [p.writable, p.enumerable, p.configurable].join('/') : 'missing';
            };
            const errorTags = ['CompileError', 'LinkError', 'RuntimeError']
                .map(n => Object.hasOwn(WebAssembly[n].prototype, Symbol.toStringTag));
            globalThis.answer = [
                objects.map(o => Object.prototype.toString.call(o)).join(),
                owners.map(shape).join(),
                errorTags.join()
            ].join('|');
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be(
            "[object WebAssembly],[object WebAssembly.Module],[object WebAssembly.Instance]," +
            "[object WebAssembly.Memory],[object WebAssembly.Table],[object WebAssembly.Tag]," +
            "[object WebAssembly.Exception],[object WebAssembly.Tag]|" +
            string.Join(",", Enumerable.Repeat("false/false/true", 7)) + "|" +
            "false,false,false");
    }

    [TestMethod]
    public async Task Imported_memory_is_visible_through_live_buffer()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(ImportedMemoryModuleBytes())}}]);
            const memory = new WebAssembly.Memory({ initial: 1 });
            const view = new Uint8Array(memory.buffer);
            view[0] = 7;
            globalThis.before = null;
            globalThis.after = null;
            WebAssembly.instantiate(bytes, { env: { memory: memory } }).then(function (result) {
                globalThis.before = result.instance.exports.read0();
                result.instance.exports.write0(9);
                globalThis.after = view[0];
            });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("after").IsNumber);

        env.Runtime.GetGlobal("before").AsNumber.Should().Be(7);
        env.Runtime.GetGlobal("after").AsNumber.Should().Be(9);
    }

    [TestMethod]
    public async Task Exported_table_exposes_length_get_set_and_grow()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(ExportedTableModuleBytes())}}]);
            globalThis.shape = null;
            WebAssembly.instantiate(bytes).then(function (result) {
                const exports = result.instance.exports;
                const table = exports.__indirect_function_table;
                const first = table.get(0);
                const before =
                    table.length + ':' +
                    (table instanceof WebAssembly.Table) + ':' +
                    (typeof first) + ':' +
                    first(41);
                table.set(0, exports.inc);
                const afterSet = table.get(0)(9);
                const oldLength = table.grow(2);
                const afterGrow =
                    table.length + ':' +
                    (table.get(1) === null) + ':' +
                    (table.get(2) === null);
                globalThis.shape = before + ':' + afterSet + ':' + oldLength + ':' + afterGrow;
            });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("shape").IsString);

        env.Runtime.GetGlobal("shape").AsString.Should().Be("1:true:function:42:10:1:3:true:true");
    }

    [TestMethod]
    public async Task Exported_memory_buffer_stays_live_after_wasm_growth()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(ExportedMemoryGrowModuleBytes())}}]);
            globalThis.answer = null;
            WebAssembly.instantiate(bytes).then(function (result) {
                const exports = result.instance.exports;
                const view = new Uint8Array(exports.memory.buffer);
                const oldPages = exports.grow(1);
                view[0] = 77;
                globalThis.answer =
                    oldPages + ':' +
                    exports.memory.buffer.byteLength + ':' +
                    exports.read0();
            });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("answer").IsString);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("1:131072:77");
    }

    [TestMethod]
    public async Task Missing_import_reports_module_and_name()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(ImportedFunctionModuleBytes())}}]);
            globalThis.error = null;
            WebAssembly.instantiate(bytes, {}).then(
                function () { globalThis.error = 'unexpected'; },
                function (err) { globalThis.error = err.message; });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("error").IsString);

        env.Runtime.GetGlobal("error").AsString.Should().Contain("env.hostAdd");
    }

    [TestMethod]
    public async Task WebAssembly_error_constructors_match_browser_shape()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, """
            const runtimeError = new WebAssembly.RuntimeError("boom", { cause: 7 });
            globalThis.errorShape =
                (runtimeError instanceof WebAssembly.RuntimeError) + ":" +
                (runtimeError instanceof Error) + ":" +
                runtimeError.name + ":" +
                runtimeError.message + ":" +
                runtimeError.cause + ":" +
                String(runtimeError) + ":" +
                (new WebAssembly.LinkError("link") instanceof WebAssembly.LinkError);

            globalThis.compileErrorShape = null;
            WebAssembly.compile(new Uint8Array([0])).then(
                function () { globalThis.compileErrorShape = "unexpected"; },
                function (err) {
                    globalThis.compileErrorShape =
                        (err instanceof WebAssembly.CompileError) + ":" +
                        (err instanceof Error) + ":" +
                        err.name;
                });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("compileErrorShape").IsString);

        env.Runtime.GetGlobal("errorShape").AsString.Should()
            .Be("true:true:RuntimeError:boom:7:RuntimeError: boom:true");
        env.Runtime.GetGlobal("compileErrorShape").AsString.Should().Be("true:true:CompileError");
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#dom-webassembly-validate", "validate")]
    [Spec("wasm-core", "https://webassembly.github.io/spec/core/exec/instructions.html#control-instructions", "try_table")]
    public async Task Module_that_uses_exception_handling_validates_and_runs()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(ExceptionHandlingModuleBytes())}}]);
            const instance = new WebAssembly.Instance(new WebAssembly.Module(bytes));
            globalThis.answer = [WebAssembly.validate(bytes), instance.exports.rethrowAndCatch(41)].join();
            globalThis.instantiated = null;
            WebAssembly.instantiate(bytes).then(
                function (result) { globalThis.instantiated = result.instance.exports.rethrowAndCatch(1); },
                function (error) { globalThis.instantiated = String(error); });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => !env.Runtime.GetGlobal("instantiated").IsNull);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("true,42");
        env.Runtime.GetGlobal("instantiated").AsNumber.Should().Be(2);
    }

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#call-an-exported-function", "call an Exported Function")]
    public void Uncaught_wasm_exception_reaches_script_as_a_WebAssembly_Exception()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(ExceptionHandlingModuleBytes())}}]);
            const instance = new WebAssembly.Instance(new WebAssembly.Module(bytes));
            let uncaught;
            try { instance.exports.throwUncaught(); } catch (e) { uncaught = e; }
            globalThis.answer = [
                uncaught instanceof WebAssembly.Exception, uncaught instanceof WebAssembly.RuntimeError
            ].join();
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("true,false");
    }

    private const string WasmJsApi = "wasm-js-api";
    private const string ToWebAssemblyValueUrl = "https://webassembly.github.io/spec/js-api/#towebassemblyvalue";

    private static string ByteList(byte[] bytes) =>
        string.Join(",", bytes.Select(b => "0x" + b.ToString("x2")));

    [SpecFact]
    [Spec(WasmJsApi, "https://webassembly.github.io/spec/js-api/#create-an-exports-object", "create an exports object")]
    public void Module_that_exports_a_tag_exposes_it_and_runs_its_functions()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            const bytes = new Uint8Array([{{ByteList(TagExportModuleBytes())}}]);
            const instance = new WebAssembly.Instance(new WebAssembly.Module(bytes));
            globalThis.answer = [instance.exports.f(), instance.exports.t instanceof WebAssembly.Tag].join();
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("1,true");
    }

    // (module
    //   (tag $t (param i32))
    //   (export "t" (tag $t))
    //   (func (export "f") (result i32) i32.const 1))
    private static byte[] TagExportModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x09,0x02,0x60,0x01,0x7f,0x00,0x60,
        0x00,0x01,0x7f,0x03,0x02,0x01,0x01,0x0d,0x03,0x01,0x00,0x00,0x07,0x09,0x02,0x01,
        0x74,0x04,0x00,0x01,0x66,0x00,0x00,0x0a,0x06,0x01,0x04,0x00,0x41,0x01,0x0b,
    ];

    // (module
    //   (tag $e (param i32))
    //   (func (export "rethrowAndCatch") (param i32) (result i32)
    //     (block $outer (result i32)
    //       (try_table (catch $e $outer)
    //         (block $inner (result exnref)
    //           (try_table (catch_all_ref $inner)
    //             (throw $e (local.get 0)))
    //           (unreachable))
    //         (throw_ref))
    //       (unreachable))
    //     (i32.const 1)
    //     (i32.add))
    //   (func (export "throwUncaught")
    //     (throw $e (i32.const 7))))
    private static byte[] ExceptionHandlingModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x0d,0x03,0x60,0x01,0x7f,0x00,0x60,
        0x01,0x7f,0x01,0x7f,0x60,0x00,0x00,0x03,0x03,0x02,0x01,0x02,0x0d,0x03,0x01,0x00,
        0x00,0x07,0x23,0x02,0x0f,0x72,0x65,0x74,0x68,0x72,0x6f,0x77,0x41,0x6e,0x64,0x43,
        0x61,0x74,0x63,0x68,0x00,0x00,0x0d,0x74,0x68,0x72,0x6f,0x77,0x55,0x6e,0x63,0x61,
        0x75,0x67,0x68,0x74,0x00,0x01,0x0a,0x28,0x02,0x1f,0x00,0x02,0x7f,0x1f,0x40,0x01,
        0x00,0x00,0x00,0x02,0x69,0x1f,0x40,0x01,0x03,0x00,0x20,0x00,0x08,0x00,0x0b,0x00,
        0x0b,0x0a,0x0b,0x00,0x0b,0x41,0x01,0x6a,0x0b,0x06,0x00,0x41,0x07,0x08,0x00,0x0b,
    ];

    private static byte[] ImportedFunctionModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
        0x01,0x07,0x01,0x60,0x02,0x7f,0x7f,0x01,0x7f,
        0x02,0x0f,0x01,0x03,0x65,0x6e,0x76,0x07,0x68,0x6f,0x73,0x74,0x41,0x64,0x64,0x00,0x00,
        0x03,0x02,0x01,0x00,
        0x07,0x08,0x01,0x04,0x63,0x61,0x6c,0x6c,0x00,0x01,
        0x0a,0x0a,0x01,0x08,0x00,0x20,0x00,0x20,0x01,0x10,0x00,0x0b,
    ];

    private static byte[] ImportedZeroArgModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
        0x01,0x04,0x01,0x60,0x00,0x00,
        0x02,0x10,0x01,0x03,0x65,0x6e,0x76,0x08,0x73,0x63,0x68,0x65,0x64,0x75,0x6c,0x65,0x00,0x00,
        0x03,0x02,0x01,0x00,
        0x07,0x08,0x01,0x04,0x63,0x61,0x6c,0x6c,0x00,0x01,
        0x0a,0x06,0x01,0x04,0x00,0x10,0x00,0x0b,
    ];

    // (module
    //   (import "env" "f" (func $f))
    //   (table (export "table") 1 funcref)
    //   (func $callsImport (call $f))
    //   (elem (i32.const 0) $callsImport))
    private static byte[] TableCallsImportModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x04,0x01,0x60,0x00,0x00,0x02,0x09,
        0x01,0x03,0x65,0x6e,0x76,0x01,0x66,0x00,0x00,0x03,0x02,0x01,0x00,0x04,0x04,0x01,
        0x70,0x00,0x01,0x07,0x09,0x01,0x05,0x74,0x61,0x62,0x6c,0x65,0x01,0x00,0x09,0x07,
        0x01,0x00,0x41,0x00,0x0b,0x01,0x01,0x0a,0x06,0x01,0x04,0x00,0x10,0x00,0x0b,
    ];

    // (module
    //   (import "env" "f" (func $f))
    //   (func $start (call $f))
    //   (start $start))
    private static byte[] StartCallsImportModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x04,0x01,0x60,0x00,0x00,0x02,0x09,
        0x01,0x03,0x65,0x6e,0x76,0x01,0x66,0x00,0x00,0x03,0x02,0x01,0x00,0x08,0x01,0x01,
        0x0a,0x06,0x01,0x04,0x00,0x10,0x00,0x0b,
    ];

    // (module
    //   (import "env" "pair" (func $pair (result i32 i32)))
    //   (func (export "call") (result i32 i32) (call $pair)))
    private static byte[] ImportedPairModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x06,0x01,0x60,0x00,0x02,0x7f,0x7f,
        0x02,0x0c,0x01,0x03,0x65,0x6e,0x76,0x04,0x70,0x61,0x69,0x72,0x00,0x00,0x03,0x02,
        0x01,0x00,0x07,0x08,0x01,0x04,0x63,0x61,0x6c,0x6c,0x00,0x01,0x0a,0x06,0x01,0x04,
        0x00,0x10,0x00,0x0b,
    ];

    // (module
    //   (import "env" "i32" (func $i32 (result i32)))
    //   (import "env" "i64" (func $i64 (result i64)))
    //   (import "env" "pair" (func $pair (result i32 i64)))
    //   (func (export "id32") (param i32) (result i32) local.get 0)
    //   (func (export "id64") (param i64) (result i64) local.get 0)
    //   (func (export "idf32") (param f32) (result f32) local.get 0)
    //   (func (export "idf64") (param f64) (result f64) local.get 0)
    //   (func (export "import32") (result i32) call $i32)
    //   (func (export "import64") (result i64) call $i64)
    //   (func (export "importPair") (result i32 i64) call $pair))
    private static byte[] ValueConversionModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x22,0x07,0x60,0x00,0x01,0x7f,0x60,
        0x00,0x01,0x7e,0x60,0x00,0x02,0x7f,0x7e,0x60,0x01,0x7f,0x01,0x7f,0x60,0x01,0x7e,
        0x01,0x7e,0x60,0x01,0x7d,0x01,0x7d,0x60,0x01,0x7c,0x01,0x7c,0x02,0x20,0x03,0x03,
        0x65,0x6e,0x76,0x03,0x69,0x33,0x32,0x00,0x00,0x03,0x65,0x6e,0x76,0x03,0x69,0x36,
        0x34,0x00,0x01,0x03,0x65,0x6e,0x76,0x04,0x70,0x61,0x69,0x72,0x00,0x02,0x03,0x08,
        0x07,0x03,0x04,0x05,0x06,0x00,0x01,0x02,0x07,0x42,0x07,0x04,0x69,0x64,0x33,0x32,
        0x00,0x03,0x04,0x69,0x64,0x36,0x34,0x00,0x04,0x05,0x69,0x64,0x66,0x33,0x32,0x00,
        0x05,0x05,0x69,0x64,0x66,0x36,0x34,0x00,0x06,0x08,0x69,0x6d,0x70,0x6f,0x72,0x74,
        0x33,0x32,0x00,0x07,0x08,0x69,0x6d,0x70,0x6f,0x72,0x74,0x36,0x34,0x00,0x08,0x0a,
        0x69,0x6d,0x70,0x6f,0x72,0x74,0x50,0x61,0x69,0x72,0x00,0x09,0x0a,0x24,0x07,0x04,
        0x00,0x20,0x00,0x0b,0x04,0x00,0x20,0x00,0x0b,0x04,0x00,0x20,0x00,0x0b,0x04,0x00,
        0x20,0x00,0x0b,0x04,0x00,0x10,0x00,0x0b,0x04,0x00,0x10,0x01,0x0b,0x04,0x00,0x10,
        0x02,0x0b,
    ];

    private static byte[] ImportedMemoryModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
        0x01,0x09,0x02,0x60,0x00,0x01,0x7f,0x60,0x01,0x7f,0x00,
        0x02,0x0f,0x01,0x03,0x65,0x6e,0x76,0x06,0x6d,0x65,0x6d,0x6f,0x72,0x79,0x02,0x00,0x01,
        0x03,0x03,0x02,0x00,0x01,
        0x07,0x12,0x02,0x05,0x72,0x65,0x61,0x64,0x30,0x00,0x00,0x06,0x77,0x72,0x69,0x74,0x65,0x30,0x00,0x01,
        0x0a,0x13,0x02,0x07,0x00,0x41,0x00,0x2d,0x00,0x00,0x0b,0x09,0x00,0x41,0x00,0x20,0x00,0x3a,0x00,0x00,0x0b,
    ];

    private static byte[] ExportedTableModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
        0x01,0x06,0x01,0x60,0x01,0x7f,0x01,0x7f,
        0x03,0x02,0x01,0x00,
        0x04,0x04,0x01,0x70,0x00,0x01,
        0x07,0x23,0x02,0x19,0x5f,0x5f,0x69,0x6e,0x64,0x69,0x72,0x65,0x63,0x74,0x5f,0x66,0x75,0x6e,0x63,0x74,0x69,0x6f,0x6e,0x5f,0x74,0x61,0x62,0x6c,0x65,0x01,0x00,0x03,0x69,0x6e,0x63,0x00,0x00,
        0x09,0x07,0x01,0x00,0x41,0x00,0x0b,0x01,0x00,
        0x0a,0x09,0x01,0x07,0x00,0x20,0x00,0x41,0x01,0x6a,0x0b,
        0x00,0x14,0x04,0x6e,0x61,0x6d,0x65,0x01,0x06,0x01,0x00,0x03,0x69,0x6e,0x63,0x04,0x05,0x01,0x00,0x02,0x74,0x30,
    ];

    private static byte[] ExportedMemoryGrowModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
        0x01,0x0a,0x02,0x60,0x01,0x7f,0x01,0x7f,0x60,0x00,0x01,0x7f,
        0x03,0x03,0x02,0x00,0x01,
        0x05,0x04,0x01,0x01,0x01,0x02,
        0x07,0x19,0x03,0x06,0x6d,0x65,0x6d,0x6f,0x72,0x79,0x02,0x00,0x04,0x67,0x72,0x6f,0x77,0x00,0x00,0x05,0x72,0x65,0x61,0x64,0x30,0x00,0x01,
        0x0a,0x10,0x02,0x06,0x00,0x20,0x00,0x40,0x00,0x0b,0x07,0x00,0x41,0x00,0x2d,0x00,0x00,0x0b,
    ];
}
