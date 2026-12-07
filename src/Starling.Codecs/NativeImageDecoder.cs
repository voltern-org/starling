using Starling.Codecs.Linux;
using Starling.Codecs.Mac;
using Starling.Codecs.Windows;
using Starling.Common.Image;

namespace Starling.Codecs;

internal static class NativeImageDecoder
{
    /// <summary>The largest full-size RGBA buffer a decoder that cannot scale
    /// while decoding may allocate before the clamp downscales it.</summary>
    internal const int MaxDecodedImageBytes = 256 * 1024 * 1024;

    /// <summary>The most pixels a retained decoded image holds, 64 MiB of
    /// RGBA. The engine keeps decoded images for the page's lifetime, so a
    /// larger image decodes at a reduced size; its intrinsic size is kept for
    /// layout. Bounding area rather than the longest side keeps a tall strip
    /// such as 800x12000 at full detail.</summary>
    internal const long MaxDecodePixels = 4096L * 4096;

    /// <summary>The longest side a retained decoded image has.</summary>
    internal const int MaxDecodeSide = 16_384;

    /// <summary>
    /// Target pixel-buffer size for an image of the given intrinsic size:
    /// unchanged within <see cref="MaxDecodePixels"/> and
    /// <see cref="MaxDecodeSide"/>, otherwise the largest proportional size
    /// within both, at least 1x1.
    /// </summary>
    internal static (int Width, int Height) ClampDecodeTarget(int width, int height)
    {
        var scale = 1.0;
        var area = (long)width * height;
        if (area > MaxDecodePixels)
        {
            scale = Math.Sqrt((double)MaxDecodePixels / area);
        }

        var longest = Math.Max(width, height);
        if (longest * scale > MaxDecodeSide)
        {
            scale = (double)MaxDecodeSide / longest;
        }

        if (scale >= 1)
        {
            return (width, height);
        }

        // The epsilon keeps an exact result such as 20000 * 0.2048 from
        // rounding down to 4095.
        return (
            Math.Max(1, (int)((width * scale) + 1e-6)),
            Math.Max(1, (int)((height * scale) + 1e-6)));
    }

    /// <summary>
    /// Portable fallback for decoders that cannot reach the clamped size while
    /// decoding: box-filter the bitmap down to the target for its intrinsic
    /// size (preserving the intrinsic dimensions for layout) and dispose the
    /// larger buffer. The full-size buffer is
    /// only a transient — it returns to the pool here instead of being
    /// retained for the lifetime of the page.
    /// </summary>
    internal static DecodedImage ClampToDecodeCap(DecodedImage decoded)
    {
        var (targetW, targetH) = ClampDecodeTarget(decoded.IntrinsicWidth, decoded.IntrinsicHeight);
        if (decoded.Width <= targetW && decoded.Height <= targetH)
        {
            return decoded;
        }

        var src = decoded;
        try
        {
            return DecodedImage.CreatePooled(
                targetW, targetH, src.IntrinsicWidth, src.IntrinsicHeight,
                dst => BoxDownscale(src.Pixels.Span, src.Width, src.Height, dst, targetW, targetH));
        }
        finally
        {
            src.Dispose();
        }
    }

    /// <summary>
    /// Area-averaging (box-filter) downscale for straight-alpha RGBA8888.
    /// Color channels are accumulated alpha-weighted (premultiplied) so fully
    /// transparent texels do not bleed their RGB into the average, then
    /// converted back to straight alpha. Box filtering is the right quality
    /// trade for large shrink ratios (every source texel contributes once).
    /// </summary>
    private static void BoxDownscale(ReadOnlySpan<byte> src, int srcW, int srcH, Span<byte> dst, int dstW, int dstH)
    {
        var xRatio = (double)srcW / dstW;
        var yRatio = (double)srcH / dstH;
        for (int dy = 0; dy < dstH; dy++)
        {
            int y0 = (int)(dy * yRatio);
            int y1 = Math.Min(srcH, Math.Max(y0 + 1, (int)Math.Ceiling((dy + 1) * yRatio)));
            for (int dx = 0; dx < dstW; dx++)
            {
                int x0 = (int)(dx * xRatio);
                int x1 = Math.Min(srcW, Math.Max(x0 + 1, (int)Math.Ceiling((dx + 1) * xRatio)));

                long rSum = 0, gSum = 0, bSum = 0, aSum = 0;
                int count = (y1 - y0) * (x1 - x0);
                for (int sy = y0; sy < y1; sy++)
                {
                    int i = (sy * srcW + x0) * 4;
                    for (int sx = x0; sx < x1; sx++, i += 4)
                    {
                        int a = src[i + 3];
                        rSum += src[i] * a;
                        gSum += src[i + 1] * a;
                        bSum += src[i + 2] * a;
                        aSum += a;
                    }
                }

                int o = (dy * dstW + dx) * 4;
                if (aSum == 0)
                {
                    dst[o] = dst[o + 1] = dst[o + 2] = dst[o + 3] = 0;
                }
                else
                {
                    dst[o] = (byte)((rSum + aSum / 2) / aSum);
                    dst[o + 1] = (byte)((gSum + aSum / 2) / aSum);
                    dst[o + 2] = (byte)((bSum + aSum / 2) / aSum);
                    dst[o + 3] = (byte)((aSum + count / 2) / count);
                }
            }
        }
    }

    /// <summary>
    /// Validates the size of a source image that a decoder scales while
    /// decoding, so no full-size buffer exists and no byte cap applies.
    /// </summary>
    internal static (int Width, int Height) ValidateSourceDimensions(long width, long height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ImageDecodeException($"Decoded image has invalid dimensions {width}x{height}.");
        }

        if (width > int.MaxValue || height > int.MaxValue)
        {
            throw new ImageDecodeException($"Decoded image dimensions {width}x{height} exceed supported integer range.");
        }

        return ((int)width, (int)height);
    }

    /// <summary>
    /// Validates the size of a full-size RGBA8888 buffer and enforces
    /// <see cref="MaxDecodedImageBytes"/>.
    /// </summary>
    internal static (int Width, int Height, int ByteLength) ValidateDecodedDimensions(long width, long height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ImageDecodeException($"Decoded image has invalid dimensions {width}x{height}.");
        }

        if (width > int.MaxValue || height > int.MaxValue)
        {
            throw new ImageDecodeException($"Decoded image dimensions {width}x{height} exceed supported integer range.");
        }

        long bytes;
        try
        {
            bytes = checked(width * height * 4L);
        }
        catch (OverflowException)
        {
            throw new ImageDecodeException($"Decoded image dimensions {width}x{height} overflow RGBA byte size.");
        }

        if (bytes > MaxDecodedImageBytes)
        {
            throw new ImageDecodeException(
                $"Decoded image dimensions {width}x{height} require {bytes} bytes, " +
                $"exceeding the safety cap of {MaxDecodedImageBytes} bytes.");
        }

        return ((int)width, (int)height, (int)bytes);
    }

    /// <summary>
    /// Pick the decoder backend for the current OS. Split out so tests can
    /// assert the dispatch decision.
    /// </summary>
    internal static IImageDecoder SelectBackend()
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst())
        {
            return new ImageIODecoder();
        }

        if (OperatingSystem.IsWindows())
        {
            return new WicDecoder();
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxImageDecoder();
        }

        throw new ImageDecodeException(
            $"No native image decoder backend for this platform ({Environment.OSVersion.Platform}).");
    }
}
