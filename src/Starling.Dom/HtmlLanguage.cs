// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Svg;

namespace Starling.Dom;

/// <summary>Resolves the content language of an element (HTML §3.2.6.2).</summary>
public static class HtmlLanguage
{
    /// <summary>Gets the declared or inherited language tag. An empty value means unknown.</summary>
    public static string Resolve(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        // Language inheritance crosses a shadow boundary to its host. A light
        // tree child always uses its DOM parent, even when assigned to a slot.
        for (Element? current = element; current is not null;
            current = current.ParentNode is ShadowRoot shadow ? shadow.Host : current.ParentNode as Element)
        {
            if (current.GetAttributeNS("http://www.w3.org/XML/1998/namespace", "lang") is { } xmlLanguage)
            {
                return xmlLanguage;
            }
            if (current.Namespace is Element.HtmlNamespace or SvgElement.SvgNamespace
                && current.GetAttributeNS(null, "lang") is { } language)
            {
                return language;
            }
        }
        return string.Empty;
    }
}
