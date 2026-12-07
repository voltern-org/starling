// SPDX-License-Identifier: Apache-2.0

using AwesomeAssertions;
using Starling.Dom;
using static Starling.Bindings.Tests.WebAssemblyStackTests;

namespace Starling.Bindings.Tests;

/// <summary>A function that WebAssembly imports runs as part of the script that called
/// into the module: script is still running, in the caller's realm.</summary>
[TestClass]
public sealed class WebAssemblyScriptContextTests
{
    private static readonly string ClickLogScript = """
        const log = [];
        const button = document.createElement('button');
        button.addEventListener('click', () => {
            log.push('listener');
            Promise.resolve().then(() => log.push('microtask'));
        });
        const click = HTMLElement.prototype.click.bind(button);
        """;

    [TestMethod]
    public void Native_import_called_from_an_export_runs_no_microtask_checkpoint()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, ClickLogScript + $$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(RecursionModuleBytes())}}]));
            new WebAssembly.Instance(module, { env: { cb: click } }).exports.viaImport(0);
            log.push('after call');
            globalThis.answer = log.join();
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("listener,after call");
    }

    [TestMethod]
    public void Native_import_called_from_a_start_function_runs_no_microtask_checkpoint()
    {
        var env = FetchTests.NewEnv("https://example.test/");
        FetchTests.Eval(env.Runtime, ClickLogScript + $$"""
            const module = new WebAssembly.Module(new Uint8Array([{{ByteList(StartCallsImportModuleBytes())}}]));
            new WebAssembly.Instance(module, { env: { cb: click } });
            log.push('after instantiation');
            globalThis.answer = log.join();
        """);

        env.Runtime.GetGlobal("answer").AsString.Should().Be("listener,after instantiation");
    }

    [TestMethod]
    public async Task PostMessage_imported_by_wasm_names_the_calling_window_as_source()
    {
        await using var server = await LocalServer.Start(ctx =>
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes("""
                <!doctype html><html><body><script>
                onmessage = e => document.documentElement.setAttribute('data-source',
                    e.source === parent ? 'parent' : e.source === window ? 'self' : String(e.source));
                </script></body></html>
                """);
            ctx.Response.ContentType = "text/html";
            ctx.Response.OutputStream.Write(bytes);
        });
        using var page = new LoopbackPage(server.BaseUrl + "/");
        page.Run($$"""
            const frame = document.createElement('iframe');
            document.body.appendChild(frame);
            frame.onload = () => {
                const target = frame.contentWindow;
                const post = target.postMessage.bind(target, 'hello', { targetOrigin: '*' });
                const module = new WebAssembly.Module(new Uint8Array([{{ByteList(RecursionModuleBytes())}}]));
                new WebAssembly.Instance(module, { env: { cb: post } }).exports.viaImport(0);
                log('posted');
            };
            frame.src = '{{server.BaseUrl}}/child.html';
            """);
        var frame = page.Document.GetElementsByTagName("iframe").Single();

        await page.PumpUntilLogged(1);
        await page.PumpUntil(() => Source(frame) is not null);

        Source(frame).Should().Be("parent");
    }

    private static string? Source(Element frame) =>
        IFrameBinding.TryGetContext(frame)?.Document.DocumentElement?.GetAttribute("data-source");
}
