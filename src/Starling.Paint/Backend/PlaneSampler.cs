// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using Starling.Css.Transforms;
using Starling.Paint.Vello;

namespace Starling.Paint.Backend;

/// <summary>
/// The inverse of a plane map's homography: device (x, y, 1) to plane
/// numerators (u, v, w). The plane point is (u / w, v / w); it lies in front
/// of the viewer when <c>w × Sign</c> is positive.
/// </summary>
internal readonly record struct PlaneInverse(
    double A, double B, double C,
    double D, double E, double F,
    double G, double H, double I,
    double Sign)
{
    /// <summary>False when the plane is seen edge-on and maps to a line.</summary>
    public static bool TryCreate(in TransformMatrix map, out PlaneInverse inverse)
    {
        // The plane map is the 3x3 homography of columns 1, 2 and 4 over rows 1, 2 and 4.
        double a = map.M11, b = map.M21, c = map.M41;
        double d = map.M12, e = map.M22, f = map.M42;
        double g = map.M14, h = map.M24, i = map.M44;
        var ia = (e * i) - (f * h);
        var ib = (c * h) - (b * i);
        var ic = (b * f) - (c * e);
        var id = (f * g) - (d * i);
        var ie = (a * i) - (c * g);
        var iF = (c * d) - (a * f);
        var ig = (d * h) - (e * g);
        var ih = (b * g) - (a * h);
        var ii = (a * e) - (b * d);
        var det = (a * ia) + (b * id) + (c * ig);
        if (det == 0 || !double.IsFinite(det))
        {
            inverse = default;
            return false;
        }

        inverse = new PlaneInverse(ia, ib, ic, id, ie, iF, ig, ih, ii, Math.Sign(det));
        return true;
    }
}

/// <summary>
/// Resamples a plane layer for the perspective warp. Level 0 is the layer
/// itself; coarser levels are 2×2 box reductions in premultiplied alpha,
/// built on first use. Samples are premultiplied RGBA in 0..1.
/// </summary>
internal sealed class PlaneSampler : IDisposable
{
    /// <summary>The most taps one sample takes along a stretched footprint.</summary>
    public const int MaxAnisotropy = 8;

    // Premultiplied channels are colour × alpha and alpha × 255, so both
    // span 0..65025 and fit 16 bits without rounding a level-0 pixel.
    private const float ChannelScale = 1f / 65025f;

    private readonly Rgba32[] _base;
    private readonly List<Level> _levels = [];

    // The level at which the chain reaches one pixel; coarser levels add nothing.
    private readonly int _coarsest;

