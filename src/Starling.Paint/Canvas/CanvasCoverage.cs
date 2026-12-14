// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Starling.Paint.Canvas;

/// <summary>Antialiased coverage of a shape over a device-pixel rectangle,
/// one byte per pixel, row by row.</summary>
internal sealed class CanvasCoverage : IDisposable
{
    private bool _pooled;

    private CanvasCoverage(Rectangle area, bool retain)
    {
        Area = area;
        var length = checked(area.Width * area.Height);
        _pooled = !retain && length >= 1024;
        Alpha = _pooled ? ArrayPool<byte>.Shared.Rent(length) : new byte[length];
        if (_pooled)
        {
            Alpha.AsSpan(0, length).Clear();
        }
    }

    public void Dispose()
    {
        if (_pooled)
        {
            _pooled = false;
            ArrayPool<byte>.Shared.Return(Alpha);
        }
    }

    public Rectangle Area { get; }

    public byte[] Alpha { get; }

    /// <summary>Rasterizes what <paramref name="draw"/> paints in white over
    /// <paramref name="area"/>. <paramref name="toDevice"/> maps drawing
    /// coordinates to device pixels.</summary>
    public static CanvasCoverage Rasterize(Rectangle area, Matrix4x4 toDevice, IntersectionRule rule, Action<DrawingCanvas> draw, bool retain = false)
    {
        var coverage = new CanvasCoverage(area, retain);
        if (area.IsEmpty)
        {
            return coverage;
        }

        try
        {
            var pixels = coverage.Alpha.AsMemory(0, area.Width * area.Height);
            using var mask = Image.WrapMemory<L8>(pixels, area.Width, area.Height);
            var options = new DrawingOptions
            {
                Transform = toDevice * Matrix4x4.CreateTranslation(-area.X, -area.Y, 0),
                IntersectionRule = rule,
            };
            mask.Mutate(context => context.Paint(canvas =>
            {
                canvas.Save(options);
                draw(canvas);
                canvas.Restore();
            }));
            return coverage;
        }
        catch
        {
            coverage.Dispose();
            throw;
        }
    }

    public static CanvasCoverage Fill(Rectangle area, IPath path, IntersectionRule rule, bool retain = false) =>
        Rasterize(area, Matrix4x4.Identity, rule, canvas => canvas.Fill(CoverageBrush.Instance, path), retain);

    // Each path paints once onto an empty L8 mask. Its scanline already contains
    // the result of blending white over black, including antialiased edges.
    private sealed class CoverageBrush : Brush
    {
        public static readonly CoverageBrush Instance = new();

        public override Brush Transform(Matrix4x4 matrix, Rectangle sourceInterest, Rectangle preparedInterest) => this;

        public override BrushRenderer<TPixel> CreateRenderer<TPixel>(Configuration configuration, GraphicsOptions options, int canvasWidth, RectangleF region)
            => new Renderer<TPixel>(configuration, options, canvasWidth);

        public override bool Equals(Brush? other) => ReferenceEquals(this, other);

        public override int GetHashCode() => typeof(CoverageBrush).GetHashCode();

        private sealed class Renderer<TPixel>(Configuration configuration, GraphicsOptions options, int canvasWidth)
            : BrushRenderer<TPixel>(configuration, options, canvasWidth) where TPixel : unmanaged, IPixel<TPixel>
        {
            public override void Apply(Span<TPixel> destinationRow, ReadOnlySpan<float> scanline, int x, int y, BrushWorkspace<TPixel> workspace)
            {
                var white = TPixel.FromRgba32(new Rgba32(255, 255, 255));
                for (var i = 0; i < scanline.Length; i++)
                {
                    var value = scanline[i];
                    if (value > 0)
                    {
                        destinationRow[i] = value >= 1 ? white : TPixel.FromScaledVector4(new Vector4(value, value, value, 1));
                    }
                }
            }
        }
    }

    /// <summary>The device pixels that <paramref name="bounds"/> touches, as a
    /// whole-pixel rectangle inside <paramref name="limit"/>.</summary>
    public static Rectangle PixelArea(RectangleF bounds, Rectangle limit)
    {
        if (!float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Right) || !float.IsFinite(bounds.Top) || !float.IsFinite(bounds.Bottom))
        {
            return limit;
        }

        var left = (int)Math.Max(limit.Left, Math.Floor(bounds.Left) - 1);
        var top = (int)Math.Max(limit.Top, Math.Floor(bounds.Top) - 1);
        var right = (int)Math.Min(limit.Right, Math.Ceiling(bounds.Right) + 1);
        var bottom = (int)Math.Min(limit.Bottom, Math.Ceiling(bounds.Bottom) + 1);
        return right <= left || bottom <= top ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right, bottom);
    }
}
