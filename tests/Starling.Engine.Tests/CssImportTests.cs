// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Properties;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A page's <c>@import</c> rules fetch their sheets, which take effect
/// at the import and show in the CSSOM.</summary>
[TestClass]
public sealed class CssImportTests
{
    private const string Import = "https://drafts.csswg.org/css-cascade-5/#at-import";
    private const string ImportRule = "https://drafts.csswg.org/cssom/#the-cssimportrule-interface";

    private static void Sheet(ImageRouteServer server, string path, string css, string? headers = null) =>
        server.Raw(path, () => ImageRouteServer.Response(200, "text/css", System.Text.Encoding.UTF8.GetBytes(css), headers));

    private static async Task<PageSession> OpenAsync(ImageRouteServer server, string body, ManualPageClock? clock = null)
    {
        server.Page("/page", "<style>html,body{margin:0}</style><p id=out>waiting</p>" + body);
        var options = new RenderOptions(new ViewportSize(80, 80), 16);
        var session = clock is null ? new PageSession(options) : new PageSession(clock, options);
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        return session;
    }

    private static async Task<string> SettleAsync(PageSession session)
    {
        var text = "";
        for (var step = 0; step < 20 && (text = (await session.QueryAsync("#out")).Single().Text) == "waiting"; step++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
        }

        return text;
    }

    private static async Task<string> ColorAsync(PageSession session, string selector) =>
        await session.GetComputedStyleAsync(selector, PropertyId.Color);

    [SpecFact]
    [Spec("css-cascade-5", Import, "6.4")]
    public async Task Imported_rules_apply_at_the_import_under_its_conditions()
    {
        using var server = await ImageRouteServer.StartAsync();
        Sheet(server, "/base.css", "#a, #b, #c, #d { color: rgb(255, 0, 0) } @import 'never.css';");
        Sheet(server, "/nested.css", "#a { color: rgb(0, 128, 0) }");
        Sheet(server, "/outer.css", "@import 'nested.css';");
        Sheet(server, "/print.css", "#b { color: rgb(0, 0, 255) }");
        Sheet(server, "/layered.css", "#c { color: rgb(0, 0, 255) }");
        Sheet(server, "/late.css", "#d { color: rgb(0, 0, 255) }");
        await using var session = await OpenAsync(server, """
            <style>
              @import url(/base.css);
              @import url(/outer.css);
              @import url(/print.css) print;
              @import url(/layered.css) layer(low);
              #c { color: rgb(0, 128, 0) }
              @import url(/late.css);
            </style>
            <i id=a></i><i id=b></i><i id=c></i><i id=d></i>
            """);

        (await ColorAsync(session, "#a")).Should().Be("rgb(0, 128, 0)", "a nested import applies after the import before it");
        (await ColorAsync(session, "#b")).Should().Be("rgb(255, 0, 0)", "a print import does not apply on screen");
        (await ColorAsync(session, "#c")).Should().Be("rgb(0, 128, 0)", "a layered import loses to unlayered rules");
        (await ColorAsync(session, "#d")).Should().Be("rgb(255, 0, 0)", "an import after a style rule is ignored");
        server.Hits("/late.css").Should().Be(0);
        server.Hits("/never.css").Should().Be(0);
    }

    [SpecFact]
    [Spec("css-cascade-5", Import, "6.4")]
    public async Task An_imported_background_paints()
    {
        using var server = await ImageRouteServer.StartAsync();
        Sheet(server, "/paint.css", "#box { position: absolute; left: 0; top: 0; width: 20px; height: 20px; background: rgb(0, 0, 255) }");
        Sheet(server, "/link.css", "@import 'paint.css';");
        await using var session = await OpenAsync(server, "<link rel=stylesheet href=/link.css><div id=box></div>");

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        var i = (10 * frame.Width + 10) * 4;
        $"{frame.Rgba[i]},{frame.Rgba[i + 1]},{frame.Rgba[i + 2]}".Should().Be("0,0,255");
    }

