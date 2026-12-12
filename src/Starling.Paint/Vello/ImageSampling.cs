// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Starling.Paint.Vello;

internal sealed class ImageSampler : Brush
{
    private readonly RasterSurface _source;
    private readonly Rectangle _bounds;
    private readonly double _ux, _uy, _u0, _vx, _vy, _v0;
    private readonly double _radiusU, _radiusV;
    private RowCache? _cache;

    // Adjacent rows occupy opposite slots, including when the image is flipped.
    private sealed class RowCache(int x, int width)
    {
        public int X { get; } = x;
        public double[] Widths { get; } = new double[width];
        // Planar channels let each SIMD lane filter and blend one output pixel.
        public float[][] Samples { get; } = [new float[4 * width], new float[4 * width]];
        public int[] Rows { get; } = [-1, -1];
    }

    public ImageSampler(RasterSurface source, Rectangle sourceRect, RectangleF destination, Matrix4x4 transform)
    {
        _source = source;
        _bounds = sourceRect;

        // Invert the canvas affine transform once, then map device pixel centres
        // directly into the source. Perspective layers have a separate plane warp.
        var determinant = ((double)transform.M11 * transform.M22) - ((double)transform.M12 * transform.M21);
        if (determinant == 0 || destination.Width == 0 || destination.Height == 0 || sourceRect.Width <= 0 || sourceRect.Height <= 0)
        {
            return;
        }

        var scaleU = sourceRect.Width / (double)destination.Width;
        var scaleV = sourceRect.Height / (double)destination.Height;
        _ux = transform.M22 * scaleU / determinant;
        _uy = -transform.M21 * scaleU / determinant;
        _vx = -transform.M12 * scaleV / determinant;
        _vy = transform.M11 * scaleV / determinant;
        _u0 = sourceRect.X - (destination.X * scaleU) + ((0.5 - transform.M41) * _ux) + ((0.5 - transform.M42) * _uy);
        _v0 = sourceRect.Y - (destination.Y * scaleV) + ((0.5 - transform.M41) * _vx) + ((0.5 - transform.M42) * _vy);

        // A one-texel box interpolates bilinearly. On reduced axes, approximate
        // the device pixel footprint with a wider axis-aligned box.
        _radiusU = 0.5 * Math.Max(1, Math.Sqrt((_ux * _ux) + (_uy * _uy)));
        _radiusV = 0.5 * Math.Max(1, Math.Sqrt((_vx * _vx) + (_vy * _vy)));
    }

    // Large upscales reuse adjacent scanlines through a mutable row cache.
    private bool UsesRowCache => Math.Abs(_vy) <= 0.25 && _radiusU == 0.5;

    internal bool CanSampleIndependently(RasterSurface target) =>
        !UsesRowCache && !_source.Overlaps(target);

    internal override void Apply(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, int y, float opacity)
    {
        if (_radiusU == 0 || !double.IsFinite(_u0) || !double.IsFinite(_v0) || !coverage.ContainsAnyExcept((byte)0))
        {
            return;
        }

        var scale = opacity / 255f;
        if (_vx == 0 && _uy == 0)
        {
            var v = Math.Clamp(_v0 + (y * _vy), _bounds.Top, _bounds.Bottom);
            var top = Math.Max(_bounds.Top, v - _radiusV);
            var bottom = Math.Min(_bounds.Bottom, v + _radiusV);
            if (bottom <= (int)top + 2)
            {
                ApplyRows(destination, coverage, x, scale, top, bottom);
                return;
            }
        }

        for (var i = 0; i < coverage.Length; i++)
        {
            if (coverage[i] != 0)
            {
                PixelBlend.Over(ref destination[i], Sample(x + i, y), coverage[i] * scale);
            }
        }
    }

