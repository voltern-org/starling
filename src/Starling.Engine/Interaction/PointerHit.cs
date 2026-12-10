// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Transforms;
using Starling.Layout.Scroll;
using DomElement = Starling.Dom.Element;
using LayoutBox = Starling.Layout.Box.Box;

namespace Starling.Engine;

/// <summary>What a pointer hits at a point: a box's content, or a scrollbar painted over it.</summary>
internal abstract record PointerHit
{
    private PointerHit()
    {
    }

    /// <summary>The innermost box whose content paints topmost at the point.</summary>
    public sealed record Content(LayoutBox Box) : PointerHit;

    /// <summary>A part of a scrollbar that paints topmost at the point.</summary>
    /// <param name="Owner">The scroller the bar scrolls.</param>
    /// <param name="Axis">The axis the bar scrolls.</param>
    /// <param name="Part">The part of the bar under the point.</param>
    /// <param name="Along">The point's position along the axis, in the coordinates of <see cref="ScrollbarOwner.TryLocate"/>.</param>
    /// <param name="ThumbTravel">How far the thumb can move along its track, in CSS px. 0 when the bar has no thumb.</param>
    public sealed record Scrollbar(ScrollbarOwner Owner, ScrollbarAxis Axis, ScrollbarPart Part, double Along, double ThumbTravel)
        : PointerHit;
}

/// <summary>The axis a scrollbar scrolls.</summary>
internal enum ScrollbarAxis
{
    Horizontal = 0,
    Vertical,
}

/// <summary>A part of a scrollbar.</summary>
internal enum ScrollbarPart
{
    Thumb = 0,

    /// <summary>The track between its start and the thumb, or the whole track of a bar with no thumb.</summary>
    TrackBefore,

    /// <summary>The track between the thumb and its end.</summary>
    TrackAfter,
}

/// <summary>The scroller a scrollbar belongs to.</summary>
internal abstract record ScrollbarOwner
{
    private ScrollbarOwner()
    {
    }

    /// <summary>The document scroller, whose bars are fixed to the viewport.</summary>
    public sealed record Viewport : ScrollbarOwner
    {
        private Viewport()
        {
        }

        public static Viewport Instance { get; } = new();
    }

    /// <summary>A scroll container.</summary>
    /// <param name="Element">The element whose box is the scroll container.</param>
    /// <param name="Plane">Maps the plane its bars paint in to page coordinates, or null when no transform applies.</param>
    public sealed record ScrollContainer(DomElement Element, TransformMatrix? Plane) : ScrollbarOwner;

    /// <summary>The state of the scroller in <paramref name="store"/>, or null when it is no longer a scroll container.</summary>
    public ScrollState? State(ScrollStateStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return this switch
        {
            ScrollContainer container => store.TryGet(container.Element, out var state) ? state : null,
            _ => store.Root,
        };
    }

    /// <summary>Scrolls this scroller alone to (<paramref name="x"/>, <paramref name="y"/>) for user input.</summary>
    public void ScrollTo(ScrollStateStore store, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(store);
        ScrollChain.ScrollTo(store, (this as ScrollContainer)?.Element, x, y);
    }

    /// <summary>Maps a viewport point into the plane the bars paint in: viewport coordinates for the viewport, and
    /// page coordinates through <see cref="ScrollContainer.Plane"/> for a scroll container. False when the plane
    /// has no point there.</summary>
    public bool TryLocate(double viewportX, double viewportY, ScrollStateStore store, out double x, out double y)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (this is not ScrollContainer container)
        {
            x = viewportX;
            y = viewportY;
            return true;
        }

        var root = store.Root;
        var pageX = viewportX + root.OffsetX;
        var pageY = viewportY + root.OffsetY;
        if (container.Plane is { } plane)
        {
            return plane.TryUnprojectPoint(pageX, pageY, out x, out y);
        }

        x = pageX;
        y = pageY;
        return true;
    }
}
