// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Paint.Vello;

internal sealed class ImageSampler : Brush
{
    private readonly RasterSurface _source;
    private readonly Rectangle _bounds;
    private readonly double _ux, _uy, _u0, _vx, _vy, _v0;
    private readonly double _radiusU, _radiusV;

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

    internal override void Apply(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, int y, float opacity)
    {
        if (_radiusU == 0 || !double.IsFinite(_u0) || !double.IsFinite(_v0))
        {
            return;
        }

        for (var i = 0; i < coverage.Length; i++)
        {
            if (coverage[i] != 0)
            {
                PixelBlend.Over(ref destination[i], Sample(x + i, y), coverage[i] * (opacity / 255f));
            }
        }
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

        // Filter in premultiplied space so hidden RGB cannot tint translucent edges.
        var sum = Vector4.Zero;
        for (var sy = firstY; sy < bottom; sy++)
        {
            var row = _source.Row(sy);
            var horizontal = Vector4.Zero;
            for (var sx = firstX; sx < right; sx++)
            {
                var weight = (float)(Math.Min(sx + 1, right) - Math.Max(sx, left));
                var color = row[sx].ToScaledVector4();
                var alpha = color.W;
                color.W = 1;
                horizontal += color * (alpha * weight);
            }

            sum += horizontal * (float)(Math.Min(sy + 1, bottom) - Math.Max(sy, top));
        }

        if (sum.W == 0)
        {
            return default;
        }

        var result = sum / sum.W;
        result.W = sum.W / (float)((right - left) * (bottom - top));
        return Rgba32.FromScaledVector4(result);
    }
}
