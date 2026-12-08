// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Each local file read that a page may not make logs one console
/// error that names the URL the page asked for.</summary>
[TestClass]
public sealed class LocalFileConsoleTests
{
    private const string SchemeFetch = "https://fetch.spec.whatwg.org/#scheme-fetch";
    private const string FromNullOrigin = "cross-origin requests to file: URLs are not allowed from origin 'null'";
    private const string FromOtherScheme = "only a file: page may load file: URLs";

    private string _directory = string.Empty;

    [TestInitialize]
    public void CreateFiles()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"starling-file-console-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "target.txt"), "secret-bytes");
        File.WriteAllText(Path.Combine(_directory, "target.css"), "#box { color: red }");
        File.WriteAllText(Path.Combine(_directory, "target.js"), "window.ran = true;");
        File.WriteAllText(Path.Combine(_directory, "target.mjs"), "export const value = 1;");
        File.WriteAllText(Path.Combine(_directory, "target.svg"), """<svg xmlns="http://www.w3.org/2000/svg" width="4" height="4"/>""");
        File.WriteAllBytes(Path.Combine(_directory, "target.ttf"), [0, 1, 0, 0]);
    }

    [TestCleanup]
    public void DeleteFiles() => Directory.Delete(_directory, recursive: true);

    [TestMethod]
    [DataRow("target.css", "<link rel=stylesheet crossorigin href=target.css>", DisplayName = "link crossorigin")]
    [DataRow("target.js", "<script crossorigin src=target.js></script>", DisplayName = "script crossorigin")]
    [DataRow("target.svg", "<img crossorigin src=target.svg>", DisplayName = "img crossorigin")]
    [DataRow("target.mjs", "<script type=module src=target.mjs></script>", DisplayName = "module script")]
    [DataRow("target.mjs", "<script>import('./target.mjs').catch(function () {});</script>", DisplayName = "import()")]
    [DataRow("target.js", "<script>new Worker('target.js');</script>", DisplayName = "Worker")]
    [DataRow("target.ttf", "<script>new FontFace('Probe', 'url(target.ttf)').load().catch(function () {});</script>", DisplayName = "FontFace")]
    [DataRow("target.txt", "<script>fetch('target.txt').catch(function () {});</script>", DisplayName = "fetch")]
    [DataRow("target.txt", "<script>var x = new XMLHttpRequest(); x.open('GET', 'target.txt'); x.send();</script>", DisplayName = "XMLHttpRequest")]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task A_refused_read_from_a_file_page_logs_one_console_error(string target, string markup)
    {
        var page = Write("page.html", markup);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await SettleAsync(session);

        var url = new Uri(Path.Combine(_directory, target)).AbsoluteUri;
        (await RefusalsAsync(session)).Should().ContainSingle()
            .Which.Should().Be($"[Error] Blocked loading {url}: {FromNullOrigin}.");
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task An_http_page_that_asks_for_a_file_logs_one_console_error_for_each_load()
    {
        var image = new Uri(Path.Combine(_directory, "target.svg")).AbsoluteUri;
        var text = new Uri(Path.Combine(_directory, "target.txt")).AbsoluteUri;
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", $$"""
            <img src="{{image}}">
            <script>fetch({{Js(text)}}).catch(function () {});</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await SettleAsync(session);

        (await RefusalsAsync(session)).Should().BeEquivalentTo(
            $"[Error] Blocked loading {image}: {FromOtherScheme}.",
            $"[Error] Blocked loading {text}: {FromOtherScheme}.");
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task An_embedded_sibling_file_logs_nothing()
    {
        var page = Write("page.html", "<link rel=stylesheet href=target.css><img src=target.svg><script src=target.js></script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await SettleAsync(session);

        (await RefusalsAsync(session)).Should().BeEmpty();
    }

    // Every console error that names a file of the test directory.
    private async Task<IReadOnlyList<string>> RefusalsAsync(PageSession session) =>
        [.. (await session.GetConsoleAsync())
            .Where(entry => entry.Level == LogLevel.Error && entry.Message.Contains(new Uri(_directory).AbsoluteUri, StringComparison.Ordinal))
            .Select(entry => entry.Message)];

    private string Write(string name, string html)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, "<!doctype html><html><head></head><body>" + html + "</body></html>");
        return new Uri(path).AbsoluteUri;
    }

    private static async Task SettleAsync(PageSession session)
    {
        for (var step = 0; step < 10; step++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
        }
    }

    private static string Js(string value) => System.Text.Json.JsonSerializer.Serialize(value);
}
