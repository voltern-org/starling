using AwesomeAssertions;
using Starling.Paint;

namespace Starling.Codecs.Tests;

/// <summary>
/// End-to-end raster decoding through the public paint entry point.
/// </summary>
[TestClass]
public sealed class NativeImageDecoderTests
{
    private static readonly string FixtureDir =
        Path.Combine(AppContext.BaseDirectory, "testdata", "images");

    private static byte[] Fixture(string name)
    {
        var path = Path.Combine(FixtureDir, name);
        File.Exists(path).Should().BeTrue($"fixture '{name}' should be copied to the test output ({path})");
        return File.ReadAllBytes(path);
    }

    /// <summary>
    /// Reads the RGBA8888 quad at pixel (x, y) from a tightly-packed,
    /// top-down DecodedImage buffer.
    /// </summary>
    private static (byte R, byte G, byte B, byte A) PixelAt(
        ReadOnlySpan<byte> pixels, int width, int x, int y)
    {
        int i = (y * width + x) * 4;
        return (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]);
    }

    // --- failure paths (run on every OS) -----------------------------------

    [TestMethod]
    public void ConvertsLinearGrayPngToSrgb()
    {
        // The embedded profile defines linear RGB. Linear 128/255 maps to sRGB 188/255.
        using var image = RasterImageDecoder.Decode(Fixture("linear-gray.png"));
        PixelAt(image.Pixels.Span, image.Width, 0, 0).Should().Be(((byte)188, (byte)188, (byte)188, (byte)255));
    }

    [TestMethod]
    public void EmptyBufferThrows()
    {
        var act = () => RasterImageDecoder.Decode(ReadOnlyMemory<byte>.Empty);
        act.Should().Throw<ImageDecodeException>();
    }

    [TestMethod]
    public void UnrecognisedBytesThrow()
    {
        byte[] garbage = [0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB];
        var act = () => RasterImageDecoder.Decode(garbage);
        act.Should().Throw<ImageDecodeException>()
            .WithMessage("*Unrecognised image format*");
    }

    [TestMethod]
    public void TruncatedPngThrows()
    {
        // Valid PNG signature so the sniffer accepts it, but no actual chunks —
        // the native codec must reject it as ImageDecodeException.
        byte[] truncated = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x00];
        var act = () => RasterImageDecoder.Decode(truncated);
        act.Should().Throw<ImageDecodeException>();
    }

    [TestMethod]
    public void ValidateDecodedDimensionsRejectsOversizedImages()
    {
        // 16384x16384 RGBA = 1 GiB, well above the 256 MiB safety cap.
        var act = () => NativeImageDecoder.ValidateDecodedDimensions(16_384, 16_384);
        act.Should().Throw<ImageDecodeException>()
            .WithMessage("*exceeding the safety cap*");
    }

    [TestMethod]
    public void ValidateDecodedDimensionsAcceptsReasonableImages()
    {
        // 4096x4096 RGBA = 64 MiB, below the cap.
        var (w, h, bytes) = NativeImageDecoder.ValidateDecodedDimensions(4_096, 4_096);
        w.Should().Be(4_096);
        h.Should().Be(4_096);
        bytes.Should().Be(4_096 * 4_096 * 4);
    }

    [TestMethod]
    public void SvgBytesThrowFromNativePathWithGuidance()
    {
        // SVG must not reach the OS-native raster codecs; Decode rejects it with
        // a message pointing at the managed rasterizer (the engine routes around
        // this via ImageFormatSniffer.LooksLikeSvg before calling Decode).
        var act = () => RasterImageDecoder.Decode("<svg></svg>"u8.ToArray());
        act.Should().Throw<ImageDecodeException>().WithMessage("*managed SVG rasterizer*");
    }

    // --- PNG: dot.png is 4x4 with distinct corner pixels -------------------

    [TestMethod]
    public void DecodesPngDimensions()
    {
        using var img = RasterImageDecoder.Decode(Fixture("dot.png"));
        img.Width.Should().Be(4);
        img.Height.Should().Be(4);
        img.Pixels.Length.Should().Be(4 * 4 * 4);
    }

    [TestMethod]
    public void DecodesPngCornerPixels()
    {
        using var img = RasterImageDecoder.Decode(Fixture("dot.png"));
        var px = img.Pixels.Span;

        // dot.png: (0,0) opaque red, (3,0) opaque green, (0,3) opaque blue,
        // (3,3) 50%-alpha white. PNG is lossless so values are exact.
        PixelAt(px, 4, 0, 0).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        PixelAt(px, 4, 3, 0).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255));
        PixelAt(px, 4, 0, 3).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));

        var (r, g, b, a) = PixelAt(px, 4, 3, 3);
        a.Should().Be(128, "the bottom-right pixel is 50% transparent (straight alpha)");
        r.Should().Be(255);
        g.Should().Be(255);
        b.Should().Be(255);
    }

    // --- JPEG: swatch.jpg is 8x8 solid mid-gray ----------------------------

    [TestMethod]
    public void DecodesJpegDimensions()
    {
        using var img = RasterImageDecoder.Decode(Fixture("swatch.jpg"));
        img.Width.Should().Be(8);
        img.Height.Should().Be(8);
        img.Pixels.Length.Should().Be(8 * 8 * 4);
    }

    [TestMethod]
    public void DecodesJpegPixelsNearGray()
    {
        using var img = RasterImageDecoder.Decode(Fixture("swatch.jpg"));
        var px = img.Pixels.Span;

        // JPEG is lossy; a flat fill survives within a few levels. Check the
        // centre pixel is close to mid-gray and fully opaque.
        var (r, g, b, a) = PixelAt(px, 8, 4, 4);
        ((int)r).Should().BeInRange(118, 138);
        ((int)g).Should().BeInRange(118, 138);
        ((int)b).Should().BeInRange(118, 138);
        a.Should().Be(255, "JPEG has no alpha channel — decode must fill opaque");
    }

    // --- WebP: tile.webp is 4x4 lossless solid orange ----------------------

    [TestMethod]
    public void DecodesWebpDimensions()
    {
        using var img = RasterImageDecoder.Decode(Fixture("tile.webp"));
        img.Width.Should().Be(4);
        img.Height.Should().Be(4);
        img.Pixels.Length.Should().Be(4 * 4 * 4);
    }

    [TestMethod]
    public void DecodesWebpPixels()
    {
        using var img = RasterImageDecoder.Decode(Fixture("tile.webp"));
        var px = img.Pixels.Span;

        // tile.webp is lossless solid orange (255,128,0,255).
        var (r, g, b, a) = PixelAt(px, 4, 2, 2);
        ((int)r).Should().BeInRange(253, 255);
        ((int)g).Should().BeInRange(126, 130);
        ((int)b).Should().BeInRange(0, 2);
        a.Should().Be(255);
    }

    // --- GIF: offset-interlaced.gif is a 40x28 two-frame GIF whose first ---
    // frame is an interlaced 30x20 rectangle at (6,5) with a transparent hole;
    // offset-interlaced-first.png is ImageMagick's coalesced first frame.

    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    [DataRow(3)]
    public void DecodesGifFirstFrameOntoTheLogicalScreen(int disposalMethod)
    {
        var bytes = Fixture("offset-interlaced.gif");
        int control = bytes.AsSpan().IndexOf(new byte[] { 0x21, 0xf9, 4 });
        control.Should().BeGreaterThanOrEqualTo(0);
        bytes[control + 3] = (byte)((bytes[control + 3] & 0xe3) | (disposalMethod << 2));
        using var gif = RasterImageDecoder.Decode(bytes);
        using var expected = RasterImageDecoder.Decode(Fixture("offset-interlaced-first.png"));

        gif.Width.Should().Be(40);
        gif.Height.Should().Be(28);
        PixelAt(gif.Pixels.Span, 40, 0, 0).A.Should().Be(0, "the canvas outside the first frame stays transparent");
        PixelAt(gif.Pixels.Span, 40, 10, 10).A.Should().Be(0, "the transparent index leaves a hole");
        PixelAt(gif.Pixels.Span, 40, 20, 15).A.Should().Be(255);
        gif.Pixels.Span.SequenceEqual(expected.Pixels.Span).Should().BeTrue(
            "every pixel should match the reference rendering of the first frame");
    }

    [TestMethod]
    public void GifFrameWithInvalidDimensionsThrows()
    {
        // A valid 1x1 logical screen whose first frame is 0x1: the frame must
        // meet the same dimension contract as the canvas.
        byte[] gif =
        [
            .. "GIF89a"u8, 1, 0, 1, 0, 0x80, 0, 0, // screen 1x1, 2-entry global table
            0, 0, 0, 255, 255, 255,
            0x2C, 0, 0, 0, 0, 0, 0, 1, 0, 0,       // frame at (0,0), 0x1
            2, 2, 0x4C, 0x01, 0,                   // LZW data
            0x3B,
        ];
        var act = () => RasterImageDecoder.Decode(gif);
        act.Should().Throw<ImageDecodeException>().WithMessage("*invalid dimensions 0x1*");
    }
}
