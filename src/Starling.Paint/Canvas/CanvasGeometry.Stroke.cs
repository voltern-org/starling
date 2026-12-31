// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Runtime.InteropServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using Starling.Common.Canvas;

namespace Starling.Paint.Canvas;

internal static partial class CanvasGeometry
{
    private const int StrokeHeader = 5;
    private const int MaxStrokeVertices = 65536;

    // Flatten curves in device pixels, construct the stroke in user space,
    // then map its outline back once. Delay conversion to float until then.
    private static bool TryStroke(CanvasPath path, CanvasStrokeStyle style, CanvasMatrix transform,
        CanvasMatrix inverse, out IPath? result)
    {
        result = null;
        var line = new List<double>(17)
        {
            Math.Min(style.LineWidth, MaxLineWidth) / 2,
            (int)style.LineCap,
            (int)style.LineJoin,
            style.MiterLimit,
            0,
        };
        PathBuilder? builder = null;
        var points = path.Points;
        double radius = line[0] * Math.Max(Math.Abs(transform.A) + Math.Abs(transform.C),
            Math.Abs(transform.B) + Math.Abs(transform.D));
        int used = 0, p = 0;
        double x = 0, y = 0;
        for (int i = 0; i < path.Verbs.Count; i++)
        {
            var verb = path.Verbs[i];
            if (verb is CanvasPathVerb.MoveTo or CanvasPathVerb.Close)
            {
                if (!AppendStroke(line, verb == CanvasPathVerb.Close, transform, ref builder))
                {
                    return false;
                }
                line.RemoveRange(StrokeHeader, line.Count - StrokeHeader);
                if (verb == CanvasPathVerb.Close)
                {
                    continue;
                }
            }

            if (verb == CanvasPathVerb.CubicTo)
            {
                used += FlattenStroke(line, inverse, x, y, points, p, radius);
                p += 4;
            }
            else
            {
                AddStrokePoint(line, inverse, points[p], points[p + 1]);
                used++;
            }
            if (used > MaxStrokeVertices)
            {
                return false;
            }

            x = points[p++];
            y = points[p++];
        }

        if (!AppendStroke(line, closed: false, transform, ref builder))
        {
            return false;
        }

        result = builder?.Build();
        return true;
    }

    private static void AddStrokePoint(List<double> line, CanvasMatrix inverse, double x, double y)
    {
        var (u, v) = inverse.Apply(x, y);
        if (line.Count > StrokeHeader && line[^2] == u && line[^1] == v)
        {
            return;
        }
        line.Add(u);
        line.Add(v);
    }

    private static int FlattenStroke(List<double> line, CanvasMatrix inverse, double x, double y,
        IReadOnlyList<double> points, int p, double radius)
    {
        ReadOnlySpan<double> cubic = [x, y, points[p], points[p + 1], points[p + 2], points[p + 3], points[p + 4], points[p + 5], radius];
        Span<double> samples = stackalloc double[512];
#if STARLING_BLOOD_ENGINE
        int count = Starling.Codecs.BloodNative.CanvasFlatten(cubic, samples) ?? FlattenCubic(cubic, samples);
#else
        int count = FlattenCubic(cubic, samples);
#endif
        if (count is < 1 or > 256)
        {
            return MaxStrokeVertices + 1;
        }

        for (int i = 0; i < count; i++)
        {
            AddStrokePoint(line, inverse, samples[2 * i], samples[2 * i + 1]);
        }
        return count;
    }

    private static bool AppendStroke(List<double> line, bool closed, CanvasMatrix transform, ref PathBuilder? builder)
    {
        if (line.Count < StrokeHeader + 4)
        {
            return true;
        }

        var data = CollectionsMarshal.AsSpan(line);
        data[4] = closed ? 1 : 0;
        if (closed && data[StrokeHeader] == data[^2] && data[StrokeHeader + 1] == data[^1])
        {
            data = data[..^2];
        }

        // Each vertex contributes a segment rectangle and at most one
        // four-point join. A one-line path fits in 36 doubles.
        int capacity = (data.Length - StrokeHeader) * 9;
        double[]? rented = null;
        Span<double> outline = capacity <= 256
            ? stackalloc double[capacity]
            : (rented = ArrayPool<double>.Shared.Rent(capacity)).AsSpan(0, capacity);
        try
        {
#if STARLING_BLOOD_ENGINE
            int length = Starling.Codecs.BloodNative.CanvasStroke(data, outline) ?? StrokePieces(data, outline);
#else
            int length = StrokePieces(data, outline);
#endif
            if (length < 1 || length > capacity)
            {
                return false;
            }
            builder ??= new PathBuilder();
            for (int i = 0; i < length;)
            {
                int count = (int)outline[i++];
                if (count == -1 && length - i >= 3)
                {
                    AddStrokeDisk(builder, transform, outline[i], outline[i + 1], outline[i + 2]);
                    i += 3;
                }
                else if (count is 3 or 4 && length - i >= count * 2)
                {
                    builder.StartFigure();
                    builder.MoveTo(DevicePoint(transform, outline[i], outline[i + 1]));
                    i += 2;
                    for (int j = 1; j < count; j++, i += 2)
                    {
                        builder.LineTo(DevicePoint(transform, outline[i], outline[i + 1]));
                    }
                    builder.CloseFigure();
                }
                else
                {
                    return false;
                }
            }
            return true;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<double>.Shared.Return(rented);
            }
        }
    }

    private static PointF DevicePoint(CanvasMatrix transform, double x, double y)
    {
        var (u, v) = transform.Apply(x, y);
        return Point(u, v);
    }

    private static void AddStrokeDisk(PathBuilder builder, CanvasMatrix transform, double x, double y, double radius)
    {
        // Four cubic quarters, with the same winding as the line rectangles.
        const double K = 0.5522847498307936;
        double dx = radius, dy = 0;
        PointF current = DevicePoint(transform, x + dx, y);
        builder.StartFigure();
        builder.MoveTo(current);
        for (int i = 0; i < 4; i++)
        {
            double u = -dy, v = dx;
            var c1 = DevicePoint(transform, x + dx + K * u, y + dy + K * v);
            var c2 = DevicePoint(transform, x + u + K * dx, y + v + K * dy);
            var end = DevicePoint(transform, x + u, y + v);
            builder.AddCubicBezier(current, c1, c2, end);
            (dx, dy) = (u, v);
            current = end;
        }
        builder.CloseFigure();
    }
}
