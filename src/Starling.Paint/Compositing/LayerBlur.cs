// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.Processing.Processors.Convolution;

namespace Starling.Paint.Compositing;

/// <summary>What a blur reads past the edge of the image.</summary>
internal enum BlurEdge
{
    Unknown = 0,

    /// <summary>Transparent black, for a layer padded to hold the blur's spread.</summary>
    Transparent,

    /// <summary>The nearest edge pixel, for a patch cut out of a larger surface.</summary>
    Clamp,

    /// <summary>The image reflected at its edges, edge pixel included, as
    /// SVG <c>edgeMode="mirror"</c>: <c>cba|abcd|dcb</c>.</summary>
    Mirror,
}

/// <summary>
/// Gaussian blur of an RGBA layer in premultiplied alpha. Small deviations run
/// the exact separable Gaussian. Larger ones average the layer down, blur
/// with three box passes per axis whose variance matches the Gaussian, and
/// scale back up, so the cost no longer grows with the radius.
/// </summary>
internal static partial class LayerBlur
{
    // At and above this deviation in device pixels the blur works on a
    // reduced copy. The image it produces is low-passed enough that the
    // bilinear upscale adds no visible error.
    private const float ReducedSigma = 8f;

    // The reduced copy keeps at least this deviation, so its box passes stay
    // wide enough to approximate the Gaussian closely.
    private const float MinReducedSigma = 4f;

    private const int MaxReduction = 16;

