// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Properties;

internal static class GridPlacement
{
    internal static bool IsLine(string name) => name is
        "grid-column-start" or "grid-column-end" or "grid-row-start" or "grid-row-end";

    internal static bool IsLine(PropertyId property) => property is
        PropertyId.GridColumnStart or PropertyId.GridColumnEnd or PropertyId.GridRowStart or PropertyId.GridRowEnd;

    // CSS Grid §8.4. Only a lone custom identifier carries over to the
    // opposite edge. A line number, a span or a numbered name implies auto.
    internal static CssValue Omitted(CssValue counterpart) => counterpart is CssKeyword ? counterpart : new CssKeyword("auto");

    internal static CssValue Compute(CssValue value)
    {
        if (value is CssNumber number)
        {
            return Integer(number, span: false);
        }
        if (value is not CssValueList list)
        {
            return value;
        }

        var index = -1;
        var span = false;
        for (var i = 0; i < list.Values.Count; i++)
        {
            if (list.Values[i] is CssNumber)
            {
                index = i;
            }
            else if (list.Values[i] is CssKeyword { Name: "span" })
            {
                span = true;
            }
        }
        if (index < 0)
        {
            return value;
        }
        var count = (CssNumber)list.Values[index];
        var result = Integer(count, span);
        if (ReferenceEquals(result, count))
        {
            return value;
        }
        var terms = list.Values.ToArray();
        terms[index] = result;
        return new CssValueList(terms);
    }

    private static CssNumber Integer(CssNumber number, bool span)
    {
        var lower = Math.Floor(number.Value);
        var rounded = number.Value - lower >= 0.5 ? lower + 1 : lower;
        if (span && rounded < 1)
        {
            rounded = 1;
        }
        return rounded == number.Value ? number : new CssNumber(rounded);
    }

    // A track breadth has a non-negative range, including the arguments
    // of minmax() and fit-content(). Keep unresolved percentages symbolic.
    internal static CssValue ComputeTracks(CssValue value)
    {
        switch (value)
        {
            case CssLength { Value: < 0 } or CssNumber { Value: 0 }:
                return CssLength.Zero;
            case CssPercentage { Value: < 0 }:
                return new CssPercentage(0);
            case CssValueList list:
                return ComputeParts(list.Values, null) ?? value;
            case CssFunctionValue { Name: "repeat" or "minmax" or "fit-content" } function:
                return ComputeParts(function.Arguments, function.Name) ?? value;
            default:
                return value;
        }

        static CssValue? ComputeParts(IReadOnlyList<CssValue> terms, string? function)
        {
            CssValue[]? changed = null;
            for (int i = 0; i < terms.Count; i++)
            {
                var term = terms[i];
                var result = i == 0 && function == "repeat" && term is CssNumber count
                    ? Integer(count, span: true)
                    : ComputeTracks(term);
                if (!ReferenceEquals(result, term))
                {
                    (changed ??= terms.ToArray())[i] = result;
                }
            }
            return changed is null ? null : function is null ? new CssValueList(changed) : new CssFunctionValue(function, changed);
        }
    }

    internal static string AutoFlow(CssValue value) => value switch
    {
        CssValueList { Values: [CssKeyword { Name: "column" }, _] or [_, CssKeyword { Name: "column" }] } => "column dense",
        CssValueList => "dense",
        CssKeyword keyword => keyword.Name,
        _ => Cascade.ComputedStyle.ToCssText(value),
    };

    // The specified form retains math even if it already folds to a
    // number. The computed form takes the resolved integer instead.
    internal static string Line(CssValue value, IReadOnlyList<CssComponentValue>? source = null, int line = 0)
    {
        string? count = source is null ? null : Calculation(source, line);
        string? name = null;
        var span = false;
        var terms = (value as CssValueList)?.Values;
        for (var i = 0; i < (terms?.Count ?? 1); i++)
        {
            var term = terms is null ? value : terms[i];
            switch (term)
            {
                case CssKeyword { Name: "span" }:
                    span = true;
                    break;
                case CssKeyword { Name: "auto" }:
                    return "auto";
                case CssKeyword keyword:
                    name = SelectorSerializer.SerializeIdent(keyword.Ident);
                    break;
                case CssNumber number:
                    count ??= number.Value.ToString(CultureInfo.InvariantCulture);
                    break;
                default:
                    count ??= Cascade.ComputedStyle.ToCssText(term);
                    break;
            }
        }

        var position = count is null || span && count == "1" && name is not null
            ? name : name is null ? count : $"{count} {name}";
        return span ? $"span {position}" : position ?? "auto";
    }

    private static string? Calculation(IReadOnlyList<CssComponentValue> source, int line)
    {
        for (var i = 0; i < source.Count; i++)
        {
            if (source[i] is CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '/' } })
            {
                if (--line < 0)
                {
                    break;
                }
            }
            else if (line == 0 && source[i] is CssFunction function)
            {
                return CalculationText.Specified([function]);
            }
        }
        return null;
    }
}
