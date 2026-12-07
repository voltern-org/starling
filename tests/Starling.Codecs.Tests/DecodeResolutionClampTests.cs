using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Paint;

namespace Starling.Codecs.Tests;

/// <summary>
/// Tests for the decode-resolution clamp: images over
/// <see cref="NativeImageDecoder.MaxDecodePixels"/> or
/// <see cref="NativeImageDecoder.MaxDecodeSide"/> decode into a
/// proportionally smaller pixel buffer while the <see cref="DecodedImage"/>
/// keeps the true intrinsic dimensions for layout.
/// </summary>
[TestClass]
public sealed class DecodeResolutionClampTests
{
    // --- ClampDecodeTarget math --------------------------------------------

    [TestMethod]
    public void ImagesWithinTheAreaAndSideLimitsAreNotClamped()
    {
        NativeImageDecoder.ClampDecodeTarget(800, 600).Should().Be((800, 600));
        NativeImageDecoder.ClampDecodeTarget(4096, 4096).Should().Be((4096, 4096));
        NativeImageDecoder.ClampDecodeTarget(800, 12_000).Should().Be((800, 12_000));
        NativeImageDecoder.ClampDecodeTarget(16_384, 1_000).Should().Be((16_384, 1_000));
        NativeImageDecoder.ClampDecodeTarget(1, 1).Should().Be((1, 1));
    }

    [TestMethod]
    public void AreaOverTheLimitScalesDownPreservingAspect()
    {
        NativeImageDecoder.ClampDecodeTarget(20_000, 20_000).Should().Be((4096, 4096));

        var (w, h) = NativeImageDecoder.ClampDecodeTarget(8192, 4096);
        ((long)w * h).Should().BeLessThanOrEqualTo(NativeImageDecoder.MaxDecodePixels);
        w.Should().Be(5792);
        h.Should().Be(2896);
    }

    [TestMethod]
    public void SideOverTheLimitScalesDown()
    {
        NativeImageDecoder.ClampDecodeTarget(40_000, 100).Should().Be((16_384, 40));
        NativeImageDecoder.ClampDecodeTarget(100, 40_000).Should().Be((40, 16_384));
    }

    [TestMethod]
    public void ExtremeAspectRatiosNeverClampToZero()
    {
        NativeImageDecoder.ClampDecodeTarget(100_000, 2).Should().Be((16_384, 1));
    }

    // --- ClampToDecodeCap (portable downscale fallback) --------------------

