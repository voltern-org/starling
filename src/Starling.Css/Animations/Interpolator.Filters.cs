// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;

namespace Starling.Css.Animations;

public static partial class Interpolator
{
    // Filter Effects 1 §6.4 and §13: pair functions in list order and pad a
    // shorter list with the matching functions' neutral values.
    private static CssValue? InterpolateFilters(CssValue from, CssValue to, double progress)
    {
        if (ReferenceEquals(from, to))
        {
            return from;
        }

        var a = Functions(from);
        var b = Functions(to);
        var count = Math.Max(a.Count, b.Count);
        if (count == 0)
        {
            return from;
        }

        var samples = new CssValue[count];
        for (var i = 0; i < count; i++)
        {
            var left = i < a.Count ? a[i] : null;
            var right = i < b.Count ? b[i] : null;
            if (left is not (null or CssFunctionValue) || right is not (null or CssFunctionValue)
                || BlendFilter(left as CssFunctionValue, right as CssFunctionValue, progress) is not { } sample)
            {
                return null;
            }
            samples[i] = sample;
        }

        return count == 1 ? samples[0] : new CssValueList(samples);

        static IReadOnlyList<CssValue> Functions(CssValue value) => value switch
        {
            CssKeyword { Name: "none" } => [],
            CssValueList list => list.Values,
            _ => [value],
        };
    }

    private static CssFunctionValue? BlendFilter(CssFunctionValue? left, CssFunctionValue? right, double progress)
    {
        var name = (left ?? right)!.Name;
        if (left is not null && right is not null && left.Name != right.Name)
        {
            return null;
        }
        if (name == "drop-shadow")
        {
            var a = DropShadow(left);
            var b = DropShadow(right);
            if (a is null || b is null || CombineShadow(a, b, progress, inset: false) is not { } shadow)
            {
                return null;
            }

            var values = new List<CssValue>(4);
            if (shadow.Color is { } color)
            {
                values.Add(color);
            }
            values.Add(shadow.OffsetX);
            values.Add(shadow.OffsetY);
            values.Add(shadow.Blur);
            return new CssFunctionValue(name, [new CssValueList(values)]);
        }

        if (left?.Arguments.Count > 1 || right?.Arguments.Count > 1)
        {
            return null;
        }
        var start = Argument(left);
        var end = Argument(right);
        CssValue? value;
        switch (name)
        {
            case "blur":
                if (Length(start) is not { } a || Length(end) is not { } b
                    || CombineDimension(a, b, progress, signed: false) is not CssLength radius)
                {
                    return null;
                }
                value = radius;
                break;
            case "hue-rotate":
                if (Degrees(start) is not { } startAngle || Degrees(end) is not { } endAngle)
                {
                    return null;
                }
                value = new CssAngle(Lerp(startAngle, endAngle, progress), CssAngleUnit.Degrees);
                break;
            case "brightness" or "contrast" or "saturate" or "grayscale" or "sepia" or "invert" or "opacity":
                var neutral = name is "grayscale" or "sepia" or "invert" ? 0 : 1;
                if (Amount(start, left is null ? neutral : 1) is not { } x || Amount(end, right is null ? neutral : 1) is not { } y)
                {
                    return null;
                }
                var max = name is "grayscale" or "sepia" or "invert" or "opacity" ? 1 : double.PositiveInfinity;
                value = new CssNumber(Math.Clamp(Lerp(x, y, progress), 0, max));
                break;
            default:
                return null;
        }

        return new CssFunctionValue(name, [value]);

        static CssValue? Argument(CssFunctionValue? function) => function?.Arguments is [var value]
            && value is not CssValueList { Values.Count: 0 } ? value : null;

        static double? Amount(CssValue? value, double fallback) => value switch
        {
            null => fallback,
            CssNumber number => number.Value,
            CssPercentage percentage => percentage.Value / 100,
            _ => null,
        };

        static CssLength? Length(CssValue? value) => value is null or CssNumber { Value: 0 } ? CssLength.Zero : value as CssLength;

        static double? Degrees(CssValue? value) => value switch
        {
            null or CssNumber { Value: 0 } => 0,
            CssAngle angle => angle.InDegrees,
            _ => null,
        };
    }

    private static CssShadow? DropShadow(CssFunctionValue? function)
    {
        if (function is null)
        {
            return new CssShadow(CssLength.Zero, CssLength.Zero, CssLength.Zero, CssLength.Zero, CssColor.Transparent, false);
        }

        return function.Arguments is [var argument] && CssBoxShadowParser.Parse(argument).Layers is [var shadow]
            && !shadow.Inset && shadow.Spread.Value == 0 ? shadow : null;
    }
}
