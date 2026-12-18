// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Css.Animations;

public static partial class Interpolator
{
    internal static bool IsSize(PropertyId property) => property is
        PropertyId.Width or PropertyId.Height or PropertyId.MaxWidth or PropertyId.MaxHeight
        or PropertyId.MinWidth or PropertyId.MinHeight or PropertyId.FlexBasis
        or PropertyId.InlineSize or PropertyId.BlockSize or PropertyId.MaxInlineSize
        or PropertyId.MaxBlockSize or PropertyId.MinInlineSize or PropertyId.MinBlockSize;

    private static readonly CssCalc Identity = new(new CalcSizeReference());
    private static readonly CssKeyword Any = new("any");

    internal static CssValue SizeEndpoint(CssValue value) => value is CssKeyword
        { Name: "auto" or "min-content" or "max-content" or "fit-content" or "stretch" or "content" }
        ? new CssCalcSize(value, Identity) : value;

    // Promotion is local to interpolation. A discrete pair keeps the keyword.
    internal static CssValue SizeResult(CssValue value) => value is CssCalcSize size && ReferenceEquals(size.Calculation, Identity)
        ? size.Basis : value;

    // CSS Values 5 §10.3: interpolate the calculations, never the bases.
    private static CssCalcSize? CombineSizes(CssValue from, CssValue to, double? progress)
    {
        var left = CanonicalSize(from);
        var right = CanonicalSize(to);
        if (left is null || right is null || (left.Basis != right.Basis && left.Basis != Any && right.Basis != Any))
        {
            return null;
        }

        var basis = left.Basis == Any ? right.Basis : left.Basis;
        var start = SizeNode(left.Calculation);
        var end = SizeNode(right.Calculation);
        // Count repeated references before reduction expands the shared tree
        // (CSS Values 5 §10.1, substitution limit).
        var remaining = 4096;
        if (!Fits(start) || !Fits(end))
        {
            return null;
        }

        // Addition combines the full calculations before interpolation.
        var a = progress is { } p ? Scale(start, 1 - p) : start;
        var b = progress is { } q ? Scale(end, q) : end;
        if (start is CalcSizeReference && b is CalcLength or CalcPercentage)
        {
            (a, b) = (b, a);
        }

        return new CssCalcSize(basis, CalcEvaluator.ToCssValue(new CalcBinary(CalcOperator.Add, a, b,
            a.Type == b.Type ? a.Type : NumericType.LengthPercentage)));

        bool Fits(CalcNode node) => --remaining >= 0 && node switch
        {
            CalcBinary binary => Fits(binary.Left) && Fits(binary.Right),
            CalcNegate negate => Fits(negate.Operand),
            CalcFunction function => function.Arguments.All(Fits),
            _ => true,
        };
    }

    private static CalcNode Scale(CalcNode node, double factor)
        => node is CalcLength { Value: 0 } or CalcPercentage { Value: 0 } ? node
            : CalcEvaluator.Reduce(new CalcBinary(CalcOperator.Multiply, node, new CalcNumber(factor), node.Type));

    private static CalcNode SizeNode(CssValue value) => value switch
    {
        CssLength length => new CalcLength(length.Value, length.Unit),
        CssPercentage percentage => new CalcPercentage(percentage.Value),
        CssCalc calc => calc.Expression,
        CssNumber { Value: 0 } => new CalcLength(0, CssLengthUnit.Px),
        _ => throw new ArgumentException("Expected a length-percentage.", nameof(value)),
    };

    private static CssCalcSize? CanonicalSize(CssValue value)
    {
        if (value is CssLength or CssPercentage or CssCalc or CssNumber { Value: 0 })
        {
            return new CssCalcSize(Any, value);
        }

        var size = SizeEndpoint(value) as CssCalcSize;
        if (size is null || size.Basis is CssKeyword)
        {
            return size;
        }

        var inner = CanonicalSize(size.Basis);
        if (inner is null)
        {
            return null;
        }

        var replacement = SizeNode(inner.Calculation);
        var basis = inner.Basis;
        if (size.Basis is not CssCalcSize && replacement.Type is NumericType.Percentage or NumericType.LengthPercentage)
        {
            basis = new CssPercentage(100);
            replacement = Substitute(replacement, percentages: true);
        }

        var calculation = Substitute(SizeNode(size.Calculation), percentages: false);
        return new CssCalcSize(basis, new CssCalc(calculation));

        CalcNode Substitute(CalcNode node, bool percentages) => node switch
        {
            CalcPercentage percentage when percentages => Scale(Identity.Expression, percentage.Value / 100),
            CalcSizeReference when !percentages => replacement,
            CalcBinary binary => binary with { Left = Substitute(binary.Left, percentages), Right = Substitute(binary.Right, percentages) },
            CalcNegate negate => new CalcNegate(Substitute(negate.Operand, percentages)),
            CalcFunction function => function with { Arguments = function.Arguments.Select(arg => Substitute(arg, percentages)).ToArray() },
            _ => node,
        };
    }
}