    [SpecFact]
    [Spec("cssom-1", ImportRule, "6.4.5")]
    public async Task Script_sees_the_imported_sheet_and_cross_origin_rules_stay_hidden()
    {
        using var server = await ImageRouteServer.StartAsync();
        var other = server.Origin.Replace("127.0.0.1", "localhost", StringComparison.Ordinal);
        Sheet(server, "/same.css", "p { color: red }");
        Sheet(server, "/cross.css", "p { color: red }");
        await using var session = await OpenAsync(server, $$"""
            <style id=s>@import url(/same.css) layer(x) supports(display: grid) screen; @import url({{other}}/cross.css);</style>
            <script>
              window.onload = function () {
                var rules = document.getElementById('s').sheet.cssRules;
                var same = rules[0].styleSheet, cross = rules[1].styleSheet, out = [];
                out.push(same.href.endsWith('/same.css'), same.ownerRule === rules[0], same.parentStyleSheet === document.getElementById('s').sheet);
                out.push(same.cssRules.length, rules[0].layerName, rules[0].supportsText, rules[0].media.mediaText, same.ownerNode);
                try { cross.cssRules; out.push('readable'); } catch (e) { out.push(e.name); }
                document.getElementById('out').textContent = out.join('|');
              };
            </script>
            """);

        (await SettleAsync(session)).Should().Be("true|true|true|1|x|display: grid|screen||SecurityError");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics.html#link-type-stylesheet", "4.6.7.17")]
    public async Task A_link_fires_load_after_its_imports_settle_even_when_one_fails()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Hold("/slow.css");
        Sheet(server, "/slow.css", "#a { color: rgb(0, 0, 255) }");
        Sheet(server, "/link.css", "@import 'slow.css'; @import 'missing.css';");
        await using var session = await OpenAsync(server, """
            <i id=a></i>
            <script>
              document.addEventListener('click', function () {
                var l = document.createElement('link');
                l.rel = 'stylesheet';
                l.href = '/link.css';
                l.onload = function () { document.getElementById('out').textContent = 'load ' + getComputedStyle(document.getElementById('a')).color; };
                l.onerror = function () { document.getElementById('out').textContent = 'error'; };
                document.head.appendChild(l);
              });
            </script>
            """);
        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        await server.Requested("/slow.css").WaitAsync(TimeSpan.FromSeconds(10));
        (await session.QueryAsync("#out")).Single().Text.Should().Be("waiting");

        server.Release("/slow.css");

        (await SettleAsync(session)).Should().Be("load rgb(0, 0, 255)");
    }

