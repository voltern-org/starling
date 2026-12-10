using AwesomeAssertions;
using Starling.Html;
using Starling.Spec;
namespace Starling.Engine.Tests;

[TestClass]
public class EngineRenderTests
{
    [TestMethod]
    public async Task Render_writes_a_non_empty_png_for_hello_html()
    {
        var fixture = Path.Combine(Path.GetTempPath(), $"starling-{Guid.NewGuid():N}.html");
        var output = Path.Combine(Path.GetTempPath(), $"starling-{Guid.NewGuid():N}.png");

        try
        {
            File.WriteAllText(fixture, "<!doctype html><body><p>Hello, world.</p></body>");
            var engine = new StarlingEngine();
            var result = await engine.RenderAsync(
                "file://" + fixture.Replace('\\', '/'),
                new RenderOptions(new ViewportSize(400, 200), 28f),
                output);

            result.IsOk.Should().BeTrue($"Render should succeed; got: {(result.IsErr ? result.Error.Message : "")}");
            File.Exists(output).Should().BeTrue();
            new FileInfo(output).Length.Should().BeGreaterThan(100, "PNG header alone is ~50 bytes; real output is larger");
            result.Value.DisplayText.Should().Be("Hello, world.");
        }
        finally
        {
            if (File.Exists(fixture))
            {
                File.Delete(fixture);
            }

            if (File.Exists(output))
            {
                File.Delete(output);
            }
        }
    }

    [TestMethod]
    public async Task Render_and_capture_of_an_overflowing_page_paint_no_scrollbars()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"starling-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var fixture = Path.Combine(dir, "page.html");
        var rendered = Path.Combine(dir, "render.png");
        var captured = Path.Combine(dir, "capture.png");