    [TestMethod]
    public void OverCapImageDownscalesAndKeepsIntrinsicDimensions()
    {
        // A solid fill wider than the side limit. The box filter must preserve
        // a solid fill exactly through any shrink.
        const int srcW = 20_000, srcH = 2;
        var buffer = new byte[srcW * srcH * 4];
        for (int i = 0; i < buffer.Length; i += 4)
        {
            buffer[i] = 200;     // R
            buffer[i + 1] = 10;  // G
            buffer[i + 2] = 30;  // B
            buffer[i + 3] = 255; // A
        }

        using var clamped = NativeImageDecoder.ClampToDecodeCap(
            DecodedImage.FromBuffer(srcW, srcH, buffer));

        clamped.Width.Should().Be(16_384);
        clamped.Height.Should().Be(1);
        clamped.IntrinsicWidth.Should().Be(srcW);
        clamped.IntrinsicHeight.Should().Be(srcH);
        clamped.Pixels.Length.Should().Be(16_384 * 1 * 4);

        var px = clamped.Pixels.Span;
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i].Should().Be(200);
            px[i + 1].Should().Be(10);
            px[i + 2].Should().Be(30);
            px[i + 3].Should().Be(255);
        }
    }

    [TestMethod]
    public void DownscaleDoesNotBleedColorFromTransparentTexels()
    {
        // Alternate fully-transparent green and opaque red columns. With
        // alpha-weighted (premultiplied) averaging the result must stay pure
        // red at half alpha — naive averaging would bleed green in.
        const int srcW = 32_768, srcH = 1;
        var buffer = new byte[srcW * srcH * 4];
        for (int x = 0; x < srcW; x++)
        {
            int i = x * 4;
            if (x % 2 == 0)
            {
                buffer[i] = 255; buffer[i + 3] = 255; // opaque red
            }
            else
            {
                buffer[i + 1] = 255; buffer[i + 3] = 0; // transparent green
            }
        }

        using var clamped = NativeImageDecoder.ClampToDecodeCap(
            DecodedImage.FromBuffer(srcW, srcH, buffer));

        clamped.Width.Should().Be(16_384);
        var px = clamped.Pixels.Span;
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i].Should().Be(255, "red must survive the average");
            px[i + 1].Should().Be(0, "transparent green must not bleed in");
            ((int)px[i + 3]).Should().BeInRange(127, 128);
        }
    }

    // --- end to end through the OS-native decoder --------------------------

    [TestMethod]
    public void NativeDecodeClampsOversizedImages()
    {
        // A solid 24-bit BMP wider than the side limit.
        const int w = 17_000, h = 16;
        var bmp = MakeSolidBmp24(w, h, r: 40, g: 90, b: 200);

        using var img = RasterImageDecoder.Decode(bmp);

        img.IntrinsicWidth.Should().Be(w);
        img.IntrinsicHeight.Should().Be(h);
        img.Width.Should().Be(16_384);
        img.Height.Should().Be(15);
        img.Pixels.Length.Should().Be(img.Width * img.Height * 4);

        // Solid fill survives any high-quality downscale exactly (within
        // rounding in the native resampler).
        var px = img.Pixels.Span;
        int mid = ((img.Height / 2) * img.Width + img.Width / 2) * 4;
        ((int)px[mid]).Should().BeInRange(38, 42);
        ((int)px[mid + 1]).Should().BeInRange(88, 92);
        ((int)px[mid + 2]).Should().BeInRange(198, 202);
        px[mid + 3].Should().Be(255);
    }

    [TestMethod]
    public void TallImageWithinTheAreaLimitKeepsFullResolution()
    {
        const int w = 800, h = 12_000;
        var bmp = MakeSolidBmp24(w, h, r: 9, g: 8, b: 7);

        using var img = RasterImageDecoder.Decode(bmp);

        img.Width.Should().Be(w);
        img.Height.Should().Be(h);
    }

    [TestMethod]
    public void PlatformDecoderDownscalesAnImageTooLargeToHoldAtFullSize()
    {
        // 9000x9000 RGBA is 324 MB, over the 256 MiB full-size cap.
        const int w = 9000, h = 9000;
        var png = TestImages.SolidPng(w, h, 10, 200, 30, 255);

        if (OperatingSystem.IsLinux())
        {
            var decode = () => RasterImageDecoder.Decode(png);
            decode.Should().Throw<ImageDecodeException>();
            return;
        }

        using var img = RasterImageDecoder.Decode(png);

        img.IntrinsicWidth.Should().Be(w);
        img.IntrinsicHeight.Should().Be(h);
        img.Width.Should().Be(4096);
        img.Height.Should().Be(4096);
        var (r, g, b, a) = TestImages.PixelAt(img, 2000, 2000);
        ((int)r).Should().BeInRange(8, 12);
        ((int)g).Should().BeInRange(198, 202);
        ((int)b).Should().BeInRange(28, 32);
        a.Should().Be(255);
    }

    [TestMethod]
    public void NativeDecodeWithinCapKeepsFullResolution()
    {
        const int w = 64, h = 8;
        var bmp = MakeSolidBmp24(w, h, r: 1, g: 2, b: 3);

        using var img = RasterImageDecoder.Decode(bmp);

        img.Width.Should().Be(w);
        img.Height.Should().Be(h);
        img.IntrinsicWidth.Should().Be(w);
        img.IntrinsicHeight.Should().Be(h);
    }

    /// <summary>
    /// Builds an uncompressed bottom-up 24-bit BMP filled with one color.
    /// </summary>
    private static byte[] MakeSolidBmp24(int width, int height, byte r, byte g, byte b)
    {
        int rowBytes = width * 3;
        int rowPadded = (rowBytes + 3) & ~3;
        int pixelBytes = rowPadded * height;
        int fileSize = 14 + 40 + pixelBytes;
        var bmp = new byte[fileSize];

        // BITMAPFILEHEADER
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        WriteI32(bmp, 2, fileSize);
        WriteI32(bmp, 10, 14 + 40); // pixel data offset

        // BITMAPINFOHEADER
        WriteI32(bmp, 14, 40);
        WriteI32(bmp, 18, width);
        WriteI32(bmp, 22, height); // positive = bottom-up
        bmp[26] = 1;               // planes
        bmp[28] = 24;              // bpp
        WriteI32(bmp, 34, pixelBytes);

        for (int y = 0; y < height; y++)
        {
            int row = 54 + y * rowPadded;
            for (int x = 0; x < width; x++)
            {
                int i = row + x * 3;
                bmp[i] = b;
                bmp[i + 1] = g;
                bmp[i + 2] = r;
            }
        }
        return bmp;
    }

    private static void WriteI32(byte[] dst, int offset, int value)
    {
        dst[offset] = (byte)value;
        dst[offset + 1] = (byte)(value >> 8);
        dst[offset + 2] = (byte)(value >> 16);
        dst[offset + 3] = (byte)(value >> 24);
    }
}
