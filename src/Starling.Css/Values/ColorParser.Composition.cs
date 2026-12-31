// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

public static partial class ColorParser
{
    internal static bool TryParseComposition(string name, IReadOnlyList<CssComponentValue> raw, out CssColorExpression expression)
    {
        expression = null!;
        var input = new ComponentValues(raw);
        int position = 0;
        int cursor = 0;
        var first = input.ReadArgument(ref position);
        if (Read(first, ref cursor) is not { } token || Read(first, ref cursor) is not null)
        {
            return false;
        }

        try
        {
            if (name == "contrast-color")
            {
                if (position <= input.Length)
                {
                    return false;
                }
                var value = CssValueParser.ParseComponentValue(token);
                if (!CssColorExpression.IsColor(value))
                {
                    return false;
                }
                expression = new CssContrastColor(value, token);
                return true;
            }

            if (name != "color-layers")
            {
                return false;
            }
            string mode = "normal";
            var candidate = token is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var keyword } }
                ? keyword.ToLowerInvariant() : string.Empty;
            if (ColorLayerBlend.Parse(candidate) is not null)
            {
                mode = candidate;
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
            var layers = new CssColorLayers.Layer[count];
            for (int i = 0; i < layers.Length; i++)
            {
                cursor = 0;
                var argument = input.ReadArgument(ref position);
                if (Read(argument, ref cursor) is not { } color || Read(argument, ref cursor) is not null)
                {
                    return false;
                }
                var value = CssValueParser.ParseComponentValue(color);
                if (!CssColorExpression.IsColor(value))
                {
                    return false;
                }
                layers[i] = new(value, color);
            }
            expression = new CssColorLayers(mode, layers);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
