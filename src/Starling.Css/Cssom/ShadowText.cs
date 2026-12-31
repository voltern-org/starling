// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

internal static class ShadowText
{
    // Preserve color names and math functions in the specified value.
    // A substitution can introduce more layers, so leave it in source order.
    internal static string? Specified(IReadOnlyList<CssComponentValue> components)
    {
        if (CssValueParser.ContainsSubstitutionFunction(components))
        {
            return null;
        }

        var text = new StringBuilder();
        var layer = new List<string>(6);
        var kinds = 0;
        for (var i = 0; i <= components.Count; i++)
        {
            if (i < components.Count && components[i] is not CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                var component = components[i];
                if (component is CssTokenValue { Token.Type: CssTokenType.Whitespace })
                {
                    continue;
                }
                var value = CssValueParser.ParseComponentValue(component);
                var kind = CssShadowShape.Component(value);
                if (kind == 0 || layer.Count == 6)
                {
                    return null;
                }
                kinds |= kind << (2 * layer.Count);
                layer.Add(component switch
                {
                    CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } } => name.ToLowerInvariant(),
                    CssTokenValue { Token.Type: CssTokenType.Number } => "0px",
                    _ when kind == 2 => CssValueSerializer.SpecifiedColor(component) ?? CssomText.Verbatim([component]),
                    CssFunction => CalculationText.Specified([component]) ?? CssomText.Verbatim([component]),
                    _ => value.ToString()!,
                });
                continue;
            }

            if (!CssShadowShape.TryParse(kinds, out var shape))
            {
                return null;
            }
            if (text.Length > 0)
            {
                text.Append(", ");
            }
            if (shape.ColorIndex >= 0)
            {
                text.Append(layer[shape.ColorIndex]).Append(' ');
            }
            text.Append(layer[shape.LengthStart]);
            for (var n = 1; n < shape.LengthCount; n++)
            {
                text.Append(' ').Append(layer[shape.LengthStart + n]);
            }
            if (shape.Inset)
            {
                text.Append(" inset");
            }
            layer.Clear();
            kinds = 0;
        }
        return text.ToString();
    }
}
