// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using static Starling.Codecs.Tests.TestImages;
using Starling.Paint;

namespace Starling.Codecs.Tests;

/// <summary>ICO and CUR entry selection, pixel decoding, and transparency.</summary>
[TestClass]
public sealed class IcoDecoderTests
{
    [TestMethod]
    public void DecodesIcoWrittenByImageIO()
    {
        // quad.ico: sips wrote a 16x16 32-bit entry with red, green and blue
        // quadrants and a white quadrant at alpha 128.
        using var img = RasterImageDecoder.Decode(Fixture("quad.ico"));

        img.Width.Should().Be(16);
        img.Height.Should().Be(16);
        PixelAt(img, 2, 2).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        PixelAt(img, 12, 2).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255));
        PixelAt(img, 2, 12).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
        PixelAt(img, 12, 12).Should().Be(((byte)255, (byte)255, (byte)255, (byte)128));
    }

    [TestMethod]
    public void AndMaskMakesPixelsTransparent()
    {
        using var img = RasterImageDecoder.Decode(Icon(1, (2, 2, 24, MaskedBlue2x2())));

        img.Width.Should().Be(2);
        img.Height.Should().Be(2);
        PixelAt(img, 0, 0).A.Should().Be(0, "the AND mask bit of the top-left pixel is set");
        PixelAt(img, 1, 0).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
        PixelAt(img, 0, 1).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
    }

    [TestMethod]
    public void DecodesCursor()
    {
        using var img = RasterImageDecoder.Decode(Icon(2, (2, 2, 24, MaskedBlue2x2())));

        PixelAt(img, 1, 1).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void PicksTheLargestEntryByDefault(int type)
    {
        var ico = Icon(type, (2, 2, 24, MaskedBlue2x2()), (32, 32, 32, SolidPng(32, 32, 0, 255, 0, 128)));

        using var img = RasterImageDecoder.Decode(ico);

        img.Width.Should().Be(32);
        PixelAt(img, 5, 5).Should().Be(((byte)0, (byte)255, (byte)0, (byte)128));
    }

    [TestMethod]
    public void PicksTheDeeperIconEntryWhenDimensionsMatch()
    {
        var ico = Icon(1, (2, 2, 24, MaskedBlue2x2()), (2, 2, 32, SolidPng(2, 2, 0, 255, 0, 128)));

        using var image = RasterImageDecoder.Decode(ico);

        PixelAt(image, 0, 0).Should().Be(((byte)0, (byte)255, (byte)0, (byte)128));
    }

    [TestMethod]
    public void EmptyDirectoryThrows()
    {
        var act = () => RasterImageDecoder.Decode(new byte[] { 0, 0, 1, 0, 0, 0 });

        act.Should().Throw<ImageDecodeException>();
    }

    /// <summary>A 2x2 24-bit icon DIB: blue, with the AND mask set for the
    /// top-left pixel. The header height counts the mask rows too.</summary>
    private static byte[] MaskedBlue2x2()
    {
        byte[] xor = [255, 0, 0, 255, 0, 0, 0, 0, 255, 0, 0, 255, 0, 0, 0, 0];
        byte[] and = [0b0000_0000, 0, 0, 0, 0b1000_0000, 0, 0, 0];
        return Dib(2, 4, 24, BiRgb, [.. xor, .. and]);
    }
}
