// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cssom;
using Starling.Css.Selectors;

namespace Starling.Css.Values;

/// <summary>CSS Anchor Positioning §3. A null name selects the default anchor.</summary>
public sealed record CssAnchor(string? Name, CssValue Side, CssValue? Fallback) : CssValue
{
    public override string ToString() => AnchorQueries.Serialize("anchor", Name, Side, Fallback);
}

/// <summary>CSS Anchor Positioning §5. The property supplies an omitted dimension.</summary>
public sealed record CssAnchorSize(string? Name, string? Dimension, CssValue? Fallback) : CssValue
{
    public override string ToString() => AnchorQueries.Serialize("anchor-size", Name, Dimension, Fallback);
}

public sealed record CalcAnchor(CssValue Query) : CalcNode
{
    public override NumericType Type => NumericType.Length;
    public override string ToString() => Query.ToString()!;
}

/// <summary>Substitutes the used lengths of anchor queries into numeric expressions.</summary>
public static partial class AnchorQueries
{
    public static bool Contains(CssValue value) => value switch
    {
        CssAnchor or CssAnchorSize => true,
        CssCalc calc => Contains(calc.Expression),
        CssCalcSize size => Contains(size.Basis) || Contains(size.Calculation),
        CssFunctionValue { Name: "fit-content", Arguments: [var limit] } => Contains(limit),
        _ => false,
    };

    private static bool Contains(CalcNode expression)
    {
        switch (expression)
        {
            case CalcAnchor:
                return true;
            case CalcBinary binary:
                return Contains(binary.Left) || Contains(binary.Right);
            case CalcNegate negate:
                return Contains(negate.Operand);
            case CalcFunction function:
                for (var i = 0; i < function.Arguments.Count; i++)
                {
                    if (Contains(function.Arguments[i]))
                    {
                        return true;
                    }
                }
                break;
        }
        return false;
    }

    /// <summary>Ask layout for each query's used length in pixels.
    /// A missing length selects the query's fallback. Return null if a
    /// required query has neither a length nor a fallback.</summary>
    public static CssValue? Resolve(CssValue value, Func<CssValue, double?> pixelValue)
    {
        switch (value)
        {
            case CssAnchor or CssAnchorSize:
                if (pixelValue(value) is { } length)
                {
                    return new CssLength(length, CssLengthUnit.Px);
                }
                var fallback = value is CssAnchor anchor ? anchor.Fallback : ((CssAnchorSize)value).Fallback;
                return fallback is null ? null : Resolve(fallback, pixelValue);
            case CssCalc calc when Contains(calc.Expression):
                return Substitute(calc.Expression, pixelValue) is { } result ? CalcEvaluator.ToCssValue(result) : null;
            case CssCalcSize size when Contains(size):
                return Resolve(size.Basis, pixelValue) is { } basis && Resolve(size.Calculation, pixelValue) is { } calculation
                    ? new CssCalcSize(basis, calculation) : null;
            case CssFunctionValue { Name: "fit-content", Arguments: [var limit] } when Contains(limit):
                return Resolve(limit, pixelValue) is { } resolved ? new CssFunctionValue("fit-content", [resolved]) : null;
            default:
                return value;
        }
    }

    private static CalcNode? Substitute(CalcNode node, Func<CssValue, double?> pixelValue)
    {
        switch (node)
        {
            case CalcAnchor anchor:
                return Resolve(anchor.Query, pixelValue) switch
                {
                    CssLength length => new CalcLength(length.Value, length.Unit),
                    CssPercentage percent => new CalcPercentage(percent.Value),
                    CssCalc calc => calc.Expression,
                    _ => null,
                };
            case CalcBinary binary:
                return Substitute(binary.Left, pixelValue) is { } left && Substitute(binary.Right, pixelValue) is { } right
                    ? binary with { Left = left, Right = right } : null;
            case CalcNegate negate:
                return Substitute(negate.Operand, pixelValue) is { } operand ? new CalcNegate(operand) : null;
            case CalcFunction function:
                var arguments = new CalcNode[function.Arguments.Count];
                for (var i = 0; i < arguments.Length; i++)
                {
                    if (Substitute(function.Arguments[i], pixelValue) is not { } term)
                    {
                        return null;
                    }
                    arguments[i] = term;
                }
                return function with { Arguments = arguments };
            default:
                return node;
        }
    }

    internal static string Serialize(string function, string? name, object? argument, CssValue? fallback)
    {
        var text = new StringBuilder(function).Append('(');
        if (name is not null)
        {
            text.Append(SelectorSerializer.SerializeIdent(name));
            if (argument is not null)
            {
                text.Append(' ');
            }
        }
        Append(text, argument);
        if (fallback is not null)
        {
            if (name is not null || argument is not null)
            {
                text.Append(", ");
            }
            Append(text, fallback);
        }
        return text.Append(')').ToString();

        static void Append(StringBuilder text, object? value)
        {
            if (value is CssCalc calculation)
            {
                CalculationText.AppendCalculation(text, calculation.Expression);
            }
            else
            {
                text.Append(value);
            }
        }
    }
}
