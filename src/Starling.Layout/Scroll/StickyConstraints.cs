// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;

namespace Starling.Layout.Scroll;

/// <summary>
/// One axis of a <c>position: sticky</c> element's layout-time constraints, in
/// the binding scroll container's content-box space along its writing-mode
/// direction. <see cref="Reversed"/> axes measure from the physical end edge,
/// so <see cref="Natural"/> is the border box's start edge in that direction.
/// </summary>
internal readonly record struct StickyAxisConstraints
{
    /// <summary>Natural (in-flow) border-box start edge.</summary>
    public required double Natural { get; init; }

    /// <summary>Border-box size along the axis.</summary>
    public required double Size { get; init; }

    /// <summary>Containing block content-box start edge, or the scroll
    /// container's scrollable-overflow start when
    /// <see cref="CbAfterScrollerOverflow"/> holds.</summary>
    public double CbStart { get; init; }

    /// <summary>Containing block content-box end edge.</summary>
    public double CbEnd { get; init; }

    /// <summary>True when the containing block is the scroll container itself:
    /// its scrollable overflow area bounds the shift.</summary>
    public bool CbAfterScrollerOverflow { get; init; }

    /// <summary>Scroll container content-box extent along the axis.</summary>
    public required double PortExtent { get; init; }

    public required double MarginStart { get; init; }

    public required double MarginEnd { get; init; }

    public double? StartInset { get; init; }

    public double? EndInset { get; init; }

    /// <summary>The nearest scrolling ancestor on this axis, or null for the
    /// document scroller.</summary>
    public Element? Scroller { get; init; }

    /// <summary>True when the axis measures from the physical end edge
    /// (<c>direction: rtl</c> or a reversed writing mode).</summary>
    public bool Reversed { get; init; }

    /// <summary>True when a position-fixed-to-viewport ancestor sits between
    /// the element and the document scroller, so the root scroll offset does
    /// not move the element.</summary>
    public bool FixedToViewport { get; init; }

    /// <summary>The scroll container's physical start padding, subtracted from
    /// its scrollable overflow extent to get content-box coordinates.</summary>
    public double ScrollerPaddingStart { get; init; }

    /// <summary>The scroll container's physical end padding, excluded from the
    /// layout overflow that bounds shifts inside the container itself.</summary>
    public double ScrollerPaddingEnd { get; init; }
}

/// <summary>
/// Layout-time record for one <c>position: sticky</c> element — everything the
/// scroll-time shift arithmetic needs, so no layout runs on a scroll tick.
/// Each axis resolves against its own nearest scroll container with a matching
/// scrollable axis, in that container's content-box space. The element's
/// position at any instant is <c>Natural - scrollOffset</c>, or
/// <c>Natural + scrollOffset</c> on a <see cref="StickyAxisConstraints.Reversed"/>
/// axis. For the root scroller that space is the viewport itself.
/// </summary>
internal readonly record struct StickyPlacement
{
    public required StickyAxisConstraints X { get; init; }

    public required StickyAxisConstraints Y { get; init; }

    /// <summary>The nearest sticky ancestor element, whose own shift moves
    /// this element's target position.</summary>
    public Element? StickyParent { get; init; }

    /// <summary>The nearest sticky ancestor at or above the containing block;
    /// sticky ancestors below it are inside the containing block and their
    /// shifts reduce the box's remaining slack in it.</summary>
    public Element? StickyCbParent { get; init; }

    public StickyConstraints Physical => new(
        (X.Reversed ? X.PortExtent - X.Natural - X.Size : X.Natural) + X.ScrollerPaddingStart,
        (Y.Reversed ? Y.PortExtent - Y.Natural - Y.Size : Y.Natural) + Y.ScrollerPaddingStart,
        X.Size, Y.Size,
        (X.Reversed ? X.PortExtent - X.CbEnd : X.CbStart) + X.ScrollerPaddingStart,
        (Y.Reversed ? Y.PortExtent - Y.CbEnd : Y.CbStart) + Y.ScrollerPaddingStart,
        (X.Reversed ? X.PortExtent - X.CbStart : X.CbEnd) + X.ScrollerPaddingStart,
        (Y.Reversed ? Y.PortExtent - Y.CbStart : Y.CbEnd) + Y.ScrollerPaddingStart,
        Y.Reversed ? Y.EndInset : Y.StartInset, X.Reversed ? X.StartInset : X.EndInset,
        Y.Reversed ? Y.StartInset : Y.EndInset, X.Reversed ? X.EndInset : X.StartInset, Y.Scroller);
}

/// <summary>Physical bounds in unscrolled padding-box coordinates, in CSS pixels.
/// Scroller identifies the vertical scroll container, or null for the viewport.</summary>
public readonly record struct StickyConstraints(
    double NaturalX, double NaturalY, double Width, double Height,
    double CbX, double CbY, double CbRight, double CbBottom,
    double? Top, double? Right, double? Bottom, double? Left, Element? Scroller);
