// SPDX-License-Identifier: Apache-2.0

using System.Text;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary>
/// <c>WebAssembly.compile</c> and <c>instantiate</c> in a dedicated worker. The worker runs on
/// its own thread, so each test pumps the page until a bounded condition holds.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class WebAssemblyWorkerCompileTests
{
    private const string PageUrl = "https://example.test/app/index.html";

    // (module (func (export "add") (param i32 i32) (result i32) local.get 0 local.get 1 i32.add))
    private const string AddBytes = """
        new Uint8Array([
            0x00,0x61,0x73,0x6d,0x01,0x00,0x00,0x00,
            0x01,0x07,0x01,0x60,0x02,0x7f,0x7f,0x01,0x7f,
            0x03,0x02,0x01,0x00,
            0x07,0x07,0x01,0x03,0x61,0x64,0x64,0x00,0x00,
            0x0a,0x09,0x01,0x07,0x00,0x20,0x00,0x20,0x01,0x6a,0x0b
        ])
        """;

    private const string CompilingWorker = """
        onmessage = function (e) {
            WebAssembly.compile(e.data)
                .then(function (module) { return WebAssembly.instantiate(module); })
                .then(function (instance) { postMessage('worker:' + instance.exports.add(40, 2)); },
                      function (error) { postMessage('failed:' + error.name); });
        };
        """;

    [SpecFact]
    [Spec("wasm-js-api", "https://webassembly.github.io/spec/js-api/#asynchronously-compile-a-webassembly-module")]
    public async Task A_worker_compiles_and_instantiates_and_the_page_stays_busy_until_it_replies()
    {
        using var page = new LoopbackPage(PageUrl);
        page.Run($$"""
            var worker = new Worker('data:text/javascript;base64,{{Convert.ToBase64String(Encoding.UTF8.GetBytes(CompilingWorker))}}');
            worker.onmessage = function (e) { log(e.data); };
            worker.postMessage({{AddBytes}});
            """);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (page.Log.Length == 0)
        {
            clock.ElapsedMilliseconds.Should().BeLessThan(10_000, $"the worker never replied. Errors: {string.Join(" | ", page.Errors)}");

            // Read the pending state before pumping. A worker queues its reply before its hold
            // on the page ends, so an idle page with no pending work here has lost the reply.
            var pending = page.Session.HasPendingHostAsyncWork;
            var ran = page.Session.PumpOnce();
            (pending || ran).Should().BeTrue("the page must stay busy while its worker compiles");
            if (!ran)
            {
                await Task.Delay(5);
            }
        }

        page.Log.Should().Equal("worker:42");
    }
}
