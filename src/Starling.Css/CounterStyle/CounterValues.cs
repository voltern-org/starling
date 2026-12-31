// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.CounterStyle;

/// <summary>Counter names are case-sensitive identifiers, including names
/// that would be colors in other contexts. Only predefined style names fold.</summary>
internal static class CounterValues
{
    internal static List<CssValue>? Parse(string property, IReadOnlyList<CssComponentValue> input)
    {
        var counterProperty = property is "counter-reset" or "counter-increment" or "counter-set";
        var result = new List<CssValue>(input.Count);
        foreach (var part in input)
        {
            if (part is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            if (part is CssFunction function)
            {
                var name = function.Name.ToLowerInvariant();
                if (counterProperty && name == "reversed")
                {
                    CssKeyword? argument = null;
                    foreach (var token in function.Values)
                    {
                        if (token is CssTokenValue { Token.Type: CssTokenType.Whitespace })
                        {
                            continue;
                        }
                        if (argument is not null || token is not CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var counterName } }
                            || !CssCounters.IsCounterName(counterName))
                        {
                            return null;
                        }
                        argument = new CssKeyword(counterName);
                    }
                    if (argument is null || property != "counter-reset")
                    {
                        return null;
                    }
                    result.Add(new CssFunctionValue(name, [argument]));
                    continue;
                }
                if (counterProperty && CssValueParser.IsMathFunction(name))
                {
                    try
                    {
                        result.Add(new CssCalc(CalcEvaluator.ParseFunctionNode(name, function.Values)));
                    }
                    catch (FormatException)
                    {
                        return null;
                    }
                    continue;
                }
                if (name is "counter" or "counters" or "symbols")
                {
                    var parsed = name == "symbols" ? Symbols(function) : Counter(function, name);
                    if (parsed is null)
                    {
                        return null;
                    }
                    result.Add(parsed);
                    continue;
                }
            }
            if (property != "content" && part is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } })
            {
                var name = ident.ToLowerInvariant();
                if (name == "none" || PropertyRegistry.IsCssWideKeyword(name) || property == "list-style" && name is "inside" or "outside")
                {
                    result.Add(new CssKeyword(name));
                }
                else
                {
                    result.Add(new CssKeyword(property is "list-style" or "list-style-type" ? CounterStyleSyntax.NormalizeName(ident) : ident));
                }
                continue;
            }

            result.Add(CssValueParser.ParseComponentValue(part));
        }
        return result;
    }

    private static CssFunctionValue? Counter(CssFunction function, string name)
    {
        var nested = name == "counters";
        var args = new List<CssValue>(nested ? 3 : 2);
        foreach (var part in function.Values)
        {
            if (part is CssTokenValue { Token.Type: CssTokenType.Whitespace or CssTokenType.Comma })
            {
                continue;
            }
            if (args.Count == 0)
            {
                if (part is not CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } }
                    || !CounterStyleSyntax.IsName(ident))
                {
                    return null;
                }
                args.Add(new CssKeyword(ident));
            }
            else if (nested && args.Count == 1 && part is CssTokenValue { Token.Type: CssTokenType.String })
            {
                args.Add(CssValueParser.ParseComponentValue(part));
            }
            else if (part is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var style } } && CounterStyleSyntax.IsName(style))
            {
                var canonical = CounterStyleSyntax.NormalizeName(style);
                if (canonical != "decimal")
                {
                    args.Add(new CssKeyword(canonical));
                }
            }
            else if (part is CssFunction anonymous && anonymous.Name.Equals("symbols", StringComparison.OrdinalIgnoreCase)
                && Symbols(anonymous) is { } symbols)
            {
                args.Add(symbols);
            }
            else
            {
                return null;
            }
        }
        return new CssFunctionValue(name, args);
    }

    private static CssFunctionValue? Symbols(CssFunction function)
    {
        if (CounterStyleSyntax.Anonymous(function.Values) is not { } parts)
        {
            return null;
        }

        var items = new List<CssValue>(parts.Length);
        foreach (var part in parts)
        {
            if (part is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: "symbolic" } })
            {
                continue;
            }
            items.Add(CssValueParser.ParseComponentValue(part));
        }
        return new CssFunctionValue("symbols", items);
    }

    internal static string Serialize(CssValue value) => value switch
    {
        CssKeyword { Name: "/" } => "/",
        CssKeyword keyword => SelectorSerializer.SerializeIdent(keyword.Ident),
        CssString text => SelectorSerializer.SerializeString(text.Value),
        CssFunctionValue { Name: "symbols" } symbols => "symbols(" + string.Join(' ', symbols.Arguments.Select(Serialize)) + ")",
        CssFunctionValue { Name: "counter" or "counters" or "reversed" } counter => counter.Name + "(" + string.Join(", ", counter.Arguments.Select(Serialize)) + ")",
        CssCalc calculation => SpecifiedCalculation(calculation),
        CssValueList list => string.Join(' ', list.Values.Select(Serialize)),
        _ => CssomDeclarationBlock.ValueText(value),
    };

    private static string SpecifiedCalculation(CssCalc value)
    {
        var text = new System.Text.StringBuilder();
        CalculationText.AppendCalculation(text, value.Expression);
        return text.ToString();
    }

    internal static bool HasCounter(IReadOnlyList<CssComponentValue> values)
    {
        foreach (var value in values)
        {
            if (value is CssFunction function && (function.Name.Equals("counter", StringComparison.OrdinalIgnoreCase)
                || function.Name.Equals("counters", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    // Only a reference that can select a different rule depends on
    // the scope. A counter name is local to the box tree, independent
    // of the tree in which a counter style was declared.
    internal static bool HasScopedStyle(PropertyId property, CssValue value)
    {
        if (property == PropertyId.ListStyleType)
        {
            return value is CssKeyword { Name: not "none" } name && CounterStyleSyntax.CanRedefine(name.Ident);
        }
        if (value is CssValueList list)
        {
            foreach (var part in list.Values)
            {
                if (HasScopedStyle(property, part))
                {
                    return true;
                }
            }
        }
        return value switch
        {
            CssFunctionValue { Name: "counter", Arguments: [_, CssKeyword name] } => CounterStyleSyntax.CanRedefine(name.Ident),
            CssFunctionValue { Name: "counters", Arguments: [_, _, CssKeyword name] } => CounterStyleSyntax.CanRedefine(name.Ident),
            _ => false,
        };
    }

    internal static string SpecifiedImage(IReadOnlyList<CssComponentValue> values, CssValue image)
    {
        foreach (var value in values)
        {
            if (value is CssFunction function && !function.Name.Equals("symbols", StringComparison.OrdinalIgnoreCase))
            {
                var source = CssomText.Prelude([function]);
                return CssValueSerializer.CanonicalizeDeclaration("list-style-image", source) ?? source;
            }
        }
        return CssomDeclarationBlock.ValueText(image);
    }
}
