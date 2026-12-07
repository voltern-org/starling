namespace Starling.Css.Values;

/// <summary>
/// Used-value-time resolution for symbolic <see cref="CssCalc"/> trees and
/// individual <see cref="CssLength"/> values. Converts em/rem/lh/rlh/v*/sv*/lv*/dv*/cq*
/// and percentages into absolute pixel lengths using a
/// <see cref="CssResolutionContext"/>.
/// </summary>
public static class CssCalcResolver
{
    /// <summary>Resolve any <see cref="CssValue"/> into a fully-evaluated form.
    /// Returns the input unchanged when no resolution is needed. When
    /// <see cref="CssResolutionContext.HasPercentageBasis"/> is false,
    /// percentages are preserved symbolically.</summary>
    public static CssValue Resolve(CssValue value, CssResolutionContext ctx)
        => value switch
        {
            CssCalc calc => NodeToValue(ResolveNode(calc.Expression, ctx)),
            CssLength { Unit: CssLengthUnit.Px } len => len,
            CssLength len => new CssLength(ToPx(len.Value, len.Unit, ctx), CssLengthUnit.Px),
            CssPercentage pct => ctx.HasPercentageBasis
                ? new CssLength(pct.Value / 100.0 * ctx.PercentageBasisPx, CssLengthUnit.Px)
                : pct,
            CssValueList list => new CssValueList(ResolveEach(list.Values, ctx)),
            CssFunctionValue fn => new CssFunctionValue(fn.Name, ResolveEach(fn.Arguments, ctx)),
            CssClipPath clip => ResolveClipPath(clip, ctx),
            CssShapeOutside shape => ResolveShapeOutside(shape, ctx),
            _ => value,
        };

    // Separate from Resolve so the lambda's closure is allocated only for clip paths.
    private static CssClipPath ResolveClipPath(CssClipPath clip, CssResolutionContext ctx)
        => clip.MapLengths(lp => Resolve(lp, ctx));

    private static CssShapeOutside ResolveShapeOutside(CssShapeOutside shape, CssResolutionContext ctx)
        => shape.MapLengths(lp => Resolve(lp, ctx));

    /// <summary>
    /// Resolves the lengths of <paramref name="value"/> to px and keeps
    /// percentages, which have no basis until a reference box is known.
    /// Returns <paramref name="value"/> when nothing changes.
    /// </summary>
    public static CssLengthPercentage Resolve(CssLengthPercentage value, CssResolutionContext ctx)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(ctx);
        if (value.Length is { Unit: CssLengthUnit.Px } || value.IsPercentage)
        {
            return value;
        }

