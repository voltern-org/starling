// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using static Starling.Codecs.Tests.TestImages;
using Starling.Paint;

namespace Starling.Codecs.Tests;

[TestClass]
public sealed class ImageDecodeSupportTests
{
    [TestMethod]
    public void ManagedFormatsDecodeOnEveryHost()
    {
        ImageDecodeSupport.CanDecode("image/gif").Should().BeTrue();
        ImageDecodeSupport.CanDecode("image/bmp").Should().BeTrue();
        ImageDecodeSupport.CanDecode("image/x-icon").Should().BeTrue();
        ImageDecodeSupport.CanDecode("image/vnd.microsoft.icon").Should().BeTrue();
    }

    [TestMethod]
    public void MatchesTheEssenceCaseInsensitively()
    {
        ImageDecodeSupport.CanDecode(" IMAGE/GIF ; foo=bar").Should().BeTrue();
        ImageDecodeSupport.CanDecode("image/x-unknown").Should().BeFalse();
        ImageDecodeSupport.CanDecode("").Should().BeFalse();
        ImageDecodeSupport.CanDecode("image/svg+xml").Should().BeFalse("SVG is not a raster codec format");
    }

    [TestMethod]
    public void EveryListedTypeIsDecodable()
    {
        ImageDecodeSupport.MimeTypes.Should().NotBeEmpty();
        ImageDecodeSupport.MimeTypes.Should().OnlyContain(type => ImageDecodeSupport.CanDecode(type));
    }

    [TestMethod]
    [DataRow("image/png", "dot.png")]
    [DataRow("image/jpeg", "swatch.jpg")]
    [DataRow("image/webp", "tile.webp")]
    public void CommonFormatsAreAdvertisedAndDecode(string type, string fixture)
    {
        ImageDecodeSupport.CanDecode(type).Should().BeTrue();
        ImageDecodeSupport.MimeTypes.Should().Contain(type);
        using var image = RasterImageDecoder.Decode(Fixture(fixture));
        image.Width.Should().BePositive();
    }
}
