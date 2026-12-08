// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Properties;
using Starling.Paint;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A <c>file:</c> page has an opaque origin, so script reads no
/// <c>file:</c> URL, not even a sibling file. Embedding still works.</summary>
[TestClass]
public sealed class FilePageReadIsolationTests
{
    private const string SchemeFetch = "https://fetch.spec.whatwg.org/#scheme-fetch";

    private string _directory = string.Empty;

    [TestInitialize]
    public void CreateFiles()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"starling-file-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "secret.txt"), "secret-bytes");
        File.WriteAllText(Path.Combine(_directory, "worker.js"), "postMessage('worker-ran');");
        File.WriteAllText(Path.Combine(_directory, "secret.mjs"), "export const secret = 'secret-bytes';");
        File.WriteAllText(Path.Combine(_directory, "secret.css"), "#box { background-color: rgb(255, 0, 0) }");
        File.WriteAllText(Path.Combine(_directory, "secret.svg"), """<svg xmlns="http://www.w3.org/2000/svg" width="4" height="4"><rect width="4" height="4" fill="red"/></svg>""");
        File.WriteAllText(Path.Combine(_directory, "classic.js"), "window.ran = (window.ran || 0) + 1;");
        File.WriteAllText(Path.Combine(_directory, "bad.js"), "secretWordsHere();");
        File.WriteAllText(Path.Combine(_directory, "child.html"), "<script>parent.postMessage('child-ran', '*');</script>");
        File.WriteAllBytes(Path.Combine(_directory, "secret.ttf"), BundledFontBytes("OpenSans-Regular.ttf"));
    }

    [TestCleanup]
    public void DeleteFiles() => Directory.Delete(_directory, recursive: true);

    // Each probe is the body of a function of the URL `u` that returns a promise
    // of what script learned.
    [TestMethod]
    [DataRow("secret.txt", "return fetch(u).then(function (r) { return r.text().then(function (t) { return 'read:' + t; }); }, function (e) { return e.name; });", "TypeError", DisplayName = "fetch")]
    [DataRow("secret.txt", "return fetch(u, { mode: 'no-cors' }).then(function (r) { return r.type + ':' + r.status + ':' + (r.body === null); }, function (e) { return e.name; });", "TypeError", DisplayName = "fetch no-cors")]
    [DataRow("secret.txt", "return fetch(u, { mode: 'same-origin' }).then(function (r) { return 'status:' + r.status; }, function (e) { return e.name; });", "TypeError", DisplayName = "fetch same-origin")]
    [DataRow("secret.txt", "return fetch(u, { method: 'HEAD' }).then(function (r) { return 'status:' + r.status; }, function (e) { return e.name; });", "TypeError", DisplayName = "fetch HEAD")]
    [DataRow("secret.txt", """
        return new Promise(function (resolve) {
            var x = new XMLHttpRequest();
            x.onload = function () { resolve('load:' + x.status + ':' + x.responseText); };
            x.onerror = function () { resolve('error:' + x.status + ':' + x.responseText); };
            x.open('GET', u);
            x.send();
        });
        """, "error:0:", DisplayName = "XMLHttpRequest")]
    [DataRow("secret.txt", """
        var x = new XMLHttpRequest();
        try { x.open('GET', u, false); x.send(); return Promise.resolve('read:' + x.status + ':' + x.responseText); }
        catch (e) { return Promise.resolve(e.name + ':' + x.status); }
        """, "Error:0", DisplayName = "XMLHttpRequest sync")]
    [DataRow("secret.mjs", "return import(u).then(function (m) { return 'read:' + m.secret; }, function (e) { return e.name; });", "TypeError", DisplayName = "import()")]
    [DataRow("secret.mjs", """
        return new Promise(function (resolve) {
            var s = document.createElement('script');
            s.type = 'module';
            s.onload = function () { resolve('load'); };
            s.onerror = function () { resolve('error'); };
            s.src = u;
            document.head.appendChild(s);
        });
        """, "error", DisplayName = "module script")]
    [DataRow("worker.js", """
        return new Promise(function (resolve) {
            try {
                var w = new Worker(u);
                w.onmessage = function (e) { resolve('message:' + e.data); };
                w.onerror = function () { resolve('error'); };
            } catch (e) { resolve(e.name); }
        });
        """, "error", DisplayName = "Worker")]
    [DataRow("worker.js", """
        return new Promise(function (resolve) {
            var source = 'try { importScripts(' + JSON.stringify(u) + '); postMessage("imported"); } catch (e) { postMessage(e.name); }';
            var w = new Worker(URL.createObjectURL(new Blob([source], { type: 'text/javascript' })));
            w.onmessage = function (e) { resolve(String(e.data)); };
            w.onerror = function () { resolve('error'); };
        });
        """, "NetworkError", DisplayName = "importScripts")]
    [DataRow("secret.txt", """
        return new Promise(function (resolve) {
            var s = new EventSource(u);
            s.onopen = function () { resolve('open'); };
            s.onerror = function () { resolve('error:' + s.readyState); s.close(); };
        });
        """, "error:2", DisplayName = "EventSource")]
    [DataRow("secret.ttf", "return new FontFace('Probe', 'url(' + u + ')').load().then(function () { return 'loaded'; }, function (e) { return e.name; });", "NetworkError", DisplayName = "FontFace")]
    [DataRow("secret.txt", "try { return Promise.resolve(String(navigator.sendBeacon(u, 'x'))); } catch (e) { return Promise.resolve(e.name); }", "TypeError", DisplayName = "sendBeacon")]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task A_file_page_learns_the_same_from_an_existing_and_a_missing_sibling(string existing, string probe, string expected)
    {
        var missing = "missing" + Path.GetExtension(existing);
        var page = Write("page.html", $$"""
            <p id=out>waiting</p>
            <script>
            function probe(u) { {{probe}} }
            var base = location.href.replace(/page\.html$/, '');
            probe(base + {{Js(existing)}}).then(function (first) {
                return probe(base + {{Js(missing)}}).then(function (second) {
                    document.getElementById('out').textContent = first + '|' + second;
                });
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await SettleAsync(session)).Should().Be(expected + "|" + expected);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#muted-errors", "8.1.3.1")]
    public async Task A_file_script_that_throws_reports_only_a_muted_error()
    {
        var page = Write("page.html", """
            <p id=out>waiting</p>
            <script>
            var reports = [];
            window.onerror = function (message, source, line, column, error) {
                reports.push([message, source, line, column, error === null].join(','));
            };
            </script>
            <script src="bad.js"></script>
            <script>document.getElementById('out').textContent = reports.join('|');</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await SettleAsync(session)).Should().Be("Script error.,,0,0,true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/canvas.html#security-with-canvas-elements", "4.12.5.1.1")]
    public async Task A_file_page_embeds_sibling_files_without_reading_them()
    {
        var page = Write("page.html", """
            <style>html,body{margin:0} #box{width:40px;height:40px}</style>
            <div id=box></div><p id=out>waiting</p>
            <link id=sheet rel=stylesheet href="secret.css">
            <script src="classic.js"></script>
            <img id=img src="secret.svg">
            <iframe id=frame src="child.html"></iframe>
            <script>
            var results = {};
            addEventListener('message', function (e) { results.frame = e.data + ':' + (document.getElementById('frame').contentDocument === null); finish(); });
            window.onload = function () {
                try { document.getElementById('sheet').sheet.cssRules; results.rules = 'read'; } catch (e) { results.rules = e.name; }
                var img = document.getElementById('img');
                results.img = img.naturalWidth;
                var c = document.createElement('canvas');
                c.width = 4; c.height = 4;
                var ctx = c.getContext('2d');
                ctx.drawImage(img, 0, 0);
                try { ctx.getImageData(0, 0, 1, 1); results.canvas = 'read'; } catch (e) { results.canvas = e.name; }
                createImageBitmap(img).then(function (bitmap) {
                    var c2 = document.createElement('canvas');
                    c2.width = 4; c2.height = 4;
                    c2.getContext('2d').drawImage(bitmap, 0, 0);
                    try { c2.getContext('2d').getImageData(0, 0, 1, 1); results.bitmap = 'read'; } catch (e) { results.bitmap = e.name; }
                    finish();
                }, function (e) { results.bitmap = e.name; finish(); });
            };
            function finish() {
                if (results.frame === undefined || results.bitmap === undefined) { return; }
                document.getElementById('out').textContent =
                    [window.ran, results.rules, results.img, results.canvas, results.bitmap, results.frame].join(',');
            }
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await SettleAsync(session)).Should().Be("1,SecurityError,4,SecurityError,SecurityError,child-ran:true");
        (await session.GetComputedStyleAsync("#box", PropertyId.BackgroundColor)).Should().Be("rgb(255, 0, 0)");
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task An_http_page_still_reads_its_own_origin()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/data.txt", () => ImageRouteServer.Response(200, "text/plain", "data"u8.ToArray()));
        server.Raw("/m.mjs", () => ImageRouteServer.Response(200, "text/javascript", "export const value = 'module';"u8.ToArray()));
        server.Page("/page", """
            <p id=out>waiting</p>
            <script>
            fetch('/data.txt').then(function (r) { return r.text(); }).then(function (text) {
                var x = new XMLHttpRequest();
                x.onload = function () {
                    import('/m.mjs').then(function (m) {
                        document.getElementById('out').textContent = [text, x.responseText, m.value].join(',');
                    });
                };
                x.open('GET', '/data.txt');
                x.send();
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await SettleAsync(session)).Should().Be("data,data,module");
    }

    private string Write(string name, string html)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, "<!doctype html><html><head></head><body>" + html + "</body></html>");
        return new Uri(path).AbsoluteUri;
    }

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