    private void ApplyRows(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, float scale, double top, double bottom)
    {
        var firstY = (int)top;
        var row = _source.Row(firstY);
        var next = bottom > firstY + 1 ? _source.Row(firstY + 1) : default;
        var firstWeight = (float)(Math.Min(firstY + 1, bottom) - Math.Max(firstY, top));
        var secondWeight = (float)(bottom - (firstY + 1));

        // At least four output rows per texel amortize the two scanlines (40 bytes per column).
        if (!next.IsEmpty && UsesRowCache && coverage.Length is >= 16 and <= 8192 &&
            (_cache is null || (_cache.X == x && _cache.Widths.Length == coverage.Length)) &&
            !destination.Overlaps(row) && !destination.Overlaps(next))
        {
            var cache = _cache ??= new RowCache(x, coverage.Length);
            var first = CachedRow(cache, row, firstY);
            var second = CachedRow(cache, next, firstY + 1);
            BlendCached(destination, coverage, scale, cache.Widths, bottom - top, first, second, firstWeight, secondWeight);

            return;
        }

        if (_cache is not null)
        {
            _cache.Rows.AsSpan().Fill(-1);
        }

        var start = _u0 + x - 0.5;
        if (next.IsEmpty && _ux == 1 && _u0 == Math.Floor(_u0) + 0.5 &&
            start >= _bounds.Left && start + coverage.Length <= _bounds.Right)
        {
            BlendAligned(destination, row.Slice((int)start, coverage.Length), coverage, scale);
            return;
        }

        for (var i = 0; i < coverage.Length; i++)
        {
            if (coverage[i] == 0)
            {
                continue;
            }

            var (left, right) = HorizontalBounds(x + i);
            Rgba32 pixel;
            if (next.IsEmpty && right <= (int)left + 1)
            {
                pixel = row[(int)left];
            }
            else
            {
                var sum = Horizontal(row, left, right) * firstWeight;
                if (!next.IsEmpty)
                {
                    sum += Horizontal(next, left, right) * secondWeight;
                }

                pixel = Normalize(sum, (right - left) * (bottom - top));
            }

            PixelBlend.Over(ref destination[i], pixel, coverage[i] * scale);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (double Left, double Right) HorizontalBounds(int x)
    {
        // Incrementing u would accumulate drift at texel boundaries.
        var u = Math.Clamp(_u0 + (x * _ux), _bounds.Left, _bounds.Right);
        return (Math.Max(_bounds.Left, u - _radiusU), Math.Min(_bounds.Right, u + _radiusU));
    }

    private float[] CachedRow(RowCache cache, ReadOnlySpan<Rgba32> row, int y)
    {
        var slot = y & 1;
        var samples = cache.Samples[slot];
        if (cache.Rows[slot] != y)
        {
            var width = cache.Widths.Length;
            for (var i = 0; i < width; i++)
            {
                var (left, right) = HorizontalBounds(cache.X + i);
                var sample = Horizontal(row, left, right);
                samples[i] = sample.W;
                samples[width + i] = sample.X;
                samples[(2 * width) + i] = sample.Y;
                samples[(3 * width) + i] = sample.Z;
                cache.Widths[i] = right - left;
            }

            cache.Rows[slot] = y;
        }

        return samples;
    }

    private static void BlendCached(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, float scale,
        double[] widths, double height, float[] first, float[] second, float firstWeight, float secondWeight)
    {
        var width = widths.Length;
        var output = MemoryMarshal.Cast<Rgba32, Vector<uint>>(destination);
        var mask = new Vector<uint>(0xff000000u);
        var vectorize = BitConverter.IsLittleEndian && Vector.IsHardwareAccelerated && scale == 1 / 255f;
        var i = 0;
        while (i < width)
        {
            var end = Math.Min(i + Vector<float>.Count, width);
            var block = i / Vector<float>.Count;
            if (vectorize && end - i == Vector<float>.Count && (output[block] & mask) == mask &&
                !coverage.Slice(i, Vector<float>.Count).ContainsAnyExcept((byte)255))
            {
                var alpha = Interpolate(i);
                if (alpha != Vector<float>.Zero)
                {
                    // Round the area to float only after multiplying, as in Normalize.
                    var area = Vector.Narrow(new Vector<double>(widths, i) * height,
                        new Vector<double>(widths, i + Vector<double>.Count) * height);
                    var divisor = Vector.ConditionalSelect(Vector.Equals(alpha, Vector<float>.Zero), Vector<float>.One, alpha);
                    var pixels = Pack(Interpolate(i + width) / divisor)
                        | (Pack(Interpolate(i + (2 * width)) / divisor) << 8)
                        | (Pack(Interpolate(i + (3 * width)) / divisor) << 16)
                        | (Pack(alpha / area) << 24);
                    output[block] = BlendOpaque(pixels, output[block]) | mask;
                }

                i = end;
                continue;
            }

            for (; i < end; i++)
            {
                if (coverage[i] == 0 || (first[i] == 0 && second[i] == 0))
                {
                    continue;
                }

                var sum = (SampleAt(first, i) * firstWeight) + (SampleAt(second, i) * secondWeight);
                var pixel = Normalize(sum, widths[i] * height);
                PixelBlend.Over(ref destination[i], pixel, coverage[i] * scale);
            }
        }

        Vector<float> Interpolate(int offset) =>
            (new Vector<float>(first, offset) * firstWeight) + (new Vector<float>(second, offset) * secondWeight);

        static Vector<uint> Pack(Vector<float> channel) =>
            Vector.ConvertToUInt32((Vector.Min(channel, Vector<float>.One) * 255f) + new Vector<float>(0.5f));

        Vector4 SampleAt(float[] row, int offset) =>
            new(row[offset + width], row[offset + (2 * width)], row[offset + (3 * width)], row[offset]);
    }

    private static void BlendAligned(Span<Rgba32> destination, ReadOnlySpan<Rgba32> source, ReadOnlySpan<byte> coverage, float scale)
    {
        var i = 0;
        if (scale == 1 / 255f && Vector.IsHardwareAccelerated && !coverage.ContainsAnyExcept((byte)255) && !destination.Overlaps(source))
        {
            var blocks = MemoryMarshal.Cast<Rgba32, Vector<uint>>(source);
            var output = MemoryMarshal.Cast<Rgba32, Vector<uint>>(destination);
            var mask = new Vector<uint>(BitConverter.IsLittleEndian ? 0xff000000u : 0xffu);
            for (var block = 0; block < blocks.Length; block++, i += Vector<uint>.Count)
            {
                var pixels = blocks[block];
                var alpha = pixels & mask;
                if (alpha == Vector<uint>.Zero)
                {
                    continue;
                }

                if (alpha == mask)
                {
                    output[block] = pixels;
                }
                else if ((output[block] & mask) == mask)
                {
                    output[block] = BlendOpaque(pixels, output[block]) | mask;
                }
                else
                {
                    var end = i + Vector<uint>.Count;
                    for (var j = i; j < end; j++)
                    {
                        if (source[j].A != 0)
                        {
                            PixelBlend.Over(ref destination[j], source[j], 1);
                        }
                    }
                }
            }
        }

        for (; i < coverage.Length; i++)
        {
            if (coverage[i] != 0 && source[i].A != 0)
            {
                PixelBlend.Over(ref destination[i], source[i], coverage[i] * scale);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> BlendOpaque(Vector<uint> source, Vector<uint> destination)
    {
        // Each 16-bit lane holds one channel. Pair R with B and G with A.
        var alpha = BitConverter.IsLittleEndian ? source >> 24 : source & new Vector<uint>(255);
        var weights = Vector.AsVectorUInt16(alpha | (alpha << 16));
        var foreground = Vector.AsVectorUInt16(source);
        var background = Vector.AsVectorUInt16(destination);
        var low = new Vector<ushort>(255);
        var even = BlendPair(foreground & low, background & low, weights);
        var odd = BlendPair(foreground >> 8, background >> 8, weights);
        return Vector.AsVectorUInt32(even | (odd << 8));
    }

    private static Vector<ushort> BlendPair(Vector<ushort> source, Vector<ushort> destination, Vector<ushort> alpha)
    {
        // With an opaque destination the divisor is 255. Round to nearest without division.
        var sum = (source * alpha) + (destination * (new Vector<ushort>(255) - alpha)) + new Vector<ushort>(128);
        return (sum + (sum >> 8)) >> 8;
    }

    internal Rgba32 Sample(int x, int y)
    {
        var u = Math.Clamp(_u0 + (x * _ux) + (y * _uy), _bounds.X, _bounds.X + _bounds.Width);
        var v = Math.Clamp(_v0 + (x * _vx) + (y * _vy), _bounds.Y, _bounds.Y + _bounds.Height);
        var left = Math.Max(_bounds.X, u - _radiusU);
        var top = Math.Max(_bounds.Y, v - _radiusV);
        var right = Math.Min(_bounds.X + _bounds.Width, u + _radiusU);
        var bottom = Math.Min(_bounds.Y + _bounds.Height, v + _radiusV);
        var firstX = (int)left;
        var firstY = (int)top;
        if (right <= firstX + 1 && bottom <= firstY + 1)
        {
            return _source[firstX, firstY];
        }

        var sum = Vector4.Zero;
        for (var sy = firstY; sy < bottom; sy++)
        {
            var horizontal = Horizontal(_source.Row(sy), left, right);
            sum += horizontal * (float)(Math.Min(sy + 1, bottom) - Math.Max(sy, top));
        }

        return Normalize(sum, (right - left) * (bottom - top));
    }

    // Filter in premultiplied space so hidden RGB cannot tint translucent edges.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 Horizontal(ReadOnlySpan<Rgba32> row, double left, double right)
    {
        var sum = Vector4.Zero;
        for (var sx = (int)left; sx < right; sx++)
        {
            var pixel = row[sx];
            if (pixel.A == 0)
            {
                continue;
            }

            var weight = (float)(Math.Min(sx + 1, right) - Math.Max(sx, left));
            var color = pixel.ToScaledVector4();
            var alpha = color.W;
            color.W = 1;
            sum += color * (alpha * weight);
        }

        return sum;
    }

    private static Rgba32 Normalize(Vector4 sum, double area)
    {
        if (sum.W == 0)
        {
            return default;
        }

        var result = sum / sum.W;
        result.W = sum.W / (float)area;
        return Rgba32.FromScaledVector4(result);
    }
}
