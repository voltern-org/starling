// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Canvas;
using Starling.Common.Image;

namespace Starling.Paint.Tests;

[TestClass]
public sealed class RasterImageEncoderTests
{
    private const int Size = 16;

    /// <summary>A 16x16 image whose red rises left to right, blue rises top to
    /// bottom and alpha falls along the diagonal, so no row or column repeats.</summary>
    private static DecodedImage Gradient()
    {
        var pixels = new byte[Size * Size * 4];
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                int i = ((y * Size) + x) * 4;
                pixels[i] = (byte)(x * 16);
                pixels[i + 1] = 40;
                pixels[i + 2] = (byte)(y * 16);
                pixels[i + 3] = (byte)(255 - ((x + y) * 8));
            }
        }

        return DecodedImage.FromBuffer(Size, Size, pixels);
    }

    [TestMethod]
    public void Png_round_trips_every_straight_alpha_pixel()
    {
        using var source = Gradient();

        using var decoded = RasterImageDecoder.Decode(RasterImageEncoder.Encode(source, CanvasImageFormat.Png, null));

        decoded.Width.Should().Be(Size);
        decoded.Height.Should().Be(Size);
        decoded.Pixels.Span.SequenceEqual(source.Pixels.Span).Should().BeTrue();
    }

    [TestMethod]
    public void Rendered_bitmap_png_round_trips_its_pixels()
    {
        using var source = Gradient();
        using var bitmap = new RenderedBitmap(Size, Size, source.Pixels.ToArray());

        using var decoded = RasterImageDecoder.Decode(bitmap.ToPng());

        decoded.Pixels.Span.SequenceEqual(source.Pixels.Span).Should().BeTrue();
    }

    [TestMethod]
    public void Jpeg_composites_translucent_pixels_onto_opaque_black()
    {
        // Half-transparent white over black is mid gray, not white.
        using var source = DecodedImage.FromBuffer(8, 8, [.. Enumerable.Repeat<byte[]>([255, 255, 255, 128], 64).SelectMany(p => p)]);

        var jpeg = RasterImageEncoder.Encode(source, CanvasImageFormat.Jpeg, 1);

        jpeg.Take(2).Should().Equal(0xFF, 0xD8);
        using var decoded = RasterImageDecoder.Decode(jpeg);
        var pixel = decoded.Pixels.Span[..4].ToArray();
        pixel[3].Should().Be(255);
        ((int)pixel[0]).Should().BeInRange(124, 132);
    }

    [TestMethod]
    [DataRow(CanvasImageFormat.Jpeg)]
    [DataRow(CanvasImageFormat.Webp)]
    public void Lossy_quality_controls_the_encoded_size(CanvasImageFormat format)
    {
        using var source = Gradient();

        var low = RasterImageEncoder.Encode(source, format, 0.05);
        var high = RasterImageEncoder.Encode(source, format, 1);

        low.Length.Should().BeLessThan(high.Length);
    }

    [TestMethod]
    [DataRow(CanvasImageFormat.Jpeg, 0.92)]
    [DataRow(CanvasImageFormat.Webp, 0.80)]
    public void Missing_or_out_of_range_quality_uses_the_format_default(CanvasImageFormat format, double defaultQuality)
    {
        using var source = Gradient();
        var expected = RasterImageEncoder.Encode(source, format, defaultQuality);

        RasterImageEncoder.Encode(source, format, null).Should().Equal(expected);
        RasterImageEncoder.Encode(source, format, 1.5).Should().Equal(expected);
        RasterImageEncoder.Encode(source, format, -0.1).Should().Equal(expected);
    }

    [TestMethod]
    public void Webp_keeps_the_alpha_channel()
    {
        using var source = Gradient();

        var webp = RasterImageEncoder.Encode(source, CanvasImageFormat.Webp, 1);

        webp.Take(4).Should().Equal("RIFF"u8.ToArray());
        using var decoded = RasterImageDecoder.Decode(webp);
        var alpha = decoded.Pixels.Span;
        ((int)alpha[3]).Should().BeGreaterThan(250, "the top-left pixel is opaque");
        ((int)alpha[(((Size * Size) - 1) * 4) + 3]).Should().BeInRange(0, 20, "the bottom-right pixel is nearly transparent");
    }
}