    [SpecFact]
    [Spec("cssom-1", "https://drafts.csswg.org/cssom/#dom-cssstylesheet-insertrule", "6.1.2")]
    public async Task Imports_added_after_load_fetch_and_restyle()
    {
        using var server = await ImageRouteServer.StartAsync();
        Sheet(server, "/inserted.css", "#a { color: rgb(0, 0, 255) }");
        Sheet(server, "/style.css", "#b { color: rgb(0, 0, 255) }");
        await using var session = await OpenAsync(server, """
            <style id=s></style><i id=a></i><i id=b></i>
            <script>
              window.onload = function () {
                document.getElementById('s').sheet.insertRule('@import url(/inserted.css);', 0);
                var style = document.createElement('style');
                style.textContent = '@import url(/style.css);';
                document.head.appendChild(style);
              };
            </script>
            """);

        for (var step = 0; step < 20 && (await ColorAsync(session, "#a") != "rgb(0, 0, 255)" || await ColorAsync(session, "#b") != "rgb(0, 0, 255)"); step++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
        }

        (await ColorAsync(session, "#a")).Should().Be("rgb(0, 0, 255)");
        (await ColorAsync(session, "#b")).Should().Be("rgb(0, 0, 255)");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#scheme-fetch", "4.3")]
    public async Task An_import_redirected_to_a_file_is_not_applied()
    {
        var path = Path.Combine(Path.GetTempPath(), $"starling-import-{Guid.NewGuid():N}.css");
        File.WriteAllText(path, "#a { color: rgb(255, 0, 0) }");
        try
        {
            using var server = await ImageRouteServer.StartAsync();
            server.Raw("/hop.css", () => ImageRouteServer.Response(302, "text/plain", [], $"Location: {new Uri(path).AbsoluteUri}\r\n"));
            await using var session = await OpenAsync(server, "<style>@import url(/hop.css); @import url('" + new Uri(path).AbsoluteUri + "');</style><i id=a></i>");

            (await ColorAsync(session, "#a")).Should().NotBe("rgb(255, 0, 0)");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#font-face-rule", "4.1")]
    public async Task Font_faces_and_keyframes_in_an_imported_sheet_take_effect()
    {
        using var server = await ImageRouteServer.StartAsync();
        Sheet(server, "/defs.css", """
            @font-face { font-family: Imported; src: url(missing.woff2); }
            @keyframes fade { from { background-color: rgb(0, 0, 255) } to { background-color: rgb(0, 0, 255) } }
            """);
        var clock = new ManualPageClock();
        await using var session = await OpenAsync(server, """
            <style>@import url(/defs.css); #a { position: absolute; left: 0; top: 0; width: 20px; height: 20px; background-color: rgb(255, 0, 0); animation: fade 100s }</style><div id=a></div>
            <script>
              window.onload = function () {
                var families = [];
                document.fonts.forEach(function (f) { families.push(f.family); });
                document.getElementById('out').textContent = families.join(',');
              };
            </script>
            """, clock);

        (await SettleAsync(session)).Should().Be("Imported");
        await session.AdvanceAsync(clock, 50);
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        var i = (5 * frame.Width + 5) * 4;
        $"{frame.Rgba[i]},{frame.Rgba[i + 1]},{frame.Rgba[i + 2]}".Should().Be("0,0,255");
    }

    [SpecFact]
    [Spec("cssom-1", "https://drafts.csswg.org/cssom/#fetching-css-style-sheets", "6.3")]
    public async Task A_redirected_sheet_resolves_relative_urls_against_its_final_url()
    {
        using var server = await ImageRouteServer.StartAsync();
        var other = server.Origin.Replace("127.0.0.1", "localhost", StringComparison.Ordinal);
        server.Raw("/moved.css", () => ImageRouteServer.Response(302, "text/plain", [], $"Location: {other}/dir/sheet.css\r\n"));
        Sheet(server, "/dir/sheet.css", "@import 'inner.css'; #box { position: absolute; left: 0; top: 0; width: 20px; height: 20px; background-image: url(bg.svg) }");
        Sheet(server, "/dir/inner.css", "#a { color: rgb(0, 128, 0) }");
        server.Svg("/dir/bg.svg", 20, 20, "blue");
        await using var session = await OpenAsync(server, "<link rel=stylesheet href=/moved.css><i id=a></i><div id=box></div>");

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        $"{server.Hits("/moved.css")} {server.Hits("/dir/sheet.css")} {server.Hits("/dir/inner.css")} {server.Hits("/inner.css")}".Should().Be("1 1 1 0");
        (await ColorAsync(session, "#a")).Should().Be("rgb(0, 128, 0)");
        server.Hits("/inner.css").Should().Be(0);
        server.Hits("/bg.svg").Should().Be(0);
        server.Hits("/dir/bg.svg").Should().BeGreaterThan(0);
    }

    [SpecFact]
    [Spec("css-cascade-5", Import, "6.4")]
    public async Task Font_faces_in_an_import_follow_all_of_its_conditions()
    {
        using var server = await ImageRouteServer.StartAsync();
        Sheet(server, "/shown.css", "@font-face { font-family: Shown; src: url(missing.woff2); }");
        Sheet(server, "/hidden.css", "@font-face { font-family: Hidden; src: url(missing.woff2); }");
        Sheet(server, "/nested.css", "@import 'hidden.css' print;");
        await using var session = await OpenAsync(server, """
            <style>
              @import url(/shown.css) supports(display: grid) screen;
              @import url(/hidden.css) supports(not (display: grid)) screen;
              @import url(/nested.css) screen;
            </style>
            <script>
              window.onload = function () {
                var families = [];
                document.fonts.forEach(function (f) { families.push(f.family); });
                document.getElementById('out').textContent = families.join(',');
              };
            </script>
            """);

        (await SettleAsync(session)).Should().Be("Shown");
    }
}
