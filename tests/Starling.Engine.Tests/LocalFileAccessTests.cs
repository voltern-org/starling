// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Starling.Css.Properties;
using Starling.Net;
using Starling.Paint;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>With <see cref="LocalFileAccess.PageDirectory"/>, a top-level
/// <c>file:</c> page reads the regular files of its own directory tree from
/// script and through CORS requests, and nothing else.</summary>
[TestClass]
public sealed class LocalFileAccessTests
{
    private const string SchemeFetch = "https://fetch.spec.whatwg.org/#scheme-fetch";
    private const string Outside = "the file is outside the page's directory";

    private string _root = string.Empty;
    private string _site = string.Empty;

    [TestInitialize]
    public void CreateFiles()
    {
        _root = Path.Combine(Path.GetTempPath(), $"starling-local-access-{Guid.NewGuid():N}");
        _site = Path.Combine(_root, "site");
        Directory.CreateDirectory(Path.Combine(_site, "assets"));
        Directory.CreateDirectory(Path.Combine(_root, "outside"));
        Directory.CreateDirectory(Path.Combine(_root, "site-evil"));
        File.WriteAllText(Path.Combine(_site, "assets", "data.txt"), "in-tree");
        File.WriteAllText(Path.Combine(_site, "assets", "site.css"), "#box { background-color: rgb(0, 128, 0) }");
        File.WriteAllText(Path.Combine(_site, "assets", "value.mjs"), "export const value = 'module';");
        File.WriteAllText(Path.Combine(_site, "assets", "worker.js"), "postMessage('worker-ran');");
        File.WriteAllBytes(Path.Combine(_site, "assets", "font.ttf"), BundledFontBytes("OpenSans-Regular.ttf"));
        File.WriteAllText(Path.Combine(_site, "child.html"), """
            <script>fetch('assets/data.txt').then(function (r) { return r.text(); })
                .then(function (t) { parent.postMessage('read:' + t, '*'); }, function (e) { parent.postMessage(e.name, '*'); });</script>
            """);
        File.WriteAllText(Path.Combine(_root, "outside", "secret.txt"), "secret-bytes");
        File.WriteAllText(Path.Combine(_root, "site-evil", "secret.txt"), "secret-bytes");
        File.CreateSymbolicLink(Path.Combine(_site, "link-to-secret.txt"), Path.Combine(_root, "outside", "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(_site, "linked-dir"), Path.Combine(_root, "outside"));
        File.CreateSymbolicLink(Path.Combine(_site, "assets", "relative-link.txt"), "data.txt");
    }

    [TestCleanup]
    public void DeleteFiles() => Directory.Delete(_root, recursive: true);

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task A_crossorigin_style_sheet_applies_only_with_the_option()
    {
        var page = Write("page.html", """
            <link rel=stylesheet crossorigin href=assets/site.css>
            <div id=box>box</div><p id=out>done</p>
            """);

        await using var strict = new PageSession(Options(LocalFileAccess.Strict));
        (await strict.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await SettleAsync(strict);
        await using var granted = new PageSession(Options(LocalFileAccess.PageDirectory));
        (await granted.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await SettleAsync(granted);

        (await strict.GetComputedStyleAsync("#box", PropertyId.BackgroundColor)).Should().NotBe("rgb(0, 128, 0)");
        (await granted.GetComputedStyleAsync("#box", PropertyId.BackgroundColor)).Should().Be("rgb(0, 128, 0)");
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public void The_default_options_stay_strict()
    {
        RenderOptions.Default.LocalFiles.Should().Be(LocalFileAccess.Strict);
        new RenderOptions(new ViewportSize(80, 80)).LocalFiles.Should().Be(LocalFileAccess.Strict);
    }

    // Each probe is the body of a function that returns a promise of what script read.
    [TestMethod]
    [DataRow("return fetch('assets/data.txt').then(function (r) { return r.text(); });", "in-tree", DisplayName = "fetch")]
    [DataRow("""
        return new Promise(function (resolve) {
            var x = new XMLHttpRequest();
            x.onload = function () { resolve(x.status + ':' + x.responseText); };
            x.onerror = function () { resolve('error'); };
            x.open('GET', 'assets/data.txt');
            x.send();
        });
        """, "200:in-tree", DisplayName = "XMLHttpRequest")]
    [DataRow("return import('./assets/value.mjs').then(function (m) { return m.value; });", "module", DisplayName = "import()")]
    [DataRow("""
        return new Promise(function (resolve) {
            var s = document.createElement('script');
            s.type = 'module';
            s.onload = function () { resolve('load'); };
            s.onerror = function () { resolve('error'); };
            s.src = 'assets/value.mjs';
            document.head.appendChild(s);
        });
        """, "load", DisplayName = "module script")]
    [DataRow("""
        return new Promise(function (resolve) {
            var w = new Worker('assets/worker.js');
            w.onmessage = function (e) { resolve(e.data); };
            w.onerror = function () { resolve('error'); };
        });
        """, "worker-ran", DisplayName = "Worker")]
    [DataRow("return new FontFace('Probe', 'url(assets/font.ttf)').load().then(function () { return 'loaded'; });", "loaded", DisplayName = "FontFace")]
    [DataRow("""
        return new Promise(function (resolve) {
            var l = document.createElement('link');
            l.rel = 'stylesheet';
            l.crossOrigin = 'anonymous';
            l.onload = function () { resolve(String(l.sheet.cssRules.length)); };
            l.onerror = function () { resolve('error'); };
            l.href = 'assets/site.css';
            document.head.appendChild(l);
        });
        """, "1", DisplayName = "cssRules")]
    [DataRow("return fetch('assets/relative-link.txt').then(function (r) { return r.text(); });", "in-tree", DisplayName = "link inside the tree")]
    [DataRow("""
        return new Promise(function (resolve) {
            addEventListener('message', function (e) { resolve(e.data); });
            var f = document.createElement('iframe');
            f.src = 'child.html';
            document.body.appendChild(f);
        });
        """, "read:in-tree", DisplayName = "file: frame")]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task A_page_reads_its_own_directory_with_the_option(string probe, string expected)
    {
        var page = Probe(probe);
        await using var session = new PageSession(Options(LocalFileAccess.PageDirectory));
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await SettleAsync(session)).Should().Be(expected);
    }

    [TestMethod]
    [DataRow("link-to-secret.txt", DisplayName = "link that leads out")]
    [DataRow("linked-dir/secret.txt", DisplayName = "linked directory that leads out")]
    [DataRow("../outside/secret.txt", DisplayName = "dot-dot")]
    [DataRow("../site-evil/secret.txt", DisplayName = "sibling directory with the same prefix")]
    [DataRow("/dev/zero", DisplayName = "device")]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task A_read_outside_the_tree_is_refused_with_the_option(string target)
    {
        var page = Probe("return fetch(" + Js(target) + ").then(function (r) { return r.text(); });");
        await using var session = new PageSession(Options(LocalFileAccess.PageDirectory));
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await SettleAsync(session)).Should().Be("TypeError");
        var url = new Uri(new Uri(page), target).AbsoluteUri;
        (await ErrorsAsync(session)).Should().ContainSingle().Which.Should().Be($"[Error] Blocked loading {url}: {Outside}.");
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task A_page_learns_the_same_from_an_existing_and_a_missing_file_outside_the_tree()
    {
        var page = Probe("""
            function read(u) { return fetch(u).then(function (r) { return r.text(); }, function (e) { return e.name; }); }
            return read('../outside/secret.txt').then(function (a) { return read('../outside/missing.txt').then(function (b) { return a + '|' + b; }); });
            """);
        await using var session = new PageSession(Options(LocalFileAccess.PageDirectory));
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await SettleAsync(session)).Should().Be("TypeError|TypeError");
        (await ErrorsAsync(session)).Should().HaveCount(2).And.OnlyContain(message => message.EndsWith($": {Outside}.", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("pipe", DisplayName = "pipe")]
    [DataRow("directory", DisplayName = "directory")]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task An_entry_in_the_tree_that_is_not_a_regular_file_is_refused_with_the_option(string kind)
    {
        var url = LocalFiles.Make(kind, Path.Combine(_site, "assets"), "entry");
        var page = Probe("return fetch(" + Js(url) + ").then(function (r) { return r.text(); });");
        await using var session = new PageSession(Options(LocalFileAccess.PageDirectory));

        var shown = await Task.Run(async () =>
        {
            (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
            return await SettleAsync(session);
        }).WaitAsync(TimeSpan.FromSeconds(10));

        shown.Should().Be("TypeError");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsers.html#sandboxed-origin-browsing-context-flag", "7.5.3")]
    public async Task A_sandboxed_file_frame_reads_nothing_with_the_option()
    {
        var page = Probe("""
            return new Promise(function (resolve) {
                addEventListener('message', function (e) { resolve(e.data); });
                var f = document.createElement('iframe');
                f.sandbox = 'allow-scripts';
                f.src = 'child.html';
                document.body.appendChild(f);
            });
            """);
        await using var session = new PageSession(Options(LocalFileAccess.PageDirectory));
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await SettleAsync(session)).Should().Be("TypeError");
    }

    // Frame script loads go through the page's shared script fetcher, which
    // must still ask the frame's own guard, even after the page cached the file.
    [TestMethod]
    [DataRow("sandboxed file: frame", "import()", DisplayName = "sandboxed file: frame, import()")]
    [DataRow("http: frame", "import()", DisplayName = "http: frame, import()")]
    [DataRow("sandboxed file: frame", "module script", DisplayName = "sandboxed file: frame, module script")]
    [DataRow("http: frame", "module script", DisplayName = "http: frame, module script")]
    [DataRow("sandboxed file: frame", "fetch", DisplayName = "sandboxed file: frame, fetch")]
    [DataRow("http: frame", "fetch", DisplayName = "http: frame, fetch")]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task A_frame_without_the_grant_cannot_load_a_file_the_page_imported(string kind, string load)
    {
        var module = new Uri(Path.Combine(_site, "assets", "value.mjs")).AbsoluteUri;
        var script = load switch
        {
            "import()" => $$"""
                import({{Js(module)}}).then(function (m) { parent.postMessage('read:' + m.value, '*'); },
                    function (e) { parent.postMessage(e.name, '*'); });
                """,
            "module script" => $$"""
                var s = document.createElement('script');
                s.type = 'module';
                s.onload = function () { parent.postMessage('read:module', '*'); };
                s.onerror = function () { parent.postMessage('TypeError', '*'); };
                s.src = {{Js(module)}};
                document.body.appendChild(s);
                """,
            _ => $$"""
                fetch({{Js(module)}}).then(function (r) { return r.text(); }).then(function (t) { parent.postMessage('read:' + t, '*'); },
                    function (e) { parent.postMessage(e.name, '*'); });
                """,
        };
        var probe = $"<body><script>{script}</script></body>";
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/frame", probe);
        File.WriteAllText(Path.Combine(_site, "probe.html"), probe);
        var frame = kind == "http: frame"
            ? $"f.src = {Js(server.Origin + "/frame")};"
            : "f.sandbox = 'allow-scripts'; f.src = 'probe.html';";
        var page = Probe($$"""
            return import('./assets/value.mjs').then(function () {
                return new Promise(function (resolve) {
                    addEventListener('message', function (e) { resolve(e.data); });
                    var f = document.createElement('iframe');
                    {{frame}}
                    document.body.appendChild(f);
                });
            });
            """);
        await using var session = new PageSession(Options(LocalFileAccess.PageDirectory));
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await SettleAsync(session)).Should().Be("TypeError");
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task An_http_page_reads_no_file_with_the_option()
    {
        var data = new Uri(Path.Combine(_site, "assets", "data.txt")).AbsoluteUri;
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", $$"""
            <p id=out>waiting</p>
            <script>
            fetch({{Js(data)}}).then(function (r) { return r.text(); }, function (e) { return e.name; })
                .then(function (t) { document.getElementById('out').textContent = t; });
            </script>
            """);
        await using var session = new PageSession(Options(LocalFileAccess.PageDirectory));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await SettleAsync(session)).Should().Be("TypeError");
    }

    private static RenderOptions Options(LocalFileAccess access) => new(new ViewportSize(80, 80), 16) { LocalFiles = access };

    private string Probe(string probe) => Write("page.html", $$"""
        <p id=out>waiting</p>
        <script>
        (function () { {{probe}} })().then(function (value) { return value; }, function (e) { return e.name; })
            .then(function (value) { document.getElementById('out').textContent = String(value); });
        </script>
        """);

    private string Write(string name, string html)
    {
        var path = Path.Combine(_site, name);
        File.WriteAllText(path, "<!doctype html><html><head></head><body>" + html + "</body></html>");
        return new Uri(path).AbsoluteUri;
    }

    private static async Task<IReadOnlyList<string>> ErrorsAsync(PageSession session) =>
        [.. (await session.GetConsoleAsync())
            .Where(entry => entry.Level == LogLevel.Error && entry.Message.Contains("file:", StringComparison.Ordinal))
            .Select(entry => entry.Message)];

    private static async Task<string> SettleAsync(PageSession session)
    {
        var text = "";
        for (var step = 0; step < 40 && (text = (await session.QueryAsync("#out")).Single().Text) == "waiting"; step++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
        }

        return text;
    }

    private static string Js(string value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static byte[] BundledFontBytes(string suffix)
    {
        var assembly = typeof(FontFaceRegistry).Assembly;
        var resource = assembly.GetManifestResourceNames().First(name => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
