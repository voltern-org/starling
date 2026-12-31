// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Engine;
using Starling.Engine.Accessibility;
using LayoutRect = Starling.Layout.Rect;

namespace Starling.Headless.Browse;

/// <summary>An outline row with the element and document-space bounds it came from.</summary>
internal sealed record BuiltRow(OutlineRow Row, Element Element, LayoutRect Bounds);

internal sealed class BuiltOutline
{
    public BuiltOutline(string title, string url, IReadOnlyList<BuiltRow> rows, int? httpStatus)
    {
        Rows = rows;
        Outline = new PageOutline(title, url, [.. rows.Select(static r => r.Row)], httpStatus);
    }

    public IReadOnlyList<BuiltRow> Rows { get; }

    public PageOutline Outline { get; }

    /// <summary>Returns -1 when no row was built from <paramref name="element"/>.</summary>
    public int IndexOf(Element element)
    {
        for (var i = 0; i < Rows.Count; i++)
        {
            if (ReferenceEquals(Rows[i].Element, element))
            {
                return i;
            }
        }

        return -1;
    }
}

internal static class OutlineBuilder
{
    public static BuiltOutline Build(LaidOutPage page)
    {
        var root = AccessibilityTreeBuilder.Build(page.Root, page.Document);
        var rows = new List<BuiltRow>();
        foreach (var child in root.Children)
        {
            Flatten(child, 0, rows);
        }

        var title = root.Name.Length > 0 ? root.Name : page.Title ?? "";
        return new BuiltOutline(title, CurrentUrl(page), rows, page.HttpStatus);
    }

    /// <summary>The document's URL now. It differs from <see cref="LaidOutPage.Url"/> once the page changes its own address, as history.pushState does.</summary>
    internal static string CurrentUrl(LaidOutPage page) =>
        Starling.Js.Hosting.DocumentAddress.For(page.Document)?.CurrentUrl ?? page.Url;

    private static void Flatten(AccessibilityNode node, int depth, List<BuiltRow> rows)
    {
        var childDepth = depth;
        if (node.Element is { } element)
        {
            rows.Add(new BuiltRow(new OutlineRow(depth, node.Role, node.Name, KindOf(node, element)), element, node.Bounds));
            childDepth = depth + 1;
        }

        foreach (var child in node.Children)
        {
            Flatten(child, childDepth, rows);
        }
    }

    private static RowKind KindOf(AccessibilityNode node, Element element) => node.Role switch
    {
        AccessibilityRole.Heading => new RowKind.Heading(Math.Clamp(node.HeadingLevel, 1, 6)),
        AccessibilityRole.Link => RowKind.Link.Instance,
        AccessibilityRole.Button => RowKind.Button.Instance,
        AccessibilityRole.CheckBox or AccessibilityRole.Switch or AccessibilityRole.RadioButton => new RowKind.Toggle(node.Checked),
        // Only real text controls hold a value the driver can set; a <select> or an
        // ARIA textbox on a <div> has no text to replace.
        AccessibilityRole.TextField or AccessibilityRole.ComboBox
            when element.LocalName is "input" or "textarea" => new RowKind.Field(node.Value ?? ""),
        _ => RowKind.Text.Instance,
    };
}
