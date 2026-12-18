// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

internal sealed record CalcSizeReference : CalcNode
{
    public override NumericType Type => NumericType.Length;
    public override string ToString() => "size";
}

public sealed record CssCalcSize(CssValue Basis, CssValue Calculation) : CssValue
{
    public CssValue SizingBasis => Basis is CssCalcSize nested ? nested.SizingBasis : Basis;

    public override string ToString() => $"calc-size({Basis}, {(Calculation is CssCalc calc ? calc.Expression : Calculation)})";

    internal bool ValidFor(string property) => SizingBasis switch
    {
        CssKeyword { Name: "auto" } => !property.StartsWith("max-", StringComparison.Ordinal),
        CssKeyword { Name: "content" } => property is "flex-basis" or "flex",
        CssKeyword keyword => keyword.Name is "min-content" or "max-content" or "fit-content" or "stretch" or "any",
        _ => true,
    };

    /// <summary>Apply nested calculations from the innermost basis outwards, in CSS pixels.</summary>
    public double Apply(double size, double? percentageBasis)
    {
        if (Basis is CssCalcSize nested)
        {
            size = nested.Apply(size, percentageBasis);
        }

        // CSS Values 5 §10.2: an indefinite percentage in the calculation
        // becomes zero, even when the basis itself behaved as auto.
        var context = CssResolutionContext.Default with { SizePx = size, PercentageBasisPx = percentageBasis ?? 0 };
        return CssCalcResolver.Resolve(Calculation, context) is CssLength length ? length.Value : size;
    }
}
