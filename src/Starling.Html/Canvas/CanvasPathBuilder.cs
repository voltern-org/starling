// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Canvas;
using Starling.Dom;

namespace Starling.Html.Canvas;

/// <summary>One corner radius of <c>roundRect</c>: a circle when both
/// radii match, otherwise an ellipse.</summary>
public readonly record struct CanvasCornerRadius(double X, double Y);

/// <summary>
/// The <c>CanvasPath</c> mixin (HTML §4.12.5.1.6) over a <see cref="CanvasPath"/>.
/// Each command maps its points through a transform before it stores them:
/// the context passes its current transform and <see cref="Path2D"/> passes
/// the identity.
/// </summary>
public sealed class CanvasPathBuilder
{
    /// <summary>The most points one path holds. A command that would pass it
    /// adds nothing, so repeated <c>addPath</c> cannot double a path without
    /// bound, and one fill or hit test walks a bounded number of segments.</summary>
    public const int MaxPoints = 1 << 18;

    private const double Tau = Math.PI * 2;

    private double _lastX;
    private double _lastY;
    private double _startX;
    private double _startY;
    private bool _hasSubpath;

    public CanvasPath Path { get; } = new();

    public void Clear()
    {
        Path.Clear();
        _hasSubpath = false;
    }

    public void MoveTo(double x, double y, CanvasMatrix transform)
    {
        if (!Finite(x, y) || !HasRoom(1))
        {
            return;
        }

        var (dx, dy) = transform.Apply(x, y);
        MoveToDevice(dx, dy);
    }

    public void LineTo(double x, double y, CanvasMatrix transform)
    {
        if (!Finite(x, y) || !HasRoom(1))
        {
            return;
        }

        var (dx, dy) = transform.Apply(x, y);
        if (!_hasSubpath)
        {
            MoveToDevice(dx, dy);
            return;
        }

        LineToDevice(dx, dy);
    }

    public void QuadraticCurveTo(double cpx, double cpy, double x, double y, CanvasMatrix transform)
    {
        if (!Finite(cpx, cpy, x, y) || !HasRoom(3))
        {
            return;
        }

        EnsureSubpath(cpx, cpy, transform);
        var (qx, qy) = transform.Apply(cpx, cpy);
        var (ex, ey) = transform.Apply(x, y);

        // A quadratic curve is the cubic whose controls lie two thirds of the
        // way from each end point to the quadratic control point.
        Path.CubicTo(
            _lastX + (qx - _lastX) * 2 / 3, _lastY + (qy - _lastY) * 2 / 3,
            ex + (qx - ex) * 2 / 3, ey + (qy - ey) * 2 / 3,
            ex, ey);
        SetLast(ex, ey);
    }

    public void BezierCurveTo(double cp1x, double cp1y, double cp2x, double cp2y, double x, double y, CanvasMatrix transform)
    {
        if (!Finite(cp1x, cp1y, cp2x, cp2y) || !Finite(x, y) || !HasRoom(3))
        {
            return;
        }

        EnsureSubpath(cp1x, cp1y, transform);
        var (ax, ay) = transform.Apply(cp1x, cp1y);
        var (bx, by) = transform.Apply(cp2x, cp2y);
        var (ex, ey) = transform.Apply(x, y);
        Path.CubicTo(ax, ay, bx, by, ex, ey);
        SetLast(ex, ey);
    }

    public void ClosePath()
    {
        if (!_hasSubpath)
        {
            return;
        }

        Path.Close();

        // The next subpath starts at the first point of the closed one.
        Path.MoveTo(_startX, _startY);
        SetLast(_startX, _startY);
    }

    public void Rect(double x, double y, double w, double h, CanvasMatrix transform)
    {
        if (!Finite(x, y, w, h) || !HasRoom(6))
        {
            return;
        }

        MoveTo(x, y, transform);
        LineTo(x + w, y, transform);
        LineTo(x + w, y + h, transform);
        LineTo(x, y + h, transform);
        ClosePath();
    }

