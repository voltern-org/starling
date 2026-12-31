// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

internal static class ColorMixSerializer
{
    // CSS Color 5 §11.1. A calculated percentage keeps its expression.
    // In that case the remaining share is unknown at declaration time.
    internal static string Serialize(CssColorMix mix)
    {
        var sb = new StringBuilder("color-mix(");
        if (mix.Space != ColorSpace.Oklab)
        {
            sb.Append("in ").Append(ColorSerializer.SpaceName(mix.Space));
            if (mix.Hue != HueInterpolationMethod.Shorter)
            {
                sb.Append(mix.Hue switch
                {
                    HueInterpolationMethod.Longer => " longer hue",
                    HueInterpolationMethod.Increasing => " increasing hue",
                    HueInterpolationMethod.Decreasing => " decreasing hue",
                    _ => throw new ArgumentOutOfRangeException(nameof(mix)),
                });
            }
            sb.Append(", ");
        }

        double sum = 0;
        int omitted = 0;
        bool hasMath = false;
        foreach (var item in mix.Items)
        {
            if (item.WeightToken is CssFunction)
            {
                hasMath = true;
            }
            else if (item.Weight is CssPercentage weight)
            {
                sum += weight.Value;
            }
            else
            {
                omitted++;
            }
        }

        double share = omitted > 0 ? Math.Max(0, 100 - sum) / omitted : 0;
        bool suppress = !hasMath && EqualWeights(mix.Items, share);
        for (int i = 0; i < mix.Items.Length; i++)
        {
            if (i != 0)
            {
                sb.Append(", ");
            }
            ref readonly var item = ref mix.Items[i];
            sb.Append(item.ColorToken is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var keyword } }
                ? keyword.ToLowerInvariant()
                : CssValueSerializer.SpecifiedColor(item.ColorToken) ?? ComputedStyle.SerializeCustomProperty([item.ColorToken]));
            if (suppress)
            {
                continue;
            }

            if (item.WeightToken is CssFunction function)
            {
                if (item.Weight is CssPercentage reduced && double.IsFinite(reduced.Value))
                {
                    sb.Append(" calc(").Append(reduced).Append(')');
                }
                else
                {
                    sb.Append(' ').Append(ComputedStyle.SerializeCustomProperty([function]));
                }
            }
            else if (item.Weight is CssPercentage percentage)
            {
                sb.Append(' ').Append(percentage);
            }
            else if (!hasMath)
            {
                sb.Append(' ').Append(ColorSerializer.Number(share)).Append('%');
            }
        }
        return sb.Append(')').ToString();
    }

    private static bool EqualWeights(ReadOnlySpan<CssColorMix.Item> items, double share)
    {
        double equal = 100d / items.Length;
        double first = (items[0].Weight as CssPercentage)?.Value ?? share;
        bool normalized = true;
        bool overfull = first > equal;
        foreach (ref readonly var item in items)
        {
            double weight = (item.Weight as CssPercentage)?.Value ?? share;
            normalized &= Math.Abs(weight - equal) <= 0.0000005;
            overfull &= weight == first;
        }
        return normalized || overfull;
    }
}
