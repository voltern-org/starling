// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>HTML "update the image data" in a live page session: images that
/// script creates or changes at any time load, fire events and paint.</summary>
[TestClass]
[TestCategory("MemoryIntensive")]
[DoNotParallelize] // Budget tests fill the decoded image heap and count process-wide collections.
public sealed class DynamicImageLoadTests
{
    private const string UpdateImageData = "https://html.spec.whatwg.org/multipage/images.html#update-the-image-data";
    private const string ImgElement = "https://html.spec.whatwg.org/multipage/embedded-content.html#the-img-element";

    private static string Pixel(RenderedBitmap frame, int x, int y)
    {
        var i = (y * frame.Width + x) * 4;
        return $"{frame.Rgba[i]},{frame.Rgba[i + 1]},{frame.Rgba[i + 2]}";
    }

    private static async Task<string> TextAsync(PageSession session, string selector) =>
        (await session.QueryAsync(selector)).Single().Text;

    // Pumps the live page until the element's text satisfies the predicate.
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

    [SpecFact]
    [Spec("html", UpdateImageData, "4.8.4.3.4")]
    public async Task Script_created_image_loads_fires_load_and_draws_into_a_canvas()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/red.svg", 20, 10, "rgb(255,0,0)");
        server.Page("/page", """
            <p id=out>pending</p><canvas id=c width=20 height=10></canvas>
            <script>
              var img = new Image();
              var before = [img.complete, img.naturalWidth];
              img.onload = function () {
                var ctx = document.getElementById('c').getContext('2d');
                ctx.drawImage(img, 0, 0);
                var d = ctx.getImageData(5, 5, 1, 1).data;
                document.getElementById('out').textContent = before.concat([img.complete, img.naturalWidth, img.naturalHeight,
                  img.width, img.currentSrc.endsWith('/red.svg'), d[0], d[3]]).join('|');
              };
              img.onerror = function () { document.getElementById('out').textContent = 'error'; };
              img.src = '/red.svg';
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await TextAsync(session, "#out")).Should().Be("true|0|true|20|10|20|true|255|255");
    }

    // An image outside the document shows in no box, so its load keeps the laid-out boxes.
    [TestMethod]
    public async Task Load_of_an_image_outside_the_document_keeps_the_box_tree()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/red.svg", 20, 10, "rgb(255,0,0)");
        server.Page("/page", """
            <p id=out>pending</p>
            <script>
              document.addEventListener('keydown', function () {
                var img = new Image();
                img.onload = function () { document.getElementById('out').textContent = 'loaded'; };
                img.src = '/red.svg';
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        var root = (await session.LaidOutPageAsync()).Root;

        await session.PressKeyAsync("a");
        (await AdvanceUntilAsync(session, "#out", static text => text == "loaded")).Should().Be("loaded");

        (await session.LaidOutPageAsync()).Root.Should().BeSameAs(root);
    }

    [SpecFact]
    [Spec("html", UpdateImageData, "4.8.4.3.4")]
    public async Task Window_load_waits_for_parser_and_script_images()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/a.svg", 4, 4, "red");
        server.Svg("/b.svg", 6, 6, "blue");
        server.Page("/page", """
            <img id=a src="/a.svg"><p id=out>pending</p>
            <script>
              var events = [];
              var b = document.createElement('img');
              b.onload = function () { events.push('b'); };
              b.src = '/b.svg';
              document.getElementById('a').onload = function () { events.push('a'); };
              window.onload = function () {
                document.getElementById('out').textContent = [events.sort().join(','),
                  document.getElementById('a').complete, b.complete, b.naturalWidth].join('|');
              };
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await TextAsync(session, "#out")).Should().Be("a,b|true|true|6");
    }

    [SpecFact]
    [Spec("html", UpdateImageData, "4.8.4.3.4")]
    public async Task An_image_inserted_after_load_paints_when_it_arrives()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/late.svg", 30, 20, "rgb(0,0,255)");
        server.Hold("/late.svg");
        server.Page("/page", """
            <style>body{margin:0;background:#fff} img{display:block}</style>
            <p id=out style="margin:0;position:absolute;top:40px">waiting</p>
            <script>
              document.addEventListener('click', function () {
                var img = document.createElement('img');
                img.onload = function () { document.getElementById('out').textContent = 'loaded'; };
                img.src = '/late.svg';
                document.body.insertBefore(img, document.body.firstChild);
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        using (var before = await session.ExportFrameAsync(CancellationToken.None))
        {
            Pixel(before, 10, 10).Should().Be("255,255,255", "the image has not arrived");
        }

        server.Release("/late.svg");
        await AdvanceUntilAsync(session, "#out", text => text == "loaded");

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue();
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        Pixel(after, 10, 10).Should().Be("0,0,255");
        Pixel(after, 40, 10).Should().Be("255,255,255", "the image is 30px wide");
    }

    [SpecFact]
    [Spec("html", UpdateImageData, "4.8.4.3.4")]
    public async Task A_src_change_keeps_the_old_image_until_the_new_one_arrives()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/red.svg", 20, 20, "rgb(255,0,0)");
        server.Svg("/green.svg", 20, 20, "rgb(0,128,0)");
        server.Hold("/green.svg");
        server.Page("/page", """
            <style>body{margin:0;background:#fff} img{display:block}</style>
            <img id=i src="/red.svg"><p id=out>-</p>
            <script>
              var img = document.getElementById('i');
              document.addEventListener('click', function () {
                img.onload = function () { document.getElementById('out').textContent = 'swapped|' + img.complete + '|' + img.currentSrc.endsWith('green.svg'); };
                img.src = '/green.svg';
                Promise.resolve().then(function () {
                  document.getElementById('out').textContent = 'pending|' + img.complete + '|' + img.currentSrc.endsWith('red.svg');
                });
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(60, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        (await TextAsync(session, "#out")).Should().Be("pending|false|true");
        using (var during = await session.ExportFrameAsync(CancellationToken.None))
        {
            Pixel(during, 10, 10).Should().Be("255,0,0", "the current request keeps its image while the pending one loads");
        }

        server.Release("/green.svg");
        (await AdvanceUntilAsync(session, "#out", text => text.StartsWith("swapped", StringComparison.Ordinal)))
            .Should().Be("swapped|true|true");
        using var after = await session.ExportFrameAsync(CancellationToken.None);
        Pixel(after, 10, 10).Should().Be("0,128,0");
    }

    [SpecFact]
    [Spec("html", ImgElement, "4.8.4.3")]
    public async Task A_failed_image_fires_error_and_is_broken()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/bad.png", () => ImageRouteServer.Response(200, "image/png", "not an image"u8.ToArray()));
        server.Page("/page", """
            <p id=out>pending</p>
            <script>
              var results = [];
              function done() {
                if (results.length < 3) { return; }
                document.getElementById('out').textContent = results.sort().join(' ');
              }
              function name(f) { try { f(); return 'none'; } catch (e) { return e.name; } }
              [['missing', '/missing.png'], ['corrupt', '/bad.png'], ['empty', '']].forEach(function (pair) {
                var img = new Image();
                img.onerror = function () {
                  var ctx = document.createElement('canvas').getContext('2d');
                  results.push(pair[0] + ':' + img.complete + ':' + img.naturalWidth + ':' + name(function () { ctx.drawImage(img, 0, 0); }));
                  done();
                };
                img.src = pair[1];
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await TextAsync(session, "#out")).Should().Be(
            "corrupt:true:0:InvalidStateError empty:true:0:InvalidStateError missing:true:0:InvalidStateError");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/embedded-content.html#dom-img-decode", "4.8.4.3")]
    public async Task Decode_fulfills_for_a_loaded_image_and_rejects_for_a_broken_one()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/ok.svg", 8, 8, "red");
        server.Page("/page", """
            <p id=out>pending</p>
            <script>
              var out = [];
              var good = new Image();
              good.src = '/ok.svg';
              good.decode().then(function () {
                out.push('good:' + good.naturalWidth);
                var bad = new Image();
                bad.src = '/missing.png';
                return bad.decode();
              }).catch(function (e) {
                out.push('bad:' + e.name);
                return new Image().decode();
              }).catch(function (e) {
                out.push('none:' + e.name);
                document.getElementById('out').textContent = out.join('|');
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await TextAsync(session, "#out")).Should().Be("good:8|bad:EncodingError|none:EncodingError");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/canvas.html#the-image-argument-is-not-origin-clean", "4.12.5.1.15")]
    public async Task Cross_origin_images_taint_a_canvas_unless_cors_allows_them()
    {
        using var other = await ImageRouteServer.StartAsync();
        other.Svg("/open.svg", 4, 4, "red", "Access-Control-Allow-Origin: *\r\n");
        other.Svg("/closed.svg", 4, 4, "red");
        using var server = await ImageRouteServer.StartAsync();
        server.Page("/page", $$"""
            <p id=out>pending</p>
            <script>
              var results = {};
              function read(img) {
                var ctx = document.createElement('canvas').getContext('2d');
                ctx.drawImage(img, 0, 0);
                try { return 'clean:' + ctx.getImageData(0, 0, 1, 1).data[0]; } catch (e) { return e.name; }
              }
              function add(key, value) {
                results[key] = value;
                if (Object.keys(results).length === 4) {
                  document.getElementById('out').textContent = ['nocors', 'cors', 'corsDenied', 'nocorsOpen'].map(function (k) { return k + '=' + results[k]; }).join(' ');
                }
              }
              function load(key, url, cors) {
                var img = new Image();
                if (cors) { img.crossOrigin = 'anonymous'; }
                img.onload = function () { add(key, read(img)); };
                img.onerror = function () { add(key, 'error'); };
                img.src = url;
              }
              load('nocors', '{{other.Origin}}/closed.svg', false);
              load('nocorsOpen', '{{other.Origin}}/open.svg', false);
              load('cors', '{{other.Origin}}/open.svg', true);
              load('corsDenied', '{{other.Origin}}/closed.svg', true);
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await TextAsync(session, "#out")).Should().Be("nocors=SecurityError cors=clean:255 corsDenied=error nocorsOpen=SecurityError");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#scheme-fetch", "4.3")]
    public async Task A_page_from_the_network_cannot_load_a_file_image()
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-local-" + Guid.NewGuid() + ".svg");
        await File.WriteAllTextAsync(path, ImageRouteServer.SvgText(5, 5, "red"));
        try
        {
            using var server = await ImageRouteServer.StartAsync();
            server.Page("/page", $$"""
                <img id=i src="{{new Uri(path).AbsoluteUri}}"><p id=out>pending</p>
                <script>
                  var img = document.getElementById('i');
                  img.onload = function () { document.getElementById('out').textContent = 'loaded'; };
                  img.onerror = function () { document.getElementById('out').textContent = 'error:' + img.naturalWidth; };
                </script>
                """);
            await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

            (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

            (await TextAsync(session, "#out")).Should().Be("error:0");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#http-redirect-fetch", "4.4")]
    public async Task An_image_follows_redirects()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/final.svg", 7, 3, "red");
        server.Raw("/moved.svg", () => ImageRouteServer.Response(302, "text/plain", [], "Location: /final.svg\r\n"));
        server.Page("/page", """
            <p id=out>pending</p>
            <script>
              var img = new Image();
              img.onload = function () { document.getElementById('out').textContent = img.naturalWidth + 'x' + img.naturalHeight; };
              img.onerror = function () { document.getElementById('out').textContent = 'error'; };
              img.src = '/moved.svg';
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await TextAsync(session, "#out")).Should().Be("7x3");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#lazy-loading-attributes", "2.5.7")]
    public async Task A_lazy_image_loads_when_it_nears_the_viewport()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/near.svg", 10, 10, "red");
        server.Svg("/far.svg", 10, 10, "blue");
        server.Page("/page", """
            <style>body{margin:0}</style>
            <img id=near loading=lazy src="/near.svg">
            <div style="height:5000px"></div>
            <img id=far loading=lazy src="/far.svg"><p id=out>-</p>
            <script>
              var far = document.getElementById('far');
              far.onload = function () { document.getElementById('out').textContent = 'far loaded'; };
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 100), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await session.AdvanceAsync();

        server.Hits("/near.svg").Should().Be(1);
        server.Hits("/far.svg").Should().Be(0, "the image is far below the viewport");

        await session.ScrollToAsync(0, 4500);
        await AdvanceUntilAsync(session, "#out", text => text == "far loaded");
        server.Hits("/far.svg").Should().Be(1);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#lazy-loading-attributes", "2.5.7")]
    public async Task A_lazy_image_of_a_live_page_without_script_loads_when_it_nears_the_viewport()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/near.svg", 10, 10, "red");
        server.Svg("/far.svg", 10, 10, "blue");
        server.Page("/page", """
            <style>body{margin:0}</style>
            <img id=near loading=lazy src="/near.svg">
            <div style="height:5000px"></div>
            <img id=far loading=lazy src="/far.svg">
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 100), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        var nearAtLoad = server.Hits("/near.svg");
        await session.AdvanceAsync();
        await session.WaitForResourceFetchesAsync();

        nearAtLoad.Should().Be(1, "a lazy image near the viewport holds the load event");
        server.Hits("/far.svg").Should().Be(0, "the image is far below the viewport");

        await session.ScrollToAsync(0, 4500);
        await session.AdvanceAsync();
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync();
        server.Hits("/far.svg").Should().Be(1);
        (await session.QueryAsync("#far")).Should().ContainSingle();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#lazy-loading-attributes", "2.5.7")]
    public async Task A_one_shot_render_loads_every_lazy_image()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/far.svg", 10, 10, "blue");
        server.Page("/page", """<div style="height:5000px"></div><img id=far loading=lazy src="/far.svg">""");
        var engine = new StarlingEngine();

        var page = await engine.LayoutPageAsync(server.Origin + "/page", new RenderOptions(new ViewportSize(100, 100), 16));
        using var laidOut = page.Value;

        server.Hits("/far.svg").Should().Be(1, "a one-shot render has no later frame to load it in");
        laidOut.Scripting.Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/images.html#select-an-image-source", "4.8.4.3.5")]
    public async Task Picture_sources_are_selected_by_media_and_type_and_reselected_on_change()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/wide.svg", 3, 3, "red");
        server.Svg("/narrow.svg", 4, 4, "red");
        server.Svg("/fallback.svg", 5, 5, "red");
        server.Page("/page", """
            <picture>
              <source srcset="/unknown.xyz" type="image/x-unknown">
              <source id=wide srcset="/wide.svg" media="(min-width: 2000px)">
              <source srcset="/narrow.svg" media="(max-width: 1999px)">
              <img id=i src="/fallback.svg">
            </picture>
            <p id=out>-</p>
            <script>
              var img = document.getElementById('i');
              var seen = [];
              img.onload = function () {
                seen.push(img.currentSrc.split('/').pop() + ':' + img.naturalWidth);
                if (seen.length === 1) {
                  document.getElementById('wide').media = '(min-width: 1px)';
                } else {
                  document.getElementById('out').textContent = seen.join('|');
                }
              };
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(300, 100), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await TextAsync(session, "#out")).Should().Be("narrow.svg:4|wide.svg:3");
        server.Hits("/unknown.xyz").Should().Be(0);
    }

    [SpecFact]
    [Spec("html", UpdateImageData, "4.8.4.3.4")]
    public async Task Images_from_markup_and_clones_load_after_load()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/a.svg", 3, 3, "red");
        server.Svg("/b.svg", 4, 4, "red");
        server.Page("/page", """
            <div id=host></div><p id=out>waiting</p>
            <script>
              var seen = [];
              function done(e) {
                seen.push(e.target.getAttribute('data-k') + ':' + e.type + ':' + e.target.naturalWidth);
                if (seen.length === 3) { document.getElementById('out').textContent = seen.sort().join(' '); }
              }
              document.addEventListener('load', done, true);
              document.addEventListener('error', done, true);
              document.addEventListener('click', function () {
                var host = document.getElementById('host');
                host.innerHTML = '<img data-k=inner src="/a.svg">';
                host.insertAdjacentHTML('beforeend', '<img data-k=adjacent src="/b.svg">');
                var clone = host.firstChild.cloneNode();
                clone.setAttribute('data-k', 'clone');
                host.appendChild(clone);
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");

        (await AdvanceUntilAsync(session, "#out", text => text != "waiting")).Should().Be("adjacent:load:4 clone:load:3 inner:load:3");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#unloading-documents", "7.5")]
    public async Task Navigating_away_abandons_image_loads_in_flight()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/slow.svg", 5, 5, "red");
        server.Hold("/slow.svg");
        server.Page("/first", """
            <p id=out>first</p>
            <script>
              document.addEventListener('click', function () {
                var img = new Image();
                img.onload = function () { document.title = 'stale load'; };
                img.src = '/slow.svg';
              });
            </script>
            """);
        server.Page("/second", "<p id=out>second</p>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/first")).IsOk.Should().BeTrue();
        await session.ClickAsync("#out");
        await session.AdvanceAsync();

        (await session.NavigateLoadedAsync(server.Origin + "/second")).IsOk.Should().BeTrue();
        server.Release("/slow.svg");
        var state = await session.AdvanceAsync();

        state.Url.Should().EndWith("/second");
        state.Title.Should().NotBe("stale load");
        (await TextAsync(session, "#out")).Should().Be("second");
    }

    [TestMethod]
    public async Task Images_created_in_a_loop_share_a_bounded_number_of_connections()
    {
        var routes = new Dictionary<string, Route>();
        for (var i = 0; i < 24; i++)
        {
            routes[$"/i{i}.svg"] = new Route("image/svg+xml", ImageRouteServer.SvgText(2, 2, "red"), 50);
        }

        routes["/page"] = new Route("text/html", """
            <!doctype html><body><p id=out>pending</p><script>
              var loaded = 0;
              for (var i = 0; i < 24; i++) {
                var img = new Image();
                img.onload = function () { if (++loaded === 24) { document.getElementById('out').textContent = 'all'; } };
                img.src = '/i' + i + '.svg';
              }
            </script></body>
            """, 0);
        using var server = new ConcurrencyTrackingServer(routes);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateLoadedAsync($"http://127.0.0.1:{server.Port}/page")).IsOk.Should().BeTrue();

        (await TextAsync(session, "#out")).Should().Be("all");
        server.MaxConcurrency.Should().BeLessThanOrEqualTo(ImageLoadLimits.Default.MaxConcurrentFetches + 1,
            "the page request may overlap the first image fetches");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#concept-response-tainted", "4.4")]
    public async Task A_same_origin_url_that_redirects_cross_origin_taints_a_canvas()
    {
        using var other = await ImageRouteServer.StartAsync();
        other.Svg("/far.svg", 4, 4, "red");
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/near.svg", 4, 4, "red");
        server.Raw("/bounce.svg", () => ImageRouteServer.Response(302, "text/plain", [], $"Location: {other.Origin}/far.svg\r\n"));
        server.Raw("/stay.svg", () => ImageRouteServer.Response(302, "text/plain", [], "Location: /near.svg\r\n"));
        server.Page("/page", """
            <p id=out>pending</p>
            <script>
              var results = {};
              function load(id, url) {
                var img = new Image();
                img.id = id;
                img.onload = function () {
                  var ctx = document.createElement('canvas').getContext('2d');
                  ctx.drawImage(img, 0, 0);
                  try { ctx.getImageData(0, 0, 1, 1); results[id] = 'clean'; } catch (e) { results[id] = e.name; }
                  if (results.bounce && results.stay) {
                    document.getElementById('out').textContent = 'bounce=' + results.bounce + ' stay=' + results.stay;
                  }
                };
                img.onerror = function () { results[id] = 'error'; };
                img.src = url;
              }
              load('bounce', '/bounce.svg');
              load('stay', '/stay.svg');
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await TextAsync(session, "#out")).Should().Be("bounce=SecurityError stay=clean");
    }

    [TestMethod]
    public async Task Swapping_through_more_images_than_the_budget_holds_keeps_loading()
    {
        const int Count = 500;
        const int Side = 640;
        ((long)Side * Side * 4 * Count).Should().BeGreaterThan(ImageLoadLimits.Default.MaxDecodedBytes);
        using var server = await ImageRouteServer.StartAsync();
        for (var i = 0; i < Count; i++)
        {
            server.Svg($"/big{i}.svg", Side, Side, "rgb(255,0,0)");
        }

        server.Svg("/keep.svg", 20, 20, "rgb(0,0,255)");
        server.Page("/page", """
            <style>body{margin:0;background:#fff} #keep{width:20px;height:20px;background:url(/keep.svg)} img{display:block;width:20px;height:20px}</style>
            <div id=keep></div><img id=i><p id=out>pending</p>
            <script>
              var img = document.getElementById('i');
              var next = 0, failed = 0;
              function step() {
                if (next === 500) { document.getElementById('out').textContent = 'done:' + failed + ':' + img.naturalWidth; return; }
                img.src = '/big' + (next++) + '.svg';
              }
              img.onload = step;
              img.onerror = function () { failed++; step(); };
              document.addEventListener('click', step);
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(60, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await session.ClickAsync(10, 10);

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var text = "";
        for (var step = 0; step < Count * 4 && !text.StartsWith("done", StringComparison.Ordinal); step++)
        {
            await session.WaitForResourceFetchesAsync(deadline.Token);
            await session.AdvanceAsync(ct: deadline.Token);
            (await session.BitmapOutput.AcquireAsync(deadline.Token)).Dispose();
            text = await TextAsync(session, "#out");
        }

        text.Should().Be($"done:0:{Side}");
        using var frame = await session.ExportFrameAsync(deadline.Token);
        Pixel(frame, 10, 10).Should().Be("0,0,255", "the displayed background stays");
        Pixel(frame, 10, 30).Should().Be("255,0,0", "the displayed image stays");
        server.Hits("/keep.svg").Should().Be(1, "a displayed image is never released and fetched again");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#concept-node-move", "4.2.3")]
    public async Task Moving_an_image_keeps_its_request()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/a.svg", 6, 6, "red");
        server.Svg("/b.svg", 7, 7, "red");
        server.Hold("/b.svg");
        server.Page("/page", """
            <div id=one><img id=done src="/a.svg"><img id=loading></div><div id=two></div><p id=out>waiting</p>
            <script>
              var loads = 0;
              var done = document.getElementById('done');
              var loading = document.getElementById('loading');
              loading.onload = function () {
                loads++;
                document.getElementById('out').textContent = [loads, done.complete, done.naturalWidth, loading.naturalWidth].join('|');
              };
              document.addEventListener('click', function () {
                loading.src = '/b.svg';
                Promise.resolve().then(function () {
                  var two = document.getElementById('two');
                  two.moveBefore(done, null);
                  two.moveBefore(loading, null);
                });
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        await server.Requested("/b.svg").WaitAsync(TimeSpan.FromSeconds(10));
        await session.AdvanceAsync();
        server.Release("/b.svg");

        (await AdvanceUntilAsync(session, "#out", text => text != "waiting")).Should().Be("1|true|6|7");
        server.Hits("/a.svg").Should().Be(1);
        server.Hits("/b.svg").Should().Be(1);
    }

    [SpecFact]
    [Spec("html", UpdateImageData, "4.8.4.3.4")]
    public async Task Images_from_document_write_and_setHTMLUnsafe_load_and_inert_documents_do_not_fetch()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/written.svg", 3, 3, "red");
        server.Svg("/unsafe.svg", 4, 4, "red");
        server.Svg("/parsed.svg", 5, 5, "red");
        server.Svg("/template.svg", 6, 6, "red");
        server.Page("/page", """
            <div id=host></div><p id=out>waiting</p>
            <script>
              var seen = [];
              function done(e) {
                seen.push(e.target.getAttribute('data-k') + ':' + e.type + ':' + e.target.naturalWidth);
                if (seen.length === 2) { document.getElementById('out').textContent = seen.sort().join(' '); }
              }
              document.addEventListener('load', done, true);
              document.addEventListener('error', done, true);
              document.write('<img data-k=written src="/written.svg">');
              document.addEventListener('click', function () {
                document.getElementById('host').setHTMLUnsafe('<img data-k=unsafe src="/unsafe.svg">');
                Document.parseHTMLUnsafe('<img src="/parsed.svg">');
                var t = document.createElement('template');
                t.innerHTML = '<img src="/template.svg">';
                t.content.firstChild.cloneNode();
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");

        (await AdvanceUntilAsync(session, "#out", text => text != "waiting")).Should().Be("unsafe:load:4 written:load:3");
        server.Hits("/parsed.svg").Should().Be(0);
        server.Hits("/template.svg").Should().Be(0);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/custom-elements.html#customized-built-in-element", "4.13.1")]
    public async Task Customized_built_in_images_keep_their_request_through_upgrade_and_clone()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Svg("/c.svg", 9, 9, "red");
        server.Page("/page", """
            <img is="x-img" id=i src="/c.svg"><p id=out>waiting</p>
            <script>
              var img = document.getElementById('i');
              img.onload = function () {
                customElements.define('x-img', class extends HTMLImageElement {}, { extends: 'img' });
                var clone = img.cloneNode();
                clone.onload = function () {
                  document.getElementById('out').textContent = [img instanceof HTMLImageElement, img.complete, img.naturalWidth,
                    clone.getAttribute('is'), clone.naturalWidth].join('|');
                };
              };
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await AdvanceUntilAsync(session, "#out", text => text != "waiting")).Should().Be("true|true|9|x-img|9");
        server.Hits("/c.svg").Should().Be(1);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/imagebitmap-and-animations.html#dom-createimagebitmap", "8.10")]
    public async Task Bitmaps_that_keep_swapped_images_alive_stay_within_the_decoded_budget()
    {
        const int Count = 40;
        const int Side = 2048;
        const long Bytes = (long)Side * Side * 4;
        (Bytes * Count).Should().BeGreaterThan(ImageLoadLimits.Default.MaxDecodedBytes);
        using var server = await ImageRouteServer.StartAsync();
        for (var i = 0; i < Count; i++)
        {
            server.Svg($"/big{i}.svg", Side, Side, "rgb(255,0,0)");
        }

        server.Svg("/after.svg", Side, Side, "rgb(0,0,255)");
        server.Page("/page", """
            <img id=i style="width:20px;height:20px"><p id=out>pending</p>
            <script>
              var img = document.getElementById('i');
              var bitmaps = [], next = 0, loaded = 0, failed = 0, phase = 'held';
              function step() {
                if (next === 40) { document.getElementById('out').textContent = 'held:' + loaded + ':' + failed; return; }
                img.src = '/big' + (next++) + '.svg';
              }
              img.onload = function () {
                if (phase === 'after') { document.getElementById('out').textContent = 'after:load'; return; }
                loaded++;
                createImageBitmap(img).then(function (b) { bitmaps.push(b); step(); });
              };
              img.onerror = function () {
                if (phase === 'after') { document.getElementById('out').textContent = 'after:error'; return; }
                failed++;
                step();
              };
              document.addEventListener('click', function () {
                if (next === 0) { step(); return; }
                phase = 'after';
                bitmaps.forEach(function (b) { b.close(); });
                bitmaps = [];
                img.src = '/after.svg';
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(60, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        await session.ClickAsync("#out");
        var held = await AdvanceUntilDoneAsync(session, "held", deadline.Token);
        var counts = held.Split(':');
        var loaded = int.Parse(counts[1], CultureInfo.InvariantCulture);
        (loaded * Bytes).Should().BeLessThanOrEqualTo(ImageLoadLimits.Default.MaxDecodedBytes);
        int.Parse(counts[2], CultureInfo.InvariantCulture).Should().Be(Count - loaded);

        await session.ClickAsync("#out");
        (await AdvanceUntilDoneAsync(session, "after", deadline.Token)).Should().Be("after:load");
    }

    private static async Task<string> AdvanceUntilDoneAsync(PageSession session, string prefix, CancellationToken ct)
    {
        var text = "";
        for (var step = 0; step < 400 && !text.StartsWith(prefix, StringComparison.Ordinal); step++)
        {
            await session.WaitForResourceFetchesAsync(ct);
            await session.AdvanceAsync(ct: ct);
            text = await TextAsync(session, "#out");
        }

        return text;
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/imagebitmap-and-animations.html#dom-createimagebitmap", "8.10")]
    public async Task Loads_past_a_budget_held_by_bitmaps_force_few_collections()
    {
        const int Side = 1024;
        const long Bytes = (long)Side * Side * 4;
        var fill = (int)(ImageLoadLimits.Default.MaxDecodedBytes / Bytes);
        const int Extra = 32;
        using var server = await ImageRouteServer.StartAsync();
        for (var i = 0; i < fill + Extra; i++)
        {
            server.Svg($"/img{i}.svg", Side, Side, "rgb(255,0,0)");
        }

        server.Page("/page", $$"""
            <img id=i style="width:20px;height:20px"><p id=out>pending</p>
            <script>
              var img = document.getElementById('i');
              var bitmaps = [], next = 0, stop = {{fill}}, failed = 0;
              function step() {
                if (next === stop) { document.getElementById('out').textContent = 'done' + stop + ':' + failed; return; }
                img.src = '/img' + (next++) + '.svg';
              }
              img.onload = function () { createImageBitmap(img).then(function (b) { bitmaps.push(b); step(); }); };
              img.onerror = function () { failed++; step(); };
              document.addEventListener('click', function () {
                if (next !== 0) { stop = {{fill + Extra}}; }
                step();
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(60, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await session.ClickAsync("#out");
        (await AdvanceUntilDoneAsync(session, $"done{fill}:", deadline.Token)).Should().StartWith($"done{fill}:");

        var before = GC.CollectionCount(2);
        await session.ClickAsync("#out");
        var done = await AdvanceUntilDoneAsync(session, $"done{fill + Extra}:", deadline.Token);
        var collections = GC.CollectionCount(2) - before;

        int.Parse(done.Split(':')[1], CultureInfo.InvariantCulture).Should().BeGreaterThanOrEqualTo(Extra);
        collections.Should().BeLessThan(Extra / 2);
    }
}
