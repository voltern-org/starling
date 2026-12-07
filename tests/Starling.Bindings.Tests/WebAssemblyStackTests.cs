// SPDX-License-Identifier: Apache-2.0

using AwesomeAssertions;
using Starling.Js.Runtime;

namespace Starling.Bindings.Tests;

/// <summary>Deep WebAssembly recursion, alone or through script, ends in an error that
/// script can catch, whichever way a call enters the module.</summary>
[TestClass]
public sealed class WebAssemblyStackTests
{
    private const string Prelude = """
        const failure = f => { try { return 'returned ' + f(); } catch (e) { return e.constructor.name; } };
        """;

    [TestMethod]
    public void Shallow_nested_call_returns_whatever_the_thread_stack_layout()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        Thread? parked = null;
        ManualResetEventSlim? release = null;

        // A parked thread's stack leaves a gap that a thread started during the call can take.
        env.Runtime.RegisterGlobal("parkThread", _ =>
        {
            var gate = new ManualResetEventSlim();
            release = gate;
            parked = new Thread(() => gate.Wait(), 16 * 1024 * 1024);
            parked.Start();
            return JsValue.Undefined;
        });
        env.Runtime.RegisterGlobal("releaseThread", _ =>
        {
            release!.Set();
            parked!.Join();
            return JsValue.Undefined;
        });

