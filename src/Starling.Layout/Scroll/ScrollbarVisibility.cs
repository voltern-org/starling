// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;

namespace Starling.Layout.Scroll;

/// <summary>[Spec] CSS Overflow 3 §3.1: when one axis of a scroller shows its scrolling mechanism.</summary>
internal enum ScrollbarVisibility : byte
{
    /// <summary><c>visible</c>, <c>hidden</c> and <c>clip</c> show none.</summary>
    Never = 0,

    /// <summary><c>auto</c> shows one only when the axis has a scroll range.</summary>
    WhenScrollable,

    /// <summary><c>scroll</c> shows the track whether or not the axis has a scroll range.</summary>
    Always,
}

/// <summary>The scrollbar visibility of both axes of one scroller.</summary>
internal readonly record struct ScrollbarAxes(ScrollbarVisibility Horizontal, ScrollbarVisibility Vertical)
{
    public static ScrollbarAxes None => default;

    /// <summary>The visibility of each axis of a box whose overflow is <paramref name="overflowX"/> and <paramref name="overflowY"/>.</summary>
    public static ScrollbarAxes Of(CssValue? overflowX, CssValue? overflowY) => new(VisibilityOf(overflowX), VisibilityOf(overflowY));

    /// <summary>Whether a bar on either axis paints at these ranges.</summary>
    public bool Paints(ScrollRange rangeX, ScrollRange rangeY) => PaintsX(rangeX) || PaintsY(rangeY);

    public bool PaintsX(ScrollRange range) => Paints(Horizontal, range);

    public bool PaintsY(ScrollRange range) => Paints(Vertical, range);

    private static bool Paints(ScrollbarVisibility visibility, ScrollRange range)
        => visibility is ScrollbarVisibility.Always || (visibility is ScrollbarVisibility.WhenScrollable && range.Length > 0);

    /// <summary>When an axis whose overflow is <paramref name="overflow"/> shows its bar.</summary>
    public static ScrollbarVisibility VisibilityOf(CssValue? overflow) => overflow switch
    {
        CssKeyword { Name: var name } when name.Equals("scroll", StringComparison.OrdinalIgnoreCase) => ScrollbarVisibility.Always,
        CssKeyword { Name: var name } when name.Equals("auto", StringComparison.OrdinalIgnoreCase) => ScrollbarVisibility.WhenScrollable,
        _ => ScrollbarVisibility.Never,
    };
}
