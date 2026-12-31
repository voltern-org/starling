// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cssom;
using Starling.Css.Selectors;

namespace Starling.Css.Values;

// CSS Fonts 4 §9.1. Palette names can refer to a different set of colors
// for each font face. Keep the mix symbolic until a face is selected.
internal static class CssFontPalette
{
    internal static CssValue Interpolate(CssValue from, CssValue to, double progress)
    {
        if (progress <= 0 || double.IsNaN(progress) || CssValueEquality.DeepEquals(from, to))
        {
            return from;
        }
        if (progress >= 1)
        {
            return to;
        }

        Span<double> percentages = stackalloc double[2];
        CompleteWeights(percentages, progress);
        return new CssFunctionValue("palette-mix",
        [
            new CssValueList([from, new CssPercentage(percentages[0])]),
            new CssValueList([to, new CssPercentage(percentages[1])]),
        ]);
    }

    internal static string Serialize(CssValue value)
    {
        if (value is CssKeyword keyword)
        {
            return Name(keyword);
        }

        var text = new StringBuilder();
        Append(text, value);
        return text.ToString();
    }

    private static string Name(CssKeyword keyword)
        => keyword.Name.StartsWith("--", StringComparison.Ordinal)
            ? SelectorSerializer.SerializeIdent(keyword.Ident) : keyword.Name;

    private static void Append(StringBuilder text, CssValue value)
    {
        if (value is CssKeyword keyword)
        {
            text.Append(Name(keyword));
            return;
        }
        if (value is not CssFunctionValue { Name: "palette-mix", Arguments: { Count: > 0 } args })
        {
            return;
        }

        text.Append("palette-mix(");
        var first = 0;
        if (args[0] is CssValueList { Values: [CssKeyword { Name: "in" }, CssKeyword space, ..] } method)
        {
            first = 1;
            if (space.Name != "oklab")
            {
                text.Append("in ").Append(space.Name == "xyz" ? "xyz-d65" : space.Name);
                if (method.Values is [_, _, CssKeyword { Name: not "shorter" } hue, _])
                {
                    text.Append(' ').Append(hue.Name).Append(" hue");
                }
                text.Append(", ");
            }
        }

        int count = args.Count - first;
        Span<double> weights = count <= 8 ? stackalloc double[count] : new double[count];
        bool hasCalculation = false;
        for (int i = 0; i < count; i++)
        {
            var (_, weight) = Parts(args[first + i]);
            hasCalculation |= weight is CssCalc;
            weights[i] = weight is CssPercentage percentage ? Math.Clamp(percentage.Value, 0, 100) : double.NaN;
        }

        // A specified calculation does not yet have a percentage. Keep
        // omitted shares absent until every weight has computed.
        bool omit = !hasCalculation;
        if (!hasCalculation)
        {
            CompleteWeights(weights, double.NaN);
            foreach (double weight in weights)
            {
                omit &= weight == 100d / count;
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (i != 0)
            {
                text.Append(", ");
            }
            var (palette, weight) = Parts(args[first + i]);
            Append(text, palette);
            if (weight is CssCalc calc)
            {
                CalculationText.AppendCalculation(text.Append(' '), calc.Expression);
            }
            else if (!omit && !double.IsNaN(weights[i]))
            {
                CssValueSerializer.AppendNumber(text.Append(' '), Math.Round(weights[i], 6));
                text.Append('%');
            }
        }
        text.Append(')');
    }

    private static (CssValue Palette, CssValue? Weight) Parts(CssValue item) => item switch
    {
        CssValueList { Values: [CssPercentage or CssCalc, var palette] } pair => (palette, pair.Values[0]),
        CssValueList { Values: [var palette, var weight] } => (palette, weight),
        _ => (item, null),
    };

    private static void CompleteWeights(Span<double> weights, double progress)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryPaletteWeights(weights, progress))
        {
            return;
        }
#endif
        if (!double.IsNaN(progress))
        {
            weights[1] = Math.Clamp(progress, 0, 1) * 100;
            weights[0] = 100 - weights[1];
            return;
        }

        int omitted = 0;
        double total = 0;
        foreach (double weight in weights)
        {
            if (double.IsNaN(weight))
            {
                omitted++;
            }
            else
            {
                total += weight;
            }
        }
        if (omitted > 0)
        {
            double share = Math.Max(100 - total, 0) / omitted;
            foreach (ref double weight in weights)
            {
                if (double.IsNaN(weight))
                {
                    weight = share;
                }
            }
        }
    }
}
