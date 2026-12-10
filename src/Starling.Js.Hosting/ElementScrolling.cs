// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings;
using Starling.Dom;

namespace Starling.Js.Hosting;

public enum ScrollAlign
{
    Start, Center, End, Nearest
}

public static class ElementScrolling
{
    public static bool IsDocumentScroller(Element element) => ReferenceEquals(element.OwnerDocument?.DocumentElement, element);

    /// <summary>True when <paramref name="element"/>'s scroll members read and scroll the viewport:
    /// it is the root element, or, as CSSOM View §6 says for quirks mode, the body element when it is
    /// not potentially scrollable.</summary>
    public static bool ScrollsViewport(ILayoutHost host, Element element)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(element);
        return IsDocumentScroller(element)
            || (element.OwnerDocument is { Mode: QuirksMode.Quirks } document && ReferenceEquals(document.HtmlBody, element)
                && !CssomViewQueries.IsPotentiallyScrollable(host, element));
    }

    public static double ReadOffset(ILayoutHost? host, Element element, bool vertical)
    {
        if (host is null)
        {
            return 0;
        }

        var metrics = ScrollsViewport(host, element) ? host.GetRootScrollMetrics()
            : host.TryGetScrollMetrics(element, out var box) ? box : default;
        return vertical ? metrics.ScrollTop : metrics.ScrollLeft;
    }

    public static void WriteOffset(ILayoutHost? host, Element element, bool vertical, double value)
    {
        if (host is null)
        {
            return;
        }

        value = double.IsFinite(value) ? value : 0;
        if (ScrollsViewport(host, element))
        {
            var metrics = host.GetRootScrollMetrics();
            host.SetRootScrollOffset(vertical ? metrics.ScrollLeft : value, vertical ? value : metrics.ScrollTop);
        }
        else if (host.TryGetScrollMetrics(element, out var box))
        {
            host.SetScrollOffset(element, vertical ? box.ScrollLeft : value, vertical ? value : box.ScrollTop);
        }
    }

    public static double Size(ILayoutHost? host, Element element, bool vertical)
    {
        if (host is null)
        {
            return 0;
        }

        if (ScrollsViewport(host, element))
        {
            var root = host.GetRootScrollMetrics();
            var size = vertical ? root.ScrollHeight : root.ScrollWidth;
            if (size > 0)
            {
                return size;
            }
        }
        else if (host.TryGetScrollMetrics(element, out var box))
        {
            return vertical ? box.ScrollHeight : box.ScrollWidth;
        }

        return host.TryGetOffsetMetrics(element, out var offsets) ? (vertical ? offsets.OffsetHeight : offsets.OffsetWidth) : 0;
    }

    /// <summary>CSSOM View §7 "scroll an element into view": each scrolling
    /// box around <paramref name="e"/>, innermost first and the viewport last,
    /// scrolls to align the element's border box with its scrollport. Each
    /// step reads the element's position again, so it sees the inner steps.</summary>
    public static void IntoView(ILayoutHost host, Element e, ScrollAlign blockAlign, ScrollAlign inlineAlign)
    {
        if (!host.TryGetBoundingClientRect(e, out _))
        {
            return;
        }

        for (var p = e.ParentElement; p is not null; p = p.ParentElement)
        {
            if (IsDocumentScroller(p))
            {
                break;
            }

            if (!host.TryGetScrollMetrics(p, out var m) || !host.TryGetBoundsInAncestor(e, p, out var target))
            {
                continue;
            }

            // The target in the scroller's own border-box space, where the
            // scrollport starts at its border; a scroll offset is the
            // target's distance from the scrollport plus the current offset.
            var nx = ResolveScrollAlign(inlineAlign, m.ScrollLeft, m.ScrollLeft + target.X - m.ClientLeft, target.Width, m.ClientWidth);
            var ny = ResolveScrollAlign(blockAlign, m.ScrollTop, m.ScrollTop + target.Y - m.ClientTop, target.Height, m.ClientHeight);
            host.SetScrollOffset(p, nx, ny);
        }

        var root = host.GetRootScrollMetrics();
        if ((root.ClientWidth > 0 || root.ClientHeight > 0) && host.TryGetBoundingClientRect(e, out var viewTarget))
        {
            var nx = ResolveScrollAlign(inlineAlign, root.ScrollLeft, root.ScrollLeft + viewTarget.X, viewTarget.Width, root.ClientWidth);
            var ny = ResolveScrollAlign(blockAlign, root.ScrollTop, root.ScrollTop + viewTarget.Y, viewTarget.Height, root.ClientHeight);
            host.SetRootScrollOffset(nx, ny);
        }
    }

    private static double ResolveScrollAlign(ScrollAlign align, double current, double pos, double size, double port)
    {
        switch (align)
        {
            case ScrollAlign.Start:
                return pos;
            case ScrollAlign.End:
                return pos + size - port;
            case ScrollAlign.Center:
                return pos + (size - port) / 2;
            default:
                // nearest: fully visible (or spanning the whole port) keeps
                // the current offset; otherwise align the closer edge, with
                // the spec's larger-than-port edge flip.
                var startOut = pos < current;
                var endOut = pos + size > current + port;
                if (startOut == endOut)
                {
                    return current;
                }

                if ((startOut && size <= port) || (endOut && size > port))
                {
                    return pos;
                }

                return pos + size - port;
        }
    }
}
