// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;

namespace Starling.Ui;

/// <summary>
/// One entry of a widget tree written as a flat list, for a caller whose data format cannot nest.
/// </summary>
/// <param name="ParentIndex">The list index of the container that holds this widget, or null for the root.</param>
/// <param name="Widget">The widget. A container has no children here; later entries name it as their parent.</param>
public readonly record struct WidgetNode(int? ParentIndex, Widget Widget);

public static class WidgetTree
{
    /// <summary>
    /// Builds the tree that <paramref name="nodes"/> describes. Children keep their list order.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The list is empty, the first entry has a parent, a later entry has none, an entry's parent is not
    /// an earlier container, or a container already has children.
    /// </exception>
    public static Widget Assemble(IReadOnlyList<WidgetNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (nodes.Count == 0)
        {
            throw new ArgumentException("A widget tree needs a root.", nameof(nodes));
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            Validate(nodes, i);
        }

        // A parent precedes its children, so walking backwards finishes every child before its parent.
        var children = new List<Widget>?[nodes.Count];
        for (var i = nodes.Count - 1; i > 0; i--)
        {
            var parent = nodes[i].ParentIndex!.Value;
            (children[parent] ??= []).Add(Finish(nodes[i].Widget, children[i]));
        }

        return Finish(nodes[0].Widget, children[0]);
    }

    private static void Validate(IReadOnlyList<WidgetNode> nodes, int index)
    {
        var (parentIndex, widget) = nodes[index];
        ArgumentNullException.ThrowIfNull(widget, nameof(nodes));
        if (ChildrenOf(widget) is { IsEmpty: false })
        {
            throw new ArgumentException($"Widget {index} is a container that already has children.", nameof(nodes));
        }

        if (index == 0)
        {
            if (parentIndex is not null)
            {
                throw new ArgumentException("The first widget is the root, so it has no parent.", nameof(nodes));
            }

            return;
        }

        if (parentIndex is not { } parent)
        {
            throw new ArgumentException($"Widget {index} has no parent; only the first widget is the root.", nameof(nodes));
        }

        if (parent < 0 || parent >= index)
        {
            throw new ArgumentException($"Widget {index} names parent {parent}, which is not an earlier widget.", nameof(nodes));
        }

        if (ChildrenOf(nodes[parent].Widget) is null)
        {
            throw new ArgumentException($"Widget {index} names parent {parent}, which is not a container.", nameof(nodes));
        }
    }

    private static ImmutableArray<Widget>? ChildrenOf(Widget widget) => widget switch
    {
        Widget.Column column => column.Children,
        Widget.Row row => row.Children,
        Widget.Section section => section.Children,
        Widget.Scroll scroll => scroll.Children,
        _ => null,
    };

    // Children were collected last to first.
    private static Widget Finish(Widget widget, List<Widget>? reversedChildren)
    {
        if (reversedChildren is null)
        {
            return widget;
        }

        reversedChildren.Reverse();
        ImmutableArray<Widget> children = [.. reversedChildren];

        return widget switch
        {
            Widget.Column => new Widget.Column(children),
            Widget.Row => new Widget.Row(children),
            Widget.Section section => new Widget.Section(section.Title, children),
            Widget.Scroll => new Widget.Scroll(children),
            _ => throw new ArgumentException("Only a container holds children.", nameof(widget)),
        };
    }
}