    /// <summary>HTML §4.12.5.1.6 <c>arcTo</c>. Throws <c>IndexSizeError</c> for a negative radius.</summary>
    public void ArcTo(double x1, double y1, double x2, double y2, double radius, CanvasMatrix transform)
    {
        if (!Finite(x1, y1, x2, y2) || !double.IsFinite(radius))
        {
            return;
        }

        EnsureSubpath(x1, y1, transform);
        if (radius < 0)
        {
            throw DomException.Create("IndexSizeError", "The radius is negative.");
        }

        if (transform.Invert() is not { } inverse || !HasRoom(8))
        {
            return;
        }

        var (x0, y0) = inverse.Apply(_lastX, _lastY);
        if ((x0 == x1 && y0 == y1) || (x1 == x2 && y1 == y2) || radius == 0)
        {
            LineTo(x1, y1, transform);
            return;
        }

        // The tangent points lie where a circle of the radius touches both
        // lines through (x1, y1).
        double ux = x0 - x1, uy = y0 - y1, vx = x2 - x1, vy = y2 - y1;
        var lu = Math.Sqrt(ux * ux + uy * uy);
        var lv = Math.Sqrt(vx * vx + vy * vy);
        var cross = ux * vy - uy * vx;
        if (Math.Abs(cross) <= 1e-12 * lu * lv)
        {
            LineTo(x1, y1, transform);
            return;
        }

        ux /= lu;
        uy /= lu;
        vx /= lv;
        vy /= lv;
        var cos = Math.Clamp(ux * vx + uy * vy, -1, 1);
        var half = Math.Acos(cos) / 2;
        var distance = radius / Math.Tan(half);
        double t0x = x1 + ux * distance, t0y = y1 + uy * distance;
        double t1x = x1 + vx * distance, t1y = y1 + vy * distance;
        var toCenter = radius / Math.Sin(half);
        double bx = ux + vx, by = uy + vy;
        var lb = Math.Sqrt(bx * bx + by * by);
        double cx = x1 + bx / lb * toCenter, cy = y1 + by / lb * toCenter;
        var start = Math.Atan2(t0y - cy, t0x - cx);
        var end = Math.Atan2(t1y - cy, t1x - cx);
        LineTo(t0x, t0y, transform);
        AppendArc(cx, cy, radius, radius, 0, start, end, cross > 0, transform, connect: false);
    }

    /// <summary>HTML §4.12.5.1.6 <c>arc</c>. Throws <c>IndexSizeError</c> for a negative radius.</summary>
    public void Arc(double x, double y, double radius, double startAngle, double endAngle, bool counterclockwise, CanvasMatrix transform) =>
        Ellipse(x, y, radius, radius, 0, startAngle, endAngle, counterclockwise, transform);

    /// <summary>HTML §4.12.5.1.6 <c>ellipse</c>. Throws <c>IndexSizeError</c> for a negative radius.</summary>
    public void Ellipse(double x, double y, double radiusX, double radiusY, double rotation, double startAngle, double endAngle,
        bool counterclockwise, CanvasMatrix transform)
    {
        if (!Finite(x, y, radiusX, radiusY) || !Finite(rotation, startAngle, endAngle))
        {
            return;
        }

        if (radiusX < 0 || radiusY < 0)
        {
            throw DomException.Create("IndexSizeError", "The radius is negative.");
        }

        if (!HasRoom(16))
        {
            return;
        }

        AppendArc(x, y, radiusX, radiusY, rotation, startAngle, endAngle, counterclockwise, transform, connect: true);
    }

    /// <summary>
    /// HTML §4.12.5.1.6 <c>roundRect</c> with radii already converted from
    /// script. Throws <see cref="ArgumentOutOfRangeException"/>, which script
    /// sees as a <c>RangeError</c>, for a wrong radius count or a negative radius.
    /// </summary>
    public void RoundRect(double x, double y, double w, double h, IReadOnlyList<CanvasCornerRadius> radii, CanvasMatrix transform)
    {
        ArgumentNullException.ThrowIfNull(radii);
        if (!Finite(x, y, w, h))
        {
            return;
        }

        if (radii.Count is < 1 or > 4)
        {
            throw new ArgumentOutOfRangeException(nameof(radii), "roundRect takes one to four radii.");
        }

        foreach (var radius in radii)
        {
            if (!double.IsFinite(radius.X) || !double.IsFinite(radius.Y))
            {
                return;
            }

            if (radius.X < 0 || radius.Y < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(radii), "A corner radius is negative.");
            }
        }

