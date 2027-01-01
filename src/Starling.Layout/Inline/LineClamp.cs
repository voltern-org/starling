// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Inline;

/// <summary>
/// The effective CSS Overflow 4 §5.1 line-clamp of a block container: a
/// numeric line count and the block overflow ellipsis (CSS Overflow 4 §4.2).
/// </summary>
internal sealed record LineClampSpec(int Lines, bool RendersEllipsis, string EllipsisText)
{
    public static LineClampSpec? Resolve(Box.Box? box)
    {
        // CSS Overflow 4 §5.3: collapse acts as auto in multicol. A fieldset's
        // anonymous content box establishes an independent formatting context.
        if (box?.Style is not { } style || style.Get(PropertyId.LineClamp) is not CssLineClamp clamp
            || clamp.Lines is not > 0 || box.Element?.LocalName == "fieldset"
            || style.Get(PropertyId.ColumnCount) is CssNumber
            || style.Get(PropertyId.ColumnWidth) is not CssKeyword { Name: "auto" })
        {
            return null;
        }

        if (style.Get(PropertyId.Display) is not CssKeyword display || !IsBlockContainer(display.Name))
        {
            return null;
        }

        // CSS Overflow 4 §5: display:-webkit-box establishes a flex container
        // unless -webkit-box-orient is vertical, so line-clamp does not apply.
        if ((display.Name is "-webkit-box" or "-webkit-inline-box")
            && style.Get(PropertyId.BoxOrient) is not CssKeyword { Name: "vertical" })
        {
            return null;
        }

        // CSS Overflow 4 §5.1.1: -webkit-line-clamp's continue:-webkit-legacy
        // only takes effect on a vertical -webkit-box/-webkit-inline-box.
        if (clamp.WebkitLegacy
            && (style.Get(PropertyId.BoxOrient) is not CssKeyword { Name: "vertical" }
                || display.Name is not ("flow-root" or "inline-block" or "-webkit-box" or "-webkit-inline-box")))
        {
            return null;
        }

        return new LineClampSpec(clamp.Lines.Value, clamp.RendersEllipsis, clamp.EllipsisText);
    }

    private static bool IsBlockContainer(string display)
        => display is "block" or "flow-root" or "list-item" or "flow-root list-item"
            or "inline-block" or "inline flow-root list-item" or "table-cell" or "table-caption"
            or "-webkit-box" or "-webkit-inline-box";
}

/// <summary>
/// The line budget of one line-clamp container and the visually suppressed
/// state of its block formatting context.
/// </summary>
internal sealed class LineClampContext(Box.Box container, LineClampSpec spec)
{
    public Box.Box Container { get; } = container;

    public LineClampSpec Spec { get; } = spec;

    /// <summary>Lines that may still be shown; null disables the count.</summary>
    public int? Remaining { get; set; } = spec.Lines;

    /// <summary>True once the clamp point is established and later content is
    /// visually suppressed.</summary>
    public bool Exhausted { get; set; }
}
