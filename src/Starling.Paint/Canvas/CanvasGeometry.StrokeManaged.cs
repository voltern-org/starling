// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Canvas;

namespace Starling.Paint.Canvas;

internal static partial class CanvasGeometry
{
    private static int FlattenCubic(ReadOnlySpan<double> cubic, Span<double> samples)
    {
        // Device-space second differences bound the chord error. Cosine
        // spacing takes smaller steps near the endpoint tangents.
        double curvature = 0;
        for (int i = 0; i < 4; i++)
        {
            curvature = Math.Max(curvature, Math.Abs(cubic[i] - 2 * cubic[i + 2] + cubic[i + 4]));
        }
        if (!double.IsFinite(curvature))
        {
            return 0;
        }

        double requested = Math.Sqrt(32 * curvature);
        if (cubic[8] > 0 && curvature > 0)
        {
            double slope = 0;
            for (int i = 0; i < 6; i++)
            {
                slope = Math.Max(slope, Math.Abs(cubic[i + 2] - cubic[i]));
            }
            if (slope > 0)
            {
                double turn = Math.PI * cubic[8] * (curvature / slope);
                requested = Math.Max(requested, Math.Min(1.5 * Math.PI * slope, turn));
            }
        }

        int n = (int)Math.Clamp(Math.Ceiling(requested), 1, 256);
        for (int i = 1; i < n; i++)
        {
            double t = 0.5 * (1 - Math.Cos(Math.PI * i / n));
            double u = 1 - t;
            double a = u * u * u, b = 3 * t * u * u, c = 3 * t * t * u, d = t * t * t;
            samples[2 * i - 2] = a * cubic[0] + b * cubic[2] + c * cubic[4] + d * cubic[6];
            samples[2 * i - 1] = a * cubic[1] + b * cubic[3] + c * cubic[5] + d * cubic[7];
        }

        samples[2 * n - 2] = cubic[6];
        samples[2 * n - 1] = cubic[7];
        return n;
    }

    // Emit the same polygon and disk records as starling_canvas_stroke_f64.
    private static int StrokePieces(ReadOnlySpan<double> values, Span<double> output)
    {
        double radius = values[0];
        var cap = (CanvasLineCap)values[1];
        var join = (CanvasLineJoin)values[2];
        bool closed = values[4] == 1;
        int n = (values.Length - StrokeHeader) / 2;
        int segments = closed ? n : n - 1;
        int at = 0;
        for (int i = 0; i < segments; i++)
        {
            int j = (i + 1) % n;
            double ax = values[5 + 2 * i], ay = values[6 + 2 * i];
            double bx = values[5 + 2 * j], by = values[6 + 2 * j];
            double ux = bx - ax, uy = by - ay;
            double length = Math.Sqrt(ux * ux + uy * uy);
            if (!(length > 0) || !double.IsFinite(length))
            {
                return 0;
            }
            ux /= length;
            uy /= length;
            if (!closed && cap == CanvasLineCap.Square)
            {
                if (i == 0)
                {
                    ax -= radius * ux;
                    ay -= radius * uy;
                }
                if (i + 1 == segments)
                {
                    bx += radius * ux;
                    by += radius * uy;
                }
            }

            double nx = radius * uy, ny = -radius * ux;
            output[at++] = 4;
            output[at++] = ax + nx;
            output[at++] = ay + ny;
            output[at++] = bx + nx;
            output[at++] = by + ny;
            output[at++] = bx - nx;
            output[at++] = by - ny;
            output[at++] = ax - nx;
            output[at++] = ay - ny;
            if (closed || i + 1 < segments)
            {
                int k = (j + 1) % n;
                double vx = values[5 + 2 * k] - bx, vy = values[6 + 2 * k] - by;
                double next = Math.Sqrt(vx * vx + vy * vy);
                if (!(next > 0) || !double.IsFinite(next))
                {
                    return 0;
                }
                AddJoin(output, ref at, bx, by, ux, uy, vx / next, vy / next, radius, join, values[3]);
            }
        }

        if (!closed && cap == CanvasLineCap.Round)
        {
            AddDisk(output, ref at, values[5], values[6], radius);
            AddDisk(output, ref at, values[^2], values[^1], radius);
        }
        return at;
    }

    private static void AddDisk(Span<double> output, ref int at, double x, double y, double radius)
    {
        output[at++] = -1;
        output[at++] = x;
        output[at++] = y;
        output[at++] = radius;
    }

    private static void AddJoin(Span<double> output, ref int at, double x, double y, double ux, double uy,
        double vx, double vy, double radius, CanvasLineJoin join, double miterLimit)
    {
        double cross = ux * vy - uy * vx;
        double dot = ux * vx + uy * vy;
        if (cross == 0 && dot > 0)
        {
            return;
        }
        if (join == CanvasLineJoin.Round)
        {
            AddDisk(output, ref at, x, y, radius);
            return;
        }
        if (cross == 0)
        {
            return;
        }

        // Order both exterior normals to match the segment's winding.
        double ax = uy * radius, ay = -ux * radius, bx = vy * radius, by = -vx * radius;
        if (cross < 0)
        {
            (ax, ay, bx, by) = (-bx, -by, -ax, -ay);
        }

        double bisector = 1 + dot;
        bool miter = join == CanvasLineJoin.Miter && bisector > 0 && 2 / bisector <= miterLimit * miterLimit;
        output[at++] = miter ? 4 : 3;
        output[at++] = x;
        output[at++] = y;
        output[at++] = x + ax;
        output[at++] = y + ay;
        if (miter)
        {
            output[at++] = x + (ax + bx) / bisector;
            output[at++] = y + (ay + by) / bisector;
        }
        output[at++] = x + bx;
        output[at++] = y + by;
    }
}
