using Starling.Css.Properties;

namespace Starling.Css.Values;

/// <summary>
/// Used-value-time resolution for symbolic <see cref="CssCalc"/> trees and
/// individual <see cref="CssLength"/> values. Converts em/rem/lh/rlh/v*/sv*/lv*/dv*/cq*
/// and percentages into absolute pixel lengths using a
/// <see cref="CssResolutionContext"/>.
/// </summary>
public static class CssCalcResolver
{
    // A selected none in light-dark() is an image, even in list-style-image.
    private static readonly CssFunctionValue TransparentImage = new("image", [CssColor.Transparent]);

    internal static CssValue ResolveProperty(PropertyId property, CssValue value, CssResolutionContext ctx)
    {
        if (property == PropertyId.BorderImageSlice && value is CssCalc or CssValueList)
        {
            return CssBorderImage.ComputeSlice(value, ctx);
        }
        var resolved = Resolve(value, ctx, SystemColors.AppliesTo(property));
        // The unit exemption for zero affects syntax only.
        if (property == PropertyId.TextIndent && resolved is CssValueList { Values: [CssNumber { Value: 0 }, ..] } indent)
        {
            var values = indent.Values.ToArray();
            values[0] = CssLength.Zero;
            return new CssValueList(values);
        }
        if (resolved is CssNumber { Value: 0 } && property is PropertyId.PaddingTop or PropertyId.PaddingRight
            or PropertyId.PaddingBottom or PropertyId.PaddingLeft or PropertyId.MarginTop or PropertyId.MarginRight
            or PropertyId.MarginBottom or PropertyId.MarginLeft or PropertyId.Top or PropertyId.Right
            or PropertyId.Bottom or PropertyId.Left or PropertyId.TextIndent
            or PropertyId.Width or PropertyId.Height or PropertyId.MinWidth or PropertyId.MinHeight
            or PropertyId.MaxWidth or PropertyId.MaxHeight or PropertyId.InlineSize or PropertyId.BlockSize
            or PropertyId.MinInlineSize or PropertyId.MinBlockSize or PropertyId.MaxInlineSize or PropertyId.MaxBlockSize
            or PropertyId.ContainIntrinsicWidth or PropertyId.ContainIntrinsicHeight
            or PropertyId.ContainIntrinsicInlineSize or PropertyId.ContainIntrinsicBlockSize)
        {
            return CssLength.Zero;
        }
        if (property == PropertyId.ObjectPosition && resolved is CssValueList components
            && CssBackground.TryParsePosition(components.Values, out var placement))
        {
            return new CssValueList([Coordinate(placement.X), Coordinate(placement.Y)]);

            static CssValue Coordinate(BackgroundPositionAxis axis)
                => axis.Calculation is not null ? new CssCalc(axis.FromStart())
                    : (axis.Edge == BackgroundEdge.Start ? axis.Offset : axis.Offset.FromOppositeEdge()).ToCssValue();
        }
        if (property is PropertyId.CounterReset or PropertyId.CounterSet or PropertyId.CounterIncrement)
        {
            return CssCounters.Computed(resolved);
        }
        return property == PropertyId.TextShadow ? CssShadowShape.ComputedTextShadow(resolved) : resolved;
    }

    /// <summary>Resolve any <see cref="CssValue"/> into a fully-evaluated form.
    /// Returns the input unchanged when no resolution is needed. When
    /// <see cref="CssResolutionContext.HasPercentageBasis"/> is false,
    /// percentages are preserved symbolically.</summary>
    public static CssValue Resolve(CssValue value, CssResolutionContext ctx)
        => Resolve(value, ctx, resolveColors: false);

