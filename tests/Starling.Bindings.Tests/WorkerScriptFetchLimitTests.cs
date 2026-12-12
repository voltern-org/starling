// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Js.Hosting.Workers;
using Starling.Net;
using Starling.Spec;
using Starling.Url;

namespace Starling.Bindings.Tests;

/// <summary>A worker script fetch ends when its body is too large or stops
/// arriving.</summary>
[TestClass]
public sealed class WorkerScriptFetchLimitTests
{
    private const string FetchUrl = "https://fetch.spec.whatwg.org/#concept-fetch";

    private static Task<Starling.Common.Result<WorkerScript, string>> FetchAsync(StarlingHttpClient http, string baseUrl, string path)
    {
        var page = UrlParser.Parse(baseUrl + "/index.html").Value;
        var script = UrlParser.Parse(baseUrl + path).Value;
        return WorkerScriptFetch.FetchAsync(http, script, null, page, Origin.Of(page), new Starling.Net.Csp.CspList(Starling.Net.Csp.CspSelfOrigin.Of(Origin.Of(page), page), []),
            new Starling.Net.LocalFileGuard(Starling.Net.LocalFileReads.None.Instance, static _ => { }), WorkerScriptKind.ClassicWorker, CancellationToken.None);
    }

    [SpecFact]
    [Spec("fetch", FetchUrl, "4.1")]
    public async Task A_worker_script_over_the_size_cap_is_refused_and_one_at_the_cap_loads()
    {
        var chunk = new byte[64 * 1024];
        Array.Fill(chunk, (byte)' ');
        await using var server = await LocalServer.Start(async ctx =>
        {
            var length = WorkerScriptFetch.MaxScriptBytes + (ctx.Request.Url!.AbsolutePath == "/big.js" ? 1 : 0);
            ctx.Response.ContentType = "text/javascript";
            ctx.Response.SendChunked = true;
            for (var remaining = length; remaining > 0; remaining -= chunk.Length)
            {
                await ctx.Response.OutputStream.WriteAsync(chunk.AsMemory(0, Math.Min(remaining, chunk.Length)));
            }
        });
        using var http = new StarlingHttpClient();

        var big = await FetchAsync(http, server.BaseUrl, "/big.js");
        var fits = await FetchAsync(http, server.BaseUrl, "/fits.js");

        big.IsErr.Should().BeTrue();
        fits.IsOk.Should().BeTrue();
        fits.Value.Source.Length.Should().Be(WorkerScriptFetch.MaxScriptBytes);
    }

    [SpecFact]
    [Spec("fetch", FetchUrl, "4.1")]
    public async Task A_worker_script_body_that_stalls_ends_at_the_request_timeout()
    {
        using var release = new CancellationTokenSource();
        await using var server = await LocalServer.Start(async ctx =>
        {
            ctx.Response.ContentType = "text/javascript";
            ctx.Response.SendChunked = true;
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("postMessage(1);"));
            await ctx.Response.OutputStream.FlushAsync();
            try
            {
                await Task.Delay(Timeout.Infinite, release.Token);
            }
            catch (OperationCanceledException)
            {
            }
        });
        using var http = new StarlingHttpClient(new StarlingHttpClientOptions { RequestTimeout = TimeSpan.FromMilliseconds(500) });

        var result = await FetchAsync(http, server.BaseUrl, "/stall.js").WaitAsync(TimeSpan.FromSeconds(20));
        await release.CancelAsync();

        result.IsErr.Should().BeTrue();
    }
}
