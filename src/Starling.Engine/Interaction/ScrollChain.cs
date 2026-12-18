// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Layout.Scroll;
using LayoutBox = Starling.Layout.Box.Box;

namespace Starling.Engine;

/// <summary>
/// User scrolls from a box: the wheel and the scrolling keys. On each axis the delta goes to the innermost scroll
/// container on the box's chain that can move that way, and what none takes goes to the viewport. Both inputs
/// scroll through here so that every rule that refuses a scroll covers both.
/// </summary>
internal static class ScrollChain
{
    /// <summary>The part of the scrollport a page step moves, so that some content stays in view across the step.</summary>
    public const double PageFraction = 0.875;

    /// <summary>Scrolls by (<paramref name="dx"/>, <paramref name="dy"/>) CSS pixels from
    /// <paramref name="start"/>, or from the viewport when it is null.</summary>
    public static void Scroll(ScrollStateStore store, LayoutBox? start, double dx, double dy)
    {
        var remaining = ScrollController.Route(store, start, dx, dy);
        if (remaining != (0, 0))
        {
            var root = store.Root;
            store.WriteDestination(null,
                store.ViewportOverflow.X == ViewportOverflowValue.Hidden ? root.OffsetX : root.OffsetX + remaining.X,
                store.ViewportOverflow.Y == ViewportOverflowValue.Hidden ? root.OffsetY : root.OffsetY + remaining.Y,
                relative: true);
        }
    }

    /// <summary>The state of the scroller that <see cref="Scroll"/> would move from <paramref name="start"/> along
    /// one axis in the direction of <paramref name="sign"/>: a scroll container, or the viewport. Null when the
    /// chain refuses to scroll that way.</summary>
    public static ScrollState? Target(ScrollStateStore store, LayoutBox? start, double sign, bool vertical)
    {
        var (element, consumed) = ScrollController.FindScroller(store, start, sign, vertical);
        if (element is not null && store.TryGet(element, out var state))
        {
            return state;
        }

        var hidden = (vertical ? store.ViewportOverflow.Y : store.ViewportOverflow.X) == ViewportOverflowValue.Hidden;
        return consumed || hidden ? null : store.Root;
    }

    /// <summary>Scrolls <paramref name="element"/>'s scroll container, or the viewport when it is null, to
    /// (<paramref name="x"/>, <paramref name="y"/>) for user input that targets that scroller alone, such as its
    /// scrollbar. The offset clamps to the range and the scroll does not chain.</summary>
    public static void ScrollTo(ScrollStateStore store, Element? element, double x, double y)
    {
        if (element is null)
        {
            store.UserScrollRoot(x, y);
        }
        else
        {
            store.Write(element, x, y);
        }
    }
}