    private static CssValue Resolve(CssValue value, CssResolutionContext ctx, bool resolveColors)
        => Computed(value switch
        {
            CssCalc calc => ResolveCalc(calc, ctx),
            CssColorExpression expression => expression.Compute(ctx),
            CssKeyword keyword when resolveColors && SystemColors.TryGet(keyword.Name, ctx.DarkColorScheme, out var system)
                => system,
            CssCalcSize size => new CssCalcSize(Resolve(size.Basis, ctx), Resolve(size.Calculation, ctx)),
            CssLength { Unit: CssLengthUnit.Px } len => len,
            CssLength len => new CssLength(ToPx(len.Value, len.Unit, ctx), CssLengthUnit.Px),
            CssTime { Unit: CssTimeUnit.Milliseconds } time => new CssTime(time.InSeconds, CssTimeUnit.Seconds),
            CssPercentage pct => ctx.HasPercentageBasis
                ? new CssLength(pct.Value / 100.0 * ctx.PercentageBasisPx, CssLengthUnit.Px)
                : pct,
            CssValueList list => ResolveEach(list, list.Values, ctx, resolveColors),
            CssFunctionValue { Name: "light-dark", Arguments: [var light, var dark] }
                => (ctx.DarkColorScheme ? dark : light) is CssKeyword { Name: "none" }
                    ? TransparentImage : Resolve(ctx.DarkColorScheme ? dark : light, ctx, resolveColors),
            CssFunctionValue { Name: "palette-mix" } palette
                => ResolveEach(palette, palette.Arguments, ctx.WithNumericPercentages(), resolveColors),
            CssFunctionValue { Name: "cross-fade" } fade => CssBackground.ComputeCrossFade(
                (CssFunctionValue)ResolveEach(fade, fade.Arguments, ctx, resolveColors: true)),
            CssFunctionValue fn => ResolveEach(fn, fn.Arguments, ctx, resolveColors),
            CssPathShape path => CssPathData.Absolute(path),
            CssClipPath clip => ResolveClipPath(clip, ctx),
            CssShapeOutside shape => ResolveShapeOutside(shape, ctx),
            _ => value,
        });

    // CSS Values §10.9.2. Only a top-level calculation loses IEEE
    // sentinels. Keep them inside ResolveNode so, for example, dividing
    // by a negative zero can still produce negative infinity.
    private static CssValue Computed(CssValue value) => value switch
    {
        CssNumber n when Special(n.Value) => new CssNumber(Finite(n.Value)),
        CssLength l when Special(l.Value) => new CssLength(Finite(l.Value), CssLengthUnit.Px),
        CssPercentage p when Special(p.Value) => new CssPercentage(Finite(p.Value) * 100),
        CssTime t when Special(t.Value) => new CssTime(Finite(t.Value), CssTimeUnit.Seconds),
        CssAngle a when Special(a.Value) => new CssAngle(0, CssAngleUnit.Degrees),
        CssFrequency f when Special(f.Value) => new CssFrequency(Finite(f.Value), CssFrequencyUnit.Hertz),
        CssResolution r when Special(r.InDppx) => new CssResolution(Math.Max(0, Finite(r.InDppx)), CssResolutionUnit.Dppx),
        CssResolution r when r.Unit != CssResolutionUnit.Dppx || r.Value < 0
            => new CssResolution(Math.Max(0, r.InDppx), CssResolutionUnit.Dppx),
        _ => value,
    };

    private static bool Special(double value) => !double.IsFinite(value) || value == 0 && double.IsNegative(value);

    // Use the last consecutive integer representable by the float-based
    // renderer for infinity. Leave all authored finite magnitudes alone.
    private static double Finite(double value) => double.IsInfinity(value) ? Math.CopySign(1 << 24, value) : 0;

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

    private static CssValue ResolveCalc(CssCalc calc, CssResolutionContext ctx)
    {
        var node = ResolveNode(calc.Expression, ctx);
        return ReferenceEquals(node, calc.Expression) && node is CalcFunction or CalcBinary or CalcNegate
            ? calc
            : NodeToValue(node);
    }

