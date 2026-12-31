// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;

namespace Starling.Dom;

/// <summary>Directionality under the HTML dir attribute rules.</summary>
public static class HtmlDirectionality
{
    private enum Direction { Undefined, Ltr, Rtl, Auto }

    /// <summary>Computes the HTML directionality of an element. Slot
    /// assignment affects automatic text discovery, not DOM inheritance.</summary>
    public static bool IsRightToLeft(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        Element? current = element;
        while (current is not null)
        {
            switch (State(current))
            {
                case Direction.Ltr:
                    return false;
                case Direction.Rtl:
                    return true;
                case Direction.Auto:
                    var direction = Automatic(current, out var host);
                    if (host is null)
                    {
                        return direction ?? false;
                    }
                    // A slot encountered in contained text delegates to
                    // its host. Keep walking even for nested shadow trees.
                    current = host;
                    break;
                default:
                    if (current is { Namespace: Element.HtmlNamespace, LocalName: "input" }
                        && HtmlInputTypes.TypeOf(current) == "tel")
                    {
                        return false;
                    }
                    current = current.ParentNode is ShadowRoot shadow ? shadow.Host : current.ParentNode as Element;
                    break;
            }
        }
        return false;
    }

    private static Direction State(Element element)
    {
        if (element.Namespace != Element.HtmlNamespace)
        {
            return Direction.Undefined;
        }
        var dir = element.GetAttributeNS(null, "dir");
        if (AsciiCase.EqualsIgnoreCase(dir, "ltr"))
        {
            return Direction.Ltr;
        }
        if (AsciiCase.EqualsIgnoreCase(dir, "rtl"))
        {
            return Direction.Rtl;
        }
        if (element.LocalName == "bdi" || AsciiCase.EqualsIgnoreCase(dir, "auto"))
        {
            return Direction.Auto;
        }
        return Direction.Undefined;
    }

    internal static bool UsesAutomatic(Element element) => State(element) == Direction.Auto;

    internal static bool ExcludesText(Element element) => element.Namespace == Element.HtmlNamespace
        && (element.LocalName is "bdi" or "script" or "style" or "textarea"
            || State(element) != Direction.Undefined);

    private static bool? Automatic(Element element, out Element? host)
    {
        host = null;
        if (element.LocalName == "textarea" || element.LocalName == "input" && HtmlInputTypes.TypeOf(element)
            is "hidden" or "text" or "search" or "tel" or "url" or "email" or "password" or "submit" or "reset" or "button")
        {
            return FirstStrong(HtmlFormControls.Value(element));
        }

        if (element.LocalName == "slot" && element.GetRootNode(default) is ShadowRoot shadow
            && shadow.AssignedNodes(element) is { Count: > 0 } assigned)
        {
            for (var i = 0; i < assigned.Count; i++)
            {
                var direction = assigned[i] switch
                {
                    Text text => FirstStrong(text.Data),
                    Element child when !ExcludesText(child) => Contained(child, out host),
                    _ => null,
                };
                if (direction.HasValue || host is not null)
                {
                    return direction;
                }
            }
            return null;
        }
        return Contained(element, out host);
    }

    // Walk the light tree in order. Skip a whole subtree at each
    // independent direction boundary, without constructing textContent.
    private static bool? Contained(Element root, out Element? host)
    {
        host = null;
        for (var current = root.FirstChild; current is not null;)
        {
            if (current is Text text && FirstStrong(text.Data) is { } direction)
            {
                return direction;
            }
            if (current is Element child && !ExcludesText(child))
            {
                if (FlatTree.IsSlotElement(child) && child.GetRootNode(default) is ShadowRoot shadow)
                {
                    host = shadow.Host;
                    return null;
                }
                if (child.FirstChild is { } first)
                {
                    current = first;
                    continue;
                }
            }
            while (current.NextSibling is null)
            {
                current = current.ParentNode!;
                if (ReferenceEquals(current, root))
                {
                    return null;
                }
            }
            current = current.NextSibling;
        }
        return null;
    }

    /// <summary>True when the first strong scalar is R or AL, false when
    /// it is L, or null if the text has no strong directional character.</summary>
    public static bool? FirstStrong(ReadOnlySpan<char> text)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.BidiFirstStrong(text, BidiStrongData.Changes) is { } result)
        {
            return result == 1 ? null : result == 3;
        }
#endif
        return BidiStrong.FirstStrong(text);
    }
}
