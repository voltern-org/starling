// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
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
        var small = ArrayPool<Vector4>.Shared.Rent(length);
        var scratch = ArrayPool<Vector4>.Shared.Rent(length);
        try
        {
            Reduce(image, small, factor, smallWidth, smallHeight, edge);
            BoxBlur(small.AsSpan(0, length), scratch.AsSpan(0, length), smallWidth, smallHeight, sigma / factor, edge);
            Expand(small, image, factor, smallWidth, smallHeight);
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
        var rented = ArrayPool<Vector4>.Shared.Rent(checked((rows + 1) * width));
        try
        {
            var work = rented.AsSpan(rows * width, width);
            var next = 0;
            for (var y = 0; y < image.Height; y++)
            {
                while (next <= y + radius && next < image.Height)
                {
                    var source = image.Row(next);
                    var horizontal = rented.AsSpan((next % rows) * width, width);
                    for (var x = 0; x < width; x++)
                    {
                        work[x] = LayerComposite.Premultiply(source[x]);
                    }

                    for (var x = 0; x < width; x++)
                    {
                        var sum = Vector4.Zero;
                        for (var i = 0; i < kernel.Length; i++)
                        {
                            sum += At(work, 0, 1, width, x + i - radius, edge) * kernel[i];
                        }

                        horizontal[x] = sum;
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
                    for (var x = 0; x < width; x++)
                    {
                        work[x] += horizontal[x] * kernel[i];
                    }
                }

                var target = image.Row(y);
                for (var x = 0; x < width; x++)
                {
                    target[x] = LayerComposite.Unpremultiply(work[x]);
                }
            }
        }
        finally
        {
            ArrayPool<Vector4>.Shared.Return(rented);
        }
    }

    // Area average of each factor-by-factor block, premultiplied. A block
    // cut by the image edge averages the pixels it has under Clamp and counts
    // the missing ones as transparent otherwise.
    private static void Reduce(RasterSurface image, Vector4[] small, int factor, int smallWidth, int smallHeight, BlurEdge edge)
    {
        var length = smallWidth * smallHeight;
        Array.Clear(small, 0, length);
        var counts = edge == BlurEdge.Clamp ? new int[length] : null;
        for (var y = 0; y < image.Height; y++)
        {
            var row = image.Row(y);
            var target = (y / factor) * smallWidth;
            for (var x = 0; x < row.Length; x++)
            {
                small[target + (x / factor)] += LayerComposite.Premultiply(row[x]);
                if (counts is not null)
                {
                    counts[target + (x / factor)]++;
                }
            }
        }

        var full = 1f / (factor * factor);
        for (var i = 0; i < length; i++)
        {
            small[i] = counts is null ? small[i] * full : small[i] / Math.Max(1, counts[i]);
        }
    }

    // Bilinear upscale of the reduced copy back over the whole image, with
    // pixel centres aligned, then back to straight alpha.
    private static void Expand(Vector4[] source, RasterSurface image, int factor, int smallWidth, int smallHeight)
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

        for (var y = 0; y < image.Height; y++)
        {
            var row = image.Row(y);
            var v = Math.Clamp(((y + 0.5f) / factor) - 0.5f, 0, smallHeight - 1);
            var top = (int)v;
            var bottom = Math.Min(top + 1, smallHeight - 1);
            var fy = v - top;
            var topRow = top * smallWidth;
            var bottomRow = bottom * smallWidth;
            for (var x = 0; x < row.Length; x++)
            {
                var upper = Vector4.Lerp(source[topRow + x0[x]], source[topRow + x1[x]], fx[x]);
                var lower = Vector4.Lerp(source[bottomRow + x0[x]], source[bottomRow + x1[x]], fx[x]);
                row[x] = LayerComposite.Unpremultiply(Vector4.Lerp(upper, lower, fy));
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