    public static void Blur(Image<Rgba32> image, float sigma, BlurEdge edge)
    {
        if (!(sigma > 0) || image.Width == 0 || image.Height == 0)
        {
            return;
        }

        if (sigma < ReducedSigma)
        {
            GaussianBlur(image, sigma, edge);
            return;
        }

        var factor = Math.Clamp((int)MathF.Floor(sigma / MinReducedSigma), 1, MaxReduction);
        var width = image.Width;
        var height = image.Height;
        var smallWidth = (width + factor - 1) / factor;
        var smallHeight = (height + factor - 1) / factor;
        var length = checked(smallWidth * smallHeight);
        // Reduction and expansion use the box pass's scratch space for rows.
        var capacity = checked(length + Math.Max(length, 3 * width));
        Vector4[]? rented = null;
        Span<Vector4> work = capacity <= 64 ? stackalloc Vector4[capacity] : (rented = ArrayPool<Vector4>.Shared.Rent(capacity));
        try
        {
            var small = work[..length];
            var scratch = work[length..];
            Reduce(image, small, scratch[..width], factor, smallWidth, edge);
            BoxBlur(small, scratch[..length], smallWidth, smallHeight, sigma / factor, edge);
            Expand(small, image, scratch, factor, smallWidth, smallHeight);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<Vector4>.Shared.Return(rented);
            }
        }
    }

    internal static void GaussianBlur(Image<Rgba32> image, float sigma, BlurEdge edge)
    {
#if STARLING_BLOOD
        if (sigma > 0 && sigma < ReducedSigma && image.Frames.Count == 1 && TryBloodBlur(image, sigma, edge))
        {
            return;
        }
#endif
        if (edge == BlurEdge.Mirror)
        {
            image.Mutate(ctx => ctx.GaussianBlur(image.Bounds, sigma, BorderWrappingMode.Mirror, BorderWrappingMode.Mirror));
            return;
        }

        image.Mutate(ctx => ctx.GaussianBlur(sigma));
    }

    /// <summary>How far the blur spreads a pixel, in the units of <paramref name="sigma"/>.</summary>
    public static double Extent(double sigma) => sigma > 0 ? Math.Ceiling(3 * sigma) : 0;

    // Area average of each factor-by-factor block, premultiplied. A block
    // cut by the image edge averages the pixels it has under Clamp and
    // Mirror, and counts the missing ones as transparent otherwise.
    private static void Reduce(Image<Rgba32> image, Span<Vector4> small, Span<Vector4> row, int factor, int smallWidth, BlurEdge edge)
    {
        var pixels = image.Frames.RootFrame.PixelBuffer;
        small.Clear();
        for (var y = 0; y < image.Height; y++)
        {
            var source = pixels.DangerousGetRowSpan(y);
            PixelOperations<Rgba32>.Instance.ToVector4(Configuration.Default, source, row, PixelConversionModifiers.Premultiply);
            var target = small.Slice((y / factor) * smallWidth, smallWidth);
            var x = 0;
            for (var column = 0; column < target.Length; column++)
            {
                var end = Math.Min(x + factor, row.Length);
                var sum = target[column];
                for (; x < end; x++)
                {
                    sum += row[x];
                }
                target[column] = sum;
            }
        }

        if (edge == BlurEdge.Transparent)
        {
            var full = 1f / (factor * factor);
            for (var i = 0; i < small.Length; i++)
            {
                small[i] *= full;
            }
            return;
        }

        // Only the final block in each dimension can be partial.
        var index = 0;
        for (var y = 0; y < image.Height; y += factor)
        {
            var rows = Math.Min(factor, image.Height - y);
            for (var x = 0; x < image.Width; x += factor)
            {
                small[index++] /= rows * Math.Min(factor, image.Width - x);
            }
        }
    }

    private readonly record struct Column(int Left, int Right, float Fraction);

    // Bilinear upscale with pixel centres aligned. Consecutive output rows
    // share one or both horizontally interpolated rows.
    private static void Expand(ReadOnlySpan<Vector4> source, Image<Rgba32> image, Span<Vector4> scratch, int factor, int smallWidth, int smallHeight)
    {
        var width = image.Width;
        var pixels = image.Frames.RootFrame.PixelBuffer;
        var row = scratch[..width];
        var upper = scratch.Slice(width, width);
        var lower = scratch.Slice(2 * width, width);
        Column[]? rented = null;
        Span<Column> columns = width <= 64 ? stackalloc Column[width] : (rented = ArrayPool<Column>.Shared.Rent(width)).AsSpan(0, width);
        try
        {
            for (var x = 0; x < width; x++)
            {
                var u = Math.Clamp(((x + 0.5f) / factor) - 0.5f, 0, smallWidth - 1);
                var left = (int)u;
                columns[x] = new Column(left, Math.Min(left + 1, smallWidth - 1), u - left);
            }

            Interpolate(source[..smallWidth], columns, lower);
            var previous = -1;
            for (var y = 0; y < image.Height; y++)
            {
                var v = Math.Clamp(((y + 0.5f) / factor) - 0.5f, 0, smallHeight - 1);
                var top = (int)v;
                if (top != previous)
                {
                    var swap = upper;
                    upper = lower;
                    lower = swap;
                    var bottom = Math.Min(top + 1, smallHeight - 1);
                    Interpolate(source.Slice(bottom * smallWidth, smallWidth), columns, lower);
                    previous = top;
                }

                var fraction = v - top;
                for (var x = 0; x < row.Length; x++)
                {
                    row[x] = Vector4.Lerp(upper[x], lower[x], fraction);
                }

                var destination = pixels.DangerousGetRowSpan(y);
                PixelOperations<Rgba32>.Instance.FromVector4Destructive(Configuration.Default, row, destination, PixelConversionModifiers.Premultiply);
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<Column>.Shared.Return(rented);
            }
        }

        static void Interpolate(ReadOnlySpan<Vector4> pixels, ReadOnlySpan<Column> columns, Span<Vector4> result)
        {
            for (var x = 0; x < columns.Length; x++)
            {
                var column = columns[x];
                result[x] = Vector4.Lerp(pixels[column.Left], pixels[column.Right], column.Fraction);
            }
        }
    }

    /// <summary>
    /// Three box blurs per axis whose combined variance equals σ², each in
    /// time linear in the pixel count whatever the radius.
    /// </summary>
    private static void BoxBlur(Span<Vector4> pixels, Span<Vector4> scratch, int width, int height, float sigma, BlurEdge edge)
    {
        Span<int> radii = stackalloc int[3];
        BoxRadii(sigma, radii);
        foreach (var radius in radii)
        {
            if (radius == 0)
            {
                continue;
            }

            Horizontal(pixels, scratch, width, radius, edge);
            Vertical(scratch, pixels, width, height, radius, edge);
        }
    }

    // Box widths of three passes that together match the variance of the Gaussian.
    private static void BoxRadii(float sigma, Span<int> radii)
    {
        var ideal = Math.Sqrt((12 * sigma * sigma / 3) + 1);
        var lower = (int)Math.Floor(ideal);
        if (lower % 2 == 0)
        {
            lower--;
        }

        var upper = lower + 2;
        var lowerCount = (int)Math.Round(((12 * sigma * sigma) - (3 * lower * lower) - (12 * lower) - 9) / ((-4.0 * lower) - 4));
        for (var i = 0; i < 3; i++)
        {
            radii[i] = ((i < lowerCount ? lower : upper) - 1) / 2;
        }
    }

    private static void Horizontal(ReadOnlySpan<Vector4> source, Span<Vector4> target, int width, int radius, BlurEdge edge)
    {
        var scale = 1f / (2 * radius + 1);
        for (var offset = 0; offset < source.Length; offset += width)
        {
            var row = source.Slice(offset, width);
            var output = target.Slice(offset, width);
            var sum = Vector4.Zero;
            for (var x = -radius; x <= radius; x++)
            {
                sum += Pixel(row, x, edge);
            }

            for (var x = 0; x < width; x++)
            {
                output[x] = sum * scale;
                sum += Pixel(row, x + radius + 1, edge) - Pixel(row, x - radius, edge);
            }
        }
    }

    // Walk contiguous rows even in the vertical pass. The last output row
    // holds the column sums until it is time to write the last pixels.
    private static void Vertical(ReadOnlySpan<Vector4> source, Span<Vector4> target, int width, int height, int radius, BlurEdge edge)
    {
        var sums = target[^width..];
        sums.Clear();
        for (var y = -radius; y <= radius; y++)
        {
            var row = Row(source, y, width, height, edge);
            for (var x = 0; x < row.Length; x++)
            {
                sums[x] += row[x];
            }
        }

        var scale = 1f / (2 * radius + 1);
        for (var y = 0; y < height - 1; y++)
        {
            var output = target.Slice(y * width, width);
            var entering = Row(source, y + radius + 1, width, height, edge);
            var leaving = Row(source, y - radius, width, height, edge);
            for (var x = 0; x < width; x++)
            {
                output[x] = sums[x] * scale;
                var added = entering.IsEmpty ? Vector4.Zero : entering[x];
                var removed = leaving.IsEmpty ? Vector4.Zero : leaving[x];
                sums[x] += added - removed;
            }
        }

        for (var x = 0; x < sums.Length; x++)
        {
            sums[x] *= scale;
        }
    }

    // The pixel at index i of a line of pixels extended past its ends by edge.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 Pixel(ReadOnlySpan<Vector4> line, int i, BlurEdge edge)
        => (uint)i < (uint)line.Length ? line[i] : edge switch
        {
            BlurEdge.Clamp => line[i < 0 ? 0 : line.Length - 1],
            BlurEdge.Mirror => line[Reflect(i, line.Length)],
            _ => Vector4.Zero,
        };

    // Row y of a width-by-height image extended past its edges by edge, or
    // empty for a transparent row.
    private static ReadOnlySpan<Vector4> Row(ReadOnlySpan<Vector4> source, int y, int width, int height, BlurEdge edge)
    {
        if ((uint)y >= (uint)height)
        {
            y = edge switch
            {
                BlurEdge.Clamp => y < 0 ? 0 : height - 1,
                BlurEdge.Mirror => Reflect(y, height),
                _ => -1,
            };

            if (y < 0)
            {
                return default;
            }
        }

        return source.Slice(y * width, width);
    }

    // Index i reflected into [0, length) with the edge element repeated.
    private static int Reflect(int i, int length)
    {
        var period = 2 * length;
        var m = ((i % period) + period) % period;
        return m < length ? m : period - 1 - m;
    }
}
