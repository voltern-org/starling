// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Layout.Scroll;

namespace Starling.Engine;

// A primary press on an overlay scrollbar drags its thumb or pages along its track. The press, its moves and its
// release reach no content: no pointer or mouse events, focus, selection or drag and drop. Browsers differ on
// whether such a press fires mousedown; this user agent fires none.
public sealed partial class PageInput
{
    // The scrollbar gesture under way, or null. The pointer belongs to it until the primary button is released.
    private ScrollbarGesture? _scrollbarGesture;

    private abstract record ScrollbarGesture
    {
        private ScrollbarGesture()
        {
        }

        // A press on the track, which paged once.
        public sealed record Track : ScrollbarGesture
        {
            private Track()
            {
            }

            public static Track Instance { get; } = new();
        }

        // A thumb drag of Bar from StartOffset on its axis, over Range.
        public sealed record Drag(PointerHit.Scrollbar Bar, double StartOffset, ScrollRange Range) : ScrollbarGesture;
    }

    /// <summary>Whether a first primary press at a viewport point would go to a scrollbar rather than the page.</summary>
    internal bool ScrollbarTakesPress(double x, double y) => PressableScrollbarAt(x, y) is not null;

    // Starts a scrollbar gesture when the press is a first primary press on a scrollbar part. Returns true when it did.
    private bool PressScrollbar(PointerInput pointer)
    {
        if (pointer.Button != MouseButton.Primary || _heldButtons != 0 || PressableScrollbarAt(pointer.X, pointer.Y) is not { } bar)
        {
            return false;
        }

        var store = _laidOut().ScrollState;
        if (bar.Owner.State(store) is not { } state)
        {
            return false;
        }

        var vertical = bar.Axis is ScrollbarAxis.Vertical;
        if (bar.Part is ScrollbarPart.Thumb)
        {
            _scrollbarGesture = new ScrollbarGesture.Drag(bar, vertical ? state.OffsetY : state.OffsetX, vertical ? state.RangeY : state.RangeX);
            return true;
        }

        var page = (vertical ? state.ScrollportHeight : state.ScrollportWidth) * ScrollChain.PageFraction;
        var step = bar.Part is ScrollbarPart.TrackAfter ? page : -page;
        bar.Owner.ScrollTo(store, state.OffsetX + (vertical ? 0 : step), state.OffsetY + (vertical ? step : 0));
        _scrollbarGesture = ScrollbarGesture.Track.Instance;
        return true;
    }

    // The scrollbar part a press at a viewport point would take. An inert scroll container takes no pointer input, so
    // the press goes to the dialog that blocks it.
    private PointerHit.Scrollbar? PressableScrollbarAt(double x, double y)
        => ScrollbarAt(x, y) is { } bar
           && !(bar.Owner is ScrollbarOwner.ScrollContainer { Element: var element } && HtmlDialog.IsInert(element))
            ? bar
            : null;

    // The scrollbar part that paints topmost at a viewport point. The picker covers the page under it.
    private PointerHit.Scrollbar? ScrollbarAt(double x, double y)
    {
        if (Picker() is { } picker && picker.Contains(x, y))
        {
            return null;
        }

        var page = _page();
        var scroll = page.ScrollState.Root;
        return BoxHitTester.HitTestPointer(page.Root, x + scroll.OffsetX, y + scroll.OffsetY, scroll.OffsetX, scroll.OffsetY,
            page.Viewport.Width, page.Viewport.Height, page.ScrollState, page.ScrollOffsetLookup, page.StickyShiftLookup,
            _paintStyle) as PointerHit.Scrollbar;
    }

    // Moves the pointer within a scrollbar gesture, dragging the thumb. Returns false when no gesture is under way.
    private bool MoveScrollbar(PointerInput pointer)
    {
        if (_scrollbarGesture is not { } gesture)
        {
            return false;
        }

        _pointerPosition = (pointer.X, pointer.Y);
        if (gesture is ScrollbarGesture.Drag drag)
        {
            DragThumb(drag, pointer.X, pointer.Y);
        }

        return true;
    }

    // Ends a scrollbar gesture on the primary release. Every release within the gesture reaches no content. Returns
    // false when no gesture is under way.
    private bool ReleaseScrollbar(PointerInput pointer)
    {
        if (!MoveScrollbar(pointer))
        {
            return false;
        }

        if (pointer.Button == MouseButton.Primary)
        {
            EndScrollbarGesture();
        }

        return true;
    }

    // The content under a still pointer may have scrolled during the gesture, so it becomes the hover target now.
    private void EndScrollbarGesture()
    {
        _scrollbarGesture = null;
        if (_pointerPosition is { } at)
        {
            Rehover(at.X, at.Y);
        }
    }

    // The offset moves by the pointer's travel along the track, scaled so that the thumb follows the pointer.
    private void DragThumb(ScrollbarGesture.Drag drag, double x, double y)
    {
        var bar = drag.Bar;
        var store = _laidOut().ScrollState;
        if (bar.ThumbTravel <= 0 || bar.Owner.State(store) is not { } state
            || !bar.Owner.TryLocate(x, y, store, out var localX, out var localY))
        {
            return;
        }

        var vertical = bar.Axis is ScrollbarAxis.Vertical;
        var along = vertical ? localY : localX;
        var offset = drag.Range.Clamp(drag.StartOffset + ((along - bar.Along) * drag.Range.Length / bar.ThumbTravel));
        bar.Owner.ScrollTo(store, vertical ? state.OffsetX : offset, vertical ? offset : state.OffsetY);
    }
}
