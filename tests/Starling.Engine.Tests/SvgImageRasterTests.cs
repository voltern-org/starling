// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// An SVG image is a vector image: each use draws it at its used size in
/// device pixels, so an edge inside it stays sharp at any size and scale.
/// Every image here is red on its left half and transparent on its right,
/// over a white page.
/// </summary>
[TestClass]
public sealed class SvgImageRasterTests
{
    private const string NaturalSizes = "https://www.w3.org/TR/css-images-3/#natural-dimensions";
    private const string DefaultSizing = "https://www.w3.org/TR/css-images-3/#default-sizing";
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);
    private static readonly (byte, byte, byte, byte) White = (255, 255, 255, 255);

    private const string HalfSized = """<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"><rect width="5" height="10" fill="red"/></svg>""";
    private const string HalfViewBox = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10"><rect width="5" height="10" fill="red"/></svg>""";

    private static async Task<PageSession> OpenAsync(ImageRouteServer server, string body, float scale)
    {
        server.Raw("/sized.svg", () => ImageRouteServer.Response(200, "image/svg+xml", System.Text.Encoding.UTF8.GetBytes(HalfSized)));
        server.Raw("/viewbox.svg", () => ImageRouteServer.Response(200, "image/svg+xml", System.Text.Encoding.UTF8.GetBytes(HalfViewBox)));
        server.Page("/page", "<style>body { margin: 0 } img, svg, canvas { display: block }</style>" + body);
        var session = new PageSession(new RenderOptions(new ViewportSize(300, 300), 16) { DeviceScaleFactor = scale });
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        return session;
    }

    private static async Task ShouldHaveASharpEdgeAsync(PageSession session, int edge, int y, (byte, byte, byte, byte) left)
    {
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(edge - 1, y).Should().Be(left, "the pixel left of the edge is fully inside the shape");
        frame.GetPixel(edge, y).Should().Be(White, "the pixel right of the edge is fully outside the shape");
    }

    [SpecFact]
    [Spec("css-images-3", NaturalSizes, "5.1")]
    public async Task An_img_draws_its_svg_at_the_device_scale()
    {
        using var server = await ImageRouteServer.StartAsync();
        await using var session = await OpenAsync(server, "<img src=/sized.svg>", scale: 2);

        await ShouldHaveASharpEdgeAsync(session, edge: 10, y: 10, Red);
    }

    [SpecFact]
    [Spec("css-images-3", DefaultSizing, "5.2")]
    public async Task An_img_draws_a_viewbox_svg_at_its_css_size()
    {
        using var server = await ImageRouteServer.StartAsync();
        await using var session = await OpenAsync(server, "<img src=/viewbox.svg style='width: 100px; height: 100px'>", scale: 1);

        await ShouldHaveASharpEdgeAsync(session, edge: 50, y: 50, Red);
    }

    [SpecFact]
    [Spec("css-images-3", DefaultSizing, "5.2")]
    public async Task A_viewbox_svg_img_without_a_css_size_fills_its_container_width()
    {
        // CSS 2.1 §10.3.2: a replaced element with a ratio and no natural
        // width takes the containing block's width when both sizes are auto.
        using var server = await ImageRouteServer.StartAsync();
        await using var session = await OpenAsync(server, "<div style='width: 200px'><img src=/viewbox.svg></div>", scale: 1);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(99, 190).Should().Be(Red, "the image is 200 by 200 and red on its left half");
        frame.GetPixel(100, 190).Should().Be(White);
        frame.GetPixel(99, 201).Should().Be(White, "the image ends 200px down");
    }

    [SpecFact]
    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#background-size", "3.9")]
    public async Task A_background_draws_its_svg_at_the_layer_size()
    {
        using var server = await ImageRouteServer.StartAsync();
        await using var session = await OpenAsync(server,
            "<div style='width: 100px; height: 100px; background: url(/viewbox.svg) 0 0 / 100px 100px no-repeat'></div>", scale: 2);

        await ShouldHaveASharpEdgeAsync(session, edge: 100, y: 100, Red);
    }

    [SpecFact]
    [Spec("css-masking-1", "https://www.w3.org/TR/css-masking-1/#the-mask-image", "6.1")]
    public async Task A_mask_draws_its_svg_at_the_layer_size()
    {
        using var server = await ImageRouteServer.StartAsync();
        await using var session = await OpenAsync(server,
            "<div style='width: 100px; height: 100px; background: blue; mask: url(/viewbox.svg) 0 0 / 100px 100px no-repeat'></div>", scale: 2);

        await ShouldHaveASharpEdgeAsync(session, edge: 100, y: 100, Blue);
    }

    [SpecFact]
    [Spec("svg2", "https://svgwg.org/svg2-draft/coords.html#ViewBoxAttribute", "8.6")]
    public async Task An_inline_svg_draws_at_its_css_size_and_the_device_scale()
    {
        using var server = await ImageRouteServer.StartAsync();
        await using var session = await OpenAsync(server,
            "<svg viewBox='0 0 10 10' style='width: 100px; height: 100px'><rect width='5' height='10' fill='red'/></svg>", scale: 2);

        await ShouldHaveASharpEdgeAsync(session, edge: 100, y: 100, Red);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/canvas.html#dom-context-2d-drawimage", "4.12.5.1.15")]
    public async Task Canvas_draw_image_draws_an_svg_at_the_destination_size()
    {
        using var server = await ImageRouteServer.StartAsync();
        await using var session = await OpenAsync(server, """
            <canvas id=c width=300 height=300></canvas>
            <img id=i src=/viewbox.svg style="display: none">
            <script>
              document.getElementById('i').onload = function () {
                document.getElementById('c').getContext('2d').drawImage(this, 0, 0, 300, 300);
              };
            </script>
            """, scale: 1);

        await ShouldHaveASharpEdgeAsync(session, edge: 150, y: 150, Red);
    }

    [SpecFact]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#image-markers", "3.1")]
    public async Task A_list_marker_draws_a_viewbox_svg_as_a_sharp_1em_square()
    {
        using var server = await ImageRouteServer.StartAsync();
        await using var session = await OpenAsync(server,
            "<ul style='margin: 0; padding-left: 100px; font-size: 20px; color: transparent; list-style-image: url(/viewbox.svg)'><li>x</li></ul>",
            scale: 2);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        var widest = 0;
        var blended = 0;
        for (var y = 0; y < frame.Height; y++)
        {
            var run = 0;
            for (var x = 0; x < frame.Width; x++)
            {
                var pixel = frame.GetPixel(x, y);
                if (pixel != Red && pixel != White)
                {
                    blended++;
                }

                run = pixel == Red ? run + 1 : 0;
                widest = Math.Max(widest, run);
            }
        }

        widest.Should().Be(20, "the marker is 1em, 40 device pixels, wide and red on its left half");
        blended.Should().Be(0, "every edge of the marker falls on a device pixel");
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/embedded-content.html#dom-img-naturalwidth", "4.8.4.3")]
    [DataRow("viewBox='0 0 600 200'", "300x100")]
    [DataRow("width='60' viewBox='0 0 600 200'", "60x20")]
    [DataRow("height='60' viewBox='0 0 600 200'", "180x60")]
    [DataRow("width='60'", "60x150")]
    [DataRow("", "300x150")]
    [DataRow("viewBox='0 0 10 0'", "300x150")]
    [DataRow("width='0'", "0x150")]
    [DataRow("width='0' viewBox='0 0 600 200'", "0x0")]
    [DataRow("width='-5' viewBox='0 0 600 200'", "300x100")]
    public async Task Natural_size_of_an_svg_follows_the_default_sizing_rules(string attributes, string expected)
    {
        // The cases and values of the WPT test
        // html/semantics/embedded-content/the-img-element/naturalWidth-naturalHeight-width-height.html.
        using var server = await ImageRouteServer.StartAsync();
        var svg = $"<svg xmlns='http://www.w3.org/2000/svg' {attributes}></svg>";
        server.Raw("/natural.svg", () => ImageRouteServer.Response(200, "image/svg+xml", System.Text.Encoding.UTF8.GetBytes(svg)));
        server.Page("/page", """
            <img id=i src="/natural.svg">
            <p id=out>-</p>
            <script>
              var img = document.getElementById('i');
              img.onload = function () {
                document.getElementById('out').textContent = img.naturalWidth + 'x' + img.naturalHeight;
              };
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(300, 100), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        (await session.QueryAsync("#out")).Single().Text.Should().Be(expected);
    }
}
