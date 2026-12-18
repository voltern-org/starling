// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

/// <summary>
/// CSS Shapes 1 §4.6: interpolation between two basic shapes of the same
/// function. Each length-percentage blends as calc() when the kinds differ.
/// </summary>
internal static class CssBasicShapeInterpolation
{
    /// <summary>The blended shape, or null when the pair only switches discretely.</summary>
    public static CssBasicShape? Interpolate(CssBasicShape from, CssBasicShape to, double p) => (from, to) switch
    {
        (CssCircleShape a, CssCircleShape b) => Circle(a, b, p),
        (CssEllipseShape a, CssEllipseShape b) => Ellipse(a, b, p),
        (CssInsetShape a, CssInsetShape b) => Inset(a, b, p),
        (CssPolygonShape a, CssPolygonShape b) => Polygon(a, b, p),
        (CssPathShape a, CssPathShape b) => InterpolatePath(a, b, p, interpolateFlags: false),
        _ => null,
    };

    private static CssCircleShape? Circle(CssCircleShape a, CssCircleShape b, double p)
    {
        if (!TryRadius(a.Radius, a.RadiusKeyword, b.Radius, b.RadiusKeyword, p, out var radius))
        {
            return null;
        }

        return new CssCircleShape(radius, radius is null ? a.RadiusKeyword : null, Position(a.Position, b.Position, p));
    }

    private static CssEllipseShape? Ellipse(CssEllipseShape a, CssEllipseShape b, double p)
    {
        if (!TryRadius(a.RadiusX, a.RadiusXKeyword, b.RadiusX, b.RadiusXKeyword, p, out var rx)
            || !TryRadius(a.RadiusY, a.RadiusYKeyword, b.RadiusY, b.RadiusYKeyword, p, out var ry))
        {
            return null;
        }

        return new CssEllipseShape(
            rx, rx is null ? a.RadiusXKeyword : null,
            ry, ry is null ? a.RadiusYKeyword : null,
            Position(a.Position, b.Position, p));
    }

    // Radii blend when both are lengths; matching keywords stay.
    private static bool TryRadius(
        CssLengthPercentage? a, string? aKeyword, CssLengthPercentage? b, string? bKeyword, double p, out CssLengthPercentage? result)
    {
        result = null;
        if (a is not null && b is not null)
        {
            result = Lerp(a, b, p);
            return true;
        }

        return a is null && b is null && (aKeyword ?? "closest-side") == (bKeyword ?? "closest-side");
    }

    private static CssShapePosition Position(CssShapePosition a, CssShapePosition b, double p)
        => new(Lerp(a.X, b.X, p), Lerp(a.Y, b.Y, p));

    private static CssInsetShape Inset(CssInsetShape a, CssInsetShape b, double p)
    {
        IReadOnlyList<CssRadiusPair>? radii = null;
        if (a.Radii is not null || b.Radii is not null)
        {
            var blended = new CssRadiusPair[4];
            for (var i = 0; i < 4; i++)
            {
                var ra = Corner(a.Radii, i);
                var rb = Corner(b.Radii, i);
                blended[i] = new CssRadiusPair(Lerp(ra.H, rb.H, p), Lerp(ra.V, rb.V, p));
            }

            radii = blended;
        }

        return new CssInsetShape(
            Lerp(a.Top, b.Top, p), Lerp(a.Right, b.Right, p), Lerp(a.Bottom, b.Bottom, p), Lerp(a.Left, b.Left, p), radii);

        static CssRadiusPair Corner(IReadOnlyList<CssRadiusPair>? radii, int i)
            => radii is { Count: 4 } ? radii[i] : new CssRadiusPair(Zero, Zero);
    }

    private static CssPolygonShape? Polygon(CssPolygonShape a, CssPolygonShape b, double p)
    {
        if (a.FillRule != b.FillRule || a.Vertices.Count != b.Vertices.Count)
        {
            return null;
        }

        var vertices = new CssPolygonVertex[a.Vertices.Count];
        for (var i = 0; i < vertices.Length; i++)
        {
            vertices[i] = new CssPolygonVertex(Lerp(a.Vertices[i].X, b.Vertices[i].X, p), Lerp(a.Vertices[i].Y, b.Vertices[i].Y, p));
        }

        return new CssPolygonShape(a.FillRule, vertices);
    }

    // SVG 2 §9.3.2 interpolates arc flags. CSS Shapes requires matching flags.
    internal static CssPathShape? InterpolatePath(CssPathShape a, CssPathShape b, double p, bool interpolateFlags)
    {
        if (a.FillRule != b.FillRule || a.Segments.Count != b.Segments.Count)
        {
            return null;
        }

        var segments = new CssPathSegment[a.Segments.Count];
        for (var i = 0; i < segments.Length; i++)
        {
            var (sa, sb) = (a.Segments[i], b.Segments[i]);
            if (sa.Command != sb.Command)
            {
                return null;
            }

            var args = new double[sa.Arguments.Count];
            for (var k = 0; k < args.Length; k++)
            {
                var isFlag = sa.Command is 'A' or 'a' && k is 3 or 4;
                if (isFlag && !interpolateFlags && sa.Arguments[k] != sb.Arguments[k])
                {
                    return null;
                }

                var value = sa.Arguments[k] + ((sb.Arguments[k] - sa.Arguments[k]) * p);
                args[k] = isFlag && value != 0 ? 1 : value;
            }

            segments[i] = new CssPathSegment(sa.Command, args);
        }

        return new CssPathShape(a.FillRule, segments);
    }

