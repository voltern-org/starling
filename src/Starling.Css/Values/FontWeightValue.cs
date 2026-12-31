// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

/// <summary>
/// Computed <c>font-weight</c> values (CSS Fonts 4 §2.2): a number from 1
/// to 1000.
/// </summary>
public static class FontWeightValue
{
    /// <summary>The computed weight of <c>normal</c>.</summary>
    public const double Normal = 400;

    /// <summary>The computed weight of <c>bold</c>.</summary>
    public const double Bold = 700;

    /// <summary>
    /// The computed weight for the specified value <paramref name="specified"/>
    /// on an element whose parent has the computed weight
    /// <paramref name="inherited"/>. Returns null for a value that is not a
    /// weight keyword or number, such as an unresolved <c>calc()</c>.
    /// </summary>
    public static double? Compute(CssValue specified, double inherited) => specified switch
    {
        CssNumber number => number.Value is >= 1 and <= 1000 && number.Value == Math.Truncate(number.Value)
            ? number.Value
            : FontAdjustment.ClampSelection(number.Value, weight: true),
        CssKeyword { Name: "normal" } => Normal,
        CssKeyword { Name: "bold" } => Bold,
        CssKeyword { Name: "bolder" } => Bolder(inherited),
        CssKeyword { Name: "lighter" } => Lighter(inherited),
        _ => null,
    };

    /// <summary>The <c>bolder</c> weight relative to <paramref name="inherited"/>
    /// (CSS Fonts 4 §2.2.1 table).</summary>
    public static double Bolder(double inherited) => inherited switch
    {
        < 350 => 400,
        < 550 => 700,
        < 900 => 900,
        _ => inherited,
    };

    /// <summary>The <c>lighter</c> weight relative to <paramref name="inherited"/>
    /// (CSS Fonts 4 §2.2.1 table).</summary>
    public static double Lighter(double inherited) => inherited switch
    {
        < 100 => inherited,
        < 550 => 100,
        < 750 => 400,
        _ => 700,
    };
}
