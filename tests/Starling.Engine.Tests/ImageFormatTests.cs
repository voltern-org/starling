// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Codecs;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>The image formats the engine requests and selects follow what this
/// host decodes.</summary>
[TestClass]
public sealed class ImageFormatTests
{
    private const string Fetching = "https://fetch.spec.whatwg.org/#fetching";
    private const string SelectImageSource = "https://html.spec.whatwg.org/multipage/images.html#select-an-image-source";

    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "images", name));

    [TestMethod]
    public void Accept_names_avif_and_webp_only_when_the_host_decodes_them()
    {
        ImageTypes.BuildAccept(["image/avif", "image/webp", "image/png", "image/jpeg", "image/gif"])
            .Should().Be("image/avif,image/webp,image/png,image/svg+xml,image/*;q=0.8,*/*;q=0.5");
        ImageTypes.BuildAccept(["image/webp", "image/png", "image/jpeg"])
            .Should().Be("image/webp,image/png,image/svg+xml,image/*;q=0.8,*/*;q=0.5");
        ImageTypes.BuildAccept(["image/gif", "image/bmp"])
            .Should().Be("image/svg+xml,image/*;q=0.8,*/*;q=0.5");
    }

    [SpecFact]
    [Spec("fetch", Fetching, "4")]
    public async Task Image_request_accepts_exactly_the_formats_this_host_decodes()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/a.bmp", () => ImageRouteServer.Response(200, "image/bmp", SolidBmp()));
        server.Page("/page", "<img id=i src=/a.bmp>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        var accept = server.RequestHeader("/a.bmp", "Accept");
        accept.Should().Be(ImageTypes.BuildAccept(ImageDecodeSupport.MimeTypes));
        accept.Should().StartWith(ImageDecodeSupport.CanDecode("image/avif") ? "image/avif," : "image/");
        accept!.Contains("image/avif", StringComparison.Ordinal).Should().Be(ImageDecodeSupport.CanDecode("image/avif"));
        accept.Contains("image/webp", StringComparison.Ordinal).Should().Be(ImageDecodeSupport.CanDecode("image/webp"));
    }

    [SpecFact]
    [Spec("html", SelectImageSource, "4.8.4.3.5")]
    public async Task Picture_skips_sources_whose_type_the_host_cannot_decode()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/a.heic", () => ImageRouteServer.Response(200, "image/heic", [0]));
        server.Raw("/a.avif", () => ImageRouteServer.Response(200, "image/avif", Fixture("quad.avif")));
        server.Raw("/a.ico", () => ImageRouteServer.Response(200, "image/x-icon", Fixture("quad.ico")));
        server.Svg("/a.svg", 3, 3, "red");
        server.Page("/page", """
            <picture>
              <source srcset="/a.heic" type="image/heic">
              <source srcset="/a.avif" type="image/avif">
              <source srcset="/a.ico" type="image/vnd.microsoft.icon">
              <img id=i src="/a.svg">
            </picture>
            <p id=out>-</p>
            <script>
              var img = document.getElementById('i');
              img.onload = function () {
                document.getElementById('out').textContent = img.currentSrc.split('/').pop() + ':' + img.naturalWidth;
              };
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(300, 100), 16));

        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();

        var expected = ImageDecodeSupport.CanDecode("image/avif") ? "a.avif:16" : "a.ico:16";
        (await session.QueryAsync("#out")).Single().Text.Should().Be(expected);
        server.Hits("/a.heic").Should().Be(0);
    }

    [TestMethod]
    public void Supported_types_include_svg_and_the_host_raster_formats()
    {
        ImageTypes.IsSupported("image/svg+xml").Should().BeTrue();
        ImageTypes.IsSupported("IMAGE/SVG+XML; charset=utf-8").Should().BeTrue();
        ImageTypes.IsSupported("image/gif").Should().BeTrue();
        ImageTypes.IsSupported("image/heic").Should().BeFalse();
        ImageTypes.IsSupported("image/avif").Should().Be(ImageDecodeSupport.CanDecode("image/avif"));
    }

    /// <summary>A 2x1 24-bit BMP.</summary>
    private static byte[] SolidBmp() =>
    [
        (byte)'B', (byte)'M', 62, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0,
        40, 0, 0, 0, 2, 0, 0, 0, 1, 0, 0, 0, 1, 0, 24, 0, 0, 0, 0, 0, 8, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 255, 0, 0, 255, 0, 0,
    ];
}
