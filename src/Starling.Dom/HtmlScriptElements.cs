// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>Script preparation steps for attribute changes and child insertions.</summary>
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

    // HTML §4.12.1.1. Run once after the whole insertion, before post-connection
    // steps. Removing children and editing an existing Text node do not qualify.
    internal static void ChildrenInserted(Node parent)
    {
        if (parent is Element { LocalName: "script", ScriptAlreadyStarted: false } script
            && script.Namespace is Element.HtmlNamespace or Svg.SvgElement.SvgNamespace
            && script.OwnerDocument?.ScriptChildrenInserted is { } prepare && script.IsConnected)
        {
            prepare(script);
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
