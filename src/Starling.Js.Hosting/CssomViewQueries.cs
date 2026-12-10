// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Bindings;
using Starling.Dom;

namespace Starling.Js.Hosting;

/// <summary>CSSOM View §7 <c>CheckVisibilityOptions</c>. The first two members are the
/// historical names of the last two.</summary>
public sealed record CheckVisibilityOptions(
    bool CheckOpacity,
    bool CheckVisibilityCSS,
    bool ContentVisibilityAuto,
    bool OpacityProperty,
    bool VisibilityProperty);

/// <summary>CSSOM View queries that script asks of the document and its elements.
/// Each answers from <see cref="ILayoutHost"/>; a null host means nothing is rendered.</summary>
public static class CssomViewQueries
{
    /// <summary>CSSOM View §5 <c>document.scrollingElement</c>.</summary>
    public static Element? ScrollingElement(ILayoutHost? host, Document document)
    {
        if (document.Mode != QuirksMode.Quirks)
        {
            return document.DocumentElement;
        }

        return document.HtmlBody is { } body && PotentiallyScrollable(host, body, parentClipIsHidden: true) is (false, false) ? body : null;
    }

    /// <summary>CSSOM View §5 <c>document.elementFromPoint()</c>: the topmost element at a
    /// viewport point, the root element when no box is there, and null outside the viewport.
    /// An element inside a shadow tree answers with its host in the document.</summary>
    public static Element? ElementFromPoint(ILayoutHost? host, Document document, double x, double y)
    {
        if (host is null || x < 0 || y < 0)
        {
            return null;
        }

        var viewport = host.GetRootScrollMetrics();
        if (x > viewport.ClientWidth || y > viewport.ClientHeight)
        {
            return null;
        }

        var element = host.HitTest(x, y);
        while (element?.GetRootNode(default) is ShadowRoot shadow)
        {
            element = shadow.Host;
        }

        return element ?? document.DocumentElement;
    }

    /// <summary>CSSOM View §5 <c>document.elementsFromPoint()</c>: the elements of the
    /// boxes at a viewport point, topmost first, ending with the root element. Empty
    /// outside the viewport. Elements in shadow trees answer with their hosts.</summary>
    public static IReadOnlyList<Element> ElementsFromPoint(ILayoutHost? host, Document document, double x, double y)
    {
        if (host is null || x < 0 || y < 0)
        {
            return [];
        }

        var viewport = host.GetRootScrollMetrics();
        if (x > viewport.ClientWidth || y > viewport.ClientHeight)
        {
            return [];
        }

        var sequence = new List<Element>();
        var seen = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        foreach (var hit in host.HitTestAll(x, y))
        {
            var element = hit;
            while (element.GetRootNode(default) is ShadowRoot shadow)
            {
                element = shadow.Host;
            }

            if (seen.Add(element))
            {
                sequence.Add(element);
            }
        }

        if (document.DocumentElement is { } root && (sequence.Count == 0 || !ReferenceEquals(sequence[^1], root)))
        {
            sequence.Remove(root);
            sequence.Add(root);
        }

        return sequence;
    }

    /// <summary>CSSOM View §7 <c>element.checkVisibility()</c>.</summary>
    public static bool CheckVisibility(ILayoutHost? host, Element element, CheckVisibilityOptions options)
    {
        if (host is null || !host.TryGetBoundingClientRect(element, out _))
        {
            return false;
        }

        for (var current = element; current is not null; current = FlatTree.InheritanceParent(current))
        {
            if (current != element && host.GetComputedProperty(current, "content-visibility") == "hidden")
            {
                return false;
            }

            if ((options.CheckOpacity || options.OpacityProperty)
                && double.TryParse(host.GetComputedProperty(current, "opacity"), NumberStyles.Float, CultureInfo.InvariantCulture, out var opacity)
                && opacity == 0)
            {
                return false;
            }
        }

        return !(options.CheckVisibilityCSS || options.VisibilityProperty)
            || host.GetComputedProperty(element, "visibility") is not ("hidden" or "collapse");
    }

    /// <summary>CSSOM View §2: the axes in which <paramref name="body"/> is potentially
    /// scrollable. <paramref name="parentClipIsHidden"/> reads <c>clip</c> on the body's parent as
    /// <c>hidden</c>, as <c>scrollingElement</c> does.</summary>
    internal static (bool X, bool Y) PotentiallyScrollable(ILayoutHost? host, Element body, bool parentClipIsHidden)
    {
        if (host is null || !host.TryGetBoundingClientRect(body, out _) || body.ParentElement is not { } parent)
        {
            return (false, false);
        }

        return (Axis("overflow-x"), Axis("overflow-y"));

        bool Axis(string property)
            => Scrolls(host.GetComputedProperty(parent, property), clipScrolls: parentClipIsHidden)
               && Scrolls(host.GetComputedProperty(body, property), clipScrolls: false);
    }

    private static bool Scrolls(string overflow, bool clipScrolls) => overflow switch
    {
        "" or "visible" => false,
        "clip" => clipScrolls,
        _ => true,
    };
}