        try
        {
            File.WriteAllText(fixture, """
                <!doctype html><body style="margin:0;height:400px">
                <div style="overflow:auto;width:60px;height:60px"><div style="height:300px"></div></div></body>
                """);
            var url = new Uri(fixture).AbsoluteUri;
            var options = new RenderOptions(new ViewportSize(100, 80), 16f);
            var engine = new StarlingEngine();

            var result = await engine.RenderAsync(url, options, rendered);
            var laid = await engine.LayoutPageAsync(url, options, CancellationToken.None);
            laid.IsOk.Should().BeTrue(laid.IsErr ? laid.Error.Message : "");
            using (var page = laid.Value)
            {
                engine.CaptureToPng(page, captured, fullPage: false);
            }

            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            foreach (var path in new[] { rendered, captured })
            {
                using var image = PngComparison.Load(path);
                PngComparison.CountExact(image, (255, 255, 255, 255)).Should().Be(image.Width * image.Height, path);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public async Task Render_fetches_and_paints_local_image_via_file_url()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"starling-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var imagePath = Path.Combine(dir, "swatch.png");
        var fixture = Path.Combine(dir, "page.html");
        var output = Path.Combine(dir, "out.png");

        try
        {
            PngComparison.WriteSolid(imagePath, 30, 20, (0, 128, 0, 255));
            File.WriteAllText(fixture,
                "<!doctype html><body><p>before<img src=\"swatch.png\">after</p></body>");

            var engine = new StarlingEngine();
            var result = await engine.RenderAsync(
                "file://" + fixture.Replace('\\', '/'),
                new RenderOptions(new ViewportSize(320, 180), 16f),
                output);

            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            using var rendered = PngComparison.Load(output);
            PngComparison.CountExact(rendered, (0, 128, 0, 255)).Should().BeGreaterThanOrEqualTo(
                300, "the 30x20 green PNG (600 px) should land in the output");
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    /// <summary>
    /// A url() in a style attribute loads like one in a stylesheet, relative
    /// to the document, including a style attribute that script sets.
    /// </summary>
    [TestMethod]
    [Spec("css-style-attr", "https://www.w3.org/TR/css-style-attr/#interpret", section: "4")]
    [Spec("css-masking-1", "https://www.w3.org/TR/css-masking-1/#the-mask-image", section: "7.5.1")]
    [DataRow("<div style=\"width:30px;height:20px;background-image:url('img/swatch.png')\"></div>", true)]
    [DataRow("<div style=\"width:30px;height:20px;background:url(img/swatch.png) no-repeat\"></div>", true)]
    [DataRow("<div id=t style=\"width:30px;height:20px\"></div><script>document.getElementById('t').style.backgroundImage = 'url(img/swatch.png)';</script>", true)]
    [DataRow("<div style=\"width:30px;height:20px;background:#008000;mask-image:url('img/clear.png')\"></div>", false)]
    [DataRow("<div style=\"width:30px;height:20px;background:#008000;-webkit-mask:url(img/clear.png) 0 0 / contain no-repeat\"></div>", false)]
    public async Task Render_loads_url_images_from_style_attributes(string body, bool expectGreen)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"starling-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, "img"));
        var fixture = Path.Combine(dir, "page.html");
        var output = Path.Combine(dir, "out.png");

        try
        {
            PngComparison.WriteSolid(Path.Combine(dir, "img", "swatch.png"), 30, 20, (0, 128, 0, 255));
            PngComparison.WriteSolid(Path.Combine(dir, "img", "clear.png"), 30, 20, (0, 0, 0, 0));
            File.WriteAllText(fixture, $"<!doctype html><body style=\"margin:0\">{body}</body>");

            var engine = new StarlingEngine();
            var result = await engine.RenderAsync(
                "file://" + fixture.Replace('\\', '/'),
                new RenderOptions(new ViewportSize(120, 80), 16f),
                output);

            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            using var rendered = PngComparison.Load(output);
            var green = PngComparison.CountExact(rendered, (0, 128, 0, 255));
            if (expectGreen)
            {
                green.Should().Be(600, "the 30x20 background image fills the element");
            }
            else
            {
                green.Should().Be(0, "the transparent mask image hides the whole element");
            }
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/media.html#attr-video-poster", section: "4.8.9")]
    public async Task Render_fetches_and_paints_video_poster_via_file_url()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"starling-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var fixture = Path.Combine(dir, "page.html");
        var output = Path.Combine(dir, "out.png");

        try
        {
            PngComparison.WriteSolid(Path.Combine(dir, "poster.png"), 30, 20, (0, 128, 0, 255));
            File.WriteAllText(fixture,
                "<!doctype html><body><video poster=\"poster.png\" src=\"clip.mp4\"></video></body>");

            var engine = new StarlingEngine();
            var result = await engine.RenderAsync(
                "file://" + fixture.Replace('\\', '/'),
                new RenderOptions(new ViewportSize(320, 180), 16f),
                output);

            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            using var rendered = PngComparison.Load(output);
            PngComparison.CountExact(rendered, (0, 128, 0, 255)).Should().Be(
                600, "the 30x20 poster is the video's natural size and paints unscaled");
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task Render_returns_err_for_missing_file()
    {
        var engine = new StarlingEngine();
        var result = await engine.RenderAsync(
            "file:///definitely-not-there.html",
            RenderOptions.Default,
            Path.Combine(Path.GetTempPath(), "unused.png"));

        result.IsErr.Should().BeTrue();
        result.Error.Message.Should().Contain("File not found");
    }

    [TestMethod]
    public async Task Render_uses_document_style_layout_and_paint_pipeline()
    {
        var fixture = Path.Combine(Path.GetTempPath(), $"starling-{Guid.NewGuid():N}.html");
        var output = Path.Combine(Path.GetTempPath(), $"starling-{Guid.NewGuid():N}.png");

        try
        {
            File.WriteAllText(fixture, """
                <!doctype html>
                <html>
                  <head>
                    <style>
                      .hero { background-color: #008000; width: 120px; height: 40px; }
                    </style>
                  </head>
                  <body><div class="hero">Styled box</div></body>
                </html>
                """);

            var engine = new StarlingEngine();
            var result = await engine.RenderAsync(
                "file://" + fixture.Replace('\\', '/'),
                new RenderOptions(new ViewportSize(240, 140), 16f),
                output);

            result.IsOk.Should().BeTrue($"Render should succeed; got: {(result.IsErr ? result.Error.Message : "")}");
            using var image = PngComparison.Load(output);
            PngComparison.CountExact(image, (0, 128, 0, 255)).Should().BeGreaterThan(1_000);
            result.Value.DisplayText.Should().Be("Styled box");
        }
        finally
        {
            if (File.Exists(fixture))
            {
                File.Delete(fixture);
            }

            if (File.Exists(output))
            {
                File.Delete(output);
            }
        }
    }

    [TestMethod]
    public void ExtractDisplayText_collapses_whitespace()
    {
        var doc = HtmlParser.Parse("<body>  Hello,   world. \n\t Next line. </body>");
        StarlingEngine.ExtractDisplayText(doc).Should().Be("Hello, world. Next line.");
    }
}
