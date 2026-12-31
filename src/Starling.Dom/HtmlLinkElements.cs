// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Runtime.CompilerServices;
using Starling.Common.Text;

namespace Starling.Dom;

/// <summary>[HTML] §4.6.7.2 link type "stylesheet": the state of a <c>&lt;link&gt;</c> element that decides
/// whether its style sheet is an alternative style sheet.</summary>
public static class HtmlLinkElements
{
    private static readonly ConditionalWeakTable<Element, object> ExplicitlyEnabled = new();
    private sealed record ParsedStyle(WeakReference<Document> Parser, bool WaitsForStyle);
    private static readonly ConditionalWeakTable<Element, ParsedStyle> ParsedStyles = new();
    private static readonly object Marker = new();
    private static readonly SearchValues<char> AsciiWhitespace = SearchValues.Create("\t\n\f\r ");

    // The link's disabled attribute was removed, which sets its "explicitly enabled" flag.
    internal static void MarkExplicitlyEnabled(Element link) => ExplicitlyEnabled.AddOrUpdate(link, Marker);

    internal static void MarkParserStyle(Element element, Document document, bool waitsForStyle) =>
        ParsedStyles.AddOrUpdate(element, new ParsedStyle(new WeakReference<Document>(document), waitsForStyle));

    // HTML §2.6.5. An explicit render token can make a dynamic sheet block.
    // An inline style can also join sheets pending at a parser barrier.
    internal static bool BlocksRendering(Element element, bool parserScript = false)
    {
        var inHead = element.ParentElement?.LocalName == "head";
        if (!inHead && element.LocalName != "style")
        {
            return false;
        }
        if (element.GetAttribute("blocking") is { } blocking)
        {
            foreach (var part in blocking.AsSpan().SplitAny(AsciiWhitespace))
            {
                if (blocking.AsSpan(part).SequenceEqual("render"))
                {
                    return true;
                }
            }
        }

        return element.LocalName switch
        {
            "script" => parserScript && !element.HasAttribute("async") && !element.HasAttribute("defer")
                && !string.Equals(element.GetAttribute("type"), "module", StringComparison.OrdinalIgnoreCase),
            "style" or "link" => ParsedStyles.TryGetValue(element, out var style)
                && (inHead || style.WaitsForStyle)
                && style.Parser.TryGetTarget(out var parser) && ReferenceEquals(parser, element.OwnerDocument),
            _ => false,
        };
    }

    /// <summary>True when the sheet of <paramref name="link"/> has its alternate flag set: <c>rel</c> has the
    /// <c>alternate</c> keyword and the link is not explicitly enabled.</summary>
    public static bool IsAlternateStyleSheet(Element link)
    {
        ArgumentNullException.ThrowIfNull(link);
        return !ExplicitlyEnabled.TryGetValue(link, out _) && HasRelationship(link, Relationships.Alternate);
    }

    [Flags]
    internal enum Relationships
    {
        None = 0,
        StyleSheet = 1,
        Alternate = 2,
        Preload = 4,
        ModulePreload = 8,
        Prefetch = 16,
        Preconnect = 32,
        DnsPrefetch = 64,
        Icon = 128,
    }

    internal static bool HasRelationship(Element link, Relationships relationship) =>
        (Rel(link) & relationship) != 0;

    internal static Relationships Rel(Element link) => ParseRel(link.GetAttribute("rel").AsSpan());

    internal static Relationships ParseRel(ReadOnlySpan<char> rel)
    {
        if (rel.IsEmpty)
        {
            return Relationships.None;
        }

#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.HtmlResourceType(rel, mode: 0) is { } flags)
        {
            return (Relationships)flags;
        }
#endif

        // rel is a set of tokens separated by ASCII whitespace.
        var relationships = Relationships.None;
        foreach (var part in rel.SplitAny(AsciiWhitespace))
        {
            var token = rel[part];
            relationships |= AsciiCase.EqualsIgnoreCase(token, "stylesheet") ? Relationships.StyleSheet
                : AsciiCase.EqualsIgnoreCase(token, "alternate") ? Relationships.Alternate
                : AsciiCase.EqualsIgnoreCase(token, "preload") ? Relationships.Preload
                : AsciiCase.EqualsIgnoreCase(token, "modulepreload") ? Relationships.ModulePreload
                : AsciiCase.EqualsIgnoreCase(token, "prefetch") ? Relationships.Prefetch
                : AsciiCase.EqualsIgnoreCase(token, "preconnect") ? Relationships.Preconnect
                : AsciiCase.EqualsIgnoreCase(token, "dns-prefetch") ? Relationships.DnsPrefetch
                : AsciiCase.EqualsIgnoreCase(token, "icon") ? Relationships.Icon
                : Relationships.None;
        }
        return relationships;
    }
}
