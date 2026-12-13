// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using AwesomeAssertions;
using Starling.Paint;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// CSS Font Loading 3 through the engine: a face that script loads and adds
/// to <c>document.fonts</c> lays out text in its family, and stops once script
/// deletes it. The page measures a run of narrow letters, which the bundled
/// monospace face draws much wider than the default face.
/// </summary>
[TestClass]
public sealed class EngineFontLoadingTests
{
    private static readonly RenderOptions DefaultOptions = new(new ViewportSize(800, 600), 16f);

    private string _directory = "";

    [TestInitialize]
    public void WriteFont()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"starling-font-loading-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        var mono = BundledFontBytes("GeistMono-Variable.ttf");
        File.WriteAllBytes(Path.Combine(_directory, "mono.ttf"), mono);
        FontTable(mono, "head"u8).Clear();
        File.WriteAllBytes(Path.Combine(_directory, "bad.ttf"), mono);
    }

    [TestCleanup]
    public void DeleteFont()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [SpecFact]
    [Spec("css-font-loading-3", "https://drafts.csswg.org/css-font-loading/#font-face-set-css", "5")]
    public async Task Script_added_face_changes_layout_until_it_is_deleted()
    {
        var html = """
            <!doctype html><html><body style='margin:0'>
            <p id='out'>?</p>
            <span id='probe' style='display: inline-block; font-family: Probe, sans-serif; font-size: 40px'>iiiiiiiiii</span>
            <script>
                var probe = document.getElementById('probe');
                var width = () => Math.round(probe.getBoundingClientRect().width);
                var before = width();
                var face = new FontFace('Probe', 'url(mono.ttf)');
                face.load().then(() => {
                    var loadedOnly = width();
                    document.fonts.add(face);
                    var added = width();
                    document.fonts.delete(face);
                    var deleted = width();
                    document.getElementById('out').textContent = 'widths ' + [before, loadedOnly, added, deleted].join(' ');
                }, e => { document.getElementById('out').textContent = 'failed ' + e.name; });
            </script>
            </body></html>
            """;

        var outcome = await RenderHtmlAsync(html);

        var widths = System.Text.RegularExpressions.Regex.Match(outcome.DisplayText, @"widths (\d+) (\d+) (\d+) (\d+)");
        widths.Success.Should().BeTrue(outcome.DisplayText);
        var (before, loadedOnly, added, deleted) = (int.Parse(widths.Groups[1].Value), int.Parse(widths.Groups[2].Value),
            int.Parse(widths.Groups[3].Value), int.Parse(widths.Groups[4].Value));
        loadedOnly.Should().Be(before, "a face outside the set does not take part in matching");
        added.Should().BeGreaterThan(before + 50, "monospace letters are wider than proportional ones");
        deleted.Should().Be(before);
    }

    /// <summary>
    /// A family declares weights 300, 400 and 700, and the page's text uses
    /// 400 and 700. Font matching never picks the 300 face, so the engine
    /// never requests it, before or after page script runs, and its
    /// <c>FontFace</c> stays unloaded.
    /// </summary>
    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#font-face-loading", "4.8")]
    public async Task Only_faces_that_text_matches_are_loaded()
    {
        var html = """
            <!doctype html><html><head><style>
            @font-face { font-family: Probe; font-weight: 300; src: url(mono.ttf?w=300); }
            @font-face { font-family: Probe; font-weight: 400; src: url(mono.ttf?w=400); }
            @font-face { font-family: Probe; font-weight: 700; src: url(mono.ttf?w=700); }
            </style></head><body style='font-family: Probe'>
            <p id='out'>?</p>
            <p>regular</p><p><b>bold</b></p>
            <script>
                document.getElementById('out').textContent = 'status ' + [...document.fonts].map(f => f.weight + ':' + f.status).join(' ');
            </script>
            </body></html>
            """;

        var (outcome, requested) = await RenderHtmlWithRequestsAsync(html);

        outcome.DisplayText.Should().Contain("status 300:unloaded 400:loaded 700:loaded");
        requested.Should().Contain("/mono.ttf?w=400").And.Contain("/mono.ttf?w=700").And.NotContain("/mono.ttf?w=300");
    }

    [SpecFact]
    [Spec("css-22", "https://www.w3.org/TR/CSS22/visudet.html#inline-non-replaced", "10.6.1")]
    public async Task Empty_inline_uses_its_primary_font_for_baseline_metrics()
    {
        var html = """
            <style>
            @font-face { font-family: Anchor; src: url(mono.ttf?anchor); unicode-range: U+0000-007F; }
            @font-face { font-family: Anchor; src: url(mono.ttf?greek); unicode-range: U+0370-03FF; }
            @font-face { font-family: Unused; src: url(mono.ttf?unused); }
            .anchor { font-family: Anchor; }
            .unused { font-family: Unused; }
            </style>
            <p>x<span class="anchor"></span></p>
            <div hidden><span class="unused"></span></div>
            <div style="display:flex"><span style="display:contents"><span class="unused"></span></span></div>
            <div class="unused"></div>
            <img class="unused" style="display:inline">
            <span class="unused" style="float:left"></span>
            <span class="unused" style="position:absolute"></span>
            """;

        var (_, requested) = await RenderHtmlWithRequestsAsync(html);

        requested.Should().Contain("/mono.ttf?anchor");
        requested.Should().NotContain("/mono.ttf?greek").And.NotContain("/mono.ttf?unused");
    }

    [SpecFact]
    [Spec("css-font-loading-3", "https://drafts.csswg.org/css-font-loading/#font-face-css-connection", "2.3")]
    public async Task Engine_loads_of_font_face_rules_settle_the_connected_faces()
    {
        var html = """
            <!doctype html><html><head><style>
            @font-face { font-family: Probe; src: url(mono.ttf); }
            @font-face { font-family: Missing; src: url(missing.ttf); }
            </style></head><body>
            <p id='out'>?</p>
            <span style='font-family: Probe'>probe</span><span style='font-family: Missing'>missing</span>
            <script>
                var [probe, missing] = [...document.fonts];
                Promise.allSettled([probe.loaded, missing.loaded]).then(results => {
                    document.getElementById('out').textContent = 'settled ' + probe.status + ' ' + missing.status + ' '
                        + results.map(r => r.status + (r.reason ? ':' + r.reason.name : '')).join(' ');
                });
            </script>
            </body></html>
            """;

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain("settled loaded error fulfilled rejected:NetworkError");
    }

    [SpecFact]
    [Spec("css-font-loading-3", "https://drafts.csswg.org/css-font-loading/#font-face-css-connection", "2.3")]
    public async Task A_late_font_load_settles_its_face_while_a_zero_delay_chain_runs()
    {
        var html = """
            <!doctype html><html><body>
            <p id='out'>?</p><p id='hops'>0</p>
            <span style='font-family: Late'>late</span>
            <script>
                var hops = 0;
                setTimeout(function hop() { document.getElementById('hops').textContent = ++hops; setTimeout(hop, 0); }, 0);
                var style = document.createElement('style');
                style.textContent = "@font-face { font-family: Late; src: url(mono.ttf); }";
                document.head.appendChild(style);
                var [face] = [...document.fonts];
                face.loaded.then(() => { document.getElementById('out').textContent = 'late ' + face.status; });
            </script>
            </body></html>
            """;

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain("late loaded");
    }

    [SpecFact]
    [Spec("css-font-loading-3", "https://drafts.csswg.org/css-font-loading/#font-face-load", "2.2")]
    public async Task Font_data_that_layout_cannot_decode_never_reports_loaded()
    {
        var html = """
            <!doctype html><html><body>
            <p id='out'>?</p>
            <script>
                var url = new FontFace('Url', 'url(bad.ttf)');
                var url2 = url.load().catch(e => e.name + ':' + url.status);
                var bin = fetch('bad.ttf').then(r => r.arrayBuffer()).then(b => {
                    var face = new FontFace('Bin', b);
                    return face.loaded.catch(e => e.name + ':' + face.status);
                });
                Promise.all([url2, bin]).then(r => { document.getElementById('out').textContent = 'results ' + r.join(' '); });
            </script>
            </body></html>
            """;

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain("results NetworkError:error SyntaxError:error");
    }

    [SpecFact]
    [Spec("css-font-loading-3", "https://drafts.csswg.org/css-font-loading/#font-face-css-connection", "2.3")]
    public async Task Rules_added_by_script_load_when_their_text_is_laid_out()
    {
        var html = """
            <!doctype html><html><body style='margin:0'>
            <p id='out'>?</p>
            <span id='a' style='display:inline-block; font: 40px StyleRule, sans-serif'>iiiiiiiiii</span>
            <span id='b' style='display:inline-block; font: 40px Inserted, sans-serif'>iiiiiiiiii</span>
            <span id='c' style='display:inline-block; font: 40px Adopted, sans-serif'>iiiiiiiiii</span>
            <style>p { color: black }</style>
            <script>
                var width = id => Math.round(document.getElementById(id).getBoundingClientRect().width);
                var before = width('a');
                var style = document.createElement('style');
                style.textContent = "@font-face { font-family: StyleRule; src: url(mono.ttf) } @font-face { font-family: Unused; src: url(mono.ttf) }";
                document.head.appendChild(style);
                document.styleSheets[0].insertRule("@media all { @font-face { font-family: Inserted; src: url(mono.ttf) } }", 0);
                var adopted = new CSSStyleSheet();
                adopted.replaceSync("@layer fonts { @font-face { font-family: Adopted; src: url(mono.ttf) } }");
                document.adoptedStyleSheets = [adopted];
                var faces = [...document.fonts];
                var initial = faces.map(f => f.family + '=' + f.status).join(',');
                document.fonts.onloading = () => {
                    document.fonts.ready.then(() => {
                        document.getElementById('out').textContent = 'late ' + initial + ' | '
                            + faces.map(f => f.family + '=' + f.status).join(',') + ' | '
                            + [width('a') > before + 50, width('b') > before + 50, width('c') > before + 50].join(',');
                    });
                };
            </script>
            </body></html>
            """;

        var outcome = await RenderHtmlAsync(html);

        outcome.DisplayText.Should().Contain(
            "late Inserted=unloaded,StyleRule=unloaded,Unused=unloaded,Adopted=unloaded"
            + " | Inserted=loaded,StyleRule=loaded,Unused=unloaded,Adopted=loaded | true,true,true");
    }

    [SpecFact]
    [Spec("css-font-loading-3", "https://drafts.csswg.org/css-font-loading/#font-face-set-ready")]
    public async Task Ready_waits_for_the_font_of_newly_inserted_text()
    {
        var html = """
            <style>
              @font-face { font-family: Inserted; src: url(mono.ttf) }
              @font-face { font-family: Unused; src: url(unused.ttf) }
            </style>
            <body><p id="out">waiting</p><span id="fallback" style="display:inline-block;font:40px sans-serif">iiiiiiiiii</span>
            <script>
              var previous = document.fonts.ready;
              var text = document.createElement('span');
              text.style.cssText = 'display:inline-block;font:40px Inserted, sans-serif';
              text.textContent = 'iiiiiiiiii';
              document.body.appendChild(text);
              var pending = document.fonts.ready;
              pending.then(set => {
                var wider = text.offsetWidth > document.getElementById('fallback').offsetWidth + 50;
                document.getElementById('out').textContent = [
                  previous !== pending, pending === set.ready, set.check('40px Inserted'), wider
                ].join(',');
              });
            </script></body>
            """;

        var (outcome, requested) = await RenderHtmlWithRequestsAsync(html);

        outcome.DisplayText.Should().Contain("true,true,true,true");
        requested.Should().NotContain("/unused.ttf");
    }

    /// <summary>
    /// After load, script adds an <c>@font-face</c> rule and text in its
    /// family. The live page fetches the face once layout asks for it,
    /// settles its <c>FontFace</c>, and lays the text out with it.
    /// </summary>
    [SpecFact]
    [Spec("css-font-loading-3", "https://drafts.csswg.org/css-font-loading/#font-face-css-connection", "2.3")]
    public async Task A_live_page_loads_a_face_first_needed_after_load()
    {
        using var server = await ImageRouteServer.StartAsync();
        var mono = BundledFontBytes("GeistMono-Variable.ttf");
        server.Raw("/mono.ttf", () => ImageRouteServer.Response(200, "font/ttf", mono));
        server.Hold("/mono.ttf");
        server.Page("/page", """
            <body style='margin:0'>
            <p id=out>waiting</p>
            <span id=probe style='display:inline-block; font: 40px Late, sans-serif'>iiiiiiiiii</span>
            <script>
              var probe = document.getElementById('probe');
              var width = () => Math.round(probe.getBoundingClientRect().width);
              var before = width();
              document.addEventListener('click', function () {
                var style = document.createElement('style');
                style.textContent = '@font-face { font-family: Late; src: url(/mono.ttf) }';
                document.head.appendChild(style);
                document.fonts.onloadingdone = function () {
                  var face = [...document.fonts][0];
                  document.getElementById('out').textContent = 'done ' + face.status + ' ' + (width() > before + 50);
                };
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(400, 200), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        await session.AdvanceAsync();
        server.Release("/mono.ttf");

        (await AdvanceUntilDoneAsync(session)).Should().Be("done loaded true");
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#font-face-loading", "4.8")]
    public async Task A_class_change_on_a_live_page_loads_the_weight_it_selects()
    {
        using var server = await ImageRouteServer.StartAsync();
        var mono = BundledFontBytes("GeistMono-Variable.ttf");
        server.Raw("/mono.ttf?w=400", () => ImageRouteServer.Response(200, "font/ttf", mono));
        server.Raw("/mono.ttf?w=700", () => ImageRouteServer.Response(200, "font/ttf", mono));
        server.Hold("/mono.ttf?w=700");
        server.Page("/page", """
            <style>
              @font-face { font-family: Probe; font-weight: 400; src: url(/mono.ttf?w=400) }
              @font-face { font-family: Probe; font-weight: 700; src: url(/mono.ttf?w=700) }
              .heavy { font-weight: 700 }
            </style>
            <body style='font-family: Probe'>
            <p id=out>waiting</p><p id=text>text</p>
            <script>
              var statuses = () => [...document.fonts].map(f => f.weight + ':' + f.status).join(' ');
              document.addEventListener('click', function () {
                document.getElementById('out').textContent = 'before ' + statuses();
                document.getElementById('text').className = 'heavy';
                document.fonts.onloadingdone = function () {
                  document.getElementById('out').textContent = 'done ' + statuses();
                };
              });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(400, 200), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        await session.ClickAsync("#out");
        (await session.QueryAsync("#out")).Single().Text.Should().Be("before 400:loaded 700:unloaded");
        server.Release("/mono.ttf?w=700");
        await session.AdvanceAsync();

        (await AdvanceUntilDoneAsync(session)).Should().Be("done 400:loaded 700:loaded");
    }

    [SpecFact]
    [Spec("css-fonts-4", "https://drafts.csswg.org/css-fonts-4/#font-face-loading", "4.8")]
    public async Task A_page_without_script_loads_the_weight_hover_selects()
    {
        using var server = await ImageRouteServer.StartAsync();
        var mono = BundledFontBytes("GeistMono-Variable.ttf");
        server.Raw("/regular.ttf", () => ImageRouteServer.Response(200, "font/ttf", mono));
        server.Raw("/bold.ttf", () => ImageRouteServer.Response(200, "font/ttf", mono));
        server.Page("/page", """
            <style>
              @font-face { font-family: Probe; font-weight: 400; src: url(/regular.ttf) }
              @font-face { font-family: Probe; font-weight: 700; src: url(/bold.ttf) }
              body { margin: 0; font: 40px Probe }
              #t:hover { font-weight: 700 }
            </style>
            <div id=t>iiii</div>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(400, 200), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        server.Hits("/bold.ttf").Should().Be(0);

        await session.MoveAsync(10, 20);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        for (var step = 0; step < 20 && server.Hits("/bold.ttf") == 0; step++)
        {
            await session.AdvanceAsync(ct: deadline.Token);
            await session.WaitForResourceFetchesAsync(deadline.Token);
        }

        server.Hits("/bold.ttf").Should().Be(1);
        await session.AdvanceAsync(ct: deadline.Token);
        (await session.BitmapOutput.NeedsRenderAsync(deadline.Token)).Should().BeTrue("the arrived face changes the text's layout");
    }

    [TestMethod]
    public async Task Removing_a_font_rule_while_its_bytes_load_leaves_the_face_unloaded()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/data", () => ImageRouteServer.Response(200, "text/plain", "ok"u8.ToArray()));
        server.Hold("/data");
        server.Hold("/face.ttf");
        server.Page("/page", """
            <style id=sheet>@font-face { font-family: Late; src: url(/face.ttf) }</style>
            <p id=out>waiting</p><span id=text></span>
            <script>
              addEventListener('load', () => {
                var text = document.getElementById('text');
                text.style.fontFamily = 'Late';
                text.textContent = 'needed';
                text.getBoundingClientRect();
                var face = [...document.fonts][0];
                fetch('/data').then(() => {
                  document.getElementById('sheet').remove();
                  document.getElementById('out').textContent = face.status + ':' + document.fonts.size;
                });
              });
            </script>
            """);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var load = new StarlingEngine().LayoutPageAsync(server.Origin + "/page", DefaultOptions, stop.Token);
        try
        {
            await Task.WhenAll(server.Requested("/data"), server.Requested("/face.ttf")).WaitAsync(stop.Token);
            server.Release("/data");
            var result = await load;
            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            using var page = result.Value;
            page.Document.GetElementById("out")!.TextContent.Should().Be("unloaded:0");
            await server.Aborted("/face.ttf").WaitAsync(stop.Token);
            server.Hits("/face.ttf").Should().Be(1);
        }
        finally
        {
            stop.Cancel();
            server.Release("/data");
            server.Release("/face.ttf");
            await ((Task)load).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [SpecFact]
    [Spec("css-inline-3", "https://drafts.csswg.org/css-inline-3/#inline-height")]
    public async Task Explicit_line_height_places_the_baseline_independently_of_the_font_line_gap()
    {
        // At 20px, Geist Mono has a 20px ascent and a 6px descent.
        // A 50-unit line gap adds 1px to its normal line height.
        var font = BundledFontBytes("GeistMono-Variable.ttf");
        BinaryPrimitives.WriteInt16BigEndian(FontTable(font, "hhea"u8)[8..], 50);
        BinaryPrimitives.WriteInt16BigEndian(FontTable(font, "OS/2"u8)[72..], 50);
        File.WriteAllBytes(Path.Combine(_directory, "gap.ttf"), font);
        var result = await RenderHtmlAsync("""
            <style>
              @font-face { font-family: Probe; src: url(gap.ttf) }
              .line { font: 20px/24px Probe }
              i { display: inline-block; width: 0; height: 0 }
            </style>
            <div class="line" id="line"><i id="marker"></i>Text</div><p id="out"></p>
            <script>
              document.fonts.ready.then(() => {
                document.getElementById('out').textContent = 'baseline=' +
                  (document.getElementById('marker').getBoundingClientRect().top - document.getElementById('line').getBoundingClientRect().top) +
                  ',loaded=' + document.fonts.check('20px Probe');
              });
            </script>
            """);
        result.DisplayText.Should().Contain("baseline=19,loaded=true");
    }

    private static async Task<string> AdvanceUntilDoneAsync(PageSession session)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var text = "";
        for (var step = 0; step < 20 && !text.StartsWith("done", StringComparison.Ordinal); step++)
        {
            await session.WaitForResourceFetchesAsync(deadline.Token);
            await session.AdvanceAsync(ct: deadline.Token);
            text = (await session.QueryAsync("#out")).Single().Text;
        }

        return text;
    }

    private static Span<byte> FontTable(byte[] font, ReadOnlySpan<byte> tag)
    {
        var tables = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        for (var i = 0; i < tables; i++)
        {
            var record = font.AsSpan(12 + (16 * i), 16);
            if (record[..4].SequenceEqual(tag))
            {
                var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
                var length = (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..]);
                return font.AsSpan(offset, length);
            }
        }

        throw new InvalidDataException("Missing font table.");
    }

    private async Task<RenderOutcome> RenderHtmlAsync(string html) => (await RenderHtmlWithRequestsAsync(html)).Outcome;

    private async Task<(RenderOutcome Outcome, IReadOnlyCollection<string> Requested)> RenderHtmlWithRequestsAsync(string html)
    {
        var page = Path.Combine(_directory, "page.html");
        var png = Path.Combine(_directory, "page.png");
        await File.WriteAllTextAsync(page, html, CancellationToken.None);
        // Script reads the fonts, which a file: page may not, so the directory is served over HTTP.
        using var server = await SnapshotHttpServer.StartAsync(_directory);
        var result = await new StarlingEngine().RenderAsync($"http://127.0.0.1:{server.Port}/page.html", DefaultOptions, png, CancellationToken.None);
        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        return (result.Value, [.. server.RequestedPaths]);
    }

    private static byte[] BundledFontBytes(string suffix)
    {
        var assembly = typeof(FontFaceRegistry).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .First(name => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
