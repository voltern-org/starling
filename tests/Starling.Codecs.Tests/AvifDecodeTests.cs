// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using static Starling.Codecs.Tests.TestImages;
using Starling.Paint;

namespace Starling.Codecs.Tests;

/// <summary>AVIF decoding through the platform codec: ImageIO on macOS, WIC
/// with the AV1 extension on Windows, libavif on Linux. A host without one
/// reports these tests inconclusive.</summary>
[TestClass]
public sealed class AvifDecodeTests
{
    [TestMethod]
    public void MacOsDecodesAvif()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(13))
        {
            Assert.Inconclusive("ImageIO decodes AVIF from macOS 13. This host is not macOS 13 or later.");
        }

        ImageDecodeSupport.CanDecode("image/avif").Should().BeTrue();
    }

    [TestMethod]
    public void DecodesEightBitAvifWithAlpha()
    {
        RequireAvif();

        // quad.avif: sips encoded a 16x16 image with red, green and blue
        // quadrants and a white quadrant at alpha 128. AVIF is lossy, so the
        // quadrant centres are checked with a tolerance.
        using var img = RasterImageDecoder.Decode(Fixture("quad.avif"));

        img.Width.Should().Be(16);
        img.Height.Should().Be(16);
        ShouldBeNear(PixelAt(img, 3, 3), 255, 0, 0, 255);
        ShouldBeNear(PixelAt(img, 12, 3), 0, 255, 0, 255);
        ShouldBeNear(PixelAt(img, 3, 12), 0, 0, 255, 255);
        ShouldBeNear(PixelAt(img, 12, 12), 255, 255, 255, 128);
    }

    [TestMethod]
    public void DecodesTenBitAvif()
    {
        RequireAvif();

        // orange10.avif: SVT-AV1 encoded 64x64 opaque (255, 128, 0) at 10 bits.
        using var img = RasterImageDecoder.Decode(Fixture("orange10.avif"));

        img.Width.Should().Be(64);
        img.Height.Should().Be(64);
        ShouldBeNear(PixelAt(img, 32, 32), 255, 128, 0, 255);
    }

    [TestMethod]
    public void CapabilityMatchesWhatTheHostDecodes()
    {
        bool decodes;
        try
        {
            RasterImageDecoder.Decode(Fixture("quad.avif")).Dispose();
            decodes = true;
        }
        catch (ImageDecodeException)
        {
            decodes = false;
        }

        ImageDecodeSupport.CanDecode("image/avif").Should().Be(decodes);
    }

    private static void RequireAvif()
    {
        if (!ImageDecodeSupport.CanDecode("image/avif"))
        {
            Assert.Inconclusive(
                "This host has no AVIF codec: macOS before 13, Windows without the AV1 Video Extension, " +
                "or Linux without libavif16.");
        }
    }

    private static void ShouldBeNear((byte R, byte G, byte B, byte A) actual, int r, int g, int b, int a)
    {
        ((int)actual.R).Should().BeInRange(r - 6, r + 6, "red of {0}", actual);
        ((int)actual.G).Should().BeInRange(g - 6, g + 6, "green of {0}", actual);
        ((int)actual.B).Should().BeInRange(b - 6, b + 6, "blue of {0}", actual);
        ((int)actual.A).Should().BeInRange(a - 3, a + 3, "alpha of {0}", actual);
    }
}
