// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Bindings.Backend;
using Starling.Js.Modules;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Spec;
using Starling.Url;

namespace Starling.Bindings.Tests;

[TestClass]
public sealed class ModuleHostBytesTests
{
    // A UTF-16 byte order mark, a NUL and bytes that are not valid UTF-8: text
    // decoding drops or replaces each of them.
    private static readonly byte[] s_raw = [0xFF, 0xFE, 0x00, 0x80, 0xC3];

    [SpecFact]
    [Spec("tc39-import-bytes", "https://tc39.es/proposal-import-bytes/", "Bytes module")]
    public void Bytes_module_imports_receive_the_file_bytes_unchanged()
    {
        var dir = Directory.CreateTempSubdirectory("starling-module-bytes-");
        try
        {
            File.WriteAllBytes(Path.Combine(dir.FullName, "data.bin"), s_raw);
            File.WriteAllBytes(Path.Combine(dir.FullName, "empty.bin"), []);
            var dataUrl = "data:application/octet-stream;base64," + Convert.ToBase64String(s_raw);
            File.WriteAllText(Path.Combine(dir.FullName, "entry.js"), $$"""
                import data from './data.bin' with { type: 'bytes' };
                import empty from './empty.bin' with { type: 'bytes' };
                import inline from '{{dataUrl}}' with { type: 'bytes' };
                globalThis.out = [Array.from(data), empty.length, Array.from(inline)].join('|');
                """);
            var documentUrl = UrlParser.Parse(new Uri(Path.Combine(dir.FullName, "index.html")).AbsoluteUri).Value;
            var runtime = new JsRuntime();
            using var http = new StarlingHttpClient();
            var host = new StarlingModuleHost(documentUrl, (url, _) =>
                Task.FromResult<string?>(File.ReadAllText(url.ToFileSystemPath())), http, CancellationToken.None);

            new ModuleLoader(runtime, host).LoadAndEvaluate("./entry.js");

            runtime.GetGlobal("out").AsString.Should().Be("255,254,0,128,195|0|255,254,0,128,195");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void File_read_observes_the_session_cancellation()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, s_raw);
            using var http = new StarlingHttpClient();
            var host = NewHost(http, new CancellationToken(canceled: true));

            var read = () => host.FetchBytes(new Uri(path).AbsoluteUri);

            read.Should().Throw<OperationCanceledException>();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void File_read_failure_returns_null()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, s_raw);
            using var http = new StarlingHttpClient();
            var host = NewHost(http, CancellationToken.None);

            // An exclusive open makes every other open of the file fail with an IOException.
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                host.FetchBytes(new Uri(path).AbsoluteUri).Should().BeNull();
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Http_read_returns_the_body_bytes_and_null_for_an_error_status()
    {
        await using var server = await LocalServer.Start(ctx =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/data.bin")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.OutputStream.Write(s_raw);
            }
            else
            {
                ctx.Response.StatusCode = 404;
            }
        });
        using var http = new StarlingHttpClient();
        var host = NewHost(http, CancellationToken.None);

        host.FetchBytes(server.BaseUrl + "/data.bin").Should().Equal(s_raw);
        host.FetchBytes(server.BaseUrl + "/missing.bin").Should().BeNull();
    }

    private static StarlingModuleHost NewHost(StarlingHttpClient http, CancellationToken ct) =>
        new(UrlParser.Parse("http://127.0.0.1/").Value,
            (_, _) => Task.FromResult<string?>(null), http, ct);
}
