// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Scroll;
using DomElement = Starling.Dom.Element;
using LayoutBox = Starling.Layout.Box.Box;

namespace Starling.Engine;

/// <summary>
/// Shared wheel-scroll routing for every host.
/// Takes the hit-tested box under the pointer and a wheel
/// delta, walks up the box tree for the deepest scroll container with room to
/// move — latched per axis, so a diagonal delta can scroll one container
/// vertically and an ancestor horizontally — writes the offsets into the
/// page's <see cref="ScrollStateStore"/>, and reports whether anything
/// consumed the delta. The caller falls through to its own root scroller
/// (the Avalonia <c>ScrollViewer</c> / the native shell's <c>scrollY</c>)
/// when nothing did.
/// </summary>
/// <remarks>
/// <para>This replaces the per-panel offset dictionary and its direct-children
/// content-extent guess: room-to-move now comes from the store's measured
/// scrollport + scrollable overflow, so deep and positioned descendants count.</para>
/// <para>Writes only set store state (offset + pending-event flag). No event
/// dispatch, no relayout — the caller schedules a repaint. Runs per wheel
/// tick: the walk allocates nothing.</para>
/// </remarks>
public static class ScrollController
{
    /// <summary>CSS px per wheel line for non-precision ticks — the constant
    /// both shells already used (scroll-model.md, Decision 3).</summary>
    public const double LinePixels = 40d;

    /// <summary>
    /// Route a wheel delta starting at <paramref name="hitBox"/>. Deltas are
    /// content-space: positive <paramref name="deltaY"/> scrolls down
    /// (offset grows), positive <paramref name="deltaX"/> scrolls right.
    /// With <paramref name="precise"/> unset the deltas are wheel lines and
    /// are converted at <see cref="LinePixels"/> px per line; a precision
    /// (trackpad pixel) delta passes through unscaled when the input event
    /// flags it (Decision 3). Returns true when any scroll container
    /// consumed any of the delta.
    /// </summary>
    public static bool TryScroll(ScrollStateStore store, LayoutBox? hitBox, double deltaX, double deltaY, bool precise)
    {
        var dx = precise ? deltaX : deltaX * LinePixels;
        var dy = precise ? deltaY : deltaY * LinePixels;
        var remaining = Route(store, hitBox, dx, dy);
        return remaining.X != dx || remaining.Y != dy;
    }

    // Return the delta available to the viewport after each axis visits its scroll chain.
    internal static (double X, double Y) Route(ScrollStateStore store, LayoutBox? hitBox, double dx, double dy)
    {
        ArgumentNullException.ThrowIfNull(store);
        var horizontal = FindScroller(store, hitBox, dx, vertical: false);
        var vertical = FindScroller(store, hitBox, dy, vertical: true);
        if (horizontal.Target is { } x && ReferenceEquals(x, vertical.Target))
        {
            Apply(store, x, dx, dy);
        }
        else
        {
            if (horizontal.Target is { } targetX)
            {
                Apply(store, targetX, dx, 0);
            }
            if (vertical.Target is { } targetY)
            {
                Apply(store, targetY, 0, dy);
            }
        }

        return (horizontal.Consumed ? 0 : dx, vertical.Consumed ? 0 : dy);
    }

    private static (DomElement? Target, bool Consumed) FindScroller(ScrollStateStore store, LayoutBox? hitBox, double delta, bool vertical)
    {
        if (delta == 0)
        {
            return default;
        }

        for (var node = hitBox; node is not null; node = node.Parent)
        {
            if (node.Style is not { } style || node.Element is not { } el
                || el.ParentNode is Starling.Dom.Document
                || (node is Starling.Layout.Box.InlineBox && style.Get(PropertyId.Display) is CssKeyword { Name: "inline" }))
            {
                continue;
            }

            var overflow = style.Get(vertical ? PropertyId.OverflowY : PropertyId.OverflowX);
            var userScrollable = IsScrollKeyword(overflow);
            if (!userScrollable && overflow is not CssKeyword { Name: "hidden" })
            {
                continue;
            }

            if (userScrollable && store.TryGet(el, out var state))
            {
                var offset = vertical ? state.OffsetY : state.OffsetX;
                var max = vertical ? state.MaxOffsetY : state.MaxOffsetX;
                var min = vertical ? state.MinOffsetY : state.MinOffsetX;
                if (delta > 0 ? offset < max : offset > min)
                {
                    return (el, true);
                }
            }

            // A scroll container without overflow is already at its boundary.
            if (style.Get(vertical ? PropertyId.OverscrollBehaviorY : PropertyId.OverscrollBehaviorX)
                is CssKeyword { Name: "contain" or "none" })
            {
                return (null, true);
            }
        }

        return default;
    }

    private static void Apply(ScrollStateStore store, DomElement element, double dx, double dy)
    {
        store.TryGet(element, out var state); // found by FindScroller, so present
        store.Write(element, state.OffsetX + dx, state.OffsetY + dy);
    }

    private static bool IsScrollKeyword(CssValue? value)
        => value is CssKeyword { Name: var n }
           && (n.Equals("scroll", StringComparison.OrdinalIgnoreCase)
            || n.Equals("auto", StringComparison.OrdinalIgnoreCase));
}
