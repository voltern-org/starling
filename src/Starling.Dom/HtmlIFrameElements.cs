// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common.Text;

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

    internal static bool CanLoadEmbeddedResource(Element element)
    {
        if (element is not { Namespace: Element.HtmlNamespace, LocalName: "object" or "embed" }
            || (element.LocalName == "object" ? !HasObjectSource(element) : element.GetAttribute("src") is not { Length: > 0 }))
        {
            return false;
        }

        for (var parent = element.ParentElement; parent is not null; parent = parent.ParentElement)
        {
            if (parent.Namespace != Element.HtmlNamespace)
            {
                continue;
            }
            if (parent.LocalName is "audio" or "video" or "embed"
                || parent.LocalName == "object" && HasObjectSource(parent) && !Fallback.TryGetValue(parent, out _))
            {
                return false;
            }
        }
        return true;
    }

    // A pending object suppresses nested requests until its handler selects fallback.
    private static readonly ConditionalWeakTable<Element, object> Fallback = new();
    private static readonly object FallbackMarker = new();

    internal static bool ShowFallback(Element element) => Fallback.TryAdd(element, FallbackMarker);
    internal static void ClearFallback(Element element) => Fallback.Remove(element);

    private static readonly ConditionalWeakTable<Element, object> RenderingAncestors = new();

    internal static void WatchRendering(Element frame)
    {
        for (Element? current = frame; current is not null; current = current.ParentElement)
        {
            RenderingAncestors.TryAdd(current, FallbackMarker);
        }
    }

    private static bool HasObjectSource(Element element)
    {
        if (string.IsNullOrWhiteSpace(element.GetAttribute("data")))
        {
            return false;
        }

        var type = element.GetAttribute("type").AsSpan();
        var separator = type.IndexOf(';');
        var essence = (separator < 0 ? type : type[..separator]).Trim(" \t\r\n\f");
        if (essence.IsEmpty)
        {
            return true;
        }
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.HtmlResourceType(essence, mode: 2) is { } kind)
        {
            return kind > 0;
        }
#endif
        return AsciiCase.EqualsIgnoreCase(essence, "text/html") || AsciiCase.EqualsIgnoreCase(essence, "application/xhtml+xml")
            || AsciiCase.EqualsIgnoreCase(essence, "text/xml") || AsciiCase.EqualsIgnoreCase(essence, "application/xml")
            || AsciiCase.EqualsIgnoreCase(essence, "image/svg+xml") || AsciiCase.EqualsIgnoreCase(essence, "text/plain")
            || AsciiCase.EqualsIgnoreCase(essence, "text/css") || AsciiCase.EqualsIgnoreCase(essence, "application/json")
            || AsciiCase.EqualsIgnoreCase(essence, "text/javascript") || AsciiCase.EqualsIgnoreCase(essence, "application/javascript")
            || AsciiCase.EqualsIgnoreCase(essence, "image/png") || AsciiCase.EqualsIgnoreCase(essence, "image/jpeg")
            || AsciiCase.EqualsIgnoreCase(essence, "image/jpg") || AsciiCase.EqualsIgnoreCase(essence, "image/pjpeg")
            || AsciiCase.EqualsIgnoreCase(essence, "image/x-ms-bmp") || AsciiCase.EqualsIgnoreCase(essence, "image/bmp")
            || AsciiCase.EqualsIgnoreCase(essence, "image/webp") || AsciiCase.EqualsIgnoreCase(essence, "image/gif")
            || AsciiCase.EqualsIgnoreCase(essence, "image/avif") || AsciiCase.EqualsIgnoreCase(essence, "image/x-icon")
            || AsciiCase.EqualsIgnoreCase(essence, "image/vnd.microsoft.icon");
    }

    // HTML iframe and frame "post-connection steps".
    internal static void Connected(Steps steps, Node node)
    {
        if (node is Element element && (IsFrame(element) || CanLoadEmbeddedResource(element)) && element.IsConnected)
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

        if (localName is "hidden" or "class" or "style" or "id" or "open" && RenderingAncestors.TryGetValue(element, out _))
        {
            if (element.LocalName is "object" or "embed")
            {
                steps.ProcessAttributes(element, FrameAttributeChange.Inserted);
            }
            foreach (var child in element.DescendantElements())
            {
                if (child is { Namespace: Element.HtmlNamespace, LocalName: "object" or "embed" })
                {
                    steps.ProcessAttributes(child, FrameAttributeChange.Inserted);
                }
            }
        }

        if (element.Namespace == Element.HtmlNamespace &&
            (element.LocalName == "object" && (localName == "data" || localName == "type" && !element.HasAttribute("data"))
            || element.LocalName == "embed" && localName is "src" or "type"))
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
