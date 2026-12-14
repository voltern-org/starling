// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Runtime.InteropServices;

namespace Starling.Paint.Canvas;

/// <summary>An approximate Gaussian blur of a single channel: three box blurs
/// per axis, each in time linear in the pixel count whatever the radius.</summary>
internal static class CanvasBlur
{
    /// <summary>The largest standard deviation applied. It bounds how far a
    /// shadow layer extends past its shape.</summary>
    public const double MaxSigma = 128;

    public static void Blur(Span<byte> channel, int width, int height, double sigma)
    {
        if (!(sigma > 0) || width == 0 || height == 0)
        {
            return;
        }

        Span<int> radii = stackalloc int[3];
        BoxRadii(Math.Min(sigma, MaxSigma), radii);
        if (radii[^1] == 0)
        {
            return;
        }

        var rows = Math.Min(height, 2 * radii[^1] + 1);
        var length = checked(width * (rows + sizeof(ushort) + 1));
        byte[]? rented = null;
        Span<byte> scratch = length <= 512 ? stackalloc byte[length] : (rented = ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length);
        try
        {
            foreach (var radius in radii)
            {
                if (radius != 0)
                {
                    BoxPass(channel, scratch, width, height, radius);
                }
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>How far the blur spreads a pixel.</summary>
    public static int Extent(double sigma) => sigma > 0 ? (int)Math.Ceiling(3 * Math.Min(sigma, MaxSigma)) : 0;

    // Box widths whose three passes match the variance of the Gaussian.
    private static void BoxRadii(double sigma, Span<int> radii)
    {
        var ideal = Math.Sqrt(12 * sigma * sigma / 3 + 1);
        var lower = (int)Math.Floor(ideal);
        if (lower % 2 == 0)
        {
            lower--;
        }

        var upper = lower + 2;
        var m = (int)Math.Round((12 * sigma * sigma - 3 * lower * lower - 12 * lower - 9) / (-4.0 * lower - 4));
        for (var i = 0; i < 3; i++)
        {
            radii[i] = ((i < m ? lower : upper) - 1) / 2;
        }
    }

    // Keep only the horizontal rows in the current vertical window.
    // The oldest row leaves before its slot receives another row.
    private static void BoxPass(Span<byte> channel, Span<byte> scratch, int width, int height, int radius)
    {
        var window = 2 * radius + 1;
        var sums = MemoryMarshal.Cast<byte, ushort>(scratch[..(width * sizeof(ushort))]);
        var padding = scratch.Slice(width * sizeof(ushort), width);
        var rows = scratch[(width * (sizeof(ushort) + 1))..];
        sums.Clear();
        padding.Clear();

        // The window is odd and at most 257. A sum fits in 16 bits.
        // Rounding the reciprocal to 24 bits cannot cross a half-integer:
        // 65535 * (window - 1) < 2^24.
        var scale = ((1u << 24) + (uint)radius) / (uint)window;
        for (var y = 0; y < Math.Min(height, radius); y++)
        {
            var row = rows.Slice(y * width, width);
            Horizontal(channel.Slice(y * width, width), row, radius, scale);
            for (var x = 0; x < width; x++)
            {
                sums[x] += row[x];
            }
        }

        for (var y = 0; y < height; y++)
        {
            var entering = padding;
            if (y + radius < height)
            {
                entering = rows.Slice((y + radius) % window * width, width);
                Horizontal(channel.Slice((y + radius) * width, width), entering, radius, scale);
            }
            var leaving = y < radius ? padding : rows.Slice((y - radius) % window * width, width);
            var output = channel.Slice(y * width, width);
            for (var x = 0; x < width; x++)
            {
                var sum = sums[x] + entering[x];
                output[x] = Average(sum, scale);
                sums[x] = (ushort)(sum - leaving[x]);
            }
        }
    }

    private static void Horizontal(ReadOnlySpan<byte> source, Span<byte> output, int radius, uint scale)
    {
        var sum = 0;
        for (var x = 0; x < Math.Min(radius, source.Length); x++)
        {
            sum += source[x];
        }

        for (var x = 0; x < source.Length; x++)
        {
            if (x + radius < source.Length)
            {
                sum += source[x + radius];
            }
            output[x] = Average(sum, scale);
            if (x >= radius)
            {
                sum -= source[x - radius];
            }
        }
    }

    private static byte Average(int sum, uint scale) => (byte)(((uint)sum * scale + (1u << 23)) >> 24);
}
