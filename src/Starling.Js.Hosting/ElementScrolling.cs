// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings;
using Starling.Dom;

namespace Starling.Js.Hosting;

public enum ScrollAlign
{
    Start, Center, End, Nearest
}

/// <summary>What an element's scroll members act on.</summary>
public enum ScrollTarget
{
    /// <summary>Nothing: the members read zero and do not scroll.</summary>
    Unavailable = 0,

    /// <summary>The viewport.</summary>
    Viewport,

    /// <summary>The element's own scrolling box.</summary>
    Element,
}

public static class ElementScrolling
{
    public static bool IsDocumentScroller(Element element) => ReferenceEquals(element.OwnerDocument?.DocumentElement, element);

    /// <summary>What <c>scroll()</c>, <c>scrollTo()</c> and <c>scrollBy()</c> on
    /// <paramref name="element"/> scroll, as CSSOM View §6 says.</summary>
    public static ScrollTarget ScrollTargetOf(ILayoutHost host, Element element)
        => TargetOf(host, element, static axes => axes is (false, false));

    // [Spec] CSSOM View §6: the scrollTop and scrollLeft steps send a quirks-mode body to the
    // viewport when it is "not potentially scrollable in at least one axis".
    private static ScrollTarget OffsetTargetOf(ILayoutHost host, Element element)
        => TargetOf(host, element, static axes => !(axes.X && axes.Y));

    private static ScrollTarget TargetOf(ILayoutHost host, Element element, Func<(bool X, bool Y), bool> bodyUsesViewport)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(element);
        var quirks = element.OwnerDocument is { Mode: QuirksMode.Quirks };
        if (IsDocumentScroller(element))
        {
            return quirks ? ScrollTarget.Unavailable : ScrollTarget.Viewport;
        }

        return quirks && IsQuirksBody(element) && bodyUsesViewport(CssomViewQueries.PotentiallyScrollable(host, element, parentClipIsHidden: false))
            ? ScrollTarget.Viewport
            : ScrollTarget.Element;
    }

    private static bool IsQuirksBody(Element element) => ReferenceEquals(element.OwnerDocument?.HtmlBody, element);

    public static double ReadOffset(ILayoutHost? host, Element element, bool vertical)
    {
        if (host is null)
        {
            return 0;
        }

        var metrics = OffsetTargetOf(host, element) switch
        {
            ScrollTarget.Viewport => host.GetRootScrollMetrics(),
            ScrollTarget.Element when host.TryGetScrollMetrics(element, out var box) => box,
            _ => default,
        };
        return vertical ? metrics.ScrollTop : metrics.ScrollLeft;
    }

    public static void WriteOffset(ILayoutHost? host, Element element, bool vertical, double value)
    {
        if (host is null)
        {
            return;
        }

        value = double.IsFinite(value) ? value : 0;
        switch (OffsetTargetOf(host, element))
        {
            case ScrollTarget.Viewport:
                var metrics = host.GetRootScrollMetrics();
                host.SetRootScrollOffset(vertical ? metrics.ScrollLeft : value, vertical ? value : metrics.ScrollTop);
                break;
            case ScrollTarget.Element when host.TryGetScrollMetrics(element, out var box):
                host.SetScrollOffset(element, vertical ? box.ScrollLeft : value, vertical ? value : box.ScrollTop);
                break;
        }
    }

    public static double Size(ILayoutHost? host, Element element, bool vertical)
    {
        if (host is null)
        {
            return 0;
        }

        // [Spec] CSSOM View §6 scrollWidth and scrollHeight: the root reads the viewport only
        // outside quirks mode, and a quirks-mode body only in an axis where it is not
        // potentially scrollable.
        var quirks = element.OwnerDocument is { Mode: QuirksMode.Quirks };
        var usesViewport = IsDocumentScroller(element)
            ? !quirks
            : quirks && IsQuirksBody(element) && CssomViewQueries.PotentiallyScrollable(host, element, parentClipIsHidden: false) is var axes && !(vertical ? axes.Y : axes.X);
        if (usesViewport)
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
        if (!host.TryGetBoundingClientRectWithoutSticky(e, out _) || ContentVisibility.HasSkippedAncestor(host, e))
        {
            return;
        }

        var snapAlign = host.GetComputedProperty(e, "scroll-snap-align");
        for (var p = e.ParentElement; p is not null; p = p.ParentElement)
        {
            if (IsDocumentScroller(p))
            {
                break;
            }

            if (!host.TryGetScrollMetrics(p, out var m) || !host.TryGetBoundsInAncestorWithoutSticky(e, p, out var target))
            {
                continue;
            }

            // The target in the scroller's own border-box space, where the
            // scrollport starts at its border; a scroll offset is the
            // target's distance from the scrollport plus the current offset.
            // CSS Scroll Snap 1 §6.2: prefer the target's own snap position
            // even if the requested alignment would select a nearer sibling.
            var (xAlign, yAlign) = (inlineAlign, blockAlign);
            if (snapAlign is not ("" or "none"))
            {
                var type = host.GetComputedProperty(p, "scroll-snap-type");
                if (type.EndsWith(" mandatory", StringComparison.Ordinal))
                {
                    var axis = type.AsSpan(0, type.IndexOf(' '));
                    var split = snapAlign.IndexOf(' ');
                    var block = split < 0 ? snapAlign.AsSpan() : snapAlign.AsSpan(0, split);
                    var inline = snapAlign.AsSpan(split + 1);
                    var vertical = host.GetComputedProperty(p, "writing-mode") is not ("" or "horizontal-tb");
                    if (axis is "x" or "both" or "pair" || axis.SequenceEqual(vertical ? "block" : "inline"))
                    {
                        xAlign = SnapAlignment(vertical ? block : inline, xAlign);
                    }
                    if (axis is "y" or "both" or "pair" || axis.SequenceEqual(vertical ? "inline" : "block"))
                    {
                        yAlign = SnapAlignment(vertical ? inline : block, yAlign);
                    }
                }
                snapAlign = "none";
            }
            var nx = ResolveScrollAlign(xAlign, m.ScrollLeft, m.ScrollLeft + target.X - m.ClientLeft, target.Width, m.ClientWidth);
            var ny = ResolveScrollAlign(yAlign, m.ScrollTop, m.ScrollTop + target.Y - m.ClientTop, target.Height, m.ClientHeight);
            host.SetScrollOffset(p, nx, ny);
        }

        var root = host.GetRootScrollMetrics();
        if ((root.ClientWidth > 0 || root.ClientHeight > 0) && host.TryGetBoundingClientRectWithoutSticky(e, out var viewTarget))
        {
            var nx = ResolveScrollAlign(inlineAlign, root.ScrollLeft, root.ScrollLeft + viewTarget.X, viewTarget.Width, root.ClientWidth);
            var ny = ResolveScrollAlign(blockAlign, root.ScrollTop, root.ScrollTop + viewTarget.Y, viewTarget.Height, root.ClientHeight);
            var (x, y) = host.RootScrollAxes(e);
            if (x || y)
            {
                host.SetRootScrollOffset(x ? nx : root.ScrollLeft, y ? ny : root.ScrollTop);
            }
        }
    }

    private static ScrollAlign SnapAlignment(ReadOnlySpan<char> value, ScrollAlign fallback) => value switch
    {
        "center" => ScrollAlign.Center,
        "start" => ScrollAlign.Start,
        "end" => ScrollAlign.End,
        _ => fallback,
    };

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
