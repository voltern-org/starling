// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>The script element's source attribute change step, which the host that runs scripts handles. It runs
/// whether script or the host set the attribute.</summary>
public static class HtmlScriptElements
{
    /// <summary>Runs <paramref name="srcSet"/> when a connected script gets an HTML src or SVG href,
    /// replacing any earlier handler.</summary>
    public static void AttachSrcSteps(Document document, Action<Element> srcSet)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(srcSet);
        document.ScriptSrcSet = srcSet;
    }

    /// <summary>Stops <paramref name="srcSet"/> handling <paramref name="document"/>'s scripts. A handler that has
    /// replaced it stays.</summary>
    public static void DetachSrcSteps(Document document, Action<Element> srcSet)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (ReferenceEquals(document.ScriptSrcSet, srcSet))
        {
            document.ScriptSrcSet = null;
        }
    }

    internal static void AttributeChanged(Element element, AttrNode attribute)
    {
        if (element.LocalName == "script" && ReferenceEquals(attribute.OwnerElement, element)
            && (element.Namespace, attribute.Namespace, attribute.LocalName) is
                (Element.HtmlNamespace, null, "src") or (Svg.SvgElement.SvgNamespace, null or Svg.SvgAnimatedString.XLinkNamespace, "href")
            && element.IsConnected && element.OwnerDocument?.ScriptSrcSet is { } srcSet)
        {
            srcSet(element);
        }
    }
}