        if (!HasRoom(20))
        {
            return;
        }

        var (upperLeft, upperRight, lowerRight, lowerLeft) = radii.Count switch
        {
            1 => (radii[0], radii[0], radii[0], radii[0]),
            2 => (radii[0], radii[1], radii[0], radii[1]),
            3 => (radii[0], radii[1], radii[2], radii[1]),
            _ => (radii[0], radii[1], radii[2], radii[3]),
        };

        Span<double> values =
        [
            x, y, w, h,
            upperLeft.X, upperLeft.Y, upperRight.X, upperRight.Y,
            lowerRight.X, lowerRight.Y, lowerLeft.X, lowerLeft.Y,
        ];
        Span<double> points = stackalloc double[34];
        if (!RoundRectPoints(values, points))
        {
            return;
        }

        MoveTo(points[0], points[1], transform);
        for (int i = 2; i < points.Length; i += 8)
        {
            LineTo(points[i], points[i + 1], transform);
            if (points[i] != points[i + 6] && points[i + 1] != points[i + 7])
            {
                BezierCurveTo(points[i + 2], points[i + 3], points[i + 4], points[i + 5],
                    points[i + 6], points[i + 7], transform);
            }
            else if (points[i] != points[i + 6] || points[i + 1] != points[i + 7])
            {
                // Collapse a degenerate ellipse onto the remaining edge.
                LineTo(points[i + 6], points[i + 7], transform);
            }
        }
        ClosePath();
        MoveTo(x, y, transform);
    }

    /// <summary>Appends <paramref name="other"/> mapped through <paramref name="transform"/>.</summary>
    public void Append(CanvasPathBuilder other, CanvasMatrix transform)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.Path.IsEmpty || !HasRoom(other.Path.PointCount))
        {
            return;
        }

        var (lastX, lastY) = transform.Apply(other._lastX, other._lastY);
        var (startX, startY) = transform.Apply(other._startX, other._startY);
        Path.Append(other.Path, transform);
        _hasSubpath = true;
        _lastX = lastX;
        _lastY = lastY;
        _startX = startX;
        _startY = startY;
    }

    private static bool RoundRectPoints(ReadOnlySpan<double> values, Span<double> points)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryCanvasRoundRect(values, points))
        {
            return true;
        }
