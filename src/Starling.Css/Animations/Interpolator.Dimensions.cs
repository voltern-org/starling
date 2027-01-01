// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using static Starling.Css.Values.CssNumericInterpolation;

namespace Starling.Css.Animations;

public static partial class Interpolator
{
    private static CssValue? CombineText(PropertyId property, CssValue from, CssValue to, double? progress)
    {
        var a = (from as CssValueList)?.Values;
        var b = (to as CssValueList)?.Values;
        if (property == PropertyId.TextIndent)
        {
            if (a is null && b is null)
            {
                return CombineDimension(from, to, progress, signed: true);
            }
            if (a is not { Count: 2 or 3 } || b?.Count != a.Count || a[1] != b[1] || (a.Count == 3 && a[2] != b[2])
                || CombineDimension(a[0], b[0], progress, signed: true) is not { } length)
            {
                return null;
            }
            return new CssValueList(a.Count == 2 ? [length, a[1]] : [length, a[1], a[2]]);
        }

        if (a is null && b is null)
        {
            return from is CssNumber && to is CssNumber ? Limit(from, to) : null;
        }

        // A missing second limit means auto. A missing third repeats the second.
        if (a is not { Count: 2 or 3 } || b is not { Count: 2 or 3 }
            || Limit(a[0], b[0]) is not { } word || Limit(a[1], b[1]) is not { } before
            || Limit(a[^1], b[^1]) is not { } after)
        {
            return null;
        }
        return CssHyphenationLimits.Specified(new CssValueList([word, before, after]));

        CssValue? Limit(CssValue x, CssValue y) => (x, y) switch
        {
            (CssNumber n, CssNumber m) => new CssNumber(progress is { } p
                ? Blend(n.Value, m.Value, p, 0, int.MaxValue, integer: true) : n.Value + m.Value),
            (CssKeyword { Name: "auto" }, CssKeyword { Name: "auto" }) => x,
            _ => null,
        };
    }

    // CSS Text §8. The normal spacing keyword interpolates as zero.
    private static CssValue? CombineSpacing(CssValue from, CssValue to, double? progress)
    {
        return CombineDimension(Spacing(from), Spacing(to), progress, signed: true);

        static CssValue Spacing(CssValue value) => value is CssKeyword { Name: "normal" } ? CssLength.Zero : value;
    }

    private static bool IsDimension(PropertyId property) => IsSize(property) || property is
        PropertyId.MarginTop or PropertyId.MarginRight or PropertyId.MarginBottom or PropertyId.MarginLeft
        or PropertyId.PaddingTop or PropertyId.PaddingRight or PropertyId.PaddingBottom or PropertyId.PaddingLeft
        or PropertyId.Top or PropertyId.Right or PropertyId.Bottom or PropertyId.Left
        or PropertyId.ScrollPaddingTop or PropertyId.ScrollPaddingRight or PropertyId.ScrollPaddingBottom or PropertyId.ScrollPaddingLeft
        or PropertyId.RowGap or PropertyId.ColumnGap or PropertyId.ColumnWidth or PropertyId.FitTolerance
        or PropertyId.OutlineWidth or PropertyId.OutlineOffset or PropertyId.ColumnRuleWidth
        or PropertyId.BorderTopWidth or PropertyId.BorderRightWidth or PropertyId.BorderBottomWidth or PropertyId.BorderLeftWidth
        or PropertyId.TextDecorationThickness or PropertyId.TextUnderlineOffset
        or PropertyId.VerticalAlign or PropertyId.FontSize;

    private static bool SignedDimension(PropertyId property) => property is
        PropertyId.MarginTop or PropertyId.MarginRight or PropertyId.MarginBottom or PropertyId.MarginLeft
        or PropertyId.Top or PropertyId.Right or PropertyId.Bottom or PropertyId.Left
        or PropertyId.TextDecorationThickness or PropertyId.TextUnderlineOffset
        or PropertyId.VerticalAlign or PropertyId.OutlineOffset;

    // CSS Values §5.6. Interpolation of a length and a percentage produces
    // a calculation. Its percentage basis can change after we sample it.
    private static CssValue? CombineDimension(CssValue from, CssValue to, double? progress, bool signed)
    {
        if (from is CssNumber { Value: 0 })
        {
            from = CssLength.Zero;
        }
        if (to is CssNumber { Value: 0 })
        {
            to = CssLength.Zero;
        }

        if (from is CssLength a && to is CssLength b)
        {
            if (a.Unit == b.Unit)
            {
                return new CssLength(Sample(a.Value, b.Value), a.Unit);
            }

            if (TryToPx(a, out var x) && TryToPx(b, out var y))
            {
                return new CssLength(Sample(x, y), CssLengthUnit.Px);
            }
        }

        if (from is CssPercentage pa && to is CssPercentage pb)
        {
            return new CssPercentage(Sample(pa.Value, pb.Value));
        }

        if (!CssBasicShapeParser.TryParseLengthPercentage(from, out var first)
            || !CssBasicShapeParser.TryParseLengthPercentage(to, out var second))
        {
            return null;
        }

        if (TryComponents(from, out var start) && TryComponents(to, out var end))
        {
            var (pixels, percent) = CombineComponents(start, end, progress);
            return MixedDimension(pixels, percent, signed);
        }

        // Non-linear calculations such as min() still need the percentage basis.
        if (progress is not { } p)
        {
            return new CssCalc(new CalcBinary(CalcOperator.Add, SizeNode(from), SizeNode(to), NumericType.LengthPercentage));
        }

        var sample = CssBasicShapeInterpolation.Lerp(first, second, p);
        if (sample.Length is { } length)
        {
            return !signed && length.Value < 0 ? CssLength.Zero : length;
        }

        return sample.IsPercentage
            ? new CssPercentage(signed ? sample.Percentage : Math.Max(0, sample.Percentage))
            : sample.Calc;

        double Sample(double left, double right)
            => progress is { } t ? Blend(left, right, t, signed ? double.NegativeInfinity : 0, double.PositiveInfinity)
                : left + right;
    }

    private static CssValue MixedDimension(double pixels, double percent, bool signed)
    {
        if (pixels == 0)
        {
            return new CssPercentage(signed ? percent : Math.Max(0, percent));
        }
        return LinearLengthPercentage.Sum(pixels, percent).ToCssValue();
    }

    private static bool TryComponents(CssValue value, out (double Px, double Percent) components)
    {
        switch (value)
        {
            case CssLength length when TryToPx(length, out var px):
                components = (px, 0);
                return true;
            case CssPercentage percentage:
                components = (0, percentage.Value);
                return true;
            case CssCalc calc:
                return calc.TryLengthPercentage(out components);
        }

        components = default;
        return false;
    }
}
