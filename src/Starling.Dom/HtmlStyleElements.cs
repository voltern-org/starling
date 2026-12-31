// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;

namespace Starling.Dom;

/// <summary>[HTML] §4.2.6 the <c>style</c> element: its "update a style block" steps run when the element
/// becomes connected, after each change of its child list or child text, and when the parser pops it. Each
/// run gives the element a new style sheet.</summary>
public static class HtmlStyleElements
{
    private sealed class StyleBlock
    {
        public int Version;
        public string? Title;
        public bool Parsing;
        public Action<Element>? RemoveSheet;
    }

    private static readonly ConditionalWeakTable<Element, StyleBlock> Blocks = new();

    // The CSSOM layer owns the actual sheet. Let a tree mutation detach its
    // owner immediately, even if no script reads the element's sheet again.
    internal static void OnSheetRemoval(Element owner, Action<Element> remove) =>
        Blocks.GetOrCreateValue(owner).RemoveSheet = remove;

    internal static void Disconnected(Element owner)
    {
        if (Blocks.TryGetValue(owner, out var block))
        {
            RemoveSheet(owner, block);
        }
    }

    private static void RemoveSheet(Element owner, StyleBlock block)
    {
        var remove = block.RemoveSheet;
        block.RemoveSheet = null;
        remove?.Invoke(owner);
    }

    // The parser inserts a style element before its text. The update waits until the parser pops the
    // element, so that no step reads a part of the text.
    internal static void BeginParsing(Element style) => Blocks.GetOrCreateValue(style).Parsing = true;

    internal static void FinishParsing(Element style)
    {
        Blocks.GetOrCreateValue(style).Parsing = false;
        Update(style);
        if (style.IsConnected)
        {
            style.OwnerDocument?.NotifyStyleSheetsChanged();
        }
    }

    /// <summary>The steps of "update a style block" that do not need the CSS parser: the new sheet takes the
    /// element's title of this moment, and that title can name the preferred CSS style sheet set.</summary>
    internal static void Update(Element style)
    {
        var block = Blocks.GetOrCreateValue(style);
        if (block.Parsing)
        {
            return;
        }

        RemoveSheet(style, block);
        block.Version++;
        // HTML gives the sheet of an element outside a document tree an empty title.
        block.Title = style.GetAttribute("title") is { Length: > 0 } title && style.GetRootNode(default) is Document ? title : null;
        if (block.Title is not null && style.OwnerDocument is { PreferredStyleSheetSetName.Length: 0 } document && HasCssType(style)
            && document.InlineStyleCheck?.Invoke(style, InlineStyleKind.StyleElement, style.ChildText) != false)
        {
            document.OfferPreferredStyleSheetSet(block.Title);
        }

        if (style.IsConnected && style.OwnerDocument is { } owner)
        {
            if (owner.StyleBlockUpdated is { } update)
            {
                update(style);
            }
            else if (owner.InactiveStyleUpdate?.TryGetTarget(out var notify) == true)
            {
                notify(style);
            }
        }
    }

    /// <summary>"Update a style block" step 3: a <c>type</c> attribute that is not empty and not
    /// <c>text/css</c> gives the element no style sheet.</summary>
    public static bool HasCssType(Element style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return style.GetAttribute("type") is not { Length: > 0 } type || type.Equals("text/css", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsReady(Element style) =>
        HasCssType(style) && (!Blocks.TryGetValue(style, out var block) || !block.Parsing);

    /// <summary>Counts the style block updates of <paramref name="style"/>. A sheet made at an older count is
    /// stale, also when the element's text is the same.</summary>
    public static int BlockVersion(Element style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return Blocks.TryGetValue(style, out var block) ? block.Version : 0;
    }

    /// <summary>The title that <paramref name="style"/> had at its last style block update, or null when it
    /// had none or was outside a document tree. A later change of the <c>title</c> attribute does not show.</summary>
    public static string? BlockTitle(Element style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return Blocks.TryGetValue(style, out var block) ? block.Title : null;
    }
}
