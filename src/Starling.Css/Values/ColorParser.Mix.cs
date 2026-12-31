// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

public static partial class ColorParser
{
    private static bool TryParseColorMix(IReadOnlyList<CssComponentValue> raw, out CssColor color)
    {
        if (TryParseMix(raw, out var mix) && mix.Compute() is CssColor concrete)
        {
            color = concrete;
            return true;
        }

        color = CssColor.Transparent;
        return false;
    }

    // CSS Color 5 §3.1. The interpolation method is optional. Percentages
    // can precede or follow the corresponding color, including the first.
    internal static bool TryParseMix(IReadOnlyList<CssComponentValue> raw, out CssColorMix mix)
    {
        mix = null!;
        var input = new ComponentValues(raw);
        int position = 0;
        var first = input.ReadArgument(ref position);
        int cursor = 0;
        var space = ColorSpace.Oklab;
        var hue = HueInterpolationMethod.Shorter;
        if (IsKeyword(Read(first, ref cursor), "in"))
        {
            if (Read(first, ref cursor) is not CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }
                || !TryInterpolationSpace(name, out space))
            {
                return false;
            }

            if (Read(first, ref cursor) is { } hint)
            {
                if (space is not (ColorSpace.Hsl or ColorSpace.Hwb or ColorSpace.Lch or ColorSpace.Oklch)
                    || hint is not CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var method } }
                    || !IsKeyword(Read(first, ref cursor), "hue")
                    || Read(first, ref cursor) is not null)
                {
                    return false;
                }

