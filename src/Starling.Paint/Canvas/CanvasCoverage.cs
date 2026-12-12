// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Paint.Vello;

namespace Starling.Paint.Canvas;

/// <summary>Antialiased coverage of a shape over a device-pixel rectangle,
/// one byte per pixel, row by row.</summary>
internal sealed class CanvasCoverage
{
    private CanvasCoverage(Rectangle area, byte[] alpha)
    {
        Area = area;
        Alpha = alpha;
    }

    public Rectangle Area { get; }

    public byte[] Alpha { get; }

    public static CanvasCoverage RasterizeText(Rectangle area, Matrix4x4 toDevice, Action<DrawingCanvas> draw)
    {
        if (area.IsEmpty)
        {
            return new CanvasCoverage(area, []);
        }

        using var mask = new RasterSurface(area.Width, area.Height);
        var options = new DrawingOptions
        {
            Transform = toDevice * Matrix4x4.CreateTranslation(-area.X, -area.Y, 0),
            IntersectionRule = IntersectionRule.NonZero,
        };
        mask.Paint(canvas =>
        {
            canvas.Save(options);
            draw(canvas);
            canvas.Restore();
        });

        var alpha = new byte[checked(area.Width * area.Height)];
        for (var y = 0; y < area.Height; y++)
        {
            var row = mask.Row(y);
            for (var x = 0; x < area.Width; x++)
            {
                alpha[y * area.Width + x] = row[x].A;
            }
        }

        return new CanvasCoverage(area, alpha);
    }

    public static CanvasCoverage Fill(Rectangle area, VectorPath path, IntersectionRule rule) =>
        new(area, VelloRaster.Fill(path, Matrix4x4.Identity, rule, area));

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
