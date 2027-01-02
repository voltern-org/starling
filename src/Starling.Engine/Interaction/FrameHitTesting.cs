// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings;
using Starling.Dom;
using Starling.Js.Hosting;

namespace Starling.Engine;

/// <summary>Map viewport input to a frame's document through its embedding elements.</summary>
internal static class FrameHitTesting
{
    internal static Element? Descend(ILayoutHost? host, Element? hit, double x, double y)
    {
        for (var depth = 0; hit is not null && host is not null && depth < MaxFrameHitDepth; depth++)
        {
            if (FrameContent(host, hit, x, y) is not { Inside: true } frame || frame.Layout.HitTest(frame.X, frame.Y) is not { } inner)
            {
                break;
            }

            (hit, host, x, y) = (inner, frame.Layout, frame.X, frame.Y);
        }

        return hit;
    }

    // Matches the frame nesting cap of the engine's frame layouts.
    private const int MaxFrameHitDepth = 8;

    // A page viewport point in the viewport of a document that Descend returns elements of. The point itself for
    // the page's document, or for one that no laid-out frame shows.
    internal static (double X, double Y) DocumentPoint(LaidOutPage page, Document document, double x, double y) =>
        PointIn(page, document, x, y, 0) is { } placed ? (placed.X, placed.Y) : (x, y);

    internal static (double X, double Y, double Width, double Height)? FrameContentPoint(LaidOutPage page, Element element, double x, double y)
    {
        if (element.OwnerDocument is not { } document || PointIn(page, document, x, y, 0) is not { } placed
            || !placed.Layout.TryGetBoxSizes(element, out var sizes)
            || !placed.Layout.TryConvertPoint(document, QuadBox.Border, element, QuadBox.Content, placed.X, placed.Y, out var point))
        {
            return null;
        }

        return (point.X, point.Y, sizes.ContentWidth, sizes.ContentHeight);
    }

    private static (ILayoutHost Layout, double X, double Y)? PointIn(LaidOutPage page, Document document, double x, double y, int depth)
    {
        if (ReferenceEquals(document, page.Document))
        {
            return page.Scripting?.LayoutHost is { } host ? (host, x, y) : null;
        }

        if (depth >= MaxFrameHitDepth || FrameContext.FrameOf(document) is not { OwnerDocument: { } container } frameElement
            || PointIn(page, container, x, y, depth + 1) is not { } parent
            || FrameContent(parent.Layout, frameElement, parent.X, parent.Y) is not { } frame || !ReferenceEquals(frame.Document, document))
        {
            return null;
        }

        return (frame.Layout, frame.X, frame.Y);
    }

    // The document a frame element shows, its layout, and the viewport point (x, y) of the layout that holds the
    // element mapped back through the element's transforms into its content box. Inside is false for a point outside
    // that content box, which a captured pointer can still report.
    private static (Document Document, ILayoutHost Layout, double X, double Y, bool Inside)? FrameContent(
        ILayoutHost host, Element element, double x, double y)
    {
        if (!IFrameBinding.IsFrameElement(element) || HtmlDialog.IsInert(element) || IFrameBinding.TryGetContext(element) is not { } context
            || host.ForFrame(element, context.Document) is not { } layout || element.OwnerDocument is not { } owner
            || !host.TryGetBoxSizes(element, out var sizes)
            || !host.TryConvertPoint(owner, QuadBox.Border, element, QuadBox.Content, x, y, out var point)
            || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
        {
            return null;
        }

        var inside = point.X >= 0 && point.Y >= 0 && point.X < sizes.ContentWidth && point.Y < sizes.ContentHeight;
        var zoom = (host as BoxLayoutHost)?.FrameStyle(element)?.EffectiveZoom ?? 1;
        if (element.LocalName is "object" or "embed" && host is BoxLayoutHost container
            && container.TryGetFrameViewport(element, out var viewport, out _))
        {
            var xInObject = point.X - viewport.X;
            var yInObject = point.Y - viewport.Y;
            inside &= xInObject >= 0 && yInObject >= 0 && xInObject < viewport.Width && yInObject < viewport.Height;
            return (context.Document, layout, xInObject / zoom, yInObject / zoom, inside);
        }
        return (context.Document, layout, point.X / zoom, point.Y / zoom, inside);
    }
}