    private static CssValue ResolveEach(CssValue parent, IReadOnlyList<CssValue> values, CssResolutionContext ctx, bool resolveColors)
    {
        CssValue[]? changed = null;
        for (int i = 0; i < values.Count; i++)
        {
            var original = values[i];
            var resolved = Resolve(original, ctx, resolveColors);
            if (changed is null && !ReferenceEquals(original, resolved))
            {
                changed = CopyPrefix(values, i);
            }

            if (changed is not null)
            {
                changed[i] = resolved;
            }
        }

        if (changed is null)
        {
            return parent;
        }

        return parent is CssFunctionValue fn ? new CssFunctionValue(fn.Name, changed) : new CssValueList(changed);
    }

    private static T[] CopyPrefix<T>(IReadOnlyList<T> values, int length)
    {
        var result = new T[values.Count];
        for (int i = 0; i < length; i++)
        {
            result[i] = values[i];
        }

        return result;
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
            case CssAnchor anchor:
                return UsesUnit(anchor.Side, matches) || anchor.Fallback is { } fallback && UsesUnit(fallback, matches);
            case CssAnchorSize sizeQuery:
                return sizeQuery.Fallback is { } sizeFallback && UsesUnit(sizeFallback, matches);
            case CssCalcSize size:
                return UsesUnit(size.Basis, matches) || UsesUnit(size.Calculation, matches);
            case CssCalculatedColor { Color: var color }:
                return color.First.Calculation is { } first && UsesUnit(first, matches)
                    || color.Second.Calculation is { } second && UsesUnit(second, matches)
                    || color.Third.Calculation is { } third && UsesUnit(third, matches)
                    || color.Alpha.Calculation is { } alpha && UsesUnit(alpha, matches);
            case CssRelativeColor relative:
                foreach (var channel in relative.Channels)
                {
                    if (channel.Node is { } expression && UsesUnit(expression, matches))
                    {
                        return true;
                    }
                }
                return UsesUnit(relative.Origin, matches);
            case CssColorMix mix:
                foreach (var item in mix.Items)
                {
                    if (UsesUnit(item.Color, matches) || item.Weight is { } weight && UsesUnit(weight, matches))
                    {
                        return true;
                    }
                }
                return false;
            case CssColorLayers layers:
                foreach (var layer in layers.Layers)
                {
                    if (UsesUnit(layer.Color, matches))
                    {
                        return true;
                    }
                }
                return false;
            case CssContrastColor contrast:
                return UsesUnit(contrast.Background, matches);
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
            case CalcAnchor query:
                return UsesUnit(query.Query, matches);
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

    /// <summary>True when <paramref name="value"/> has a length relative to the root element's font.</summary>
    public static bool UsesRootFontUnits(CssValue value) => UsesUnit(value, IsRootFontUnit);

    private static bool IsRootFontUnit(CssLengthUnit unit)
        => unit is CssLengthUnit.Rem or CssLengthUnit.Rlh or CssLengthUnit.Rex
            or CssLengthUnit.Rcap or CssLengthUnit.Rch or CssLengthUnit.Ric;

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
            CalcSizeReference when ctx.SizePx is { } size => new CalcLength(size, CssLengthUnit.Px),
            CalcLength { Unit: CssLengthUnit.Px } or CalcAngle { Unit: CssAngleUnit.Degrees }
                or CalcTime { Unit: CssTimeUnit.Seconds } or CalcFrequency { Unit: CssFrequencyUnit.Hertz }
                or CalcResolution { Unit: CssResolutionUnit.Dppx } => node,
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
            CalcFunction { Name: "calc", Arguments: [var numeric] } => ResolveNode(numeric, ctx),
            CalcFunction { Name: "calc-mix" } mix => CalcEvaluator.ResolveMix(mix, ctx),
            CalcFunction f => ResolveFunction(f, ctx),
            _ => node,
        };