    public PlaneSampler(RasterSurface layer)
    {
        Width = layer.Width;
        Height = layer.Height;
        _base = ArrayPool<Rgba32>.Shared.Rent(Width * Height);
        layer.CopyPixelDataTo(MemoryMarshal.AsBytes(_base.AsSpan(0, Width * Height)));
        _coarsest = (int)Math.Ceiling(Math.Log2(Math.Max(Width, Height)));
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>
    /// The layer around pixel coordinate (<paramref name="u"/>,
    /// <paramref name="v"/>), whose centres sit at integers, filtered over the
    /// footprint whose axes are (<paramref name="dux"/>, <paramref name="dvx"/>)
    /// and (<paramref name="duy"/>, <paramref name="dvy"/>) in layer pixels.
    /// </summary>
    public Vector4 Sample(double u, double v, double dux, double dvx, double duy, double dvy)
    {
        var lengthX = Math.Sqrt((dux * dux) + (dvx * dvx));
        var lengthY = Math.Sqrt((duy * duy) + (dvy * dvy));
        var major = Math.Max(lengthX, lengthY);

        // The negated test also sends a NaN footprint to the bilinear path.
        if (!(major > 1))
        {
            return BaseBilinear(u, v);
        }

        var minor = Math.Max(Math.Min(lengthX, lengthY), 1e-9);
        var taps = (int)Math.Min(Math.Ceiling(major / minor), MaxAnisotropy);
        var lod = Math.Min(Math.Log2(major / taps), _coarsest);
        if (taps == 1)
        {
            return Trilinear(u, v, lod);
        }

        var (stepU, stepV) = lengthX >= lengthY ? (dux, dvx) : (duy, dvy);
        var sum = Vector4.Zero;
        for (var k = 0; k < taps; k++)
        {
            var t = ((k + 0.5) / taps) - 0.5;
            sum += Trilinear(u + (t * stepU), v + (t * stepV), lod);
        }

        return sum / taps;
    }

    public void Dispose()
    {
        ArrayPool<Rgba32>.Shared.Return(_base);
        foreach (var level in _levels)
        {
            ArrayPool<ushort>.Shared.Return(level.Pixels);
        }

        _levels.Clear();
    }

    private Vector4 Trilinear(double u, double v, double lod)
    {
        if (lod <= 0)
        {
            return BaseBilinear(u, v);
        }

        var fine = (int)Math.Floor(lod);
        var blend = (float)(lod - fine);
        var near = LevelBilinear(fine, u, v);
        return blend <= 0 ? near : Vector4.Lerp(near, LevelBilinear(fine + 1, u, v), blend);
    }

    private Vector4 LevelBilinear(int index, double u, double v)
    {
        if (index == 0)
        {
            return BaseBilinear(u, v);
        }

        var level = LevelAt(index);

        // Pixel centres of level n sit at (p + 0.5) × 2^n - 0.5 in level-0 pixels.
        var factor = 1d / (1 << level.Shift);
        var lu = ((u + 0.5) * factor) - 0.5;
        var lv = ((v + 0.5) * factor) - 0.5;
        var x0 = (int)Math.Floor(lu);
        var y0 = (int)Math.Floor(lv);
        var fx = (float)(lu - x0);
        var fy = (float)(lv - y0);
        var sum = (level.Tap(x0, y0) * ((1 - fx) * (1 - fy)))
            + (level.Tap(x0 + 1, y0) * (fx * (1 - fy)))
            + (level.Tap(x0, y0 + 1) * ((1 - fx) * fy))
            + (level.Tap(x0 + 1, y0 + 1) * (fx * fy));
        return sum * ChannelScale;
    }

    private Vector4 BaseBilinear(double u, double v)
    {
        var x0 = (int)Math.Floor(u);
        var y0 = (int)Math.Floor(v);
        var fx = (float)(u - x0);
        var fy = (float)(v - y0);
        var sum = (BaseTap(x0, y0) * ((1 - fx) * (1 - fy)))
            + (BaseTap(x0 + 1, y0) * (fx * (1 - fy)))
            + (BaseTap(x0, y0 + 1) * ((1 - fx) * fy))
            + (BaseTap(x0 + 1, y0 + 1) * (fx * fy));
        return sum * ChannelScale;
    }

    // Outside the layer is transparent, so the plane's edges fade.
    private Vector4 BaseTap(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
        {
            return Vector4.Zero;
        }

        var p = _base[(y * Width) + x];
        return new Vector4(p.R, p.G, p.B, 255) * p.A;
    }

    private Level LevelAt(int index)
    {
        while (_levels.Count < index)
        {
            _levels.Add(_levels.Count == 0 ? ReduceBase() : Reduce(_levels[^1]));
        }

        return _levels[index - 1];
    }

    private Level ReduceBase()
    {
        var level = Level.Create(1, (Width + 1) / 2, (Height + 1) / 2);
        for (var y = 0; y < level.Height; y++)
        {
            for (var x = 0; x < level.Width; x++)
            {
                var sum = BaseTap(2 * x, 2 * y) + BaseTap((2 * x) + 1, 2 * y)
                    + BaseTap(2 * x, (2 * y) + 1) + BaseTap((2 * x) + 1, (2 * y) + 1);
                level.Store(x, y, sum * 0.25f);
            }
        }

        return level;
    }

    private static Level Reduce(Level source)
    {
        var level = Level.Create(source.Shift + 1, Math.Max(1, (source.Width + 1) / 2), Math.Max(1, (source.Height + 1) / 2));
        for (var y = 0; y < level.Height; y++)
        {
            for (var x = 0; x < level.Width; x++)
            {
                var sum = source.Tap(2 * x, 2 * y) + source.Tap((2 * x) + 1, 2 * y)
                    + source.Tap(2 * x, (2 * y) + 1) + source.Tap((2 * x) + 1, (2 * y) + 1);
                level.Store(x, y, sum * 0.25f);
            }
        }

        return level;
    }

    /// <summary>One reduction: premultiplied channels, four per pixel.</summary>
    private readonly record struct Level(ushort[] Pixels, int Shift, int Width, int Height)
    {
        public static Level Create(int shift, int width, int height)
            => new(ArrayPool<ushort>.Shared.Rent(width * height * 4), shift, width, height);

        public Vector4 Tap(int x, int y)
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            {
                return Vector4.Zero;
            }

            var i = ((y * Width) + x) * 4;
            return new Vector4(Pixels[i], Pixels[i + 1], Pixels[i + 2], Pixels[i + 3]);
        }

        public void Store(int x, int y, Vector4 value)
        {
            var i = ((y * Width) + x) * 4;
            Pixels[i] = (ushort)MathF.Round(value.X);
            Pixels[i + 1] = (ushort)MathF.Round(value.Y);
            Pixels[i + 2] = (ushort)MathF.Round(value.Z);
            Pixels[i + 3] = (ushort)MathF.Round(value.W);
        }
    }
}
