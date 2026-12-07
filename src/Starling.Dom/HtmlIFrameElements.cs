// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>The iframe and frame insertion and attribute change steps, which the host that loads frames handles. They
/// run for every change to the tree, whether the parser, script or the host made it.</summary>
public static class HtmlIFrameElements
{
    /// <summary>Hands the frame steps of <paramref name="document"/> to a host, replacing any earlier one.</summary>
    /// <param name="document">The document whose frames the host loads.</param>
    /// <param name="processAttributes">HTML "process the iframe attributes": runs when a frame becomes connected,
    /// and when a connected frame's <c>src</c> or <c>srcdoc</c> attribute is set, changed or removed.</param>
    /// <param name="nameChanged">Runs when a connected frame's <c>name</c> attribute changes.</param>
    public static void Attach(Document document, Action<Element, FrameAttributeChange> processAttributes, Action<Element> nameChanged)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(processAttributes);
        ArgumentNullException.ThrowIfNull(nameChanged);
        document.FrameSteps = new Steps(processAttributes, nameChanged);
    }

    /// <summary>Stops running the frame steps of <paramref name="document"/>.</summary>
    public static void Detach(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.FrameSteps = null;
    }

    internal static bool IsFrame(Element element) =>
        element.Namespace == Element.HtmlNamespace && element.LocalName is "iframe" or "frame";

    internal static bool CanLoadObjectDocument(Element element)
    {
        if (element is not { Namespace: Element.HtmlNamespace, LocalName: "object" } || string.IsNullOrWhiteSpace(element.GetAttribute("data")))
        {
            return false;
        }

        var type = element.GetAttribute("type").AsSpan();
        var separator = type.IndexOf(';');
        var essence = (separator < 0 ? type : type[..separator]).Trim();
        return essence.IsEmpty || essence.Equals("text/html", StringComparison.OrdinalIgnoreCase)
            || essence.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase);
    }

    // HTML iframe and frame "post-connection steps".
    internal static void Connected(Steps steps, Node node)
    {
        if (node is Element element && (IsFrame(element) || CanLoadObjectDocument(element)) && element.IsConnected)
        {
            steps.ProcessAttributes(element, FrameAttributeChange.Inserted);
        }
    }

    internal static void AttributeChanged(Element element, string localName)
    {
        if (!element.IsConnected || element.OwnerDocument?.FrameSteps is not { } steps)
        {
            return;
        }

        if (element.LocalName == "object" && localName is "data" or "type")
        {
            steps.ProcessAttributes(element, FrameAttributeChange.Src);
            return;
        }
        if (!IsFrame(element))
        {
            return;
        }

        switch (localName)
        {
            case "src":
                steps.ProcessAttributes(element, FrameAttributeChange.Src);
                break;
            case "srcdoc" when element.LocalName == "iframe":
                steps.ProcessAttributes(element, FrameAttributeChange.Srcdoc);
                break;
            case "name":
                steps.NameChanged(element);
                break;
        }
    }

    internal sealed record Steps(Action<Element, FrameAttributeChange> ProcessAttributes, Action<Element> NameChanged);
}

/// <summary>What made a frame process its attributes.</summary>
public enum FrameAttributeChange
{
    /// <summary>The frame became connected.</summary>
    Inserted,

    /// <summary>The frame's <c>src</c> attribute was set, changed or removed.</summary>
    Src,

    /// <summary>The iframe's <c>srcdoc</c> attribute was set, changed or removed.</summary>
    Srcdoc,
}