    private static CalcNode ResolveFunction(CalcFunction f, CssResolutionContext ctx)
    {
        CalcNode[]? changed = null;
        bool canFold = true;
        bool percentage = false;
        for (int i = 0; i < f.Arguments.Count; i++)
        {
            var original = f.Arguments[i];
            var resolved = ResolveNode(original, ctx);
            if (changed is null && !ReferenceEquals(original, resolved))
            {
                changed = CopyPrefix(f.Arguments, i);
            }

            if (changed is not null)
            {
                changed[i] = resolved;
            }

            if (i == 0)
            {
                percentage = resolved is CalcPercentage;
            }

            if (IsLiteralOrFolded(resolved) && double.IsNaN(GetValue(resolved)))
            {
                return CalcEvaluator.CanonicalLiteral(double.NaN, f.Type);
            }

            // Percentages without a basis can only be compared with percentages.
            canFold &= IsLiteralOrFolded(resolved) && (resolved is CalcPercentage) == percentage;
        }

        if (f.Name == "random")
        {
            return CalcEvaluator.SimplifyRandom(changed is null ? f : f with { Arguments = changed },
                percentages: ctx.NumericPercentages && f.Type == NumericType.Percentage);
        }
        if (!canFold)
        {
            return changed is null ? f : f with { Arguments = changed };
        }

        var args = changed ?? f.Arguments;
        bool round = f.Name.StartsWith("round-", StringComparison.Ordinal);
        var name = round ? "round" : f.Name;
        return name switch
        {
            "min" or "max" => Literal(Extreme(args, name == "min"), PreferredUnit(args), args[0].Type),
            "clamp" => Literal(Math.Max(GetValue(args[0]), Math.Min(GetValue(args[1]), GetValue(args[2]))), PreferredUnit(args), args[1].Type),
            "mod" or "rem" => Literal(CalcEvaluator.Remainder(GetValue(args[0]), GetValue(args[1]), name == "mod"),
                PreferredUnit(args), args[0].Type),
            "abs" => Literal(Math.Abs(GetValue(args[0])), PreferredUnit(args), args[0].Type),
            "sign" => Literal(CalcEvaluator.Sign(GetValue(args[0])), default, NumericType.Number),
            "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "atan2"
                or "sqrt" or "exp" or "log" or "pow" or "hypot"
                or "progress" or "progress-no-clamp" => CalcEvaluator.FoldMath(name, args),
            "round" => Literal(CalcEvaluator.Round(GetValue(args[0]), GetValue(args[1]), round ? f.Name.AsSpan(6) : "nearest"),
                PreferredUnit(args), args[0].Type),
            _ => changed is null ? f : f with { Arguments = changed },
        };
    }

