// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;

namespace Starling.Layout.Tree;

/// <summary>
/// CSS 2.1 §17.2.1 anonymous table objects: the box-tree fix-up that gives
/// every table-internal box its required parent and child types.
/// </summary>
internal static class TableBoxes
{
    /// <summary>The display keyword of <paramref name="box"/>, or null.</summary>
    internal static string? Display(Box.Box box)
        => box.Kind != BoxKind.Text && box.Style?.Get(PropertyId.Display) is CssKeyword k ? k.Name : null;

    internal static bool IsTable(string? display) => display is "table" or "inline-table";

    internal static bool IsRowGroup(string? display)
        => display is "table-row-group" or "table-header-group" or "table-footer-group";

    /// <summary>True for a box that only a table may contain: a row group,
    /// row, cell, caption, column or column group.</summary>
    internal static bool IsTableInternal(string? display)
        => display is not null && display.StartsWith("table-", StringComparison.Ordinal);

    /// <summary>True for a box this fix-up created, which no element owns.</summary>
    internal static bool IsAnonymousTablePart(Box.Box box)
        => box is BlockBox { Element: null } && (IsTable(Display(box)) || IsTableInternal(Display(box)));

    /// <summary>
    /// True when <paramref name="parent"/>'s children depend on table fix-up,
    /// so an incremental splice of them must fall back to a full build.
    /// </summary>
    internal static bool HasTableStructure(Box.Box parent)
    {
        var display = Display(parent);
        if (IsTable(display) || IsRowGroup(display) || display == "table-row")
        {
            return true;
        }

        foreach (var child in parent.Children)
        {
            if (IsAnonymousTablePart(child) || IsTableInternal(Display(child)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Wraps the children of <paramref name="parent"/> so they have the types
    /// its display requires (CSS 2.1 §17.2.1): whitespace between table parts
    /// is dropped, other content of a table or row group goes in an anonymous
    /// row, other content of a row goes in an anonymous cell, and table parts
    /// outside a table go in an anonymous table, and a column group keeps only
    /// its columns. Does not recurse; the caller
    /// visits the new boxes, which wraps their children in turn.
    /// </summary>
    internal static void Fix(Box.Box parent)
    {
        if (parent.Kind is BoxKind.Text or BoxKind.Replaced)
        {
            return;
        }

        var display = Display(parent);
        if (IsTable(display))
        {
            WrapRuns(parent, static d => d is "table-caption" or "table-row" or "table-column" or "table-column-group" || IsRowGroup(d), "table-row");
        }
        else if (IsRowGroup(display))
        {
            WrapRuns(parent, static d => d == "table-row", "table-row");
        }
        else if (display == "table-row")
        {
            WrapRuns(parent, static d => d == "table-cell", "table-cell");
        }
        else if (display == "table-column-group")
        {
            // CSS 2.1 §17.2.1 rule 1.1: a column group holds only columns.
            parent.Children.RemoveAll(static child => Display(child) != "table-column");
        }
        else if (display == "table-column")
        {
            // CSS 2.1 §17.2.1 rule 1.1: a column's children are not rendered.
            parent.Children.Clear();
        }
        else
        {
            WrapMisparented(parent);
        }
    }

    /// <summary>Wraps each run of children that <paramref name="proper"/>
    /// rejects in one anonymous box of <paramref name="wrapperDisplay"/>.</summary>
    private static void WrapRuns(Box.Box parent, Func<string?, bool> proper, string wrapperDisplay)
    {
        // A wrapper takes the place of its first child, so the output
        // never overtakes the unread children.
        var children = parent.Children;
        var written = 0;
        Box.Box? wrapper = null;
        for (var index = 0; index < children.Count; index++)
        {
            var child = children[index];
            if (proper(Display(child)))
            {
                wrapper = null;
                if (written != index)
                {
                    children[written] = child;
                }
                written++;
                continue;
            }

            // CSS 2.2 §17.2.1 removes anonymous whitespace between proper
            // table parts even when the table preserves spaces inside cells.
            if (wrapper is null && IsWhitespace(child))
            {
                var next = index + 1;
                while (next < children.Count && IsWhitespace(children[next]))
                {
                    next++;
                }
                if (next == children.Count || IsTableInternal(Display(children[next])))
                {
                    index = next - 1;
                    continue;
                }
                if (IsCollapsibleWhitespace(child))
                {
                    continue;
                }
            }

            if (wrapper is null)
            {
                wrapper = NewAnonymous(parent, wrapperDisplay);
                children[written++] = wrapper;
            }

            wrapper.AppendChild(child);
        }
        children.RemoveRange(written, children.Count - written);

        // Whitespace that trails the last content of a wrapper is not content.
        if (wrapper is not null)
        {
            while (wrapper.Children.Count > 0 && IsCollapsibleWhitespace(wrapper.Children[^1]))
            {
                wrapper.Children.RemoveAt(wrapper.Children.Count - 1);
            }
        }
    }

    /// <summary>Wraps each run of table-internal children of a box that is not
    /// a table part in an anonymous table. Whitespace inside a run joins it.</summary>
    private static void WrapMisparented(Box.Box parent)
    {
        var children = parent.Children;
        var written = 0;
        var index = 0;
        while (index < children.Count)
        {
            var child = children[index];
            if (!NeedsTable(child))
            {
                if (written != index)
                {
                    children[written] = child;
                }
                written++;
                index++;
                continue;
            }

            var table = NewAnonymous(parent, "table");
            children[written++] = table;
            table.AppendChild(child);
            index++;
            while (index < children.Count)
            {
                // Only whitespace followed by another table part belongs
                // to this wrapper. Leave trailing whitespace in the parent.
                var next = index;
                while (next < children.Count && IsWhitespace(children[next]))
                {
                    next++;
                }
                if (next == children.Count || !NeedsTable(children[next]))
                {
                    break;
                }

                while (index <= next)
                {
                    table.AppendChild(children[index++]);
                }
            }
        }
        children.RemoveRange(written, children.Count - written);

        static bool NeedsTable(Box.Box child) => IsTableInternal(Display(child)) && !IsOutOfFlow(child);
    }

    private static BlockBox NewAnonymous(Box.Box parent, string display)
    {
        var style = parent.Style?.ForAnonymousChild().WithOverrides(
            new Dictionary<PropertyId, CssValue> { [PropertyId.Display] = new CssKeyword(display) });
        return new BlockBox(style, element: null) { Parent = parent };
    }

    private static readonly SearchValues<char> CollapsibleWhiteSpace = SearchValues.Create(" \t\n\r");

    private static bool IsOutOfFlow(Box.Box box) => Block.BlockLayout.IsOutOfFlow(box.Style);

    private static bool IsWhitespace(Box.Box box)
        => box is TextBox text && !text.Text.AsSpan().ContainsAnyExcept(CollapsibleWhiteSpace);

    private static bool IsCollapsibleWhitespace(Box.Box box)
        => IsWhitespace(box) && box.Style?.Get(PropertyId.WhiteSpaceCollapse) is not CssKeyword { Name: "preserve" or "preserve-breaks" or "preserve-spaces" or "break-spaces" };
}
