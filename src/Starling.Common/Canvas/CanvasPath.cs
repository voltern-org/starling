// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Canvas;

/// <summary>One drawing command of a <see cref="CanvasPath"/>.</summary>
public enum CanvasPathVerb : byte
{
    /// <summary>Starts a subpath at one point.</summary>
    MoveTo,

    /// <summary>A straight line to one point.</summary>
    LineTo,

    /// <summary>A cubic Bézier curve through two control points to an end point.</summary>
    CubicTo,

    /// <summary>Closes the current subpath back to its first point.</summary>
    Close,
}

/// <summary>
/// Path geometry as subpaths of lines and cubic curves. Every subpath starts
/// with <see cref="CanvasPathVerb.MoveTo"/>. Coordinates are stored after any
/// transform the caller applied, as the canvas path model requires.
/// </summary>
public sealed class CanvasPath
{
    private readonly List<CanvasPathVerb> _verbs = [];
    private readonly List<double> _points = [];

    public IReadOnlyList<CanvasPathVerb> Verbs => _verbs;

    /// <summary>The x, y pairs of the verbs in order: one pair for a move or line,
    /// three for a curve, none for a close.</summary>
    public IReadOnlyList<double> Points => _points;

    public bool IsEmpty => _verbs.Count == 0;

    /// <summary>The number of stored points, which bounds the memory a path holds.</summary>
    public int PointCount => _points.Count / 2;

    public void MoveTo(double x, double y)
    {
        _verbs.Add(CanvasPathVerb.MoveTo);
        _points.Add(x);
        _points.Add(y);
    }

    public void LineTo(double x, double y)
    {
        _verbs.Add(CanvasPathVerb.LineTo);
        _points.Add(x);
        _points.Add(y);
    }

    public void CubicTo(double x1, double y1, double x2, double y2, double x, double y)
    {
        _verbs.Add(CanvasPathVerb.CubicTo);
        _points.Add(x1);
        _points.Add(y1);
        _points.Add(x2);
        _points.Add(y2);
        _points.Add(x);
        _points.Add(y);
    }

    public void Close() => _verbs.Add(CanvasPathVerb.Close);

    public void Clear()
    {
        _verbs.Clear();
        _points.Clear();
    }

    /// <summary>Appends every subpath of <paramref name="other"/> with each point
    /// mapped through <paramref name="transform"/>.</summary>
    public void Append(CanvasPath other, CanvasMatrix transform)
    {
        ArgumentNullException.ThrowIfNull(other);
        var verbs = other._verbs.ToArray();
        var points = other._points.ToArray();
        _verbs.AddRange(verbs);
        for (var i = 0; i < points.Length; i += 2)
        {
            var (x, y) = transform.Apply(points[i], points[i + 1]);
            _points.Add(x);
            _points.Add(y);
        }
    }

    public CanvasPath Copy()
    {
        var copy = new CanvasPath();
        copy._verbs.AddRange(_verbs);
        copy._points.AddRange(_points);
        return copy;
    }

    public CanvasPath Transformed(CanvasMatrix transform)
    {
        var copy = new CanvasPath();
        copy.Append(this, transform);
        return copy;
    }

    /// <summary>The smallest rectangle that holds every point, control points
    /// included, or null for a path without points.</summary>
    public (double Left, double Top, double Right, double Bottom)? Bounds()
    {
        if (_points.Count == 0)
        {
            return null;
        }

        double left = double.PositiveInfinity, top = double.PositiveInfinity;
        double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
        for (var i = 0; i < _points.Count; i += 2)
        {
            left = Math.Min(left, _points[i]);
            right = Math.Max(right, _points[i]);
            top = Math.Min(top, _points[i + 1]);
            bottom = Math.Max(bottom, _points[i + 1]);
        }

        return (left, top, right, bottom);
    }

    /// <summary>
    /// Whether (x, y) is inside the area the path encloses under
    /// <paramref name="rule"/>. Open subpaths count as closed. A point on the
    /// edge counts as inside.
    /// </summary>
    public bool Contains(double x, double y, CanvasFillRule rule)
    {
        var winding = 0;
        var crossings = 0;
        var onEdge = false;
        foreach (var segment in Segments(closeOpen: true))
        {
            var (ax, ay, bx, by) = segment;
            if (ax == bx && ay == by)
            {
                continue;
            }

            double px = x, py = y;
            if (Math.Abs(ax) > 1e150 || Math.Abs(bx) > 1e150 || Math.Abs(px) > 1e150)
            {
                NormalizeAxis(ref ax, ref bx, ref px);
            }
            if (Math.Abs(ay) > 1e150 || Math.Abs(by) > 1e150 || Math.Abs(py) > 1e150)
            {
                NormalizeAxis(ref ay, ref by, ref py);
            }
            if (OnSegment(px, py, ax, ay, bx, by))
            {
                onEdge = true;
                break;
            }

            if (ay <= py)
            {
                if (by > py && Cross(ax, ay, bx, by, px, py) > 0)
                {
                    winding++;
                    crossings++;
                }
            }
            else if (by <= py && Cross(ax, ay, bx, by, px, py) < 0)
            {
                winding--;
                crossings++;
            }
        }

        return onEdge || (rule == CanvasFillRule.Evenodd ? (crossings & 1) == 1 : winding != 0);
    }