    private static double Extreme(IReadOnlyList<CalcNode> args, bool minimum)
    {
        if (args.Count == 0)
        {
            throw new InvalidOperationException("Sequence contains no elements");
        }

        double result = GetValue(args[0]);
        for (int i = 1; i < args.Count; i++)
        {
            double next = GetValue(args[i]);
            result = minimum ? Math.Min(result, next) : Math.Max(result, next);
        }

        return result;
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
                CalcOperator.Divide => new CalcNumber(ln.Value / rn.Value),
                _ => new CalcBinary(op, left, right, resultType),
            };
        }
        if (op is CalcOperator.Multiply or CalcOperator.Divide)
        {
            if (right is CalcNumber n2)
            {
                return Scale(left, op == CalcOperator.Multiply ? n2.Value : 1.0 / n2.Value);
            }

            if (op == CalcOperator.Divide && left.Type == right.Type && IsLiteralOrFolded(left) && IsLiteralOrFolded(right))
            {
                return new CalcNumber(GetValue(left) / GetValue(right));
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
        if (op is CalcOperator.Add or CalcOperator.Subtract && left is CalcTime lT && right is CalcTime rT)
        {
            return CalcEvaluator.AddTimes(op, lT, rT);
        }
        if (op is CalcOperator.Add or CalcOperator.Subtract && left is CalcResolution lR && right is CalcResolution rR)
        {
            return CalcEvaluator.AddResolutions(op, lR, rR);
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

    internal static double ToPx(double value, CssLengthUnit unit, CssResolutionContext ctx)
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
            CssLengthUnit.Rex => value * (ctx.RootMetrics?.XHeight.Value ?? ctx.RootFontSizePx * .5),
            CssLengthUnit.Rcap => value * (ctx.RootMetrics?.CapHeight.Value ?? ctx.RootFontSizePx * .7),
            CssLengthUnit.Rch => value * (ctx.RootMetrics?.ZeroAdvance.Value ?? ctx.RootFontSizePx * .5),
            CssLengthUnit.Ric => value * (ctx.RootMetrics?.IcAdvance.Value ?? ctx.RootFontSizePx),
            CssLengthUnit.Vw => value * ctx.ViewportWidthPx / 100.0,
            CssLengthUnit.Vh => value * ctx.ViewportHeightPx / 100.0,
            CssLengthUnit.Vmin => value * Math.Min(ctx.ViewportWidthPx, ctx.ViewportHeightPx) / 100.0,
            CssLengthUnit.Vmax => value * Math.Max(ctx.ViewportWidthPx, ctx.ViewportHeightPx) / 100.0,
            CssLengthUnit.Vi => value * ctx.ViewportInlinePx / 100.0,
            CssLengthUnit.Vb => value * ctx.ViewportBlockPx / 100.0,
            CssLengthUnit.Svw => value * ctx.SmallViewportWidthPx / 100.0,
            CssLengthUnit.Svh => value * ctx.SmallViewportHeightPx / 100.0,
            CssLengthUnit.Svi => value * (ctx.HorizontalViewport ? ctx.SmallViewportWidthPx : ctx.SmallViewportHeightPx) / 100.0,
            CssLengthUnit.Svb => value * (ctx.HorizontalViewport ? ctx.SmallViewportHeightPx : ctx.SmallViewportWidthPx) / 100.0,
            CssLengthUnit.Svmin => value * Math.Min(ctx.SmallViewportWidthPx, ctx.SmallViewportHeightPx) / 100.0,
            CssLengthUnit.Svmax => value * Math.Max(ctx.SmallViewportWidthPx, ctx.SmallViewportHeightPx) / 100.0,
            CssLengthUnit.Lvw => value * ctx.LargeViewportWidthPx / 100.0,
            CssLengthUnit.Lvh => value * ctx.LargeViewportHeightPx / 100.0,
            CssLengthUnit.Lvi => value * (ctx.HorizontalViewport ? ctx.LargeViewportWidthPx : ctx.LargeViewportHeightPx) / 100.0,
            CssLengthUnit.Lvb => value * (ctx.HorizontalViewport ? ctx.LargeViewportHeightPx : ctx.LargeViewportWidthPx) / 100.0,
            CssLengthUnit.Lvmin => value * Math.Min(ctx.LargeViewportWidthPx, ctx.LargeViewportHeightPx) / 100.0,
            CssLengthUnit.Lvmax => value * Math.Max(ctx.LargeViewportWidthPx, ctx.LargeViewportHeightPx) / 100.0,
            CssLengthUnit.Dvw => value * ctx.DynamicViewportWidthPx / 100.0,
            CssLengthUnit.Dvh => value * ctx.DynamicViewportHeightPx / 100.0,
            CssLengthUnit.Dvi => value * (ctx.HorizontalViewport ? ctx.DynamicViewportWidthPx : ctx.DynamicViewportHeightPx) / 100.0,
            CssLengthUnit.Dvb => value * (ctx.HorizontalViewport ? ctx.DynamicViewportHeightPx : ctx.DynamicViewportWidthPx) / 100.0,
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
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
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
