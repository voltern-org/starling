// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Style sheets, CSS images and scripts that a live page adds after load.</summary>
[TestClass]
public sealed class DynamicResourceLoadTests
{
    private const string LinkType = "https://html.spec.whatwg.org/multipage/links.html#link-type-stylesheet";

    private static string Pixel(RenderedBitmap frame, int x, int y)
    {
        var i = (y * frame.Width + x) * 4;
        return $"{frame.Rgba[i]},{frame.Rgba[i + 1]},{frame.Rgba[i + 2]}";
    }

    private static async Task<string> TextAsync(PageSession session, string selector) =>
        (await session.QueryAsync(selector)).Single().Text;

    // Each step waits for the fetches in flight, then runs their events.
    private static async Task<string> AdvanceUntilAsync(PageSession session, string selector, Func<string, bool> done)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var text = "";
        for (var step = 0; step < 20; step++)
        {
            await session.WaitForResourceFetchesAsync(deadline.Token);
            await session.AdvanceAsync(ct: deadline.Token);
            text = await TextAsync(session, selector);
            if (done(text))
            {
                return text;
            }
        }

        throw new InvalidOperationException($"The page did not settle. Last text: {text}");
    }

    private static void Css(ImageRouteServer server, string path, string css) =>
        server.Raw(path, () => ImageRouteServer.Response(200, "text/css", Encoding.UTF8.GetBytes(css)));

    private const string Base = """
        <style>html,body{margin:0;background:#fff} #box{width:40px;height:40px}</style>
        <div id=box></div><p id=out style="position:absolute;top:50px;margin:0">waiting</p>
        """;

    [SpecFact]
    [Spec("html", LinkType, "4.6.7.18")]
    public async Task A_stylesheet_link_added_after_load_restyles_when_it_arrives()
    {
        using var server = await ImageRouteServer.StartAsync();
        Css(server, "/late.css", "#box { background: rgb(0, 0, 255) }");
        server.Hold("/late.css");
        server.Page("/page", Base + """
            <script>
              document.addEventListener('click', function () {
                var link = document.createElement('link');
                link.rel = 'stylesheet';
                link.href = '/late.css';
                link.onload = function () { document.getElementById('out').textContent = 'loaded:' + (link.sheet !== null) + ':' + link.sheet.cssRules.length; };
                document.head.appendChild(link);
                document.getElementById('out').textContent = 'pending:' + (link.sheet === null);
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        (await TextAsync(session, "#out")).Should().Be("pending:true");
        using (var before = await session.ExportFrameAsync(CancellationToken.None))
        {
            Pixel(before, 20, 20).Should().Be("255,255,255");
        }

        server.Release("/late.css");
        (await AdvanceUntilAsync(session, "#out", text => text != "pending:true")).Should().Be("loaded:true:1");
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        Pixel(after, 20, 20).Should().Be("0,0,255");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics.html#update-a-style-block", "4.2.6")]
    public async Task A_style_element_inserted_or_edited_after_load_restyles()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", Base + """
            <script>
              var clicks = 0;
              var style;
              document.addEventListener('click', function () {
                clicks++;
                if (clicks === 1) {
                  style = document.createElement('style');
                  style.textContent = '#box { background: rgb(255, 0, 0) }';
                  document.head.appendChild(style);
                } else {
                  style.firstChild.data = '#box { background: rgb(0, 128, 0) }';
                }
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        using (var inserted = await session.ExportFrameAsync(CancellationToken.None))
        {
            Pixel(inserted, 20, 20).Should().Be("255,0,0");
        }

        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        using var edited = await session.ExportFrameAsync(CancellationToken.None);
        Pixel(edited, 20, 20).Should().Be("0,128,0");
    }

    [SpecFact]
    [Spec("html", LinkType, "4.6.7.18")]
    public async Task A_stylesheet_link_that_fails_fires_error_and_leaves_no_sheet()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", Base + """
            <script>
              document.addEventListener('click', function () {
                var link = document.createElement('link');
                link.rel = 'stylesheet';
                link.href = '/missing.css';
                link.onerror = function () { document.getElementById('out').textContent = 'error:' + (link.sheet === null); };
                link.onload = function () { document.getElementById('out').textContent = 'load'; };
                document.head.appendChild(link);
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");

        (await AdvanceUntilAsync(session, "#out", text => text != "waiting")).Should().Be("error:true");
    }

    [SpecFact]
    [Spec("css-backgrounds", "https://drafts.csswg.org/css-backgrounds-3/#background-image", "3.3")]
    public async Task A_background_image_that_appears_after_load_is_fetched_and_painted()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/bg.svg", 40, 40, "rgb(0,0,255)");
        server.Svg("/rule.svg", 40, 40, "rgb(0,128,0)");
        server.Page("/page", Base + """
            <div id=second style="width:40px;height:40px"></div>
            <script>
              document.addEventListener('click', function () {
                document.getElementById('box').style.backgroundImage = 'url(/bg.svg)';
                var style = document.createElement('style');
                style.textContent = '#second { background-image: url(/rule.svg) }';
                document.head.appendChild(style);
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        server.Hits("/bg.svg").Should().Be(0);
        server.Hits("/rule.svg").Should().Be(0);

        await session.ClickAsync("#out");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pixel = "";
        for (var step = 0; step < 10 && pixel != "0,0,255|0,128,0"; step++)
        {
            await session.AdvanceAsync(ct: deadline.Token);
            using var frame = await session.ExportFrameAsync(deadline.Token);
            pixel = Pixel(frame, 20, 20) + "|" + Pixel(frame, 20, 76);
            await session.WaitForResourceFetchesAsync(deadline.Token);
        }

        pixel.Should().Be("0,0,255|0,128,0");

        server.Hits("/bg.svg").Should().Be(1);
        server.Hits("/rule.svg").Should().Be(1);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#prepare-the-script-element", "4.12.1.1")]
    public async Task Scripts_inserted_after_load_fire_load_and_error()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/ok.js", () => ImageRouteServer.Response(200, "text/javascript", "window.ran = (window.ran || 0) + 1;"u8.ToArray()));
        server.Page("/page", Base + """
            <script>
              var events = [];
              function add(name) {
                var s = document.createElement('script');
                s.src = name;
                s.onload = function () { events.push('load:' + name + ':' + window.ran); report(); };
                s.onerror = function () { events.push('error:' + name); report(); };
                document.head.appendChild(s);
              }
              function report() {
                if (events.length === 2) { document.getElementById('out').textContent = events.sort().join(' '); }
              }
              document.addEventListener('click', function () { add('/ok.js'); add('/missing.js'); });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");

        (await AdvanceUntilAsync(session, "#out", text => text != "waiting")).Should().Be("error:/missing.js load:/ok.js:1");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#prepare-the-script-element", "4.12.1.1")]
    public async Task An_inserted_script_runs_once_its_fetch_settles_after_the_task_that_inserted_it()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/chunk.js", () => ImageRouteServer.Response(200, "text/javascript",
            "document.getElementById('out').textContent = 'ran:' + window.state;"u8.ToArray()));
        server.Hold("/chunk.js");
        server.Page("/page", Base + """
            <script>
              document.addEventListener('click', function () {
                var s = document.createElement('script');
                s.src = '/chunk.js';
                document.head.appendChild(s);
                window.state = 'clicked';
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");
        await server.Requested("/chunk.js").WaitAsync(TimeSpan.FromSeconds(10));
        (await TextAsync(session, "#out")).Should().Be("waiting", "the script's response is held");
        server.Release("/chunk.js");

        // Only reads from here: the session's page loop runs the script. The guard is against a hang only.
        var guard = System.Diagnostics.Stopwatch.StartNew();
        var text = await TextAsync(session, "#out");
        while (text == "waiting" && guard.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(5);
            text = await TextAsync(session, "#out");
        }

        text.Should().Be("ran:clicked");
    }

    [SpecFact]
    [Spec("html", LinkType, "4.6.7.18")]
    public async Task Link_media_disabled_and_rel_changes_after_load_restyle()
    {
        using var server = await ImageRouteServer.StartAsync();
        Css(server, "/blue.css", "#box { background: rgb(0, 0, 255) }");
        server.Page("/page", Base + """
            <link id=l rel=stylesheet href="/blue.css">
            <script>
              var link = document.getElementById('l');
              var steps = [
                function () { link.media = '(max-width: 10px)'; },
                function () { link.media = 'all'; },
                function () { link.disabled = true; },
                function () { link.disabled = false; },
                function () { link.rel = 'alternate'; },
                function () { link.rel = 'stylesheet'; },
              ];
              var step = 0;
              document.addEventListener('click', function () { steps[step++](); });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        var seen = new List<string>();
        using (var first = await session.ExportFrameAsync(CancellationToken.None))
        {
            seen.Add(Pixel(first, 20, 20));
        }

        for (var i = 0; i < 6; i++)
        {
            await session.ClickAsync("#out");
            await AdvanceUntilAsync(session, "#out", static _ => true);
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
            using var frame = await session.ExportFrameAsync(CancellationToken.None);
            seen.Add(Pixel(frame, 20, 20));
        }

        const string Blue = "0,0,255";
        const string White = "255,255,255";
        seen.Should().Equal(Blue, White, Blue, White, Blue, White, Blue);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/links.html#link-type-preload", "4.6.7.15")]
    public async Task Preload_and_modulepreload_links_added_after_load_fire_their_events()
    {
        using var server = await ImageRouteServer.StartAsync();
        Css(server, "/pre.css", "#box { color: red }");
        server.Svg("/pic.svg", 2, 2, "red");
        server.Raw("/mod.js", () => ImageRouteServer.Response(200, "text/javascript", "export const x = 1;"u8.ToArray()));
        server.Page("/page", Base + """
            <script>
              var events = [];
              function add(rel, as, href) {
                var l = document.createElement('link');
                l.rel = rel;
                if (as) { l.as = as; }
                l.href = href;
                l.onload = function () { events.push(rel + ':' + href + ':load'); report(); };
                l.onerror = function () { events.push(rel + ':' + href + ':error'); report(); };
                document.head.appendChild(l);
              }
              function report() {
                if (events.length === 6) { document.getElementById('out').textContent = events.sort().join(' '); }
              }
              document.addEventListener('click', function () {
                add('preload', 'style', '/pre.css');
                add('preload', 'style', '/gone.css');
                add('modulepreload', null, '/mod.js');
                add('modulepreload', null, '/gone.js');
                add('preload', 'image', '/pic.svg');
                add('preload', 'font', '/f.woff2');
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");

        (await AdvanceUntilAsync(session, "#out", text => text != "waiting")).Should().Be(
            "modulepreload:/gone.js:error modulepreload:/mod.js:load preload:/f.woff2:error preload:/gone.css:error "
            + "preload:/pic.svg:load preload:/pre.css:load");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#list-of-scripts-that-will-execute-in-order-as-soon-as-possible", "4.12.1.1")]
    public async Task Inserted_scripts_with_async_false_run_in_insertion_order()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/first.js", () => ImageRouteServer.Response(200, "text/javascript", "window.order.push('first');"u8.ToArray()));
        server.Raw("/second.js", () => ImageRouteServer.Response(200, "text/javascript", "window.order.push('second');"u8.ToArray()));
        server.Raw("/third.js", () => ImageRouteServer.Response(200, "text/javascript", "window.order.push('third'); document.getElementById('out').textContent = window.order.join(',');"u8.ToArray()));
        server.Hold("/first.js");
        server.Page("/page", Base + """
            <script>
              window.order = [];
              document.addEventListener('click', function () {
                ['/first.js', '/second.js', '/third.js'].forEach(function (src) {
                  var s = document.createElement('script');
                  s.async = false;
                  s.src = src;
                  document.head.appendChild(s);
                });
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        await server.Requested("/first.js").WaitAsync(TimeSpan.FromSeconds(10));
        server.Release("/first.js");

        (await AdvanceUntilAsync(session, "#out", text => text != "waiting")).Should().Be("first,second,third");
    }

    [SpecFact]
    [Spec("html", LinkType, "4.6.7.18")]
    [DataRow("/late.css")]
    [DataRow("/late-import.css")]
    public async Task A_sheet_added_by_onload_loads_in_the_background(string held)
    {
        using var server = await ImageRouteServer.StartAsync();
        Css(server, "/late.css", "#box { background: rgb(0, 0, 255) }");
        Css(server, "/late-import.css", "#box { background: rgb(0, 0, 255) }");
        Css(server, "/importer.css", "@import 'late-import.css';");
        server.Hold(held);
        var href = held == "/late.css" ? "/late.css" : "/importer.css";
        server.Page("/page", Base + $$"""
            <script>
              window.onload = function () {
                var link = document.createElement('link');
                link.rel = 'stylesheet';
                link.href = '{{href}}';
                link.onload = function () { document.getElementById('out').textContent = 'loaded'; };
                link.onerror = function () { document.getElementById('out').textContent = 'error'; };
                document.head.appendChild(link);
              };
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await session.AdvanceAsync();
        using (var before = await session.ExportFrameAsync(CancellationToken.None))
        {
            Pixel(before, 20, 20).Should().Be("255,255,255");
        }

        (await TextAsync(session, "#out")).Should().Be("waiting");
        server.Release(held);
        (await AdvanceUntilAsync(session, "#out", text => text != "waiting")).Should().Be("loaded");
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        Pixel(after, 20, 20).Should().Be("0,0,255");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics.html#the-style-element", "4.2.6")]
    public async Task Parsed_style_elements_fire_load_or_error_before_the_window_loads()
    {
        using var server = await ImageRouteServer.StartAsync();
        Css(server, "/good.css", "#box { color: rgb(0, 0, 255) }");
        Css(server, "/cycle.css", "@import 'cycle.css';");
        Css(server, "/outer-bad.css", "@import 'missing.css';");
        server.Page("/page", Base + """
            <script>var log = [];</script>
            <style onload="log.push('plain:load')" onerror="log.push('plain:error')">#box { color: red }</style>
            <style onload="log.push('good:load')" onerror="log.push('good:error')">@import url(/good.css);</style>
            <style onload="log.push('bad:load')" onerror="log.push('bad:error')">@import url(/missing.css);</style>
            <style onload="log.push('nested:load')" onerror="log.push('nested:error')">@import url(/outer-bad.css);</style>
            <style onload="log.push('cycle:load')" onerror="log.push('cycle:error')">@import url(/cycle.css);</style>
            <script>window.onload = function () { log.push('window'); document.getElementById('out').textContent = log.join(' '); };</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await AdvanceUntilAsync(session, "#out", text => text != "waiting")).Should()
            .Be("plain:load good:load bad:error nested:error cycle:load window");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics.html#update-a-style-block", "4.2.6")]
    public async Task An_inserted_style_element_fires_load_once_per_update_after_its_imports()
    {
        using var server = await ImageRouteServer.StartAsync();
        Css(server, "/held.css", "#box { background: rgb(0, 0, 255) }");
        Css(server, "/second.css", "#box { background: rgb(0, 128, 0) }");
        server.Hold("/held.css");
        server.Page("/page", Base + """
            <script>
              var log = [], style, clicks = 0;
              function show() { document.getElementById('out').textContent = log.join(' '); }
              document.addEventListener('click', function () {
                clicks++;
                if (clicks === 1) {
                  style = document.createElement('style');
                  style.onload = function () { log.push('load'); show(); };
                  style.onerror = function () { log.push('error'); show(); };
                  style.textContent = '@import url(/held.css);';
                  document.head.appendChild(style);
                  log.push('inserted');
                  show();
                } else {
                  style.textContent = '@import url(/second.css);';
                  log.push('changed');
                  show();
                }
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        await server.Requested("/held.css").WaitAsync(TimeSpan.FromSeconds(10));
        await session.AdvanceAsync();
        (await TextAsync(session, "#out")).Should().Be("inserted");

        server.Release("/held.css");
        (await AdvanceUntilAsync(session, "#out", text => text != "inserted")).Should().Be("inserted load");
        using (var first = await session.ExportFrameAsync(CancellationToken.None))
        {
            Pixel(first, 20, 20).Should().Be("0,0,255");
        }

        await session.ClickAsync("#out");
        (await AdvanceUntilAsync(session, "#out", text => text != "inserted load changed")).Should().Be("inserted load changed load");
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync();
        await session.AdvanceAsync();
        (await TextAsync(session, "#out")).Should().Be("inserted load changed load");
        using var second = await session.ExportFrameAsync(CancellationToken.None);
        Pixel(second, 20, 20).Should().Be("0,128,0");
    }
}