        CssValue resolved = value.Calc is { } calc ? Resolve(calc, ctx) : Resolve(value.Length!, ctx);
        return resolved switch
        {
            CssLength l => CssLengthPercentage.FromLength(l),
            CssPercentage pct => CssLengthPercentage.FromPercentage(pct.Value),
            CssCalc c => ReferenceEquals(c, value.Calc) ? value : CssLengthPercentage.FromCalc(c),
            _ => value,
        };
    }

    // A loop, not a lambda: a lambda's closure would be allocated on every
    // Resolve call, including the many that return the value unchanged.
    private static List<CssValue> ResolveEach(IReadOnlyList<CssValue> values, CssResolutionContext ctx)
    {
        var resolved = new List<CssValue>(values.Count);
        foreach (var value in values)
        {
            resolved.Add(Resolve(value, ctx));
        }

        return resolved;
    }

    /// <summary>True when resolving <paramref name="value"/> reads the query
    /// container size: it holds a <c>cq*</c> length.</summary>
    public static bool UsesContainerUnits(CssValue value) => UsesUnit(value, IsContainerUnit);

    /// <summary>True when <paramref name="value"/> has a length relative to the element's own font: em, ex, ch, cap, ic or lh.</summary>
    public static bool UsesFontRelativeUnits(CssValue value) => UsesUnit(value, IsFontRelativeUnit);

    private static bool UsesUnit(CssValue value, Func<CssLengthUnit, bool> matches)
    {
        switch (value)
        {
            case CssLength len:
                return matches(len.Unit);
            case CssCalc calc:
                return UsesUnit(calc.Expression, matches);
            case CssValueList list:
                foreach (var v in list.Values)
                {
                    if (UsesUnit(v, matches))
                    {
                        return true;
                    }
                }

                return false;
            case CssFunctionValue fn:
                foreach (var a in fn.Arguments)
                {
                    if (UsesUnit(a, matches))
                    {
                        return true;
                    }
                }

                return false;
            case CssClipPath clip:
                return clip.Shape is { } clipShape && ShapeUsesUnit(clipShape, matches);
            case CssShapeOutside { Shape: { } shape }:
                return ShapeUsesUnit(shape, matches);
            default:
                return false;
        }
    }

    // Separate from UsesUnit so non-shape values allocate no closure.
    private static bool ShapeUsesUnit(CssBasicShape shape, Func<CssLengthUnit, bool> matches)
    {
        var uses = false;
        shape.MapLengths(lp =>
        {
            uses |= lp.Length is { } l ? matches(l.Unit) : lp.Calc is { } c && UsesUnit(c.Expression, matches);
            return lp;
        });
        return uses;
    }

    private static bool UsesUnit(CalcNode node, Func<CssLengthUnit, bool> matches)
    {
        switch (node)
        {
            case CalcLength l:
                return matches(l.Unit);
            case CalcNegate n:
                return UsesUnit(n.Operand, matches);
            case CalcBinary b:
                return UsesUnit(b.Left, matches) || UsesUnit(b.Right, matches);
            case CalcFunction f:
                foreach (var a in f.Arguments)
                {
                    if (UsesUnit(a, matches))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    /// <summary>True when <paramref name="value"/> has a length relative to the root element's font: rem or rlh.</summary>
    public static bool UsesRootFontUnits(CssValue value) => UsesUnit(value, IsRootFontUnit);

    private static bool IsRootFontUnit(CssLengthUnit unit) => unit is CssLengthUnit.Rem or CssLengthUnit.Rlh;

    private static bool IsFontRelativeUnit(CssLengthUnit unit)
        => unit is CssLengthUnit.Em or CssLengthUnit.Ex or CssLengthUnit.Ch or CssLengthUnit.Cap
            or CssLengthUnit.Ic or CssLengthUnit.Lh;

    private static bool IsContainerUnit(CssLengthUnit unit)
        => unit is CssLengthUnit.Cqw or CssLengthUnit.Cqh or CssLengthUnit.Cqi or CssLengthUnit.Cqb
            or CssLengthUnit.Cqmin or CssLengthUnit.Cqmax;

    /// <summary>Resolve a <see cref="CssLength"/> directly to pixels.</summary>
    public static double ResolveToPx(CssLength length, CssResolutionContext ctx)
        => ToPx(length.Value, length.Unit, ctx);

    /// <summary>Walk a calc tree, resolving every relative leaf to its absolute
    /// counterpart and folding constants. Returns the simplified node.</summary>
    public static CalcNode ResolveNode(CalcNode node, CssResolutionContext ctx)
        => node switch
        {
            CalcLength l => new CalcLength(ToPx(l.Value, l.Unit, ctx), CssLengthUnit.Px),
            CalcPercentage p when ctx.HasPercentageBasis
                => new CalcLength(p.Value / 100.0 * ctx.PercentageBasisPx, CssLengthUnit.Px),
            CalcPercentage p => p,
            CalcAngle a => new CalcAngle(a.InDegrees(), CssAngleUnit.Degrees),
            CalcTime t => new CalcTime(t.InSeconds(), CssTimeUnit.Seconds),
            CalcFrequency f => new CalcFrequency(f.InHertz(), CssFrequencyUnit.Hertz),
            CalcResolution r => new CalcResolution(r.InDppx(), CssResolutionUnit.Dppx),
            CalcNegate n => Negate(ResolveNode(n.Operand, ctx)),
            CalcBinary b => Combine(b.Op, ResolveNode(b.Left, ctx), ResolveNode(b.Right, ctx), b.ResultType),
            CalcFunction f => ResolveFunction(f, ctx),
            _ => node,
        };

    private static CalcNode ResolveFunction(CalcFunction f, CssResolutionContext ctx)
    {
        var args = f.Arguments.Select(a => ResolveNode(a, ctx)).ToList();
        var name = f.Name.StartsWith("round-") ? "round" : f.Name;
        var strategy = f.Name.StartsWith("round-") ? f.Name["round-".Length..] : "nearest";

        // A percentage without a basis cannot be compared with a length, so
        // such a function stays symbolic until layout gives the basis.
        if (!args.All(IsLiteralOrFolded)
            || (args.Any(a => a is CalcPercentage) && !args.All(a => a is CalcPercentage)))
        {
            return f with { Arguments = args };
        }

        return name switch
        {
            "min" => Literal(args.Min(GetValue), PreferredUnit(args), args[0].Type),
            "max" => Literal(args.Max(GetValue), PreferredUnit(args), args[0].Type),
            "clamp" => Literal(Math.Clamp(GetValue(args[1]), GetValue(args[0]), GetValue(args[2])), PreferredUnit(args), args[1].Type),
            "mod" => DoMod(GetValue(args[0]), GetValue(args[1]), PreferredUnit(args), args[0].Type, true),
            "rem" => DoMod(GetValue(args[0]), GetValue(args[1]), PreferredUnit(args), args[0].Type, false),
            "abs" => Literal(Math.Abs(GetValue(args[0])), PreferredUnit(args), args[0].Type),
            "sign" => Literal(Math.Sign(GetValue(args[0])), default, NumericType.Number),
            "round" => DoRound(GetValue(args[0]), GetValue(args[1]), strategy, PreferredUnit(args), args[0].Type),
            _ => f with { Arguments = args },
        };
    }

    private static CalcNode DoMod(double a, double b, UnitKind unit, NumericType type, bool isMod)
    {
        if (b == 0)
        {
            return Literal(double.NaN, unit, type);
        }

        var v = isMod ? a - Math.Floor(a / b) * b : a - Math.Truncate(a / b) * b;
        return Literal(v, unit, type);
    }

    private static CalcNode DoRound(double a, double b, string strategy, UnitKind unit, NumericType type)
    {
        if (b == 0)
        {
            return Literal(double.NaN, unit, type);
        }

        var q = a / b;
        var rounded = strategy switch
        {
            "up" => Math.Ceiling(q),
            "down" => Math.Floor(q),
            "to-zero" => Math.Truncate(q),
            _ => Math.Round(q, MidpointRounding.ToEven),
        };
        return Literal(rounded * b, unit, type);
    }

    private static CalcNode Combine(CalcOperator op, CalcNode left, CalcNode right, NumericType resultType)
    {
        if (left is CalcNumber ln && right is CalcNumber rn)
        {
            return op switch
            {
                CalcOperator.Add => new CalcNumber(ln.Value + rn.Value),
                CalcOperator.Subtract => new CalcNumber(ln.Value - rn.Value),
                CalcOperator.Multiply => new CalcNumber(ln.Value * rn.Value),
                CalcOperator.Divide => new CalcNumber(rn.Value == 0 ? double.NaN : ln.Value / rn.Value),
                _ => new CalcBinary(op, left, right, resultType),
            };
        }
        if (op is CalcOperator.Multiply or CalcOperator.Divide)
        {
            if (right is CalcNumber n2)
            {
                return Scale(left, op == CalcOperator.Multiply ? n2.Value : (n2.Value == 0 ? double.NaN : 1.0 / n2.Value));
            }

            if (left is CalcNumber n1 && op == CalcOperator.Multiply)
            {
                return Scale(right, n1.Value);
            }
        }
        if (op is CalcOperator.Add or CalcOperator.Subtract && left is CalcLength lL && right is CalcLength rL)
        {
            var sum = lL.Value + (op == CalcOperator.Add ? 1 : -1) * rL.Value;
            return new CalcLength(sum, CssLengthUnit.Px);
        }
        if (op is CalcOperator.Add or CalcOperator.Subtract && left is CalcPercentage lP && right is CalcPercentage rP)
        {
            var sum = lP.Value + (op == CalcOperator.Add ? 1 : -1) * rP.Value;
            return new CalcPercentage(sum);
        }
        if (op is CalcOperator.Add or CalcOperator.Subtract && left is CalcAngle lA && right is CalcAngle rA)
        {
            var sum = lA.Value + (op == CalcOperator.Add ? 1 : -1) * rA.Value;
            return new CalcAngle(sum, CssAngleUnit.Degrees);
        }
        return new CalcBinary(op, left, right, resultType);
    }

    private static CalcNode Negate(CalcNode op)
        => op switch
        {
            CalcNumber n => new CalcNumber(-n.Value),
            CalcLength l => new CalcLength(-l.Value, l.Unit),
            CalcPercentage p => new CalcPercentage(-p.Value),
            CalcAngle a => new CalcAngle(-a.Value, a.Unit),
            CalcTime t => new CalcTime(-t.Value, t.Unit),
            CalcFrequency f => new CalcFrequency(-f.Value, f.Unit),
            CalcResolution r => new CalcResolution(-r.Value, r.Unit),
            _ => new CalcNegate(op),
        };

    private static CalcNode Scale(CalcNode n, double s)
        => n switch
        {
            CalcNumber x => new CalcNumber(x.Value * s),
            CalcLength x => new CalcLength(x.Value * s, x.Unit),
            CalcPercentage x => new CalcPercentage(x.Value * s),
            CalcAngle x => new CalcAngle(x.Value * s, x.Unit),
            CalcTime x => new CalcTime(x.Value * s, x.Unit),
            CalcFrequency x => new CalcFrequency(x.Value * s, x.Unit),
            CalcResolution x => new CalcResolution(x.Value * s, x.Unit),
            _ => new CalcBinary(CalcOperator.Multiply, n, new CalcNumber(s), n.Type),
        };

    private static CssValue NodeToValue(CalcNode node)
        => node switch
        {
            CalcNumber n => new CssNumber(n.Value),
            CalcLength l => new CssLength(l.Value, l.Unit),
            CalcPercentage p => new CssPercentage(p.Value),
            CalcAngle a => new CssAngle(a.Value, a.Unit),
            CalcTime t => new CssTime(t.Value, t.Unit),
            CalcFrequency f => new CssFrequency(f.Value, f.Unit),
            CalcResolution r => new CssResolution(r.Value, r.Unit),
            _ => new CssCalc(node),
        };

    private static double ToPx(double value, CssLengthUnit unit, CssResolutionContext ctx)
        => unit switch
        {
            CssLengthUnit.Px => value,
            CssLengthUnit.Pt => value * 4d / 3d,
            CssLengthUnit.Pc => value * 16d,
            CssLengthUnit.In => value * 96d,
            CssLengthUnit.Cm => value * 96d / 2.54d,
            CssLengthUnit.Mm => value * 96d / 25.4d,
            CssLengthUnit.Q => value * 96d / 101.6d,
            CssLengthUnit.Em => value * ctx.FontSizePx,
            CssLengthUnit.Rem => value * ctx.RootFontSizePx,
            CssLengthUnit.Ex => value * ctx.XHeightPx,
            CssLengthUnit.Cap => value * ctx.CapHeightPx,
            CssLengthUnit.Ch => value * ctx.ZeroAdvancePx,
            CssLengthUnit.Ic => value * ctx.IcAdvancePx,
            CssLengthUnit.Lh => value * ctx.LineHeightPx,
            CssLengthUnit.Rlh => value * ctx.RootLineHeightPx,
            CssLengthUnit.Vw => value * ctx.ViewportWidthPx / 100.0,
            CssLengthUnit.Vh => value * ctx.ViewportHeightPx / 100.0,
            CssLengthUnit.Vmin => value * Math.Min(ctx.ViewportWidthPx, ctx.ViewportHeightPx) / 100.0,
            CssLengthUnit.Vmax => value * Math.Max(ctx.ViewportWidthPx, ctx.ViewportHeightPx) / 100.0,
            CssLengthUnit.Vi => value * ctx.ViewportInlinePx / 100.0,
            CssLengthUnit.Vb => value * ctx.ViewportBlockPx / 100.0,
            CssLengthUnit.Svw => value * ctx.SmallViewportWidthPx / 100.0,
            CssLengthUnit.Svh => value * ctx.SmallViewportHeightPx / 100.0,
            CssLengthUnit.Svmin => value * Math.Min(ctx.SmallViewportWidthPx, ctx.SmallViewportHeightPx) / 100.0,
            CssLengthUnit.Svmax => value * Math.Max(ctx.SmallViewportWidthPx, ctx.SmallViewportHeightPx) / 100.0,
            CssLengthUnit.Lvw => value * ctx.LargeViewportWidthPx / 100.0,
            CssLengthUnit.Lvh => value * ctx.LargeViewportHeightPx / 100.0,
            CssLengthUnit.Lvmin => value * Math.Min(ctx.LargeViewportWidthPx, ctx.LargeViewportHeightPx) / 100.0,
            CssLengthUnit.Lvmax => value * Math.Max(ctx.LargeViewportWidthPx, ctx.LargeViewportHeightPx) / 100.0,
            CssLengthUnit.Dvw => value * ctx.DynamicViewportWidthPx / 100.0,
            CssLengthUnit.Dvh => value * ctx.DynamicViewportHeightPx / 100.0,
            CssLengthUnit.Dvmin => value * Math.Min(ctx.DynamicViewportWidthPx, ctx.DynamicViewportHeightPx) / 100.0,
            CssLengthUnit.Dvmax => value * Math.Max(ctx.DynamicViewportWidthPx, ctx.DynamicViewportHeightPx) / 100.0,
            CssLengthUnit.Cqw => value * ctx.ContainerWidthPx / 100.0,
            CssLengthUnit.Cqh => value * ctx.ContainerHeightPx / 100.0,
            CssLengthUnit.Cqi => value * ctx.ContainerInlinePx / 100.0,
            CssLengthUnit.Cqb => value * ctx.ContainerBlockPx / 100.0,
            CssLengthUnit.Cqmin => value * Math.Min(ctx.ContainerWidthPx, ctx.ContainerHeightPx) / 100.0,
            CssLengthUnit.Cqmax => value * Math.Max(ctx.ContainerWidthPx, ctx.ContainerHeightPx) / 100.0,
            _ => value,
        };

    private static bool IsLiteralOrFolded(CalcNode n) => n is CalcNumber or CalcLength or CalcPercentage
        or CalcAngle or CalcTime or CalcFrequency or CalcResolution;

    private static double GetValue(CalcNode n) => n switch
    {
        CalcNumber x => x.Value,
        CalcLength x => x.Value,
        CalcPercentage x => x.Value,
        CalcAngle x => x.InDegrees(),
        CalcTime x => x.InSeconds(),
        CalcFrequency x => x.InHertz(),
        CalcResolution x => x.InDppx(),
        _ => 0,
    };

    private enum UnitKind { Number, LengthPx, Percentage, AngleDeg, TimeSec, FreqHz, ResDppx }

    private static UnitKind PreferredUnit(IReadOnlyList<CalcNode> args)
    {
        foreach (var a in args)
        {
            switch (a)
            {
                case CalcLength: return UnitKind.LengthPx;
                case CalcAngle: return UnitKind.AngleDeg;
                case CalcTime: return UnitKind.TimeSec;
                case CalcFrequency: return UnitKind.FreqHz;
                case CalcResolution: return UnitKind.ResDppx;
                case CalcPercentage: return UnitKind.Percentage;
            }
        }

        return UnitKind.Number;
    }

    private static CalcNode Literal(double v, UnitKind unit, NumericType _) => unit switch
    {
        UnitKind.LengthPx => new CalcLength(v, CssLengthUnit.Px),
        UnitKind.AngleDeg => new CalcAngle(v, CssAngleUnit.Degrees),
        UnitKind.TimeSec => new CalcTime(v, CssTimeUnit.Seconds),
        UnitKind.FreqHz => new CalcFrequency(v, CssFrequencyUnit.Hertz),
        UnitKind.ResDppx => new CalcResolution(v, CssResolutionUnit.Dppx),
        UnitKind.Percentage => new CalcPercentage(v),
        _ => new CalcNumber(v),
    };
}

internal static class CalcResolverExtensions
{
    public static double InSeconds(this CalcTime t) => t.Unit == CssTimeUnit.Seconds ? t.Value : t.Value / 1000.0;

    public static double InHertz(this CalcFrequency f) => f.Unit == CssFrequencyUnit.Hertz ? f.Value : f.Value * 1000.0;

    public static double InDppx(this CalcResolution r) => r.Unit switch
    {
        CssResolutionUnit.Dppx => r.Value,
        CssResolutionUnit.Dpi => r.Value / 96.0,
        CssResolutionUnit.Dpcm => r.Value * 2.54 / 96.0,
        _ => r.Value,
    };
}
