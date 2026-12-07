// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
namespace Starling.Engine.Tests;

/// <summary>
/// A parser-inserted <c>&lt;iframe src&gt;</c> draws its same-origin child
/// document inside the frame box, on both the PNG and the interactive path.
/// </summary>
[TestClass]
public class EngineIFrameRenderTests
{
    private const string ParentHtml =
        "<!doctype html><body style=\"margin:0\"><iframe src=\"child.html\" width=\"400\" height=\"200\" style=\"border:0\"></iframe></body>";
    private const string ChildHtml =
        "<!doctype html><body style=\"background:#fde68a\"><h2>Child frame</h2></body>";

    [TestMethod]
    public async Task Render_paints_static_iframe_child_document_inside_the_frame_box()
    {
        var dir = CreateFixture();
        var output = Path.Combine(dir, "out.png");
        try
        {
            var engine = new StarlingEngine();
            var result = await engine.RenderAsync(
                FileUrl(Path.Combine(dir, "iframe.html")),
                new RenderOptions(new ViewportSize(600, 400), 16f),
                output);

            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            using var image = PngComparison.Load(output);
            AssertChildFillsFrame(image.GetPixel);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public async Task LayoutPage_paints_static_iframe_child_document_inside_the_frame_box()
    {
        var dir = CreateFixture();
        try
        {
            var engine = new StarlingEngine();
            var result = await engine.LayoutPageAsync(
                FileUrl(Path.Combine(dir, "iframe.html")),
                new RenderOptions(new ViewportSize(600, 400), FontSize: 16f),
                CancellationToken.None);

            result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
            using var page = result.Value;
            using var bitmap = engine.RenderFrame(page, 0);
            AssertChildFillsFrame(bitmap.GetPixel);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssertChildFillsFrame(Func<int, int, (byte R, byte G, byte B, byte A)> pixel)
    {
        (byte R, byte G, byte B, byte A) childBackground = (0xfd, 0xe6, 0x8a, 255);
        // The frame box spans x 0..400, y 0..200 (body margin 0, no border).
        pixel(390, 190).Should().Be(childBackground, "the child body background fills the frame viewport");
        pixel(5, 195).Should().Be(childBackground);
        pixel(500, 100).Should().NotBe(childBackground, "the child stays inside the frame box");
        pixel(200, 300).Should().NotBe(childBackground, "the child stays inside the frame box");

        var hasHeadingInk = false;
        for (var y = 0; y < 80 && !hasHeadingInk; y++)
        {
            for (var x = 0; x < 200; x++)
            {
                var p = pixel(x, y);
                if (p.R < 100 && p.G < 100 && p.B < 100)
                {
                    hasHeadingInk = true;
                    break;
                }
            }
        }

        hasHeadingInk.Should().BeTrue("the child heading paints inside the frame");
    }

    private static string CreateFixture()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"starling-iframe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "iframe.html"), ParentHtml);
        File.WriteAllText(Path.Combine(dir, "child.html"), ChildHtml);
        return dir;
    }

    private static string FileUrl(string path) => "file://" + path.Replace('\\', '/');
}
