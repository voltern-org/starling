// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;

namespace Starling.Dom;

/// <summary>The attributes the engine itself reads when it styles, lays out or paints a document.</summary>
internal static class RenderingAttributes
{
    // Add a name here in the change that makes style, layout or paint read it. A missing name
    // shows as a page that stops updating; an extra one only costs a layout.
    private static readonly FrozenSet<string> s_readByEngine = FrozenSet.ToFrozenSet(
    [
        // Selector matching and the cascade.
        "class", "id", "style", "lang", "xml:lang", "dir", "hidden", "open", "contenteditable",
        "headingoffset", "headingreset",
        "href", "type", "value", "checked", "selected", "disabled", "readonly", "required",
        "placeholder", "indeterminate", "switch", "multiple", "name", "pattern", "minlength", "step", "form",

        // Intrinsic size and painted content of replaced elements, controls and list items.
        "src", "srcset", "sizes", "width", "height", "alt", "title", "aria-label", "size", "start",

        // Which stylesheets apply.
        "rel", "media",

        // Standard rendering attributes with no reader in the engine today.
        "colspan", "rowspan", "span", "cols", "rows", "wrap", "reversed", "label",
        "min", "max", "low", "high", "optimum", "maxlength", "poster", "controls", "data",
        "align", "valign", "bgcolor", "background", "border", "bordercolor", "cellpadding",
        "cellspacing", "color", "face", "nowrap", "hspace", "vspace", "frame", "rules",
        "text", "link", "vlink", "alink", "marginwidth", "marginheight", "popover", "inert",
    ], StringComparer.OrdinalIgnoreCase);

    public static bool IsReadByEngine(Element element, string attributeName)
        => attributeName.Length == 0 || s_readByEngine.Contains(attributeName) || IsInForeignContent(element);

    // An inline svg is painted from a serialization of its whole subtree, every attribute included.
    private static bool IsInForeignContent(Element element)
    {
        for (Node? node = element; node is Element current; node = current.ParentNode)
        {
            if (current.Namespace != Element.HtmlNamespace
                || current.LocalName.Equals("svg", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
