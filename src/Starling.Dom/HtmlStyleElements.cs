// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Dom;

/// <summary>[HTML] §4.2.6 the <c>style</c> element: its "update a style block" steps run after each change of
/// the element's child list, and give the element a new style sheet.</summary>
public static class HtmlStyleElements
{
    private static readonly ConditionalWeakTable<Element, StrongBox<int>> ChildListChanges = new();

    internal static void ChildrenChanged(Element style) => ChildListChanges.GetOrCreateValue(style).Value++;

    /// <summary>Counts the changes of the child list of <paramref name="style"/>. A sheet made at an older
    /// count is stale, also when the element's text is the same.</summary>
    public static int ChildListVersion(Element style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return ChildListChanges.TryGetValue(style, out var changes) ? changes.Value : 0;
    }
}
