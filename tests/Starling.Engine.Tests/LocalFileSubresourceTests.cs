// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Paint;
using Starling.Css.Properties;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A page from the network cannot read the local file system through
/// any subresource it loads.</summary>
[TestClass]
public sealed class LocalFileSubresourceTests
{
    private const string SchemeFetch = "https://fetch.spec.whatwg.org/#scheme-fetch";

    private string _directory = string.Empty;

    [TestInitialize]
    public void CreateFiles()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"starling-local-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "leak.css"), "#box { background: rgb(255, 0, 0) }");
        File.WriteAllText(Path.Combine(_directory, "leak.js"), "window.leaked = (window.leaked || 0) + 1;");
        File.WriteAllText(Path.Combine(_directory, "leak.mjs"), "export const leaked = 1; window.leaked = (window.leaked || 0) + 1;");
        File.WriteAllText(Path.Combine(_directory, "leak.html"), "<body style='margin:0;background:rgb(255,0,0)'>");
        File.WriteAllBytes(Path.Combine(_directory, "leak.ttf"), BundledFontBytes("OpenSans-Regular.ttf"));
    }

    [TestCleanup]
    public void DeleteFiles() => Directory.Delete(_directory, recursive: true);

    private string FileUrl(string name) => new Uri(Path.Combine(_directory, name)).AbsoluteUri;

    private static async Task<(ImageRouteServer Server, PageSession Session)> OpenAsync(string html, ManualPageClock clock)
    {
        var server = await ImageRouteServer.StartAsync();
        server.Page("/page", """<style>html,body{margin:0;background:#fff} #box{width:40px;height:40px}</style><div id=box></div><p id=out>waiting</p>""" + html);
        var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        return (server, session);
    }

    private static async Task<string> SettleAsync(PageSession session, ManualPageClock clock)
    {
        var text = "";
        for (var step = 0; step < 20 && (text = (await session.QueryAsync("#out")).Single().Text) == "waiting"; step++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync(clock, (step + 1) * 50);
        }

        return text;
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task An_http_page_cannot_load_a_file_stylesheet()
    {
        var clock = new ManualPageClock();
        var (server, session) = await OpenAsync($$"""
            <link id=parsed rel=stylesheet href="{{FileUrl("leak.css")}}">
            <script>
              var events = [];
              document.getElementById('parsed').onerror = function () { events.push('parsed:error'); };
              document.getElementById('parsed').onload = function () { events.push('parsed:load'); };
              window.onload = function () {
                var late = document.createElement('link');
                late.rel = 'stylesheet';
                late.href = '{{FileUrl("leak.css")}}';
                late.onload = function () { events.push('late:load'); document.getElementById('out').textContent = events.join(' '); };
                late.onerror = function () { events.push('late:error'); document.getElementById('out').textContent = events.join(' '); };
                document.head.appendChild(late);
              };
            </script>
            """, clock);
        using (server)
        {
            await using (session)
            {
                (await SettleAsync(session, clock)).Should().Be("parsed:error late:error");
                (await session.GetComputedStyleAsync("#box", PropertyId.BackgroundColor)).Should().NotBe("rgb(255, 0, 0)");
            }
        }
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task An_http_page_cannot_load_a_file_script_module_or_import()
    {
        var clock = new ManualPageClock();
        var (server, session) = await OpenAsync($$"""
            <script>var events = [];</script>
            <script src="{{FileUrl("leak.js")}}" onload="events.push('classic:load')" onerror="events.push('classic:error')"></script>
            <script type=module src="{{FileUrl("leak.mjs")}}" onload="events.push('module:load')" onerror="events.push('module:error')"></script>
            <script>
              window.onload = function () {
                var s = document.createElement('script');
                s.src = '{{FileUrl("leak.js")}}';
                s.onerror = function () {
                  events.push('inserted:error');
                  import('{{FileUrl("leak.mjs")}}').then(function () { report('import:loaded'); }, function () { report('import:rejected'); });
                };
                s.onload = function () { report('inserted:loaded'); };
                document.head.appendChild(s);
              };
              function report(last) {
                document.getElementById('out').textContent = [events.join(' '), window.leaked, last].join('|');
              }
            </script>
            """, clock);
        using (server)
        {
            await using (session)
            {
                (await SettleAsync(session, clock)).Should().Be("classic:error module:error inserted:error||import:rejected");
            }
        }
    }

    [SpecFact]
    [Spec("css-fonts", "https://drafts.csswg.org/css-fonts-4/#font-fetching-requirements", "4.8.2")]
    public async Task An_http_page_cannot_load_a_file_font()
    {
        var clock = new ManualPageClock();
        var (server, session) = await OpenAsync($$"""
            <style>@font-face { font-family: Leak; src: url("{{FileUrl("leak.ttf")}}"); } #box { font-family: Leak }</style>
            <div style="font-family: Leak">text</div>
            <script>
              window.onload = function () {
                var rule = 'none';
                document.fonts.forEach(function (face) { if (face.family === 'Leak') { rule = face.status; } });
                new FontFace('Scripted', 'url({{FileUrl("leak.ttf")}})').load().then(
                  function () { document.getElementById('out').textContent = rule + '|loaded'; },
                  function () { document.getElementById('out').textContent = rule + '|rejected'; });
              };
            </script>
            """, clock);
        using (server)
        {
            await using (session)
            {
                (await SettleAsync(session, clock)).Should().Be("error|rejected");
            }
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/links.html#link-type-preload", "4.6.7.15")]
    public async Task An_http_page_cannot_preload_a_file()
    {
        var clock = new ManualPageClock();
        var (server, session) = await OpenAsync($$"""
            <script>
              var events = [];
              window.onload = function () {
                [['style', 'leak.css'], ['script', 'leak.js'], ['font', 'leak.ttf'], ['fetch', 'leak.css']].forEach(function (pair) {
                  var l = document.createElement('link');
                  l.rel = 'preload';
                  l.as = pair[0];
                  l.href = '{{new Uri(Path.GetTempPath()).AbsoluteUri}}' + '__DIR__/' + pair[1];
                  l.onload = function () { add(pair[0] + ':load'); };
                  l.onerror = function () { add(pair[0] + ':error'); };
                  document.head.appendChild(l);
                });
              };
              function add(e) {
                events.push(e);
                if (events.length === 4) { document.getElementById('out').textContent = events.sort().join(' '); }
              }
            </script>
            """.Replace("__DIR__", Path.GetFileName(_directory), StringComparison.Ordinal), clock);
        using (server)
        {
            await using (session)
            {
                (await SettleAsync(session, clock)).Should().Be("fetch:error font:error script:error style:error");
            }
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#process-the-iframe-attributes", "4.8.5")]
    public async Task An_http_page_cannot_frame_a_file()
    {
        using var beacon = await ImageRouteServer.StartAsync();
        File.WriteAllText(Path.Combine(_directory, "leak.html"), $$"""
            <body style='margin:0;background:rgb(255,0,0)'>
            <script>
            parent.postMessage('ran', '*');
            new Image().src = '{{beacon.Origin}}/beacon';
            </script>
            """);
        var clock = new ManualPageClock();
        var (server, session) = await OpenAsync($$"""
            <iframe id=frame src="{{FileUrl("leak.html")}}" style="position:absolute;top:0;left:0;width:60px;height:60px;border:0"></iframe>
            <script>
            var events = [];
            addEventListener('message', function (e) { events.push('message:' + e.data); });
            document.getElementById('frame').onload = function () { events.push('load'); };
            addEventListener('load', function () {
              setTimeout(function () {
                var frame = document.getElementById('frame');
                events.push('doc:' + (frame.contentDocument === null ? 'null' : 'object'));
                document.getElementById('out').textContent = events.join(' ');
              }, 100);
            });
            </script>
            """, clock);
        using (server)
        {
            await using (session)
            {
                var outcome = await SettleAsync(session, clock);
                using var frame = await session.ExportFrameAsync(CancellationToken.None);
                var i = (20 * frame.Width + 20) * 4;

                outcome.Should().Be("load doc:null", "the frame shows an empty error document, so no script of the file runs");
                beacon.Hits("/beacon").Should().Be(0);
                $"{frame.Rgba[i]},{frame.Rgba[i + 1]},{frame.Rgba[i + 2]}".Should().NotBe("255,0,0");
            }
        }
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task An_http_page_cannot_tell_an_existing_file_frame_from_a_missing_one()
    {
        var script = $$"""
            <script>
            var frame = document.getElementById('frame');
            var loads = 0;
            frame.onload = function () { loads++; };
            frame.onerror = function () { loads += 100; };
            addEventListener('load', function () {
              setTimeout(function () {
                var win = frame.contentWindow;
                document.getElementById('out').textContent = [loads, frame.contentDocument === null, frames.length, win === null].join(',');
              }, 100);
            });
            </script>
            """;
        var existingClock = new ManualPageClock();
        var (existingServer, existing) = await OpenAsync($"<iframe id=frame src='{FileUrl("leak.html")}'></iframe>" + script, existingClock);
        var missingClock = new ManualPageClock();
        var (missingServer, missing) = await OpenAsync($"<iframe id=frame src='{FileUrl("missing.html")}'></iframe>" + script, missingClock);
        using (existingServer)
        using (missingServer)
        {
            await using (existing)
            await using (missing)
            {
                var existingOutcome = await SettleAsync(existing, existingClock);
                var missingOutcome = await SettleAsync(missing, missingClock);

                existingOutcome.Should().Be(missingOutcome);
                existingOutcome.Should().Be("1,true,1,false");
            }
        }
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    public async Task A_file_page_still_frames_a_sibling_file()
    {
        File.WriteAllText(Path.Combine(_directory, "child.html"), "<script>parent.postMessage('ran', '*');</script>");
        var page = Path.Combine(_directory, "page.html");
        File.WriteAllText(page, """
            <p id=out>waiting</p>
            <script>addEventListener('message', function (e) { document.getElementById('out').textContent = e.data; });</script>
            <iframe src="child.html"></iframe>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 80), 16));

        (await session.NavigateLoadedAsync(new Uri(page).AbsoluteUri)).IsOk.Should().BeTrue();

        (await SettleAsync(session, clock)).Should().Be("ran");
    }

    private static byte[] BundledFontBytes(string suffix)
    {
        var assembly = typeof(FontFaceRegistry).Assembly;
        var resource = assembly.GetManifestResourceNames().First(name => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#http-redirect-fetch", "4.4")]
    public async Task A_stylesheet_redirected_to_a_file_is_not_applied()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/hop.css", () => ImageRouteServer.Response(302, "text/plain", [], $"Location: {FileUrl("leak.css")}\r\n"));
        server.Page("/page", """
            <style>html,body{margin:0;background:#fff} #box{width:40px;height:40px}</style><div id=box></div><p id=out>waiting</p>
            <link id=sheet rel=stylesheet href="/hop.css">
            <script>
              var sheet = document.getElementById('sheet');
              sheet.onload = function () { document.getElementById('out').textContent = 'load'; };
              sheet.onerror = function () { document.getElementById('out').textContent = 'error'; };
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await SettleAsync(session, clock)).Should().Be("error");
        (await session.GetComputedStyleAsync("#box", PropertyId.BackgroundColor)).Should().NotBe("rgb(255, 0, 0)");
        server.Hits("/hop.css").Should().Be(1);
    }

    [SpecFact]
    [Spec("fetch", SchemeFetch, "4.3")]
    [DataRow("device", "error")]
    [DataRow("pipe", "error")]
    [DataRow("link-to-pipe", "error")]
    [DataRow("link-to-device", "error")]
    [DataRow("empty", "load")]
    public async Task A_file_page_reads_only_regular_files_as_stylesheets(string kind, string outcome)
    {
        var href = LocalFiles.Make(kind, _directory, "target.css");
        var page = Path.Combine(_directory, "page.html");
        File.WriteAllText(page, $$"""
            <p id=out>waiting</p>
            <script>
              var l = document.createElement('link');
              l.rel = 'stylesheet';
              l.href = '{{href}}';
              l.onload = function () { document.getElementById('out').textContent = 'load'; };
              l.onerror = function () { document.getElementById('out').textContent = 'error'; };
              document.head.appendChild(l);
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 80), 16));

        var shown = await Task.Run(async () =>
        {
            (await session.NavigateLoadedAsync(new Uri(page).AbsoluteUri)).IsOk.Should().BeTrue();
            return await SettleAsync(session, clock);
        }).WaitAsync(TimeSpan.FromSeconds(10));

        shown.Should().Be(outcome);
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#concept-fetch", "4.1")]
    public async Task A_stylesheet_over_the_response_size_cap_is_refused()
    {
        using var server = await ImageRouteServer.StartAsync();
        var rule = "#box { background: rgb(255, 0, 0) }"u8.ToArray();
        var padding = new byte[Starling.Net.GuardedFetch.MaxResponseBytes + 1 - rule.Length];
        Array.Fill(padding, (byte)' ');
        server.Raw("/big.css", () => ImageRouteServer.Response(200, "text/css", [.. rule, .. padding]));
        server.Raw("/fits.css", () => ImageRouteServer.Response(200, "text/css", "#fits { color: rgb(0, 0, 255) }"u8.ToArray()));
        server.Page("/page", """
            <div id=box></div><div id=fits></div><p id=out>waiting</p>
            <script>
              var events = [];
              ['/big.css', '/fits.css'].forEach(function (href) {
                var l = document.createElement('link');
                l.rel = 'stylesheet';
                l.href = href;
                l.onload = function () { add(href + ':load'); };
                l.onerror = function () { add(href + ':error'); };
                document.head.appendChild(l);
              });
              function add(e) {
                events.push(e);
                if (events.length === 2) { document.getElementById('out').textContent = events.sort().join(' '); }
              }
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await SettleAsync(session, clock)).Should().Be("/big.css:error /fits.css:load");
        (await session.GetComputedStyleAsync("#box", PropertyId.BackgroundColor)).Should().NotBe("rgb(255, 0, 0)");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#prepare-the-script-element", "4.12.1.1")]
    public async Task A_cross_origin_module_needs_cors_and_a_classic_script_does_not()
    {
        using var server = await ImageRouteServer.StartAsync();
        var other = server.Origin.Replace("127.0.0.1", "localhost", StringComparison.Ordinal);
        server.Raw("/classic.js", () => ImageRouteServer.Response(200, "text/javascript", "window.ran = (window.ran || '') + 'classic ';"u8.ToArray()));
        server.Raw("/closed.mjs", () => ImageRouteServer.Response(200, "text/javascript", "window.ran = (window.ran || '') + 'closed ';"u8.ToArray()));
        server.Raw("/open.mjs", () => ImageRouteServer.Response(
            200, "text/javascript", "window.ran = (window.ran || '') + 'open ';"u8.ToArray(), "Access-Control-Allow-Origin: *\r\n"));
        server.Page("/page", $$"""
            <p id=out>waiting</p>
            <script src="{{other}}/classic.js"></script>
            <script type=module src="{{other}}/closed.mjs" onerror="window.ran = (window.ran || '') + 'closed:error '"></script>
            <script type=module src="{{other}}/open.mjs"></script>
            <script>
              window.onload = function () {
                import('{{other}}/closed.mjs?dynamic').then(
                  function () { report('import:loaded'); }, function () { report('import:rejected'); });
              };
              function report(last) { document.getElementById('out').textContent = window.ran + last; }
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await SettleAsync(session, clock)).Should().Be("classic closed:error open import:rejected");
    }

    [SpecFact]
    [Spec("fileapi", "https://w3c.github.io/FileAPI/#blob-url-resolve", "8.4")]
    public async Task A_file_page_loads_its_own_blob_urls_as_style_sheets_and_images()
    {
        var page = Path.Combine(_directory, "page.html");
        File.WriteAllText(page, """
            <style>html,body{margin:0;background:#fff} #box{width:40px;height:40px}</style><div id=box></div><p id=out>waiting</p>
            <script>
              var events = [];
              var css = URL.createObjectURL(new Blob(['#box { background: rgb(0, 0, 255) }'], { type: 'text/css' }));
              var svg = URL.createObjectURL(new Blob(['<svg xmlns="http://www.w3.org/2000/svg" width="4" height="4"/>'], { type: 'image/svg+xml' }));
              var link = document.createElement('link');
              link.rel = 'stylesheet';
              link.href = css;
              link.onload = function () { add('sheet:load'); };
              link.onerror = function () { add('sheet:error'); };
              document.head.appendChild(link);
              var img = new Image();
              img.onload = function () { add('img:load'); };
              img.onerror = function () { add('img:error'); };
              img.src = svg;
              function add(e) {
                events.push(e);
                if (events.length === 2) { document.getElementById('out').textContent = events.sort().join(' '); }
              }
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(new Uri(page).AbsoluteUri)).IsOk.Should().BeTrue();

        (await SettleAsync(session, clock)).Should().Be("img:load sheet:load");
        (await session.GetComputedStyleAsync("#box", PropertyId.BackgroundColor)).Should().Be("rgb(0, 0, 255)");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#cors-settings-attributes", "2.5.4")]
    public async Task Same_origin_sheets_and_scripts_with_crossorigin_apply_and_run()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/a.css", () => ImageRouteServer.Response(200, "text/css", "#box { background-color: rgb(0, 0, 255) }"u8.ToArray()));
        server.Raw("/b.css", () => ImageRouteServer.Response(200, "text/css", "#late { background-color: rgb(0, 128, 0) }"u8.ToArray()));
        server.Raw("/a.js", () => ImageRouteServer.Response(200, "text/javascript", "window.ran = (window.ran || '') + 'classic ';"u8.ToArray()));
        server.Raw("/m.mjs", () => ImageRouteServer.Response(200, "text/javascript", "window.ran = (window.ran || '') + 'module ';"u8.ToArray()));
        server.Raw("/b.js", () => ImageRouteServer.Response(200, "text/javascript", "window.ran = (window.ran || '') + 'inserted ';"u8.ToArray()));
        server.Page("/page", """
            <link rel=stylesheet crossorigin href="/a.css">
            <script crossorigin src="/a.js"></script>
            <script type=module crossorigin=use-credentials src="/m.mjs"></script>
            <div id=box></div><div id=late></div><p id=out>waiting</p>
            <script>
              window.onload = function () {
                var l = document.createElement('link');
                l.rel = 'stylesheet';
                l.crossOrigin = 'anonymous';
                l.href = '/b.css';
                document.head.appendChild(l);
                var s = document.createElement('script');
                s.crossOrigin = 'anonymous';
                s.src = '/b.js';
                s.onload = function () { document.getElementById('out').textContent = window.ran; };
                document.head.appendChild(s);
              };
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await SettleAsync(session, clock)).Should().Be("classic module inserted ");
        // A sheet added by a load handler loads in the background, so it
        // applies on a frame after its fetch settles.
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync();
        (await session.GetComputedStyleAsync("#box", PropertyId.BackgroundColor)).Should().Be("rgb(0, 0, 255)");
        (await session.GetComputedStyleAsync("#late", PropertyId.BackgroundColor)).Should().Be("rgb(0, 128, 0)");
    }
}
