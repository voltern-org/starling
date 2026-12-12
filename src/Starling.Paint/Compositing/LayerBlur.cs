// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Starling.Paint.Vello;

namespace Starling.Paint.Compositing;

/// <summary>What a blur reads past the edge of the image.</summary>
internal enum BlurEdge
{
    Unknown = 0,

    /// <summary>Transparent black, for a layer padded to hold the blur's spread.</summary>
    Transparent,

    /// <summary>The nearest edge pixel, for a patch cut out of a larger surface.</summary>
    Clamp,
}

/// <summary>
/// Gaussian blur of an RGBA layer in premultiplied alpha. Small deviations run
/// the exact separable Gaussian. Larger ones average the layer down, blur
/// with three box passes per axis whose variance matches the Gaussian, and
/// scale back up, so the cost no longer grows with the radius.
/// </summary>
internal static class LayerBlur
{
    // At and above this deviation in device pixels the blur works on a
    // reduced copy. The image it produces is low-passed enough that the
    // bilinear upscale adds no visible error.
    private const float ReducedSigma = 8f;

    // The reduced copy keeps at least this deviation, so its box passes stay
    // wide enough to approximate the Gaussian closely.
    private const float MinReducedSigma = 4f;

    private const int MaxReduction = 16;

    public static void Blur(RasterSurface image, float sigma, BlurEdge edge)
    {
        if (!(sigma > 0) || image.Width == 0 || image.Height == 0)
        {
            return;
        }

        if (sigma < ReducedSigma)
        {
            Gaussian(image, sigma, edge);
            return;
        }

        var factor = Math.Clamp((int)MathF.Floor(sigma / MinReducedSigma), 1, MaxReduction);
        var width = image.Width;
        var height = image.Height;
        var smallWidth = (width + factor - 1) / factor;
        var smallHeight = (height + factor - 1) / factor;
        var length = smallWidth * smallHeight;
        // Each worker reuses two expanded scanlines. Limit scratch space for wide images.
        var bands = Math.Max(1, Math.Min(Math.Min(Environment.ProcessorCount, smallHeight),
            Math.Min(width * height / (1 << 17), (1 << 17) / width)));
        var small = ArrayPool<Vector4>.Shared.Rent(length);
        var scratch = ArrayPool<Vector4>.Shared.Rent(Math.Max(length, 2 * width * bands));
        try
        {
            ForBands(bands, smallHeight, (_, start, stop) => Reduce(image, small, factor, smallWidth, edge, start, stop));
            BoxBlur(small.AsSpan(0, length), scratch.AsSpan(0, length), smallWidth, smallHeight, sigma / factor, edge);
            Expand(small, scratch, image, factor, smallWidth, smallHeight, bands);
        }
        finally
        {
            ArrayPool<Vector4>.Shared.Return(small);
            ArrayPool<Vector4>.Shared.Return(scratch);
        }
    }

    /// <summary>How far the blur spreads a pixel, in the units of <paramref name="sigma"/>.</summary>
    public static double Extent(double sigma) => sigma > 0 ? Math.Ceiling(3 * sigma) : 0;

