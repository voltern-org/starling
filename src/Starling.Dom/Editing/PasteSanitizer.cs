// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;

namespace Starling.Dom.Editing;

/// <summary>Reduces pasted markup to content that cannot run script or load active content: an allowlist of
/// HTML text, list, table and media elements and of their presentational attributes. Elements that hold
/// script, styles, frames or plugins go with their content; other elements outside the list give way to
/// their children.</summary>
public static class PasteSanitizer
{
    private static readonly FrozenSet<string> Allowed = FrozenSet.ToFrozenSet(
    [
        "a", "abbr", "address", "article", "aside", "b", "bdi", "bdo", "blockquote", "br", "caption", "cite",
        "code", "col", "colgroup", "dd", "del", "details", "dfn", "div", "dl", "dt", "em", "figcaption",
        "figure", "footer", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "i", "img", "ins", "kbd", "li",
        "main", "mark", "nav", "ol", "p", "pre", "q", "rp", "rt", "ruby", "s", "samp", "section", "small", "span",
        "strong", "sub", "summary", "sup", "table", "tbody", "td", "tfoot", "th", "thead", "time", "tr", "u", "ul",
        "var", "wbr",
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> Dropped = FrozenSet.ToFrozenSet(
    [
        "script", "style", "template", "iframe", "frame", "frameset", "object", "embed", "applet", "noscript",
        "noembed", "noframes", "title", "head", "meta", "link", "base", "xmp", "plaintext", "math", "svg",
        "audio", "video", "source", "track", "canvas", "portal", "fencedframe", "input", "textarea", "select",
        "button", "form", "dialog", "slot",
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> GlobalAttributes = FrozenSet.ToFrozenSet(
    [
        "dir", "lang", "title", "style",
    ], StringComparer.Ordinal);

    /// <summary>Sanitizes <paramref name="fragment"/> in place.</summary>
    public static void Sanitize(DocumentFragment fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        SanitizeChildren(fragment);
    }

    private static void SanitizeChildren(Node parent)
    {
        var child = parent.FirstChild;
        while (child is not null)
        {
            var next = child.NextSibling;
            switch (child)
            {
                case Text:
                    break;
                case Element element when element.Namespace == Element.HtmlNamespace && Allowed.Contains(element.LocalName):
                    SanitizeAttributes(element);
                    SanitizeChildren(element);
                    break;
                case Element element when element.Namespace != Element.HtmlNamespace || Dropped.Contains(element.LocalName):
                    parent.RemoveChild(element);
                    break;
                case Element element:
                    // Unwrap: the children take the element's place and are sanitized there.
                    next = element.FirstChild ?? next;
                    while (element.FirstChild is { } inner)
                    {
                        parent.InsertBefore(inner, element);
                    }

                    parent.RemoveChild(element);
                    break;
                default:
                    parent.RemoveChild(child);
                    break;
            }

            child = next;
        }
    }

    private static void SanitizeAttributes(Element element)
    {
        for (var i = element.Attributes.Count - 1; i >= 0; i--)
        {
            var attribute = element.Attributes[i];
            if (!IsAllowed(element.LocalName, attribute.Name, attribute.Value))
            {
                element.Attributes.RemoveNamedItem(attribute.Name);
            }
        }
    }

    private static bool IsAllowed(string element, string name, string value) => name switch
    {
        _ when GlobalAttributes.Contains(name) => true,
        "href" when element == "a" => IsSafeUrl(value, allowData: false),
        "src" when element == "img" => IsSafeUrl(value, allowData: true),
        "alt" or "width" or "height" when element == "img" => true,
        "colspan" or "rowspan" or "headers" or "scope" when element is "td" or "th" => true,
        "span" when element is "col" or "colgroup" => true,
        "start" or "reversed" or "type" when element == "ol" => true,
        "value" when element == "li" => true,
        "cite" when element is "blockquote" or "q" or "del" or "ins" => IsSafeUrl(value, allowData: false),
        "datetime" when element is "time" or "del" or "ins" => true,
        "open" when element == "details" => true,
        _ => false,
    };

    // http, https and mailto URLs, relative URLs, and data URLs for images. A scheme is the text before the
    // first colon when no slash, question mark or number sign comes first, read without the ASCII tab, line
    // feed and carriage return that the URL parser strips.
    private static bool IsSafeUrl(string value, bool allowData)
    {
        var url = value.Trim().Replace("\t", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal)
            .Replace("\r", "", StringComparison.Ordinal);
        var colon = url.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0 || url.AsSpan(0, colon).IndexOfAny('/', '?', '#') >= 0)
        {
            return true;
        }

        var scheme = url[..colon].ToLowerInvariant();
        return scheme is "http" or "https" or "mailto" || (allowData && scheme == "data" && url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase));
    }
}
