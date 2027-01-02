// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>[HTML] §4.2.5.3 the refresh pragma of a <c>&lt;meta http-equiv=refresh&gt;</c> that becomes connected,
/// which the host that navigates the document handles, and the document's "will declaratively refresh" flag.</summary>
public static class HtmlMetaElements
{
    internal static void ConsiderEmbeddedSizing(Document document, Node node)
    {
        if (document is { IsHtml: true, EmbeddedSizingPolicy: null }
            && node is Element { Namespace: Element.HtmlNamespace, LocalName: "meta" } meta
            && string.Equals(meta.GetAttribute("name"), "responsive-embedded-sizing", StringComparison.OrdinalIgnoreCase)
            && meta.GetRootNode(default) == document)
        {
            document.EmbeddedSizingPolicy = meta.GetAttribute("content") ?? "";
        }
    }

    // HTML §4.2.5.1. A shadow tree does not contribute page metadata.
    internal static bool IsColorScheme(Node node)
        => node is Element { Namespace: Element.HtmlNamespace, LocalName: "meta" } meta
            && string.Equals(meta.GetAttribute("name"), "color-scheme", StringComparison.OrdinalIgnoreCase)
            && meta.GetRootNode(default) is Document;

    internal static bool ChangesColorScheme(Element meta, string attribute, string? previous)
        => meta is { Namespace: Element.HtmlNamespace, LocalName: "meta", IsConnected: true }
            && attribute is "name" or "content"
            && (IsColorScheme(meta) || attribute == "name"
                && string.Equals(previous, "color-scheme", StringComparison.OrdinalIgnoreCase)
                && meta.GetRootNode(default) is Document);

    /// <summary>Runs <paramref name="refreshInserted"/> when a refresh meta element with a non-empty <c>content</c>
    /// becomes connected to <paramref name="document"/>, replacing any earlier handler. Null stops it.</summary>
    public static void AttachRefreshSteps(Document document, Action<Element>? refreshInserted)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.MetaRefreshInserted = refreshInserted;
    }

    /// <summary>Sets the document's "will declaratively refresh" flag. False when it was already set, and the
    /// refresh must not start.</summary>
    public static bool TryBeginRefresh(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.WillDeclarativelyRefresh)
        {
            return false;
        }

        document.WillDeclarativelyRefresh = true;
        return true;
    }

    internal static void Connected(Action<Element> refreshInserted, Node node)
    {
        if (node is Element { LocalName: "meta", Namespace: Element.HtmlNamespace } meta && meta.IsConnected
            && meta.GetAttribute("content") is { Length: > 0 }
            && string.Equals(meta.GetAttribute("http-equiv")?.Trim(), "refresh", StringComparison.OrdinalIgnoreCase))
        {
            refreshInserted(meta);
        }
    }
}
