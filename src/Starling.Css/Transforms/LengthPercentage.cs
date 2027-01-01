// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Css.Values;

namespace Starling.Css.Transforms;

/// <summary>
/// The reference box that transform percentages resolve against. Every
/// length reaches a transform computed, so only absolute units remain.
/// </summary>
public readonly record struct TransformContext(double Width, double Height)
{
    /// <summary>A zero-sized reference box.</summary>
    public static TransformContext Empty { get; } = new(0, 0);

    /// <summary>
    /// The length in px. A relative unit means the length was not computed
    /// against its element, so it resolves to 0, as an unresolvable length does.
    /// </summary>
    public static double ToPx(CssLength length) => length.Unit switch
    {
        CssLengthUnit.Px => length.Value,
        _ when length.Unit.IsAbsolute() => length.Unit.AbsoluteToPx(length.Value),
        _ => 0,
    };

    /// <summary>A computed <c>calc()</c> of lengths and percentages in px, with percentages taken of <paramref name="basis"/>.</summary>
    public static double ResolveCalc(CssCalc calc, double basis)
        => CssCalcResolver.Resolve(calc, PercentageOnly with { PercentageBasisPx = basis }) switch
        {
            CssLength length => ToPx(length),
            CssNumber number => number.Value,
            _ => 0,
        };

    // A computed calc() holds only absolute lengths and percentages, so every
    // field but the percentage basis goes unread.
    private static readonly CssResolutionContext PercentageOnly = new(
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, double.NaN);
}

/// <summary>
/// A <c>&lt;length-percentage&gt;</c> transform argument, kept unresolved until
/// used-value time.
/// </summary>
public abstract record LengthPercentage
{
    private protected LengthPercentage()
    {
    }

    public static LengthPercentage Zero { get; } = new Fixed(new CssLength(0, CssLengthUnit.Px));

    /// <summary>The px value, with percentages taken of <paramref name="basis"/>.</summary>
    public abstract double Resolve(double basis, in TransformContext context);

    /// <summary>True for a length with a unit other than px or an absolute unit, or any percentage.</summary>
    public abstract bool NeedsContext { get; }

    public abstract bool IsZero { get; }

    /// <summary>A length in any unit.</summary>
    public sealed record Fixed(CssLength Length) : LengthPercentage
    {
        public override double Resolve(double basis, in TransformContext context) => TransformContext.ToPx(Length);

        public override bool NeedsContext => !Length.Unit.IsAbsolute();

        public override bool IsZero => Length.Value == 0;

        public override string ToString() => Length.Unit == CssLengthUnit.Px
            ? TransformMatrix.FormatNumber(Length.Value) + "px"
            : Length.ToString();
    }

    /// <summary>A percentage of the reference box axis.</summary>
    public sealed record Percent(double Value) : LengthPercentage
    {
        public override double Resolve(double basis, in TransformContext context) => Value / 100 * basis;

        public override bool NeedsContext => true;

        public override bool IsZero => Value == 0;

        public override string ToString() => Value.ToString(CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>A <c>calc()</c> that mixes lengths and percentages.</summary>
    public sealed record Mixed(CssCalc Calc) : LengthPercentage
    {

        public override double Resolve(double basis, in TransformContext context)
        {
            return TransformContext.ResolveCalc(Calc, basis);
        }

        public override bool NeedsContext => true;

        public override bool IsZero => false;

        public override string ToString()
        {
            var text = new StringBuilder();
            Cssom.CalculationText.AppendCalculation(text, Calc.Expression);
            return text.ToString();
        }
    }
}