    /// <summary>The path as straight segments, with curves flattened. With
    /// <paramref name="closeOpen"/>, an open subpath gets a closing segment.</summary>
    public IEnumerable<(double X0, double Y0, double X1, double Y1)> Segments(bool closeOpen)
    {
        double startX = 0, startY = 0, lastX = 0, lastY = 0;
        var open = false;
        var p = 0;
        var flattened = new List<(double X, double Y)>();
        for (var v = 0; v < _verbs.Count; v++)
        {
            switch (_verbs[v])
            {
                case CanvasPathVerb.MoveTo:
                    if (open && closeOpen && (lastX != startX || lastY != startY))
                    {
                        yield return (lastX, lastY, startX, startY);
                    }

                    startX = lastX = _points[p];
                    startY = lastY = _points[p + 1];
                    p += 2;
                    open = true;
                    break;
                case CanvasPathVerb.LineTo:
                    yield return (lastX, lastY, _points[p], _points[p + 1]);
                    lastX = _points[p];
                    lastY = _points[p + 1];
                    p += 2;
                    break;
                case CanvasPathVerb.CubicTo:
                    flattened.Clear();
                    FlattenCubic(lastX, lastY, _points[p], _points[p + 1], _points[p + 2], _points[p + 3], _points[p + 4], _points[p + 5], flattened);
                    foreach (var (fx, fy) in flattened)
                    {
                        yield return (lastX, lastY, fx, fy);
                        lastX = fx;
                        lastY = fy;
                    }

                    p += 6;
                    break;
                case CanvasPathVerb.Close:
                    if (open && (lastX != startX || lastY != startY))
                    {
                        yield return (lastX, lastY, startX, startY);
                    }

                    lastX = startX;
                    lastY = startY;
                    open = false;
                    break;
            }
        }

        if (open && closeOpen && (lastX != startX || lastY != startY))
        {
            yield return (lastX, lastY, startX, startY);
        }
    }

    private static void FlattenCubic(double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3, List<(double X, double Y)> output)
    {
        // The control polygon length bounds the curve length; a step per two
        // units keeps the error well under a pixel, capped so one huge curve
        // cannot allocate without bound.
        var length = Math.Sqrt(Square(x1 - x0) + Square(y1 - y0)) + Math.Sqrt(Square(x2 - x1) + Square(y2 - y1)) + Math.Sqrt(Square(x3 - x2) + Square(y3 - y2));
        var steps = double.IsFinite(length) ? (int)Math.Clamp(Math.Ceiling(length / 2), 4, 256) : 4;
        for (var i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            var mt = 1 - t;
            var a = mt * mt * mt;
            var b = 3 * mt * mt * t;
            var c = 3 * mt * t * t;
            var d = t * t * t;
            output.Add((a * x0 + b * x1 + c * x2 + d * x3, a * y0 + b * y1 + c * y2 + d * y3));
        }
    }

    private static double Square(double v) => v * v;

    // Finite transforms can overflow device coordinates. Rescale the axis
    // for this crossing only, keeping subtraction and the cross product finite.
    private static void NormalizeAxis(ref double a, ref double b, ref double point)
    {
        double limit = double.MaxValue;
        double max = Math.Min(limit, Math.Max(Math.Abs(a), Math.Max(Math.Abs(b), Math.Abs(point))));
        double scale = 1e150 / max;
        a = Math.Clamp(a, -limit, limit) * scale;
        b = Math.Clamp(b, -limit, limit) * scale;
        point = Math.Clamp(point, -limit, limit) * scale;
    }

    private static double Cross(double ax, double ay, double bx, double by, double px, double py) =>
        (bx - ax) * (py - ay) - (px - ax) * (by - ay);

    private static bool OnSegment(double px, double py, double ax, double ay, double bx, double by)
    {
        const double Epsilon = 1e-9;
        if (Math.Abs(Cross(ax, ay, bx, by, px, py)) > Epsilon * Math.Max(1, Math.Abs(bx - ax) + Math.Abs(by - ay)))
        {
            return false;
        }

        return px >= Math.Min(ax, bx) - Epsilon && px <= Math.Max(ax, bx) + Epsilon
            && py >= Math.Min(ay, by) - Epsilon && py <= Math.Max(ay, by) + Epsilon;
    }
}

/// <summary>The rule that decides which points a path encloses.</summary>
public enum CanvasFillRule
{
    Nonzero,
    Evenodd,
}
