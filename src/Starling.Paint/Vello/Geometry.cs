// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.InteropServices;
using Clipper2Lib;

namespace Starling.Paint.Vello;

internal enum IntersectionRule
{
    NonZero = 0,
    EvenOdd = 1,
}

internal enum BooleanOperation
{
    Intersection,
    Union,
}

// The integer values cross the native stroke boundary.
internal enum LineCap
{
    Butt = 0,
    Round = 1,
    Square = 2,
}

internal enum LineJoin
{
    Miter = 0,
    Round = 1,
    Bevel = 2,
    MiterRevert = 3,
}

internal sealed record StrokeOptions
{
    public LineCap LineCap { get; init; }
    public LineJoin LineJoin { get; init; }
    public double MiterLimit { get; init; } = 4;
}

public readonly record struct PathFigure(ReadOnlyMemory<PointF> Points, bool IsClosed);

public class VectorPath
{
    internal VectorPath(double[] commands)
    {
        Commands = commands;
    }

    /// <summary>Each verb precedes its coordinate pairs: move (0), line (1), quadratic (2), cubic (3), close (4).</summary>
    internal ReadOnlyMemory<double> Commands { get; }

    public RectangleF Bounds
    {
        get
        {
            Span<double> bounds = stackalloc double[4];
            VelloNative.PathBounds(Commands.Span, (nuint)Commands.Length, bounds);
            return RectangleF.FromLTRB((float)bounds[0], (float)bounds[1], (float)bounds[2], (float)bounds[3]);
        }
    }

    private static int CommandSize(double verb) => verb switch
    {
        0 or 1 => 3,
        2 => 5,
        3 => 7,
        4 => 1,
        _ => throw new InvalidOperationException("Invalid path verb."),
    };

    public VectorPath Transform(Matrix4x4 matrix)
    {
        if (matrix.IsIdentity)
        {
            return this;
        }

        var result = Commands.ToArray();
        for (var i = 0; i < result.Length;)
        {
            var end = i + CommandSize(result[i]);
            for (i++; i < end; i += 2)
            {
                var x = result[i];
                var y = result[i + 1];
                result[i] = x * matrix.M11 + y * matrix.M21 + matrix.M41;
                result[i + 1] = x * matrix.M12 + y * matrix.M22 + matrix.M42;
            }
        }

        return new VectorPath(result);
    }

    public VectorPath AsClosedPath()
    {
        var commands = Commands.Span;
        var result = new List<double>(commands.Length + 1);
        var open = false;
        while (!commands.IsEmpty)
        {
            if (commands[0] == 0 && open)
            {
                result.Add(4);
            }

            open = commands[0] != 4;
            var size = CommandSize(commands[0]);
            result.AddRange(commands[..size]);
            commands = commands[size..];
        }

        if (open)
        {
            result.Add(4);
        }

        return result.Count == Commands.Length ? this : new VectorPath(result.ToArray());
    }

    public IReadOnlyList<PathFigure> Flatten()
    {
        var data = VelloNative.PathFlatten(Commands.Span, (nuint)Commands.Length, out var length);
        var commands = TakeCommands(data, length);
        var figures = new List<PathFigure>();
        var points = new List<PointF>();
        for (var i = 0; i < commands.Length;)
        {
            var verb = commands[i++];
            if (verb != 1 && points.Count != 0)
            {
                figures.Add(new PathFigure(points.ToArray(), verb == 4));
                points.Clear();
            }

            if (verb != 4)
            {
                points.Add(new PointF((float)commands[i], (float)commands[i + 1]));
                i += 2;
            }
        }

        if (points.Count != 0)
        {
            figures.Add(new PathFigure(points.ToArray(), false));
        }

        return figures;
    }

    internal bool Contains(PointF point, IntersectionRule rule, Vector2 scale)
    {
        var winding = 0;
        foreach (var figure in Flatten())
        {
            var points = figure.Points.Span;
            if (points.Length < 3)
            {
                continue;
            }

            var a = (Vector2)points[^1] * scale;
            foreach (var p in points)
            {
                var b = (Vector2)p * scale;
                var cross = ((double)b.X - a.X) * (point.Y - a.Y) - ((double)b.Y - a.Y) * (point.X - a.X);
                if (cross == 0 && point.X >= Math.Min(a.X, b.X) && point.X <= Math.Max(a.X, b.X)
                    && point.Y >= Math.Min(a.Y, b.Y) && point.Y <= Math.Max(a.Y, b.Y))
                {
                    return true;
                }

                if (a.Y <= point.Y && b.Y > point.Y && cross > 0)
                {
                    winding++;
                }
                else if (b.Y <= point.Y && a.Y > point.Y && cross < 0)
                {
                    winding--;
                }

                a = b;
            }
        }

        return rule == IntersectionRule.NonZero ? winding != 0 : (winding & 1) != 0;
    }

    internal VectorPath GenerateOutline(float width, StrokeOptions options) => GenerateOutline(width, [], 0, options);

    /// <summary>Pattern lengths and offset are multiples of the stroke width.</summary>
    internal VectorPath GenerateOutline(float width, ReadOnlySpan<float> pattern, float offset, StrokeOptions options)
    {
        var data = VelloNative.PathStroke(Commands.Span, (nuint)Commands.Length, width, options.LineCap, options.LineJoin,
            options.MiterLimit, pattern, (nuint)pattern.Length, offset, out var length);
        return new VectorPath(TakeCommands(data, length));
    }

    private static double[] TakeCommands(nint data, nuint length)
    {
        if (data == 0)
        {
            return [];
        }

        try
        {
            var result = new double[checked((int)length)];
            Marshal.Copy(data, result, 0, result.Length);
            return result;
        }
        finally
        {
            VelloNative.PathFree(data, length);
        }
    }

    internal VectorPath Clip(BooleanOperation operation, VectorPath other) => Clip(operation, IntersectionRule.NonZero, other);

    internal VectorPath Clip(BooleanOperation operation, IntersectionRule rule, VectorPath other)
    {
        var type = operation == BooleanOperation.Intersection ? ClipType.Intersection : ClipType.Union;
        var fill = rule == IntersectionRule.NonZero ? FillRule.NonZero : FillRule.EvenOdd;
        var contours = Clipper.BooleanOp(type, Contours(), other.Contours(), fill, 4);
        var builder = new PathBuilder();
        foreach (var contour in contours)
        {
            builder.StartFigure();
            foreach (var point in contour)
            {
                builder.LineTo(new PointF((float)point.x, (float)point.y));
            }

            builder.CloseFigure();
        }

        return builder.Build();
    }

    private PathsD Contours()
    {
        var paths = new PathsD();
        foreach (var figure in Flatten())
        {
            var contour = new PathD(figure.Points.Length);
            foreach (var point in figure.Points.Span)
            {
                contour.Add(new PointD(point.X, point.Y));
            }

            paths.Add(contour);
        }

        return paths;
    }
}
