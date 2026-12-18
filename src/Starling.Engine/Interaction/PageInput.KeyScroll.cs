// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Layout.Scroll;
using LayoutBox = Starling.Layout.Box.Box;

namespace Starling.Engine;

// Scrolling by key, the default action of a keydown that nothing else used. The UI Events specification leaves it to
// the user agent; the steps follow desktop browsers.
public sealed partial class PageInput
{
    private abstract record KeyScroll(bool Vertical, bool Forward)
    {
        public sealed record Line(bool Vertical, bool Forward) : KeyScroll(Vertical, Forward);

        public sealed record Page(bool Forward) : KeyScroll(Vertical: true, Forward);

        public sealed record Edge(bool Forward) : KeyScroll(Vertical: true, Forward);

        // The signed distance the step moves a scroller in state along its axis.
        public double Distance(ScrollState state) => this switch
        {
            Line => Signed(ScrollController.LinePixels),
            Page => Signed(state.ScrollportHeight * ScrollChain.PageFraction),
            Edge => (Forward ? state.MaxOffsetY : state.MinOffsetY) - state.OffsetY,
            _ => throw new InvalidOperationException("Unknown key scroll."),
        };

        private double Signed(double distance) => Forward ? distance : -distance;

        public static KeyScroll? Of(string key, EventModifiers modifiers)
        {
            if ((modifiers & (EventModifiers.Control | EventModifiers.Alt | EventModifiers.Meta)) != 0)
            {
                return null;
            }

            return key switch
            {
                "ArrowDown" => new Line(Vertical: true, Forward: true),
                "ArrowUp" => new Line(Vertical: true, Forward: false),
                "ArrowRight" => new Line(Vertical: false, Forward: true),
                "ArrowLeft" => new Line(Vertical: false, Forward: false),
                "PageDown" => new Page(Forward: true),
                "PageUp" => new Page(Forward: false),
                " " => new Page(Forward: (modifiers & EventModifiers.Shift) == 0),
                "End" => new Edge(Forward: true),
                "Home" => new Edge(Forward: false),
                _ => null,
            };
        }
    }

    // Scrolls from the focused element, or the viewport when none has focus, by the step of key.
    private void ScrollByKey(string key, EventModifiers modifiers)
    {
        if (KeyScroll.Of(key, modifiers) is not { } scroll)
        {
            return;
        }

        var page = _laidOut();
        var store = page.ScrollState;
        var start = page.Document.FocusedElement is { } focused ? BoxOfNearest(page, focused) : null;
        if (ScrollChain.Target(store, start, scroll.Forward ? 1 : -1, scroll.Vertical) is not { } target)
        {
            return;
        }

        var distance = scroll.Distance(target);
        if (scroll is KeyScroll.Edge)
        {
            var (element, _) = ScrollController.FindScroller(store, start, distance, vertical: true);
            ScrollChain.ScrollTo(store, element, target.OffsetX, target.OffsetY + distance);
            return;
        }

        ScrollChain.Scroll(store, start, scroll.Vertical ? 0 : distance, scroll.Vertical ? distance : 0);
    }

    // The box of element, or of its nearest flat-tree ancestor with one, such as for an element with display: contents.
    private static LayoutBox? BoxOfNearest(LaidOutPage page, Element element)
    {
        var lookup = CaretGeometry.BoxLookup.Of(page);
        for (Node? node = element; node is not null; node = FlatParent(node))
        {
            if (node is Element current && (lookup is null ? FindBox(page.Root, current) : lookup.ElementBox(current)) is { } box)
            {
                return box;
            }
        }

        return null;
    }

    private static LayoutBox? FindBox(LayoutBox root, Element element)
    {
        var pending = new Stack<LayoutBox>();
        pending.Push(root);
        while (pending.TryPop(out var box))
        {
            if (ReferenceEquals(box.Element, element))
            {
                return box;
            }

            for (var i = box.Children.Count - 1; i >= 0; i--)
            {
                pending.Push(box.Children[i]);
            }
        }

        return null;
    }
}
