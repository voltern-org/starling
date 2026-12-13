// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A script-drawn canvas bitmap is the canvas element's replaced
/// content in a rendered frame.</summary>
[TestClass]
public sealed class CanvasFrameTests
{
    private const string Canvas = "https://html.spec.whatwg.org/multipage/canvas.html#the-canvas-element";

    private static string Pixel(RenderedBitmap frame, int x, int y)
    {
        var i = (y * frame.Width + x) * 4;
        return $"{frame.Rgba[i]},{frame.Rgba[i + 1]},{frame.Rgba[i + 2]},{frame.Rgba[i + 3]}";
    }

    [SpecFact]
    [Spec("html", Canvas, "4.12.5")]
    public async Task Script_drawn_fill_appears_in_the_frame_and_redraws_invalidate_it()
    {
        using var files = new Pages();
        var url = files.Write("canvas.html", """
            <style>body{margin:0;background:rgb(255,255,255)}canvas{display:block}</style>
            <canvas id=c width=40 height=30></canvas>
            <script>
              var ctx = document.getElementById('c').getContext('2d');
              ctx.fillStyle = 'rgb(255,0,0)';
              ctx.fillRect(10, 5, 20, 10);
              document.addEventListener('click', function(){
                setTimeout(function(){ ctx.fillStyle = 'rgb(0,0,255)'; ctx.fillRect(10, 5, 20, 10); }, 100);
              });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        using (var frame = await session.ExportFrameAsync(CancellationToken.None))
        {
            Pixel(frame, 15, 10).Should().Be("255,0,0,255");
            Pixel(frame, 5, 10).Should().Be("255,255,255,255", "the bitmap is transparent outside the fill");
            Pixel(frame, 60, 10).Should().Be("255,255,255,255", "the canvas is 40px wide");
        }

        await session.ClickAsync(15, 10);
        await session.AdvanceAsync(clock, 150);

        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("the bitmap changed without a layout change");
        using var redrawn = await session.ExportFrameAsync(CancellationToken.None);
        Pixel(redrawn, 15, 10).Should().Be("0,0,255,255");
    }

    private const string RedFill = """
        <style>body{margin:0;background:rgb(255,255,255)}canvas{display:block}</style>
        <canvas id=c width=40 height=30></canvas>
        <script>
          var ctx = document.getElementById('c').getContext('2d');
          ctx.fillStyle = 'rgb(255,0,0)';
          ctx.fillRect(10, 5, 20, 10);
        </script>
        """;

    private static string Pixel(DecodedImage image, int x, int y)
    {
        var rgba = image.Pixels.Span;
        var i = (y * image.Width + x) * 4;
        return $"{rgba[i]},{rgba[i + 1]},{rgba[i + 2]},{rgba[i + 3]}";
    }

    [SpecFact]
    [Spec("html", Canvas, "4.12.5")]
    public async Task A_one_shot_layout_paints_the_bitmap_its_scripts_drew()
    {
        using var files = new Pages();
        var url = files.Write("canvas.html", RedFill);
        var engine = new StarlingEngine();
        var result = await engine.LayoutPageAsync(url, new RenderOptions(new ViewportSize(80, 60), 16), CancellationToken.None);
        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");

        using var page = result.Value;
        using var frame = engine.RenderFrame(page, nowMs: 0);
        Pixel(frame, 15, 10).Should().Be("255,0,0,255");
        Pixel(frame, 5, 10).Should().Be("255,255,255,255", "the bitmap is transparent outside the fill");
    }

    [SpecFact]
    [Spec("html", Canvas, "4.12.5")]
    public async Task A_one_shot_render_writes_the_bitmap_its_scripts_drew()
    {
        using var files = new Pages();
        var url = files.Write("canvas.html", RedFill);
        var output = Path.Combine(files.Directory, "canvas.png");
        var result = await new StarlingEngine().RenderAsync(url, new RenderOptions(new ViewportSize(80, 60), 16), output, CancellationToken.None);
        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");

        var image = ImageFetcher.Decode(File.ReadAllBytes(output), budget: null).PixelsAtConcreteSize(80, 60);
        Pixel(image, 15, 10).Should().Be("255,0,0,255");
        Pixel(image, 5, 10).Should().Be("255,255,255,255", "the bitmap is transparent outside the fill");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/canvas.html#dom-context-2d-fillstyle", "4.12.5.1.18")]
    public async Task Style_values_resolve_against_the_canvas_element_computed_style()
    {
        using var files = new Pages();
        var url = files.Write("styles.html", """
            <style>html{font-size:12px}body{margin:0;color:rgb(0,128,0);font-size:20px}#r{direction:rtl}canvas{display:block}</style>
            <canvas id=c width=200 height=40></canvas><div id=r><canvas id=d width=200 height=40></canvas></div><p id=out></p>
            <script>
              var ctx = document.getElementById('c').getContext('2d');
              var detached = document.createElement('canvas').getContext('2d');
              var out = [];
              ctx.fillStyle = 'currentcolor'; ctx.strokeStyle = 'currentColor'; ctx.shadowColor = 'currentcolor';
              detached.fillStyle = 'currentcolor';
              out.push(ctx.fillStyle, ctx.strokeStyle, ctx.shadowColor, detached.fillStyle);
              ctx.font = '2em serif'; out.push(ctx.font);
              ctx.font = '150% serif'; out.push(ctx.font);
              ctx.font = '1rem serif'; out.push(ctx.font);
              detached.font = '2em serif'; out.push(detached.font);
              function inkLeftOf(context) {
                context.font = '20px sans-serif'; context.fillStyle = 'black';
                context.fillText('WWW', 100, 30);
                var d = context.getImageData(0, 0, 200, 40).data, left = 0, right = 0;
                for (var y = 0; y < 40; y++) for (var x = 0; x < 200; x++) {
                  if (d[(y * 200 + x) * 4 + 3] > 0) { if (x < 100) left++; else right++; }
                }
                return left > right;
              }
              var rtl = document.getElementById('d').getContext('2d');
              out.push(inkLeftOf(ctx), rtl.direction, inkLeftOf(rtl));
              document.getElementById('out').textContent = out.join('|');
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(240, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.QueryAsync("#out")).Single().Text.Should()
            .Be("#008000|#008000|#008000|#000000|40px serif|30px serif|12px serif|20px serif|false|inherit|true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/canvas.html#check-the-usability-of-the-image-argument", "4.12.5.1.15")]
    public async Task Failed_images_throw_and_same_origin_blob_images_draw_untainted()
    {
        const string RedPixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==";
        using var files = new Pages();
        files.Write("images.html", $$"""
            <div style="height:50px"></div><img id=bad src="missing.png"><img id=good src="data:image/png;base64,{{RedPixel}}">
            <p id=out></p>
            <script>
              var bytes = Uint8Array.from(atob('{{RedPixel}}'), function (ch) { return ch.charCodeAt(0); });
              var blobImage = new Image();
              blobImage.src = URL.createObjectURL(new Blob([bytes], { type: 'image/png' }));
              document.body.appendChild(blobImage);
              function name(f) { try { f(); return 'none'; } catch (e) { return e.name; } }
              document.addEventListener('click', function () {
                var out = [];
                var ctx = document.createElement('canvas').getContext('2d');
                out.push(name(function () { ctx.drawImage(document.getElementById('bad'), 0, 0); }));
                ctx.drawImage(document.getElementById('good'), 0, 0);
                out.push(ctx.getImageData(0, 0, 1, 1).data[0]);
                var b = document.createElement('canvas').getContext('2d');
                b.drawImage(blobImage, 0, 0);
                out.push(name(function () { out.push(b.getImageData(0, 0, 1, 1).data[0]); }));
                document.getElementById('out').textContent = out.join('|');
              });
            </script>
            """);
        using var server = await SnapshotHttpServer.StartAsync(files.Directory);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(120, 120), 16));
        (await session.NavigateLoadedAsync($"http://127.0.0.1:{server.Port}/images.html")).IsOk.Should().BeTrue();
        await session.ClickAsync(20, 20);

        (await session.QueryAsync("#out")).Single().Text.Should().Be("InvalidStateError|255|255|none");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-canvas-frames-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><head></head><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
