// SPDX-License-Identifier: Apache-2.0

using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary>
/// The asynchronous entry points of the WebAssembly JavaScript Interface, driven through a
/// page script session so that results arrive as queued tasks.
/// </summary>
[TestClass]
public sealed class WebAssemblyAsyncCompileTests
{
    private const string JsApi = "https://webassembly.github.io/spec/js-api/";

    // (module (func (export "add") (param i32 i32) (result i32) local.get 0 local.get 1 i32.add))
    private const string AddModule = """
        globalThis.addBytes = function () {
            return new Uint8Array([
                0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
                0x01,0x07,0x01,0x60,0x02,0x7f,0x7f,0x01,0x7f,
                0x03,0x02,0x01,0x00,
                0x07,0x07,0x01,0x03,0x61,0x64,0x64,0x00,0x00,
                0x0a,0x09,0x01,0x07,0x00,0x20,0x00,0x20,0x01,0x6a,0x0b
            ]);
        };
        """;

    [SpecFact]
    [Spec("wasm-js-api", JsApi + "#asynchronously-compile-a-webassembly-module")]
    public async Task Compile_resolves_in_a_later_task_with_a_module_that_runs()
    {
        using var page = NewPage();
        page.Run("""
            WebAssembly.compile(addBytes()).then(function (module) {
                log('compiled:' + (module instanceof WebAssembly.Module) + ':' +
                    new WebAssembly.Instance(module).exports.add(40, 2));
            });
            Promise.resolve().then(function () { log('microtask'); });
            log('sync');
            """);

        page.Log.Should().Equal("sync", "microtask");

        await page.PumpUntilLogged(3);

        page.Log.Should().Equal("sync", "microtask", "compiled:true:42");
        page.Errors.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("wasm-js-api", JsApi + "#dom-webassembly-instantiate")]
    public async Task Instantiate_bytes_resolves_in_a_later_task_with_module_and_instance()
    {
        using var page = NewPage();
        page.Run("""
            WebAssembly.instantiate(addBytes()).then(function (result) {
                log('instantiated:' +
                    (result.module instanceof WebAssembly.Module) + ':' +
                    (result.instance instanceof WebAssembly.Instance) + ':' +
                    result.instance.exports.add(40, 2));
            });
            Promise.resolve().then(function () { log('microtask'); });
            log('sync');
            """);

        page.Log.Should().Equal("sync", "microtask");

        await page.PumpUntilLogged(3);

        page.Log.Should().Equal("sync", "microtask", "instantiated:true:true:42");
        page.Errors.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("wasm-js-api", JsApi + "#asynchronously-instantiate-a-webassembly-module")]
    public async Task Instantiate_module_resolves_in_a_later_task_with_an_instance()
    {
        using var page = NewPage();
        page.Run("""
            var module = new WebAssembly.Module(addBytes());
            WebAssembly.instantiate(module).then(function (instance) {
                log('instance:' + (instance instanceof WebAssembly.Instance) + ':' + instance.exports.add(1, 2));
            });
            Promise.resolve().then(function () { log('microtask'); });
            log('sync');
            """);

        page.Log.Should().Equal("sync", "microtask");

        await page.PumpUntilLogged(3);

        page.Log.Should().Equal("sync", "microtask", "instance:true:3");
    }

    [SpecFact]
    [Spec("wasm-js-api", JsApi + "#asynchronously-instantiate-a-webassembly-module")]
    public void Instantiate_module_rejects_a_missing_import_with_a_link_error()
    {
        using var page = NewPage();
        // (module (import "env" "f" (func)))
        page.Run("""
            var module = new WebAssembly.Module(new Uint8Array([
                0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
                0x01,0x04,0x01,0x60,0x00,0x00,
                0x02,0x09,0x01,0x03,0x65,0x6e,0x76,0x01,0x66,0x00,0x00
            ]));
            WebAssembly.instantiate(module, { env: {} }).catch(function (error) {
                log('rejected:' + (error instanceof WebAssembly.LinkError));
            });
            """);

        page.PumpUntilIdle();

        page.Log.Should().Equal("rejected:true");
    }

    [SpecFact]
    [Spec("wasm-js-api", JsApi + "#asynchronously-instantiate-a-webassembly-module")]
    public async Task Instantiations_in_flight_together_each_link_their_own_imports()
    {
        using var page = NewPage();
        // (module (import "env" "f" (func (result i32))) (func (export "g") (result i32) call 0))
        page.Run("""
            var module = new WebAssembly.Module(new Uint8Array([
                0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
                0x01,0x05,0x01,0x60,0x00,0x01,0x7f,
                0x02,0x09,0x01,0x03,0x65,0x6e,0x76,0x01,0x66,0x00,0x00,
                0x03,0x02,0x01,0x00,
                0x07,0x05,0x01,0x01,0x67,0x00,0x01,
                0x0a,0x06,0x01,0x04,0x00,0x10,0x00,0x0b
            ]));
            Promise.all([
                WebAssembly.instantiate(module, { env: { f: function () { return 1; } } }),
                WebAssembly.instantiate(module, { env: { f: function () { return 2; } } }),
                WebAssembly.instantiate(addBytes()),
            ]).then(function (results) {
                log([results[0].exports.g(), results[1].exports.g(), results[2].instance.exports.add(1, 1)].join(','));
            });
            """);

        await page.PumpUntilLogged(1);

        page.Log.Should().Equal("1,2,2");
    }

