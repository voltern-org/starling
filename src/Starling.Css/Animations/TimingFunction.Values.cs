// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Css.WebAnimations;

namespace Starling.Css.Animations;

public abstract partial record TimingFunction
{
    // CSS Easing §2.2 and §2.4 add constraints beyond the value grammar.
    // A pair of input positions still belongs to a single linear stop.
    internal static bool ValidStops(CssFunction function)
    {
        var values = new ComponentValues(function.Values);
        if (function.Name.Equals("linear", StringComparison.OrdinalIgnoreCase))
        {
            return values.ArgumentCount() >= 2;
        }

        var count = double.NaN;
        var minimum = 1;
        for (var i = 0; i < values.Length; i++)
        {
            switch (values[i])
            {
                case CssTokenValue { Token: { Type: CssTokenType.Number, Number: var number } }:
                    count = number;
                    break;
                case CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }
                    when name.Equals("jump-none", StringComparison.OrdinalIgnoreCase):
                    minimum = 2;
                    break;
                case CssFunction math:
                    // Math functions clamp to the position's range at computed-value time.
                    return CalcEvaluator.ParseFunction(math.Name, math.Values) is not CssNumber { Value: double.NaN };
            }
        }
        return count >= minimum;
    }

    internal static string ComputedText(CssValue value)
    {
        if (value is not CssValueList list)
        {
            return ComputedItem(value);
        }

        var text = new StringBuilder();
        foreach (var item in list.Values)
        {
            if (item is CssKeyword { Name: "" })
            {
                continue;
            }
            if (text.Length > 0)
            {
                text.Append(", ");
            }
            text.Append(ComputedItem(item));
        }
        return text.ToString();
    }

    private static string ComputedItem(CssValue item)
    {
        if (item is CssKeyword keyword)
        {
            return Keyword(keyword.Name);
        }

        return FromCss(item) switch
        {
            LinearEasingFunction linear => Easing.Serialize(linear),
            StepsTimingFunction steps when item is CssFunctionValue { Arguments: [_, CssKeyword position] }
                && steps.Position != StepPosition.JumpEnd => $"steps({steps.StepCount}, {position.Name})",
            StepsTimingFunction steps => $"steps({steps.StepCount})",
            CubicBezierTimingFunction curve => string.Create(CultureInfo.InvariantCulture,
                $"cubic-bezier({curve.X1}, {curve.Y1}, {curve.X2}, {curve.Y2})"),
            _ => "linear",
        };
    }

    // The specified form keeps omitted stop positions and calc() wrappers.
    // The computed form above expands stops and resolves their input positions.
    internal static string? SpecifiedText(string canonical)
    {
        var items = new CssParser(canonical).ParseComponentValueList();
        if (CssValueParser.ContainsSubstitutionFunction(items))
        {
            return canonical;
        }

        var text = new StringBuilder(canonical.Length);
        try
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                        break;
                    case CssTokenValue { Token.Type: CssTokenType.Comma }:
                        text.Append(", ");
                        break;
                    case CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }:
                        text.Append(Keyword(name.ToLowerInvariant()));
                        break;
                    case CssFunction function:
                        AppendSpecified(text, function);
                        break;
                    default:
                        return null;
                }
            }
        }
        catch (FormatException)
        {
            return null;
        }
        return text.ToString();
    }

    private static string Keyword(string name) => name switch
    {
        "step-start" => "steps(1, start)",
        "step-end" => "steps(1)",
        _ => name,
    };

    private static void AppendSpecified(StringBuilder text, CssFunction function)
    {
        var name = function.Name.ToLowerInvariant();
        var input = new ComponentValues(function.Values);
        var start = text.Length;
        text.Append(name).Append('(');
        var offset = 0;
        while (offset <= input.Length)
        {
            var first = offset == 0;
            var argument = input.ReadArgument(ref offset);
            var output = -1;
            for (var i = 0; i < argument.Length; i++)
            {
                if (argument[i] is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var position } }
                    && name == "steps" && (position.Equals("end", StringComparison.OrdinalIgnoreCase)
                        || position.Equals("jump-end", StringComparison.OrdinalIgnoreCase)))
                {
                    text.Append(')');
                    return;
                }

                if (name == "linear" && argument[i] is CssTokenValue { Token.Type: CssTokenType.Number })
                {
                    output = i;
                }
            }
            if (!first)
            {
                text.Append(", ");
            }
            if (output >= 0)
            {
                text.Append(CssomText.Token(((CssTokenValue)argument[output]).Token));
            }

            var separate = output >= 0;
            for (var i = 0; i < argument.Length; i++)
            {
                if (i == output || argument[i] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
                {
                    continue;
                }
                if (separate)
                {
                    text.Append(' ');
                }
                separate = true;
                if (argument[i] is CssFunction math && math.Name.Equals("calc", StringComparison.OrdinalIgnoreCase))
                {
                    var reduced = CalcEvaluator.ParseFunction(math.Name, math.Values);
                    if (name == "linear" && reduced is CssNumber { Value: double.NaN })
                    {
                        text.Length = start;
                        text.Append(ComputedItem(CssValueParser.Parse([function])));
                        return;
                    }
                    if (reduced is CssNumber or CssPercentage)
                    {
                        text.Append("calc(").Append(reduced).Append(')');
                        continue;
                    }
                }
                text.Append(argument[i] is CssTokenValue token
                    ? CssomText.Token(token.Token) : CssomText.Verbatim([argument[i]]));
            }
        }
        text.Append(')');
    }
}
