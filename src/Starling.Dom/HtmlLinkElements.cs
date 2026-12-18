// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Runtime.CompilerServices;

namespace Starling.Dom;

/// <summary>[HTML] §4.6.7.2 link type "stylesheet": the state of a <c>&lt;link&gt;</c> element that decides
/// whether its style sheet is an alternative style sheet.</summary>
public static class HtmlLinkElements
{
    private static readonly ConditionalWeakTable<Element, object> ExplicitlyEnabled = new();
    private static readonly object Marker = new();
    private static readonly SearchValues<char> AsciiWhitespace = SearchValues.Create("\t\n\f\r ");

    // The link's disabled attribute was removed, which sets its "explicitly enabled" flag.
    internal static void MarkExplicitlyEnabled(Element link) => ExplicitlyEnabled.AddOrUpdate(link, Marker);

    /// <summary>True when the sheet of <paramref name="link"/> has its alternate flag set: <c>rel</c> has the
    /// <c>alternate</c> keyword and the link is not explicitly enabled.</summary>
    public static bool IsAlternateStyleSheet(Element link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (ExplicitlyEnabled.TryGetValue(link, out _) || link.GetAttribute("rel") is not { } rel)
        {
            return false;
        }

        // rel is a set of tokens separated by ASCII whitespace.
        foreach (var token in rel.AsSpan().SplitAny(AsciiWhitespace))
        {
            if (rel.AsSpan(token).Equals("alternate", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