    [SpecFact]
    [Spec("wasm-js-api", JsApi + "#asynchronously-compile-a-webassembly-module")]
    public async Task Compile_rejects_invalid_bytes_with_a_compile_error_in_a_later_task()
    {
        using var page = NewPage();
        page.Run("""
            var returned = WebAssembly.compile(new Uint8Array([0x00, 0x61, 0x73, 0x6d, 0x02]));
            returned.catch(function (error) {
                log('rejected:' + (error instanceof WebAssembly.CompileError));
            });
            Promise.resolve().then(function () { log('microtask'); });
            log('returned:' + (returned instanceof Promise));
            """);

        page.Log.Should().Equal("returned:true", "microtask");

        await page.PumpUntilLogged(3);

        page.Log.Should().Equal("returned:true", "microtask", "rejected:true");
    }

    [SpecFact]
    [Spec("webidl", "https://webidl.spec.whatwg.org/#es-operations")]
    public void Compile_rejects_an_argument_that_is_not_a_buffer_source()
    {
        using var page = NewPage();
        page.Run("""
            try {
                WebAssembly.compile(42).catch(function (error) { log('rejected:' + (error instanceof TypeError)); });
            } catch (error) {
                log('threw');
            }
            """);

        page.PumpUntilIdle();

        page.Log.Should().Equal("rejected:true");
    }

    [SpecFact]
    [Spec("wasm-js-api", JsApi + "#dom-webassembly-compile")]
    public async Task Compile_and_instantiate_use_the_bytes_as_they_were_at_the_call()
    {
        using var page = NewPage();
        page.Run("""
            var forCompile = addBytes();
            WebAssembly.compile(forCompile).then(function (module) {
                log('compile:' + new WebAssembly.Instance(module).exports.add(2, 3));
            }, function (error) { log('compile failed:' + error.name); });
            forCompile.fill(0);

            var forInstantiate = addBytes();
            WebAssembly.instantiate(forInstantiate.buffer).then(function (result) {
                log('instantiate:' + result.instance.exports.add(4, 5));
            }, function (error) { log('instantiate failed:' + error.name); });
            forInstantiate.fill(0);
            """);

        await page.PumpUntilLogged(2);

        page.Log.Should().BeEquivalentTo("compile:5", "instantiate:9");
    }

    [SpecFact]
    [Spec("wasm-js-api", JsApi + "#asynchronously-compile-a-webassembly-module")]
    public async Task Tasks_run_and_the_page_stays_busy_while_a_compile_is_held()
    {
        using var page = NewPage();
        var release = new TaskCompletionSource();
        try
        {
            WebAssemblyBinding.HoldCompiles(PageRealm(page), release.Task);
            page.Run("""
                WebAssembly.compile(addBytes()).then(function (module) {
                    log('compiled:' + new WebAssembly.Instance(module).exports.add(20, 22));
                });
                setTimeout(function () { log('timer'); }, 0);
                """);

            await page.PumpUntilLogged(1);

            page.Log.Should().Equal("timer");
            page.Session.HasPendingHostAsyncWork.Should().BeTrue();
        }
        finally
        {
            release.SetResult();
        }

        await page.PumpUntilLogged(2);

        page.Log.Should().Equal("timer", "compiled:42");
    }

    [SpecFact]
    [Spec("wasm-js-api", JsApi + "#asynchronously-compile-a-webassembly-module")]
    public async Task A_page_torn_down_during_a_compile_drops_every_result()
    {
        var page = NewPage();
        var release = new TaskCompletionSource();
        try
        {
            WebAssemblyBinding.HoldCompiles(PageRealm(page), release.Task);
            page.Run("""
                WebAssembly.compile(addBytes()).then(function () { log('compiled'); });
                WebAssembly.compile(new Uint8Array([0])).catch(function () { log('rejected'); });
                WebAssembly.instantiate(addBytes()).then(function () { log('instantiated'); });
                WebAssembly.instantiate(new WebAssembly.Module(addBytes())).then(function () { log('instance'); });
                """);
            page.Dispose();
        }
        finally
        {
            release.SetResult();
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (page.Session.HasPendingHostAsyncWork)
        {
            clock.ElapsedMilliseconds.Should().BeLessThan(10_000, "the held compiles never finished");
            await Task.Delay(5);
        }

        page.Session.DrainMicrotasks();

        page.Log.Should().BeEmpty();
        page.Errors.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("wasm-js-api", JsApi + "#asynchronously-compile-a-webassembly-module")]
    public async Task A_result_already_queued_when_its_realm_shuts_down_is_dropped()
    {
        // A realm with no session runs posted tasks as microtasks, so the queued result
        // runs at the next drain, after the shutdown.
        var env = FetchTests.NewEnv("https://example.test/");
        var release = new TaskCompletionSource();
        WebAssemblyBinding.HoldCompiles(env.Runtime.Realm, release.Task);
        FetchTests.Eval(env.Runtime, AddModule + """
            globalThis.outcome = 'pending';
            WebAssembly.compile(addBytes()).then(function () { globalThis.outcome = 'compiled'; });
            """);
        release.SetResult();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (FetchBinding.HasPendingFetches(env.Runtime))
        {
            clock.ElapsedMilliseconds.Should().BeLessThan(10_000, "the held compile never finished");
            await Task.Delay(5);
        }

        WebSocketBinding.Shutdown(env.Runtime);
        await FetchTests.PumpUntil(env.Runtime, static () => false, timeoutMs: 100);

        env.Runtime.GetGlobal("outcome").AsString.Should().Be("pending");
    }

    private static Starling.Js.Runtime.JsRealm PageRealm(SessionPage page) =>
        WindowBinding.ActiveRealm(page.Document) ?? throw new InvalidOperationException("The page has no realm.");

    private static SessionPage NewPage()
    {
        var page = new SessionPage();
        page.Run(AddModule);
        return page;
    }
}
