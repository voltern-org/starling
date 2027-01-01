using Starling.Css.Values;
using Starling.Layout.Block;

namespace Starling.Layout.Position;

/// <summary>
/// CSS <c>position</c> keyword values. <see cref="Sticky"/> is implemented
/// as <em>clamped-relative</em>: the element shifts only when its in-flow
/// frame would violate a <c>top</c> / <c>right</c> / <c>bottom</c> /
/// <c>left</c> threshold relative to its containing block's content rect,
/// and the result is clamped to stay inside that rect. The scroll-driven
/// shift (sticky's defining behaviour in browsers) requires a "nearest
/// scrolling ancestor" concept which the layout engine doesn't expose yet
/// — that part is future work.
/// </summary>
internal enum PositionKind : byte
{
    Static,
    Relative,
    Absolute,
    Fixed,
    Sticky,
}

/// <summary>
/// A length-or-auto inset value for one of <c>top</c>/<c>right</c>/
/// <c>bottom</c>/<c>left</c>. Percentages resolve at layout time against the
/// containing block's content-box dimension, so we keep the original CSS
/// shape around long enough to apply the right basis.
/// </summary>
internal readonly record struct Inset(CssValue? Value, Size? Viewport)
{
    public static Inset Auto => default;
    public static Inset Pixels(double px) => new(new CssLength(px, CssLengthUnit.Px), null);

    public double? Resolve(double? basisPx) => Value is null || basisPx is null && UsesPercentage(Value)
        ? null : BlockLayout.ResolveLength(Value, basisPx, Viewport, allowAuto: true);

    private static bool UsesPercentage(CssValue value)
    {
        switch (value)
        {
            case CssPercentage:
                return true;
            case CssCalc calc:
                return UsesPercentage(calc.Expression);
            case CssCalcSize size:
                return UsesPercentage(size.Basis) || UsesPercentage(size.Calculation);
            case CssValueList list:
                foreach (var item in list.Values)
                {
                    if (UsesPercentage(item))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static bool UsesPercentage(CalcNode node)
    {
        switch (node)
        {
            case CalcPercentage:
                return true;
            case CalcNegate negate:
                return UsesPercentage(negate.Operand);
            case CalcBinary binary:
                return UsesPercentage(binary.Left) || UsesPercentage(binary.Right);
            case CalcFunction function:
                foreach (var argument in function.Arguments)
                {
                    if (UsesPercentage(argument))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }
}

/// <summary>
/// Resolved position-related properties for an element.
/// <see cref="ZIndex"/> is exposed for paint-order use but paint reordering
/// is out of scope for B6-2; the value is parsed and stored only.
/// </summary>
internal readonly record struct PositionedProps(
    PositionKind Kind,
    Inset Top,
    Inset Right,
    Inset Bottom,
    Inset Left,
    int? ZIndex)
{
    public static PositionedProps Static { get; } = new(
        PositionKind.Static, Inset.Auto, Inset.Auto, Inset.Auto, Inset.Auto, null);

    /// <summary>True when this element establishes a containing block for
    /// <c>position: absolute</c> descendants — i.e. any positioning other
    /// than <c>static</c>.</summary>
    public bool IsContainingBlockForAbsolute =>
        Kind is PositionKind.Relative or PositionKind.Absolute or PositionKind.Fixed or PositionKind.Sticky;

    /// <summary>True when this element is removed from normal flow.</summary>
    public bool IsOutOfFlow => Kind is PositionKind.Absolute or PositionKind.Fixed;
}
