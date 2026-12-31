// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Layout.Scroll;

/// <summary>The overflow behavior of the viewport on one axis. The viewport reads
/// <c>visible</c> as <c>auto</c> and <c>clip</c> as <c>hidden</c>, so no other value exists.</summary>
public enum ViewportOverflowValue
{
    /// <summary>The initial value, which <c>visible</c> becomes on the viewport.</summary>
    Auto = 0,

    /// <summary>The user cannot scroll the axis. Script can.</summary>
    Hidden,

    Scroll,
}

/// <summary>The viewport's used overflow on each axis. The default is <c>auto</c> on both.</summary>
public readonly record struct ViewportOverflow(ViewportOverflowValue X, ViewportOverflowValue Y);

/// <summary>
/// The viewport's overflow and the element it came from. That element has a used overflow of
/// <c>visible</c>; <see cref="Source"/> is null when no element gave its overflow.
/// </summary>
public readonly record struct ViewportOverflowPropagation(ViewportOverflow Overflow, Element? Source)
{
    private sealed record PrincipalFlow(Element Root, CssValue WritingMode, CssValue Direction);
    private PrincipalFlow? Principal { get; init; }

    /// <summary>
    /// [Spec] CSS Overflow 3 §3.3: the root element's overflow applies to the viewport unless
    /// the root's display is none. When the root is an HTML <c>html</c> element whose overflow
    /// is visible on both axes, the overflow of its first <c>body</c> child whose display is not
    /// none applies instead. [Spec] CSS Containment 1 §2: containment on either element keeps
    /// the body's overflow on the body.
    /// </summary>
    internal static ViewportOverflowPropagation Resolve(Element root, ComputedStyle rootStyle, Func<Element, ComputedStyle> styleOf)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(rootStyle);
        ArgumentNullException.ThrowIfNull(styleOf);

        if (IsDisplayNone(rootStyle))
        {
            return default;
        }

        if (IsHtml(root, "html") && !IsContained(rootStyle)
            && FirstRenderedBody(root, styleOf) is { } body && !IsContained(body.Style))
        {
            var viewport = IsVisible(rootStyle.Get(PropertyId.OverflowX)) && IsVisible(rootStyle.Get(PropertyId.OverflowY))
                ? From(body.Element, body.Style)
                : From(root, rootStyle);
            // CSS Writing Modes §8 propagates both values even when overflow stays on the root.
            if (!rootStyle.SameValue(PropertyId.WritingMode, body.Style) || !rootStyle.SameValue(PropertyId.Direction, body.Style))
            {
                viewport = viewport with
                {
                    Principal = new(root, body.Style.Get(PropertyId.WritingMode), body.Style.Get(PropertyId.Direction)),
                };
            }
            return viewport;
        }

        return From(root, rootStyle);
    }

    /// <summary>True when restyling, inserting or removing <paramref name="element"/> can change
    /// the source: it is the root element or a <c>body</c> child of an HTML <c>html</c> root.</summary>
    internal static bool CanChangeSource(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.ParentNode is Document
            || (IsHtml(element, "body") && element.ParentElement is { ParentNode: Document } parent && IsHtml(parent, "html"));
    }

    /// <summary>The element's style after overflow and principal flow propagate to the viewport.</summary>
    public ComputedStyle UsedStyle(Element element, ComputedStyle style)
    {
        var used = ReferenceEquals(element, Source) ? UsedStyleOfSource(style) : style;
        if (Principal is { } flow && ReferenceEquals(flow.Root, element))
        {
            used = used.WithOverrides(new Dictionary<PropertyId, CssValue>
            {
                [PropertyId.WritingMode] = flow.WritingMode,
                [PropertyId.Direction] = flow.Direction,
            });
        }
        return used;
    }

    /// <summary>The viewport's overflow when <paramref name="style"/> is the style of the source.</summary>
    internal static ViewportOverflow OverflowOf(ComputedStyle style)
        => new(ValueOf(style.Get(PropertyId.OverflowX)), ValueOf(style.Get(PropertyId.OverflowY)));

    /// <summary>The overflow values of <paramref name="style"/> as used on the element that gave
    /// them to the viewport: <c>visible</c> on both axes. One computed style always gives the
    /// same used style, so a box that holds it can be matched to the style it came from.</summary>
    internal static ComputedStyle UsedStyleOfSource(ComputedStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        if (IsVisible(style.Get(PropertyId.OverflowX)) && IsVisible(style.Get(PropertyId.OverflowY)))
        {
            return style;
        }

        return s_usedStyles.GetValue(style, static computed => computed.WithOverrides(new Dictionary<PropertyId, CssValue>
        {
            [PropertyId.OverflowX] = Visible,
            [PropertyId.OverflowY] = Visible,
        }));
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ComputedStyle, ComputedStyle> s_usedStyles = new();

    private static readonly CssKeyword Visible = new("visible");

    private static ViewportOverflowPropagation From(Element source, ComputedStyle style) => new(OverflowOf(style), source);

    private static (Element Element, ComputedStyle Style)? FirstRenderedBody(Element root, Func<Element, ComputedStyle> styleOf)
    {
        foreach (var child in root.Children)
        {
            if (!IsHtml(child, "body"))
            {
                continue;
            }

            var style = styleOf(child);
            if (!IsDisplayNone(style))
            {
                return (child, style);
            }
        }

        return null;
    }

    private static ViewportOverflowValue ValueOf(CssValue? value) => value is CssKeyword { Name: var name } ? name switch
    {
        "hidden" or "clip" => ViewportOverflowValue.Hidden,
        "scroll" => ViewportOverflowValue.Scroll,
        _ => ViewportOverflowValue.Auto,
    } : ViewportOverflowValue.Auto;

    private static bool IsHtml(Element element, string localName)
        => element.Namespace == Element.HtmlNamespace && element.LocalName == localName;

    private static bool IsVisible(CssValue? value) => value is CssKeyword { Name: "visible" };

    private static bool IsDisplayNone(ComputedStyle style) => style.Get(PropertyId.Display) is CssKeyword { Name: "none" };

    // The used value of contain is not none when contain names a containment, or when
    // content-visibility or a size container type turns containment on.
    private static bool IsContained(ComputedStyle style)
        => style.Get(PropertyId.Contain) is not CssKeyword { Name: "none" }
           || style.Get(PropertyId.ContentVisibility) is not CssKeyword { Name: "visible" }
           || NamesSizeContainer(style.Get(PropertyId.ContainerType));

    private static bool NamesSizeContainer(CssValue? value) => value switch
    {
        CssKeyword { Name: "size" or "inline-size" } => true,
        CssValueList list => list.Values.Any(NamesSizeContainer),
        _ => false,
    };
}