    private static readonly CssLengthPercentage Zero = CssLengthPercentage.FromLength(CssLength.Zero);

    /// <summary>Blends two length-percentages, as calc() when they are of different kinds or units.</summary>
    internal static CssLengthPercentage Lerp(CssLengthPercentage a, CssLengthPercentage b, double p)
    {
        if (a.IsPercentage && b.IsPercentage)
        {
            return CssLengthPercentage.FromPercentage(a.Percentage + ((b.Percentage - a.Percentage) * p));
        }

        if (a.Length is { } la && b.Length is { } lb && la.Unit == lb.Unit)
        {
            return CssLengthPercentage.FromLength(new CssLength(la.Value + ((lb.Value - la.Value) * p), la.Unit));
        }

        var terms = new Dictionary<CssLengthUnit, double>();
        if (TryAddLinear(a, 1 - p, terms, out var pa) && TryAddLinear(b, p, terms, out var pb))
        {
            return FromLinear(pa + pb, terms);
        }

        var sum = new CalcBinary(CalcOperator.Add, Scale(a, 1 - p), Scale(b, p), NumericType.LengthPercentage);
        return CssLengthPercentage.FromCalc(new CssCalc(sum));

        static CalcNode Scale(CssLengthPercentage v, double k)
            => v.IsPercentage ? new CalcPercentage(v.Percentage * k)
                : v.Length is { } l ? new CalcLength(l.Value * k, l.Unit)
                : new CalcBinary(CalcOperator.Multiply, v.Calc!.Expression, new CalcNumber(k), NumericType.LengthPercentage);
    }

    /// <summary>
    /// Adds <paramref name="value"/> times <paramref name="k"/> to a sum of
    /// lengths by unit, returning its percentage part, or false when it is not
    /// a sum of scaled lengths and percentages.
    /// </summary>
    internal static bool TryAddLinear(CssLengthPercentage value, double k, Dictionary<CssLengthUnit, double> lengths, out double percent)
    {
        percent = 0;
        if (value.IsPercentage)
        {
            percent = value.Percentage * k;
            return true;
        }

        if (value.Length is { } l)
        {
            lengths[l.Unit] = lengths.GetValueOrDefault(l.Unit) + (l.Value * k);
            return true;
        }

        return TryAddNode(value.Calc!.Expression, k, lengths, ref percent);

        static bool TryAddNode(CalcNode node, double k, Dictionary<CssLengthUnit, double> lengths, ref double percent)
        {
            switch (node)
            {
                case CalcPercentage pct:
                    percent += pct.Value * k;
                    return true;
                case CalcLength len:
                    lengths[len.Unit] = lengths.GetValueOrDefault(len.Unit) + (len.Value * k);
                    return true;
                case CalcNegate neg:
                    return TryAddNode(neg.Operand, -k, lengths, ref percent);
                case CalcBinary { Op: CalcOperator.Add } add:
                    return TryAddNode(add.Left, k, lengths, ref percent) && TryAddNode(add.Right, k, lengths, ref percent);
                case CalcBinary { Op: CalcOperator.Subtract } sub:
                    return TryAddNode(sub.Left, k, lengths, ref percent) && TryAddNode(sub.Right, -k, lengths, ref percent);
                case CalcBinary { Op: CalcOperator.Multiply, Right: CalcNumber n } mul:
                    return TryAddNode(mul.Left, k * n.Value, lengths, ref percent);
                case CalcBinary { Op: CalcOperator.Multiply, Left: CalcNumber n } mul:
                    return TryAddNode(mul.Right, k * n.Value, lengths, ref percent);
                default:
                    return false;
            }
        }
    }

    /// <summary>The simplest value for a percentage plus lengths: a plain value when one term remains, else calc().</summary>
    internal static CssLengthPercentage FromLinear(double percent, Dictionary<CssLengthUnit, double> lengths)
    {
        CalcNode? node = null;
        CssLength? single = null;
        var count = 0;
        foreach (var (unit, value) in lengths)
        {
            if (value == 0)
            {
                continue;
            }

            count++;
            single = new CssLength(value, unit);
            node = node is null
                ? new CalcLength(value, unit)
                : value < 0
                    ? new CalcBinary(CalcOperator.Subtract, node, new CalcLength(-value, unit), NumericType.Length)
                    : new CalcBinary(CalcOperator.Add, node, new CalcLength(value, unit), NumericType.Length);
        }

        if (node is null)
        {
            return CssLengthPercentage.FromPercentage(percent);
        }

        if (percent == 0 && count == 1)
        {
            return CssLengthPercentage.FromLength(single!);
        }

        // The percentage leads, so 100% minus a length reads as it is written.
        CalcNode sum = node switch
        {
            CalcLength { Value: < 0 } first when count == 1
                => new CalcBinary(CalcOperator.Subtract, new CalcPercentage(percent), new CalcLength(-first.Value, first.Unit), NumericType.LengthPercentage),
            _ => new CalcBinary(CalcOperator.Add, new CalcPercentage(percent), node, NumericType.LengthPercentage),
        };
        return CssLengthPercentage.FromCalc(new CssCalc(sum));
    }
}