    private static void Gaussian(RasterSurface image, float sigma, BlurEdge edge)
    {
        var radius = (int)Extent(sigma);
        Span<float> kernel = stackalloc float[(2 * radius) + 1];
        var total = 0f;
        for (var i = 0; i < kernel.Length; i++)
        {
            var distance = (i - radius) / sigma;
            kernel[i] = MathF.Exp(-0.5f * distance * distance);
            total += kernel[i];
        }

        for (var i = 0; i < kernel.Length; i++)
        {
            kernel[i] /= total;
        }

        // Keep only the horizontally blurred rows needed by the vertical pass.
        // A row can be overwritten in the surface once it enters the ring.
        var width = image.Width;
        var rows = Math.Min(kernel.Length, image.Height);
        var rented = ArrayPool<Vector4>.Shared.Rent(checked(((rows + 1) * width) + (2 * radius)));
        try
        {
            var padded = rented.AsSpan(rows * width, width + (2 * radius));
            var work = padded.Slice(radius, width);
            padded[..radius].Clear();
            padded[^radius..].Clear();
            var next = 0;
            for (var y = 0; y < image.Height; y++)
            {
                while (next <= y + radius && next < image.Height)
                {
                    var source = image.Row(next);
                    var horizontal = rented.AsSpan((next % rows) * width, width);
                    for (var x = 0; x < width; x++)
                    {
                        work[x] = FromPixel(source[x]);
                    }

                    if (edge == BlurEdge.Clamp)
                    {
                        padded[..radius].Fill(work[0]);
                        padded[^radius..].Fill(work[^1]);
                    }

                    horizontal.Clear();
                    for (var i = 0; i < kernel.Length; i++)
                    {
                        Accumulate(horizontal, padded.Slice(i, width), kernel[i]);
                    }

                    next++;
                }

                work.Clear();
                for (var i = 0; i < kernel.Length; i++)
                {
                    var index = y + i - radius;
                    if (edge == BlurEdge.Transparent && (uint)index >= (uint)image.Height)
                    {
                        continue;
                    }

                    var row = Math.Clamp(index, 0, image.Height - 1) % rows;
                    var horizontal = rented.AsSpan(row * width, width);
                    Accumulate(work, horizontal, kernel[i]);
                }

                var target = image.Row(y);
                for (var x = 0; x < width; x++)
                {
                    target[x] = ToPixel(work[x]);
                }
            }
        }
        finally
        {
            ArrayPool<Vector4>.Shared.Return(rented);
        }
    }

    // Vectorize across pixels so each sum keeps the kernel's addition order.
    private static void Accumulate(Span<Vector4> target, ReadOnlySpan<Vector4> source, float weight)
    {
        var sums = MemoryMarshal.Cast<Vector4, Vector<float>>(target);
        var pixels = MemoryMarshal.Cast<Vector4, Vector<float>>(source);
        for (var i = 0; i < sums.Length; i++)
        {
            sums[i] += pixels[i] * weight;
        }

        for (var x = sums.Length * (Vector<float>.Count / 4); x < target.Length; x++)
        {
            target[x] += source[x] * weight;
        }
    }

    private static void ForBands(int bands, int height, Action<int, int, int> process)
    {
        if (bands == 1)
        {
            process(0, 0, height);
        }
        else
        {
            Parallel.For(0, bands, band => process(band,
                (int)((long)band * height / bands), (int)((long)(band + 1) * height / bands)));
        }
    }

    // Area average of each factor-by-factor block, premultiplied. A block
    // cut by the image edge averages the pixels it has under Clamp and counts
    // the missing ones as transparent otherwise.
    private static void Reduce(RasterSurface image, Vector4[] small, int factor, int smallWidth, BlurEdge edge, int start, int stop)
    {
        var full = 1f / (factor * factor);
        for (var y = start; y < stop; y++)
        {
            var target = small.AsSpan(y * smallWidth, smallWidth);
            target.Clear();
            var rows = Math.Min(factor, image.Height - (y * factor));
            for (var dy = 0; dy < rows; dy++)
            {
                var row = image.Row((y * factor) + dy);
                for (var x = 0; x < smallWidth; x++)
                {
                    var sum = target[x];
                    var end = Math.Min((x + 1) * factor, row.Length);
                    for (var i = x * factor; i < end; i++)
                    {
                        sum += FromPixel(row[i]);
                    }

                    target[x] = sum;
                }
            }

            for (var x = 0; x < smallWidth; x++)
            {
                var columns = Math.Min(factor, image.Width - (x * factor));
                target[x] = edge == BlurEdge.Clamp ? target[x] / (rows * columns) : target[x] * full;
            }
        }
    }

