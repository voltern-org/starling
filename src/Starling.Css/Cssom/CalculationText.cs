// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

internal static class CalculationText
{
    // CSS Values 4 §10.13. Even a calculation reduced to one literal
    // retains calc() in specified style. A substitution remains verbatim.
    internal static string? Specified(IReadOnlyList<CssComponentValue> values)
    {
        if (!HasCalculation(values) || CssValueParser.ContainsSubstitutionFunction(values))
        {
            return null;
        }

        var text = new StringBuilder();
        try
        {
            return AppendComponents(text, values) ? text.ToString() : null;
        }
        catch (FormatException)
        {
            // Preserve an unrecognized calculation in a property whose
            // grammar has its own numeric syntax, such as relative color.
            return null;
        }
    }

    private static bool HasCalculation(IReadOnlyList<CssComponentValue> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is CssFunction function)
            {
                var name = function.Name.ToLowerInvariant();
                if (CssValueParser.IsMathFunction(name) || ContainsMathArguments(name) && HasCalculation(function.Values))
                {
                    return true;
                }
            }
        }
        return false;
    }

    // Serialize only containers whose arguments are regular numeric terms.
    // Color channels, timing functions and other custom grammars keep their
    // own property-specific serialization.
    private static bool ContainsMathArguments(string name) => name is
        "matrix" or "matrix3d" or "rotate" or "rotate3d" or "rotatex" or "rotatey" or "rotatez"
        or "translate" or "translate3d" or "translatex" or "translatey" or "translatez"
        or "scale" or "scale3d" or "scalex" or "scaley" or "scalez"
        or "skew" or "skewx" or "skewy" or "perspective" or "image-set";

    private static bool AppendComponents(StringBuilder text, IReadOnlyList<CssComponentValue> values)
    {
        int start = text.Length;
        for (var i = 0; i < values.Count; i++)
        {
            var item = values[i];
            if (item is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }
            if (item is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                text.Append(',');
                continue;
            }

            if (text.Length > start)
            {
                text.Append(' ');
            }
            if (item is CssTokenValue token)
            {
                text.Append(CssomText.Token(token.Token));
                continue;
            }
            if (item is not CssFunction function)
            {
                return false;
            }

            var name = function.Name.ToLowerInvariant();
            if (!CssValueParser.IsMathFunction(name))
            {
                if (!ContainsMathArguments(name) && name != "url")
                {
                    return false;
                }

                text.Append(function.Name).Append('(');
                if (!AppendComponents(text, function.Values))
                {
                    return false;
                }
                text.Append(')');
                continue;
            }

            var node = CalcEvaluator.ParseFunctionNode(name, function.Values);
            if (node is CalcFunction)
            {
                Append(text, node, nested: false);
            }
            else
            {
                text.Append("calc(");
                Append(text, node, nested: false);
                text.Append(')');
            }
        }

        return true;
    }

    private static void Append(StringBuilder text, CalcNode node, bool nested)
    {
        switch (node)
        {
            case CalcBinary binary:
                if (nested)
                {
                    text.Append('(');
                }
                var left = binary.Left;
                var right = binary.Right;
                if (binary.Op is CalcOperator.Add or CalcOperator.Multiply && Order(left) > Order(right))
                {
                    (left, right) = (right, left);
                }
                Append(text, left, nested: true);
                text.Append(binary.Op switch
                {
                    CalcOperator.Add => " + ",
                    CalcOperator.Subtract => " - ",
                    CalcOperator.Multiply => " * ",
                    CalcOperator.Divide => " / ",
                    _ => throw new ArgumentOutOfRangeException(nameof(node)),
                });
                Append(text, right, nested: true);
                if (nested)
                {
                    text.Append(')');
                }
                break;
            case CalcFunction function:
                if (function.Name.StartsWith("round-", StringComparison.Ordinal))
                {
                    text.Append("round(").Append(function.Name.AsSpan(6)).Append(", ");
                }
                else
                {
                    text.Append(function.Name).Append('(');
                }
                for (var i = 0; i < function.Arguments.Count; i++)
                {
                    if (i != 0)
                    {
                        text.Append(", ");
                    }
                    Append(text, function.Arguments[i], nested: false);
                }
                text.Append(')');
                break;
            case CalcLength length when !length.Unit.IsAbsolute():
                AppendLiteral(text, length.Value, length.Unit.ToCssText());
                break;
            default:
                AppendLiteral(text, CalcEvaluator.GetAbsoluteValue(node), node switch
                {
                    CalcLength => "px",
                    CalcPercentage => "%",
                    CalcAngle => "deg",
                    CalcResolution => "dppx",
                    CalcTime => "s",
                    CalcFrequency => "hz",
                    _ => "",
                });
                break;
        }
    }

    private static void AppendLiteral(StringBuilder text, double value, string unit)
    {
        if (double.IsFinite(value))
        {
            CssValueSerializer.AppendNumber(text, Math.Round(value, 6));
        }
        else
        {
            text.Append(double.IsNaN(value) ? "NaN" : value < 0 ? "-infinity" : "infinity");
            if (unit.Length > 0)
            {
                text.Append(" * 1");
            }
        }
        text.Append(unit);
    }

    private static int Order(CalcNode node) => node switch
    {
        CalcNumber => 0,
        CalcPercentage => 1,
        CalcLength or CalcAngle or CalcResolution or CalcFrequency or CalcTime => 2,
        _ => 3,
    };
}
