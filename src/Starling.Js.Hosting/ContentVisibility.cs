// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings;
using Starling.Dom;

namespace Starling.Js.Hosting;

/// <summary>CSS Containment 2 §4 content-visibility checks from computed style values.</summary>
internal static class ContentVisibility
{
    private const string SvgNamespace = "http://www.w3.org/2000/svg";

    /// <summary>True when <paramref name="element"/> skips its contents:
    /// <c>content-visibility: hidden</c> on a box where size containment can apply.</summary>
    public static bool SkipsContents(ILayoutHost host, Element element)
    {
        if (host.GetComputedProperty(element, "content-visibility") != "hidden")
        {
            return false;
        }

        var display = host.GetComputedProperty(element, "display");
        return Applies(element, display.Length == 0 ? "inline" : display);
    }

    public static bool HasSkippedAncestor(ILayoutHost host, Element element)
    {
        for (var ancestor = FlatTree.InheritanceParent(element); ancestor is not null; ancestor = FlatTree.InheritanceParent(ancestor))
        {
            if (SkipsContents(host, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    public static bool Applies(Element element, string display)
    {
        if (element.Namespace == SvgNamespace)
        {
            return element.LocalName == "svg" && element.ParentElement?.Namespace != SvgNamespace;
        }

        if (display is "none" or "contents" or "table" or "inline-table"
            or "table-row-group" or "table-header-group" or "table-footer-group"
            or "table-row" or "table-cell" or "table-column-group" or "table-column"
            || display.StartsWith("ruby", StringComparison.Ordinal))
        {
            return false;
        }

        return display != "inline" || IsReplaced(element);
    }

    private static bool IsReplaced(Element element)
        => element.Namespace == Element.HtmlNamespace
            && element.LocalName is "img" or "input" or "textarea" or "canvas" or "video" or "audio"
                or "iframe" or "object" or "embed" or "meter" or "progress" or "select" or "button";
}
