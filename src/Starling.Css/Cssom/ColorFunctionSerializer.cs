// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

internal static class ColorFunctionSerializer
{
    internal static string Scheme(IReadOnlyList<CssValue> values)
    {
        var text = new StringBuilder();
        bool only = false;
        foreach (var value in values)
        {
            if (value is CssKeyword { Name: "only" })
            {
                only = true;
                continue;
            }
            if (text.Length > 0)
            {
                text.Append(' ');
            }
            text.Append(value is CssKeyword keyword && keyword.Name is not ("light" or "dark" or "normal")
                && !Properties.PropertyRegistry.IsCssWideKeyword(keyword.Name)
                ? Selectors.SelectorSerializer.SerializeIdent(keyword.Ident) : ComputedStyle.ToCssText(value));
        }
        if (only)
        {
            text.Append(" only");
        }
        return text.ToString();
    }

    internal static string Origin(CssComponentValue item)
        => item is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var keyword } }
            ? keyword.ToLowerInvariant()
            : CssValueSerializer.SpecifiedColor(item) ?? ComputedStyle.SerializeCustomProperty([item]);

    internal static string SerializeComposition(CssColorExpression value, bool computed)
    {
        if (value is CssContrastColor contrast)
        {
            var background = computed ? ComputedStyle.ToCssText(contrast.Background) : Origin(contrast.ColorToken);
            return $"contrast-color({background})";
        }

        var result = new StringBuilder("color-layers(");
        var layers = (CssColorLayers)value;
        if (computed || layers.Mode != "normal")
        {
            result.Append(layers.Mode).Append(", ");
        }
        for (int i = 0; i < layers.Layers.Length; i++)
        {
            if (i > 0)
            {
                result.Append(", ");
            }
            ref readonly var layer = ref layers.Layers[i];
            result.Append(computed ? ComputedStyle.ToCssText(layer.Color) : Origin(layer.ColorToken));
        }
        return result.Append(')').ToString();
    }

    // CSS Color 4 §15. Keep calculations in specified Lab and color()
    // channels even after simplification. Legacy colors serialize as RGB
    // as soon as their components can be evaluated.
    internal static string Serialize(ColorParser.AbsoluteColor color)
    {
        bool legacy = color.Name is "rgb" or "hsl" or "hwb";
        if (!color.HasCalculations || legacy && !color.NeedsContext)
        {
            return color.Compute().ToString();
        }

        Span<double> values = stackalloc double[5];
        color.Normalize(values, null);
        var text = new StringBuilder(color.Name).Append('(');
        if (color.Name == "color")
        {
            text.Append(ColorSerializer.SpaceName(color.Space)).Append(' ');
        }
        double scale = color.Name == "rgb" ? 255 : legacy ? 100 : 1;
        AppendChannel(text, color.First, values[0] * (color.Name == "rgb" ? 255 : 1), legacy);
        AppendChannel(text.Append(' '), color.Second, values[1] * scale, legacy);
        AppendChannel(text.Append(' '), color.Third, values[2] * scale, legacy);
        if (values[3] != 1 || !legacy && color.Alpha.Calculation is not null)
        {
            AppendChannel(text.Append(" / "), color.Alpha, values[3], legacy);
        }
        return text.Append(')').ToString();
    }

    private static void AppendChannel(StringBuilder text, ColorParser.Channel channel, double normalized, bool legacy)
    {
        if (channel.Calculation is { } calculation && (!legacy || channel.NeedsContext))
        {
            CalculationText.AppendColorChannel(text, calculation);
        }
        else
        {
            text.Append(ColorSerializer.Channel(normalized));
        }
    }

    internal static string Serialize(CssRelativeColor value, bool computed = false)
    {
        var origin = computed ? ComputedStyle.ToCssText(value.Origin) : Origin(value.OriginToken);
        var sb = new StringBuilder(value.Name).Append("(from ").Append(origin);
        if (value.Name == "color")
        {
            sb.Append(' ').Append(ColorSerializer.SpaceName(value.Space));
        }
        for (int i = value.Name == "alpha" ? 3 : 0; i < (value.HasAlpha ? 4 : 3); i++)
        {
            sb.Append(i == 3 ? " / " : " ");
            var channel = value.Channels[i];
            if (channel.IsMath)
            {
                CalculationText.AppendColorChannel(sb, channel.Node!);
            }
            else
            {
                sb.Append(channel.Node switch
                {
                    null => "none",
                    CalcColorChannel symbol => symbol.Name,
                    _ => channel.Node.ToString(),
                });
            }
        }
        return sb.Append(')').ToString();
    }

    internal static string? LightDark(IReadOnlyList<CssComponentValue> values)
    {
        CssComponentValue? first = null;
        CssComponentValue? second = null;
        bool comma = false;
        foreach (var item in values)
        {
            if (item is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }
            if (item is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                comma = true;
            }
            else if (!comma && first is null)
            {
                first = item;
            }
            else if (comma && second is null)
            {
                second = item;
            }
            else
            {
                return null;
            }
        }
        return first is not null && second is not null ? $"light-dark({Origin(first)}, {Origin(second)})" : null;
    }

    // CSS Color 5 §11.1. A calculated percentage keeps its expression.
    // In that case the remaining share is unknown at declaration time.
    internal static string Serialize(CssColorMix mix, bool computed = false)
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
            sb.Append(computed && item.ColorToken is CssFunction
                ? ComputedStyle.ToCssText(item.Color) : Origin(item.ColorToken));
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