        // Blazor's runtime calls this export from script while one of its own calls runs.
        FetchTests.Eval(env.Runtime, Prelude + $$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(RecursionModuleBytes())}}]));
            const e = new WebAssembly.Instance(module, { env: { cb: n => {
                releaseThread();
                return e.mono_wasm_write_managed_pointer_unsafe(n);
            } } }).exports;
            const results = [];
            for (let i = 0; i < 5; i++) {
                parkThread();
                results.push(failure(() => e.viaImport(1000)));
            }
            globalThis.answer = results.join();
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be(
            "returned 1000,returned 1000,returned 1000,returned 1000,returned 1000");
    }

    [TestMethod]
    public void Deep_recursion_in_a_nested_call_is_a_RuntimeError()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, Prelude + $$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(RecursionModuleBytes())}}]));
            const results = [];
            for (const target of ['mono_wasm_write_managed_pointer_unsafe', 'recurse', 'table']) {
                const e = new WebAssembly.Instance(module, { env: {
                    cb: n => target === 'table' ? e.table.get(0)(n) : e[target](n)
                } }).exports;
                results.push(
                    failure(() => e.viaImport(1000)),
                    failure(() => e.viaImport(1e8)),
                    failure(() => e.viaImport(10)));
            }
            globalThis.answer = results.join();
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be(string.Join(",", Enumerable.Repeat(
            "returned 1000,RuntimeError,returned 10", 3)));
    }

    [TestMethod]
    public void Deep_recursion_during_instantiation_is_a_RuntimeError_on_a_default_size_thread()
    {
        var env = FetchTests.NewEnv("https://example.test/");

        // A host thread with the platform's default stack size.
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                Evaluate();
            }
            catch (Exception exception)
            {
                failed = exception;
            }
        });
        thread.Start();
        thread.Join();

        failed.Should().BeNull();
        env.Runtime.GetGlobal("answer").AsString.Should().Be("RuntimeError,returned true,RuntimeError");

        void Evaluate() => FetchTests.Eval(env.Runtime, Prelude + $$"""
            const recursion = new WebAssembly.Module(new Uint8Array([{{ByteList(RecursionModuleBytes())}}]));
            const deepStart = new WebAssembly.Module(new Uint8Array([{{ByteList(DeepStartModuleBytes())}}]));
            const callingStart = new WebAssembly.Module(new Uint8Array([{{ByteList(StartCallsImportModuleBytes())}}]));
            const other = new WebAssembly.Instance(recursion, { env: { cb: () => 0 } }).exports;
            globalThis.answer = [
                failure(() => new WebAssembly.Instance(deepStart)),
                failure(() => new WebAssembly.Instance(callingStart, { env: { cb: () => other.recurse(1000) } }) instanceof WebAssembly.Instance),
                failure(() => new WebAssembly.Instance(callingStart, { env: { cb: () => other.recurse(1e8) } })),
            ].join();
        """);
    }

    [TestMethod]
    public async Task Deep_recursion_in_a_start_function_rejects_instantiate_with_a_RuntimeError()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, $$"""
            globalThis.answer = null;
            WebAssembly.instantiate(new Uint8Array([{{ByteList(DeepStartModuleBytes())}}])).then(
                () => { globalThis.answer = 'fulfilled'; },
                reason => { globalThis.answer = reason.constructor.name; });
        """);

        await FetchTests.PumpUntil(env.Runtime, () => env.Runtime.GetGlobal("answer").IsString);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("RuntimeError");
    }

    [TestMethod]
    public void Script_and_wasm_calling_each_other_deeply_end_in_a_catchable_error()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, Prelude + $$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(RecursionModuleBytes())}}]));
            const tag = new WebAssembly.Tag({ parameters: ['i32'] });
            const exn = new WebAssembly.Exception(tag, [7]);
            let bottom = () => 0;
            const e = new WebAssembly.Instance(module, { env: {
                cb: n => n === 0 ? bottom() : 1 + e.viaImport(n - 1)
            } }).exports;
            const deep = failure(() => e.viaImport(100000));
            const after = failure(() => e.viaImport(10));
            bottom = () => { throw exn; };
            let thrown;
            try { e.viaImport(50); } catch (x) { thrown = x; }
            const caughter = new WebAssembly.Instance(module, { env: {
                cb: n => { try { return caughter.recurse(n); } catch (x) { return -7; } }
            } }).exports;
            globalThis.answer = [
                deep === 'RangeError' || deep === 'RuntimeError', after, thrown === exn,
                failure(() => caughter.viaImport(1e8))
            ].join();
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("true,returned 10,true,returned -7");
    }

    [TestMethod]
    public void Wasm_of_many_realms_nested_on_one_stack_ends_in_a_catchable_error()
    {
        const int realmCount = 20;
        var runtimes = new JsRuntime[realmCount];
        for (var i = realmCount - 1; i >= 0; i--)
        {
            var runtime = FetchTests.NewEnv("https://example.test/").Runtime;
            runtime.SetGlobal("next", i + 1 < realmCount ? runtimes[i + 1].GetGlobal("e") : JsValue.Undefined);
            FetchTests.Eval(runtime, $$"""
                globalThis.failures = [];
                const module = new WebAssembly.Module(new Uint8Array([{{ByteList(ChainModuleBytes())}}]));
                globalThis.e = new WebAssembly.Instance(module, { env: { cb: () => {
                    if (next === undefined) { return 0; }
                    try { return next.down(60000); } catch (x) { failures.push(x.constructor.name); return 0; }
                } } }).exports;
            """);
            runtimes[i] = runtime;
        }

        FetchTests.Eval(runtimes[0], "globalThis.result = typeof e.down(60000);");

        runtimes[0].GetGlobal("result").AsString.Should().Be("number");
        var failures = runtimes
            .Select(runtime =>
            {
                FetchTests.Eval(runtime, "globalThis.failureNames = failures.join();");
                return runtime.GetGlobal("failureNames").AsString;
            })
            .Where(names => names.Length > 0)
            .SelectMany(names => names.Split(','))
            .ToList();
        failures.Should().NotBeEmpty().And.OnlyContain(name => name == "RangeError" || name == "RuntimeError");
    }

    internal static string ByteList(byte[] bytes) =>
        string.Join(",", bytes.Select(b => "0x" + b.ToString("x2")));

    // (module
    //   (import "env" "cb" (func $cb (param i32) (result i32)))
    //   (table (export "table") 1 funcref)
    //   (elem (i32.const 0) $recurse)
    //   (func $recurse (export "recurse") (param i32) (result i32)
    //     (if (result i32) (i32.eqz (local.get 0))
    //       (then (i32.const 0))
    //       (else (i32.add (i32.const 1) (call $recurse (i32.sub (local.get 0) (i32.const 1)))))))
    //   (func $mono (export "mono_wasm_write_managed_pointer_unsafe") (param i32) (result i32)
    //     ;; the body of $recurse, calling $mono)
    //   (func (export "viaImport") (param i32) (result i32)
    //     (call $cb (local.get 0))))
    internal static byte[] RecursionModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x06,0x01,0x60,0x01,0x7f,0x01,0x7f,
        0x02,0x0a,0x01,0x03,0x65,0x6e,0x76,0x02,0x63,0x62,0x00,0x00,0x03,0x04,0x03,0x00,
        0x00,0x00,0x04,0x04,0x01,0x70,0x00,0x01,0x07,0x48,0x04,0x05,0x74,0x61,0x62,0x6c,
        0x65,0x01,0x00,0x07,0x72,0x65,0x63,0x75,0x72,0x73,0x65,0x00,0x01,0x26,0x6d,0x6f,
        0x6e,0x6f,0x5f,0x77,0x61,0x73,0x6d,0x5f,0x77,0x72,0x69,0x74,0x65,0x5f,0x6d,0x61,
        0x6e,0x61,0x67,0x65,0x64,0x5f,0x70,0x6f,0x69,0x6e,0x74,0x65,0x72,0x5f,0x75,0x6e,
        0x73,0x61,0x66,0x65,0x00,0x02,0x09,0x76,0x69,0x61,0x49,0x6d,0x70,0x6f,0x72,0x74,
        0x00,0x03,0x09,0x07,0x01,0x00,0x41,0x00,0x0b,0x01,0x01,0x0a,0x34,0x03,0x15,0x00,
        0x20,0x00,0x45,0x04,0x7f,0x41,0x00,0x05,0x41,0x01,0x20,0x00,0x41,0x01,0x6b,0x10,
        0x01,0x6a,0x0b,0x0b,0x15,0x00,0x20,0x00,0x45,0x04,0x7f,0x41,0x00,0x05,0x41,0x01,
        0x20,0x00,0x41,0x01,0x6b,0x10,0x02,0x6a,0x0b,0x0b,0x06,0x00,0x20,0x00,0x10,0x00,
        0x0b,
    ];

    // (module
    //   (func $recurse (param i32) (result i32) ;; the body of $recurse above)
    //   (func $start (drop (call $recurse (i32.const 100000000))))
    //   (start $start))
    private static byte[] DeepStartModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x09,0x02,0x60,0x01,0x7f,0x01,0x7f,
        0x60,0x00,0x00,0x03,0x03,0x02,0x00,0x01,0x08,0x01,0x01,0x0a,0x22,0x02,0x15,0x00,
        0x20,0x00,0x45,0x04,0x7f,0x41,0x00,0x05,0x41,0x01,0x20,0x00,0x41,0x01,0x6b,0x10,
        0x00,0x6a,0x0b,0x0b,0x0a,0x00,0x41,0x80,0xc2,0xd7,0x2f,0x10,0x00,0x1a,0x0b,
    ];

    // (module
    //   (import "env" "cb" (func $cb (param i32) (result i32)))
    //   (func $start (drop (call $cb (i32.const 0))))
    //   (start $start))
    internal static byte[] StartCallsImportModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x09,0x02,0x60,0x01,0x7f,0x01,0x7f,
        0x60,0x00,0x00,0x02,0x0a,0x01,0x03,0x65,0x6e,0x76,0x02,0x63,0x62,0x00,0x00,0x03,
        0x02,0x01,0x01,0x08,0x01,0x01,0x0a,0x09,0x01,0x07,0x00,0x41,0x00,0x10,0x00,0x1a,
        0x0b,
    ];

    // (module
    //   (import "env" "cb" (func $cb (result i32)))
    //   (func $down (export "down") (param i32) (result i32)
    //     (if (result i32) (i32.eqz (local.get 0))
    //       (then (call $cb))
    //       (else (i32.add (i32.const 1) (call $down (i32.sub (local.get 0) (i32.const 1))))))))
    private static byte[] ChainModuleBytes() =>
    [
        0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,0x01,0x0a,0x02,0x60,0x00,0x01,0x7f,0x60,
        0x01,0x7f,0x01,0x7f,0x02,0x0a,0x01,0x03,0x65,0x6e,0x76,0x02,0x63,0x62,0x00,0x00,
        0x03,0x02,0x01,0x01,0x07,0x08,0x01,0x04,0x64,0x6f,0x77,0x6e,0x00,0x01,0x0a,0x17,
        0x01,0x15,0x00,0x20,0x00,0x45,0x04,0x7f,0x10,0x00,0x05,0x41,0x01,0x20,0x00,0x41,
        0x01,0x6b,0x10,0x01,0x6a,0x0b,0x0b,
    ];
}
