// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// An inline <c>&lt;svg&gt;</c>, drawn from the DOM, and the same markup as
/// an <c>&lt;img&gt;</c>, drawn by the image decoder, paint the same pixels.
/// </summary>
[TestClass]
[Spec("svg2", "https://www.w3.org/TR/SVG2/render.html")]
public sealed class InlineSvgParityTests
{
    private const int Size = 100;

    // Presentation attributes and inline style only, which both front ends read the same way.
    [SpecFact]
    [DataRow("""<rect x="10" y="10" width="80" height="60" rx="8" fill="#3a6" stroke="#123" stroke-width="4"/>""")]
    [DataRow("""<circle cx="50" cy="50" r="30" fill="none" stroke="rgb(200,40,40)" stroke-width="6" stroke-dasharray="12 6" stroke-dashoffset="3"/>""")]
    [DataRow("""<g transform="rotate(20 50 50)" opacity="0.6"><path d="M20 20 L80 20 L50 80 Z" fill="#e33" fill-rule="evenodd"/></g>""")]
    [DataRow("""<defs><linearGradient id="g"><stop offset="0" stop-color="#00f"/><stop offset="1" stop-color="#f0f"/></linearGradient></defs><rect width="100" height="100" fill="url(#g)"/>""")]
    [DataRow("""<defs><clipPath id="c" clipPathUnits="objectBoundingBox"><circle cx=".5" cy=".5" r=".5"/></clipPath></defs><rect x="10" y="10" width="80" height="80" fill="#36c" clip-path="url(#c)"/>""")]
    [DataRow("""<defs><rect id="r" width="30" height="30"/></defs><use href="#r" x="10" y="10" fill="#c63"/><use href="#r" x="60" y="60" style="fill:#3c6"/>""")]
    [DataRow("""<polyline points="10,90 30,20 50,70 70,10 90,90" fill="none" stroke="#333" stroke-width="5" stroke-linejoin="round" stroke-linecap="round"/>""")]
    [DataRow("""<g transform="scale(4)"><rect x="5" y="5" width="15" height="15" fill="none" stroke="#c00" stroke-width="2" vector-effect="non-scaling-stroke"/></g>""")]
    [DataRow("""<clipPath id="t"><text x="5" y="75" font-size="70">Hi</text></clipPath><rect width="100" height="100" fill="#06c" clip-path="url(#t)"/>""")]
    public async Task Inline_svg_and_the_same_svg_as_an_image_paint_alike(string content)
    {
        var markup = $"""<svg xmlns="http://www.w3.org/2000/svg" width="{Size}" height="{Size}">{content}</svg>""";
        using var files = new Pages();
        File.WriteAllText(Path.Combine(files.Directory, "image.svg"), markup);

        using var inline = await RenderAsync(files, "inline.html", markup);
        using var image = await RenderAsync(files, "image.html", """<img src="image.svg">""");

        var worst = 0;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var a = inline.GetPixel(x, y);
                var b = image.GetPixel(x, y);
                worst = Math.Max(worst, Math.Max(Math.Max(Math.Abs(a.Item1 - b.Item1), Math.Abs(a.Item2 - b.Item2)),
                    Math.Max(Math.Abs(a.Item3 - b.Item3), Math.Abs(a.Item4 - b.Item4))));
            }
        }

        worst.Should().BeLessThanOrEqualTo(2);
    }

    private static async Task<Starling.Common.Image.RenderedBitmap> RenderAsync(Pages files, string name, string body)
    {
        var url = files.Write(name, "<style>body{margin:0;background:#fff}svg,img{display:block}</style>" + body);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(Size, Size), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        return await session.ExportFrameAsync(CancellationToken.None);
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-svg-parity-" + Guid.NewGuid());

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