                switch (method.ToLowerInvariant())
                {
                    case "shorter": break;
                    case "longer": hue = HueInterpolationMethod.Longer; break;
                    case "increasing": hue = HueInterpolationMethod.Increasing; break;
                    case "decreasing": hue = HueInterpolationMethod.Decreasing; break;
                    default: return false;
                }
            }
        }
        else
        {
            position = 0;
        }

        int count = input.ArgumentCount(position);
        if (count == 0)
        {
            return false;
        }

        var items = new CssColorMix.Item[count];
        try
        {
            for (int i = 0; i < items.Length; i++)
            {
                var arg = input.ReadArgument(ref position);
                cursor = 0;
                var color = Read(arg, ref cursor);
                var weight = Read(arg, ref cursor);
                if (color is null || Read(arg, ref cursor) is not null)
                {
                    return false;
                }
                if (weight is not null && (color is CssTokenValue { Token.Type: CssTokenType.Percentage }
                    || color is CssFunction fn && CssValueParser.IsMathFunction(fn.Name.ToLowerInvariant())))
                {
                    (weight, color) = (color, weight);
                }

                var value = CssValueParser.ParseComponentValue(color);
                if (!CssColorExpression.IsColor(value))
                {
                    return false;
                }
                CssValue? percent = null;
                if (weight is not null)
                {
                    percent = CssValueParser.ParseComponentValue(weight);
                    if (weight is CssFunction)
                    {
                        if (percent is not (CssPercentage or CssCalc { Expression.Type: NumericType.Percentage }))
                        {
                            return false;
                        }
                    }
                    else if (percent is not CssPercentage { Value: >= 0 and <= 100 })
                    {
                        return false;
                    }
                }
                items[i] = new(value, percent, color, weight);
            }
        }
        catch (FormatException)
        {
            return false;
        }

        mix = new CssColorMix(space, hue, items);
        return true;
    }

    private static CssComponentValue? Read(ComponentValues values, ref int position)
    {
        while (position < values.Length)
        {
            if (values[position++] is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                return values[position - 1];
            }
        }
        return null;
    }

    private static bool IsKeyword(CssComponentValue? item, string keyword)
        => item is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }
            && name.Equals(keyword, StringComparison.OrdinalIgnoreCase);

    private static bool TryInterpolationSpace(string name, out ColorSpace space)
    {
        switch (name.ToLowerInvariant())
        {
            case "lab": space = ColorSpace.Lab; return true;
            case "oklab": space = ColorSpace.Oklab; return true;
            case "lch": space = ColorSpace.Lch; return true;
            case "oklch": space = ColorSpace.Oklch; return true;
            case "hsl": space = ColorSpace.Hsl; return true;
            case "hwb": space = ColorSpace.Hwb; return true;
            default: return TryParseSpace(name, out space);
        }
    }

    // CSS Color 4 §13.2. A missing component converts as zero. Restore the
    // missing flag on its analogue, or on a wholly missing analogous set.
    internal static (double C1, double C2, double C3) InterpolationComponents(ColorSpace target, CssColor color)
    {
        bool bytes = color.Space == ColorSpace.Srgb && !color.IsColorFunction
            && color.C1 == 0 && color.C2 == 0 && color.C3 == 0;
        double c1 = bytes ? color.R / 255d : color.C1;
        double c2 = bytes ? color.G / 255d : color.C2;
        double c3 = bytes ? color.B / 255d : color.C3;
        if (color.Space == target)
        {
            return (c1, c2, c3);
        }

        if (target is ColorSpace.Hsl or ColorSpace.Hwb or ColorSpace.Lch or ColorSpace.Oklch)
        {
            RemovePowerlessHue(color.Space, ref c1, ref c2, ref c3);
        }
        var (x, y, z) = ColorConversion.ToXyzD65(color.Space, NotNaN(c1), NotNaN(c2), NotNaN(c3));
        var (a, b, c) = XyzToSpace(target, x, y, z);
        // Dividing by the distance to black or white can magnify a
        // roundoff error in a neutral's RGB components into full saturation.
        if (target == ColorSpace.Hsl && Achromatic(color.Space, c1, c2, c3))
        {
            b = 0;
        }
        RemovePowerlessHue(target, ref a, ref b, ref c);

        if (!double.IsNaN(c1) && !double.IsNaN(c2) && !double.IsNaN(c3))
        {
            return (a, b, c);
        }

        static string Components(ColorSpace space) => space switch
        {
            ColorSpace.Lab or ColorSpace.Oklab => "Lab",
            ColorSpace.Lch or ColorSpace.Oklch => "LCH",
            ColorSpace.Hsl => "HCL",
            ColorSpace.Hwb => "HWK",
            _ => "RGB",
        };
        string from = Components(color.Space);
        string to = Components(target);
        bool missingSet = (to.Contains(from[0]) || double.IsNaN(c1))
            && (to.Contains(from[1]) || double.IsNaN(c2))
            && (to.Contains(from[2]) || double.IsNaN(c3));
        bool Missing(char channel) => from.IndexOf(channel) switch
        {
            0 => double.IsNaN(c1),
            1 => double.IsNaN(c2),
            2 => double.IsNaN(c3),
            _ => missingSet,
        };
        return (Missing(to[0]) ? double.NaN : a, Missing(to[1]) ? double.NaN : b, Missing(to[2]) ? double.NaN : c);
    }

    // CSS Color 4 §4.4.1. A hue written in the same space is retained.
    // At either side of a conversion, remove it and avoid amplifying
    // nearly neutral channels in later arithmetic.
    private static void RemovePowerlessHue(ColorSpace space, ref double a, ref double b, ref double c)
    {
        if (space == ColorSpace.Hsl && NotNaN(b) <= 0.00001)
        {
            a = double.NaN;
            b = Math.Min(0, b);
        }
        else if (space == ColorSpace.Hwb)
        {
            double sum = NotNaN(b) + NotNaN(c);
            if (sum >= 0.99999 - 1e-15)
            {
                a = double.NaN;
                if (sum < 1)
                {
                    if (double.IsNaN(c))
                    {
                        b = 1;
                    }
                    else
                    {
                        c = 1 - NotNaN(b);
                    }
                }
            }
        }
        else if (space == ColorSpace.Lch && NotNaN(b) <= 0.0015 || space == ColorSpace.Oklch && NotNaN(b) <= 0.000004)
        {
            b = Math.Min(0, b);
            c = double.NaN;
        }
    }

    private static bool Achromatic(ColorSpace space, double a, double b, double c) => space switch
    {
        ColorSpace.Lab or ColorSpace.Oklab => b == 0 && c == 0,
        ColorSpace.Lch or ColorSpace.Oklch or ColorSpace.Hsl => b == 0,
        ColorSpace.Hwb => b + c >= 1,
        ColorSpace.XyzD50 or ColorSpace.XyzD65 => false,
        _ => a == b && b == c,
    };
}