#endif
        double x = values[0], y = values[1], w = values[2], h = values[3];
        double right = x + w, bottom = y + h;
        if (!Finite(right, bottom))
        {
            return false;
        }

        // Associate the radii with the vertices in drawing order. Reflection
        // already reverses that order, so the radii themselves stay in place.
        double horizontal = Math.Min(Ratio(Math.Abs(w), values[4], values[6]), Ratio(Math.Abs(w), values[8], values[10]));
        double vertical = Math.Min(Ratio(Math.Abs(h), values[5], values[11]), Ratio(Math.Abs(h), values[7], values[9]));
        double scale = Math.Min(horizontal, vertical);
        double sx = w < 0 ? -scale : scale, sy = h < 0 ? -scale : scale;

        points[0] = x + sx * values[4];
        points[1] = y;
        Corner(points[2..], right, y, right - sx * values[6], y, right, y + sy * values[7]);
        Corner(points[10..], right, bottom, right, bottom - sy * values[9], right - sx * values[8], bottom);
        Corner(points[18..], x, bottom, x + sx * values[10], bottom, x, bottom - sy * values[11]);
        Corner(points[26..], x, y, x, y + sy * values[5], points[0], y);
        return true;

        static double Ratio(double edge, double first, double second)
        {
            double sum = first + second;
            if (sum <= edge)
            {
                return 1;
            }
            return double.IsFinite(sum) ? edge / sum : (edge * 0.5) / (first * 0.5 + second * 0.5);
        }

        static void Corner(Span<double> points, double x, double y, double ax, double ay, double bx, double by)
        {
            const double K = 0.5522847498307936; // 4 tan(π/8) / 3
            points[0] = ax;
            points[1] = ay;
            points[2] = ax + (x - ax) * K;
            points[3] = ay + (y - ay) * K;
            points[4] = bx + (x - bx) * K;
            points[5] = by + (y - by) * K;
            points[6] = bx;
            points[7] = by;
        }
    }

    private void AppendArc(double cx, double cy, double rx, double ry, double rotation, double start,
        double end, bool backwards, CanvasMatrix transform, bool connect)
    {
        Span<double> points = stackalloc double[26];
#if STARLING_BLOOD_ENGINE
        ReadOnlySpan<double> values = [cx, cy, rx, ry, rotation, start, end, backwards ? 1 : 0];
        int count = Starling.Codecs.BloodNative.CanvasArc(values, points)
            ?? ArcPoints(cx, cy, rx, ry, rotation, start, end, backwards, points);
#else
        int count = ArcPoints(cx, cy, rx, ry, rotation, start, end, backwards, points);
#endif
        if (connect)
        {
            LineTo(points[0], points[1], transform);
        }
        for (int i = 2; i < 2 + (count - 1) * 6; i += 6)
        {
            BezierCurveTo(points[i], points[i + 1], points[i + 2], points[i + 3], points[i + 4], points[i + 5], transform);
        }
    }

    private static int ArcPoints(double cx, double cy, double rx, double ry, double rotation, double start,
        double end, bool backwards, Span<double> points)
    {
        var (s, c) = Math.SinCos(rotation);
        var (v, u) = Math.SinCos(start);
        SetPoint(points, u, v);
        if (start == end || (rx == 0 && ry == 0))
        {
            return 1;
        }

        double sweep = backwards ? start - end : end - start;
        if (sweep >= Tau || sweep == -Tau)
        {
            sweep = Tau;
        }
        else if (sweep < 0)
        {
            if (sweep < -Tau)
            {
                var (b, a) = Math.SinCos(end);
                double cross = u * b - v * a;
                sweep = Math.Atan2(backwards ? -cross : cross, u * a + v * b);
            }
            if (sweep <= 0)
            {
                sweep += Tau;
            }
        }

        int count = Math.Clamp((int)Math.Ceiling(sweep / (Math.PI / 2)), 1, 4);
        double step = (backwards ? -sweep : sweep) / count;
        double k = 4.0 / 3 * Math.Tan(step / 4);
        // Rotating the direction vector preserves a quarter turn even at
        // angles so large that adding the step would round to the start.
        var (ds, dc) = Math.SinCos(step);
        for (int i = 0, at = 2; i < count; i++, at += 6)
        {
            double x = u * dc - v * ds, y = u * ds + v * dc;
            if (i + 1 == count)
            {
                (y, x) = Math.SinCos(sweep == Tau ? start : end);
            }

            SetPoint(points[at..], u - k * v, v + k * u);
            SetPoint(points[(at + 2)..], x + k * y, y - k * x);
            SetPoint(points[(at + 4)..], x, y);
            u = x;
            v = y;
        }
        return count + 1;

        void SetPoint(Span<double> point, double a, double b)
        {
            double px = rx * a, py = ry * b;
            point[0] = cx + px * c - py * s;
            point[1] = cy + px * s + py * c;
        }
    }

    private void EnsureSubpath(double x, double y, CanvasMatrix transform)
    {
        if (!_hasSubpath)
        {
            var (dx, dy) = transform.Apply(x, y);
            MoveToDevice(dx, dy);
        }
    }

    private void MoveToDevice(double x, double y)
    {
        Path.MoveTo(x, y);
        _hasSubpath = true;
        _startX = x;
        _startY = y;
        SetLast(x, y);
    }

    private void LineToDevice(double x, double y)
    {
        Path.LineTo(x, y);
        SetLast(x, y);
    }

    private void SetLast(double x, double y)
    {
        _lastX = x;
        _lastY = y;
    }

    private bool HasRoom(int points) => Path.PointCount <= MaxPoints - points;

    private static bool Finite(double a, double b) => double.IsFinite(a) && double.IsFinite(b);

    private static bool Finite(double a, double b, double c) => double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c);

    private static bool Finite(double a, double b, double c, double d) => Finite(a, b) && Finite(c, d);
}
