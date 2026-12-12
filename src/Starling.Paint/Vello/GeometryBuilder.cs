// SPDX-License-Identifier: Apache-2.0
namespace Starling.Paint.Vello;

internal sealed class PathBuilder
{
    private readonly List<double> _commands = [];
    private PointF? _start;
    private PointF? _current;

    public void StartFigure()
    {
        _start = null;
        _current = null;
    }

    public void MoveTo(PointF point)
    {
        _commands.Add(0);
        AddPoint(point);
        _start = _current = point;
    }

    public void LineTo(PointF point)
    {
        if (_current is not { } current)
        {
            MoveTo(point);
            return;
        }

        if (_start is null)
        {
            MoveTo(current);
        }

        _commands.Add(1);
        AddPoint(point);
        _current = point;
    }

    public void AddLine(PointF start, PointF end)
    {
        Connect(start);
        LineTo(end);
    }

    public void AddLines(ReadOnlySpan<PointF> points)
    {
        foreach (var point in points)
        {
            LineTo(point);
        }
    }

    public void AddQuadraticBezier(PointF start, PointF control, PointF end)
    {
        Connect(start);
        _commands.Add(2);
        AddPoint(control);
        AddPoint(end);
        _current = end;
    }

    public void AddCubicBezier(PointF start, PointF first, PointF second, PointF end)
    {
        Connect(start);
        _commands.Add(3);
        AddPoint(first);
        AddPoint(second);
        AddPoint(end);
        _current = end;
    }

    private void Connect(PointF start)
    {
        if (_start is null)
        {
            MoveTo(start);
        }
        else if (_current != start)
        {
            LineTo(start);
        }
    }

    private void AddPoint(PointF point)
    {
        _commands.Add(point.X);
        _commands.Add(point.Y);
    }

    public void CloseFigure()
    {
        if (_start is not null)
        {
            _commands.Add(4);
            // A line after close starts a new subpath at the previous origin.
            _current = _start;
            _start = null;
        }
    }

    public VectorPath Build() => new(_commands.ToArray());
}

internal static class EmptyPath
{
    public static VectorPath ClosedPath { get; } = new([]);
}

internal sealed class RectanglePolygon(float x, float y, float width, float height)
    : VectorPath([0, x, y, 1, x + width, y, 1, x + width, y + height, 1, x, y + height, 4])
{
    public RectanglePolygon(RectangleF rect) : this(rect.X, rect.Y, rect.Width, rect.Height)
    {
    }

    internal readonly record struct MaskKey(double X0, double Y0, double X1, double Y1, System.Drawing.Size Size);

    internal MaskKey GetMaskKey(Rectangle area)
    {
        var points = Commands.Span;
        return new MaskKey(points[1] - area.X, points[2] - area.Y, points[7] - area.X, points[8] - area.Y, area.Size);
    }

    internal RectangleF TransformedBounds(System.Numerics.Matrix4x4 matrix)
    {
        // Affine extrema occur at corners. Match VectorPath.Transform's double arithmetic.
        var points = Commands.Span;
        var left = double.PositiveInfinity;
        var top = double.PositiveInfinity;
        var right = double.NegativeInfinity;
        var bottom = double.NegativeInfinity;
        for (var i = 1; i < points.Length; i += 3)
        {
            var px = points[i] * matrix.M11 + points[i + 1] * matrix.M21 + matrix.M41;
            var py = points[i] * matrix.M12 + points[i + 1] * matrix.M22 + matrix.M42;
            left = Math.Min(left, px);
            top = Math.Min(top, py);
            right = Math.Max(right, px);
            bottom = Math.Max(bottom, py);
        }

        return RectangleF.FromLTRB((float)left, (float)top, (float)right, (float)bottom);
    }

    public bool TryGetPixelBounds(System.Numerics.Matrix4x4 matrix, Rectangle limit, out Rectangle bounds)
    {
        bounds = default;
        if (matrix.M12 != 0 || matrix.M21 != 0)
        {
            return false;
        }

        var points = Commands.Span;
        var x0 = points[1] * matrix.M11 + matrix.M41;
        var y0 = points[2] * matrix.M22 + matrix.M42;
        var x1 = points[7] * matrix.M11 + matrix.M41;
        var y1 = points[8] * matrix.M22 + matrix.M42;
        if (!double.IsInteger(x0) || !double.IsInteger(y0) || !double.IsInteger(x1) || !double.IsInteger(y1))
        {
            return false;
        }

        bounds = Rectangle.FromLTRB((int)Math.Clamp(Math.Min(x0, x1), limit.Left, limit.Right),
            (int)Math.Clamp(Math.Min(y0, y1), limit.Top, limit.Bottom),
            (int)Math.Clamp(Math.Max(x0, x1), limit.Left, limit.Right),
            (int)Math.Clamp(Math.Max(y0, y1), limit.Top, limit.Bottom));
        return true;
    }
}

internal sealed class EllipsePolygon(float centerX, float centerY, float width, float height)
    : VectorPath(Ellipse(centerX, centerY, width / 2, height / 2))
{
    private static double[] Ellipse(double x, double y, double rx, double ry)
    {
        const double Kappa = 0.5522847498307936;
        var dx = Kappa * rx;
        var dy = Kappa * ry;
        return
        [
            0, x + rx, y,
            3, x + rx, y + dy, x + dx, y + ry, x, y + ry,
            3, x - dx, y + ry, x - rx, y + dy, x - rx, y,
            3, x - rx, y - dy, x - dx, y - ry, x, y - ry,
            3, x + dx, y - ry, x + rx, y - dy, x + rx, y,
            4,
        ];
    }
}

internal sealed class Polygon(ReadOnlySpan<PointF> points) : VectorPath(Create(points))
{
    private static double[] Create(ReadOnlySpan<PointF> points)
    {
        if (points.IsEmpty)
        {
            return [];
        }

        var commands = new double[points.Length * 3 + 1];
        for (var i = 0; i < points.Length; i++)
        {
            commands[i * 3] = i == 0 ? 0 : 1;
            commands[i * 3 + 1] = points[i].X;
            commands[i * 3 + 2] = points[i].Y;
        }

        commands[^1] = 4;
        return commands;
    }
}

internal sealed class ComplexPolygon(IReadOnlyList<VectorPath> paths) : VectorPath(Combine(paths))
{
    private static double[] Combine(IReadOnlyList<VectorPath> paths)
    {
        var commands = new double[paths.Sum(static path => path.Commands.Length)];
        var remaining = commands.AsSpan();
        foreach (var path in paths)
        {
            path.Commands.Span.CopyTo(remaining);
            remaining = remaining[path.Commands.Length..];
        }

        return commands;
    }
}