    // Bilinear upscale of the reduced copy back over the whole image, with
    // pixel centres aligned, then back to straight alpha.
    private static void Expand(Vector4[] source, Vector4[] scratch, RasterSurface image, int factor, int smallWidth, int smallHeight, int bands)
    {
        var x0 = new int[image.Width];
        var x1 = new int[image.Width];
        var fx = new float[image.Width];
        for (var x = 0; x < image.Width; x++)
        {
            var u = Math.Clamp(((x + 0.5f) / factor) - 0.5f, 0, smallWidth - 1);
            x0[x] = (int)u;
            x1[x] = Math.Min(x0[x] + 1, smallWidth - 1);
            fx[x] = u - x0[x];
        }

        ForBands(bands, image.Height, (band, start, stop) =>
        {
            var cache = scratch.AsSpan(2 * band * image.Width, 2 * image.Width);
            // Adjacent output rows share one or both horizontal interpolations.
            var next = 0;
            for (var y = start; y < stop; y++)
            {
                var row = image.Row(y);
                var v = Math.Clamp(((y + 0.5f) / factor) - 0.5f, 0, smallHeight - 1);
                var top = (int)v;
                var bottom = Math.Min(top + 1, smallHeight - 1);
                var fy = v - top;
                next = Math.Max(next, top);
                while (next <= bottom)
                {
                    var input = source.AsSpan(next * smallWidth, smallWidth);
                    var expanded = cache.Slice((next % 2) * row.Length, row.Length);
                    for (var x = 0; x < expanded.Length; x++)
                    {
                        expanded[x] = Vector4.Lerp(input[x0[x]], input[x1[x]], fx[x]);
                    }

                    next++;
                }

                var upper = cache.Slice((top % 2) * row.Length, row.Length);
                var lower = cache.Slice((bottom % 2) * row.Length, row.Length);
                for (var x = 0; x < row.Length; x++)
                {
                    row[x] = ToPixel(Vector4.Lerp(upper[x], lower[x], fy));
                }
            }
        });
    }

    // Match LayerComposite's scaling and rounding, but convert all four channels together.
    private static Vector4 FromPixel(Rgba32 pixel)
    {
        var bytes = Vector128.CreateScalar(Unsafe.BitCast<Rgba32, uint>(pixel)).AsByte();
        var channels = Vector128.WidenLower(Vector128.WidenLower(bytes)).AsInt32();
        var color = Vector128.ConvertToSingle(channels).AsVector4() / 255f;
        return (color * color.W) with { W = color.W };
    }

    private static Rgba32 ToPixel(Vector4 color)
    {
        if (!(color.W > 0))
        {
            return default;
        }

        var straight = (color / color.W) with { W = color.W };
        var scaled = (Vector4.Clamp(straight, Vector4.Zero, Vector4.One) * 255f) + new Vector4(0.5f);
        var channels = Vector128.ConvertToInt32Native(scaled.AsVector128());
        var shorts = Vector128.Narrow(channels, channels);
        var bytes = Vector128.Narrow(shorts, shorts).AsUInt32().ToScalar();
        return Unsafe.BitCast<uint, Rgba32>(bytes);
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

            BoxPass(pixels, scratch, width, height, radius, edge, horizontal: true);
            BoxPass(scratch, pixels, width, height, radius, edge, horizontal: false);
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

    private static void BoxPass(Span<Vector4> source, Span<Vector4> target, int width, int height, int radius, BlurEdge edge, bool horizontal)
    {
        var lines = horizontal ? height : width;
        var count = horizontal ? width : height;
        var stride = horizontal ? 1 : width;
        var scale = 1f / ((2 * radius) + 1);
        for (var line = 0; line < lines; line++)
        {
            var start = horizontal ? line * width : line;
            var sum = Vector4.Zero;
            for (var i = -radius; i <= radius; i++)
            {
                sum += At(source, start, stride, count, i, edge);
            }

            for (var i = 0; i < count; i++)
            {
                target[start + (i * stride)] = sum * scale;
                sum += At(source, start, stride, count, i + radius + 1, edge) - At(source, start, stride, count, i - radius, edge);
            }
        }
    }

    private static Vector4 At(Span<Vector4> source, int start, int stride, int count, int index, BlurEdge edge)
    {
        if ((uint)index < (uint)count)
        {
            return source[start + (index * stride)];
        }

        if (edge != BlurEdge.Clamp)
        {
            return Vector4.Zero;
        }

        return source[start + (Math.Clamp(index, 0, count - 1) * stride)];
    }
}
