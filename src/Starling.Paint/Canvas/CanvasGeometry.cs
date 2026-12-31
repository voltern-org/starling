// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using Starling.Common.Canvas;

namespace Starling.Paint.Canvas;

/// <summary>Converts canvas geometry to ImageSharp.Drawing paths and strokes.</summary>
internal static partial class CanvasGeometry
{
    // Points far outside any bitmap still rasterize correctly when clamped,
    // and stay inside float range.
    private const double CoordinateLimit = 1e7;

    /// <summary>The widest line a stroke uses: wide enough to cover every clamped coordinate.</summary>
    public const double MaxLineWidth = 4 * CoordinateLimit;

    /// <summary>The path as ImageSharp figures, or null when it has no figure
    /// with more than one point.</summary>
    public static IPath? ToPath(CanvasPath path)
    {
        var builder = new PathBuilder();
        var verbs = path.Verbs;
        var points = path.Points;
        var p = 0;
        var segments = 0;
        PointF start = default;
        PointF current = default;
        for (var v = 0; v < verbs.Count; v++)
        {
            switch (verbs[v])
            {
                case CanvasPathVerb.MoveTo:
                    builder.StartFigure();
                    current = start = Point(points[p], points[p + 1]);
                    builder.MoveTo(current);
                    p += 2;
                    break;
                case CanvasPathVerb.LineTo:
                    {
                        var next = Point(points[p], points[p + 1]);
                        builder.LineTo(next);
                        current = next;
                        segments++;
                        p += 2;
                        break;
                    }
                case CanvasPathVerb.CubicTo:
                    {
                        var c1 = Point(points[p], points[p + 1]);
                        var c2 = Point(points[p + 2], points[p + 3]);
                        var end = Point(points[p + 4], points[p + 5]);
                        builder.AddCubicBezier(current, c1, c2, end);
                        current = end;
                        segments++;
                        p += 6;
                        break;
                    }
                case CanvasPathVerb.Close:
                    builder.CloseFigure();
                    current = start;
                    break;
            }
        }

        return segments == 0 ? null : builder.Build();
    }

    public static Matrix4x4 ToMatrix(CanvasMatrix m) => new(
        (float)m.A, (float)m.B, 0f, 0f,
        (float)m.C, (float)m.D, 0f, 0f,
        0f, 0f, 1f, 0f,
        (float)m.E, (float)m.F, 0f, 1f);

    /// <summary>
    /// The device-space outline of the stroke of a device-space path. The
    /// path goes back to user space so the line width, dashes and joins follow
    /// the transform, as the canvas stroke steps require. Null when nothing
    /// would be drawn.
    /// </summary>
    public static IPath? StrokeOutline(CanvasPath path, CanvasStrokeStyle style, CanvasMatrix transform)
    {
        if (transform.Invert() is not { } inverse || !(style.LineWidth > 0) || !double.IsFinite(style.LineWidth))
        {
            return null;
        }

        if (style.Dash.Count == 0 && TryStroke(path, style, transform, inverse, out var result))
        {
            return result;
        }

        if (ToPath(path.Transformed(inverse)) is not { } user)
        {
            return null;
        }

        // Coordinates stop at the limit, so a wider line covers the same pixels.
        var lineWidth = Math.Min(style.LineWidth, MaxLineWidth);
        var width = (float)lineWidth;
        var options = new StrokeOptions
        {
            LineCap = style.LineCap switch
            {
                Common.Canvas.CanvasLineCap.Round => LineCap.Round,
                Common.Canvas.CanvasLineCap.Square => LineCap.Square,
                _ => LineCap.Butt,
            },
            LineJoin = style.LineJoin switch
            {
                Common.Canvas.CanvasLineJoin.Round => LineJoin.Round,
                Common.Canvas.CanvasLineJoin.Bevel => LineJoin.Bevel,
                _ => LineJoin.MiterRevert,
            },
            MiterLimit = style.MiterLimit,
        };

        IPath outline;
        if (style.Dash.Count > 0 && DashSegments(user, style) <= MaxDashSegments)
        {
            // ImageSharp measures dashes in multiples of the line width.
            var pattern = new float[style.Dash.Count];
            for (var i = 0; i < pattern.Length; i++)
            {
                pattern[i] = (float)(style.Dash[i] / lineWidth);
            }

            outline = user.GenerateOutline(width, pattern, (float)(style.DashOffset / lineWidth), options);
        }
        else
        {
            outline = user.GenerateOutline(width, options);
        }

        return outline.Transform(ToMatrix(transform));
    }

    // A dash pattern far finer than the path would make one stroke build
    // billions of segments. Past this count the stroke is drawn solid.
    private const double MaxDashSegments = 1 << 16;

    private static double DashSegments(IPath path, CanvasStrokeStyle style)
    {
        var period = 0d;
        foreach (var dash in style.Dash)
        {
            period += dash;
        }

        if (!(period > 0))
        {
            return double.PositiveInfinity;
        }

        var length = 0d;
        foreach (var figure in path.Flatten())
        {
            var points = figure.Points.Span;
            for (var i = 1; i < points.Length; i++)
            {
                length += Vector2.Distance(points[i - 1], points[i]);
            }

            if (figure.IsClosed && points.Length > 1)
            {
                length += Vector2.Distance(points[^1], points[0]);
            }
        }

        return length / period * style.Dash.Count;
    }

    private static PointF Point(double x, double y) =>
        new((float)Math.Clamp(x, -CoordinateLimit, CoordinateLimit), (float)Math.Clamp(y, -CoordinateLimit, CoordinateLimit));
}
