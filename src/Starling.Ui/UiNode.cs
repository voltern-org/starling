// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Layout;

namespace Starling.Ui;

/// <summary>Where a layout pass put a node.</summary>
internal readonly record struct Placement(Rect Bounds, int Generation);

/// <summary>
/// The layout record of one widget. Its structure is complete when the constructor returns: children,
/// fit height, growth and focus order. Each layout pass then records where it placed the node and the
/// text it fitted.
/// </summary>
internal class UiNode
{
    // buildChildren runs inside this constructor, so it may store the node it receives as a parent and
    // must read nothing else from it.
    public UiNode(Widget widget, UiNode? parent, int indexInParent, int? focusIndex, Func<UiNode, UiNode[]> buildChildren)
    {
        Widget = widget;
        Parent = parent;
        IndexInParent = indexInParent;
        FocusIndex = focusIndex;
        Children = buildChildren(this);
        (FitHeight, Grows) = Measure(widget, Children);
    }

    public Widget Widget { get; }

    public UiNode? Parent { get; }

    public int IndexInParent { get; }

    /// <summary>The node's place in focus order, or null when it cannot take focus.</summary>
    public int? FocusIndex { get; }

    public UiNode[] Children { get; }

    /// <summary>The height the widget takes where it does not fill.</summary>
    public double FitHeight { get; }

    /// <summary>Whether the widget takes a share of a column's leftover height.</summary>
    public bool Grows { get; }

    /// <summary>Where the last layout pass that reached this node put it, or null when none has. A pass
    /// skips nodes that are scrolled out of view, so an older generation means the node is not on screen.</summary>
    public Placement? Placed { get; set; }

    /// <summary>A button's width when its label is not cut, or null before it is measured.</summary>
    public double? NaturalWidth { get; set; }

    /// <summary>The widget's first line of text as last fitted, or null before a pass fits it.</summary>
    public TextLine? Primary { get; set; }

    /// <summary>The widget's second line of text as last fitted, or null when it has none or no pass has
    /// fitted it.</summary>
    public TextLine? Secondary { get; set; }

    public static UiNode[] NoChildren(UiNode node) => [];

    // Fit heights come from structure alone, never from shaping, so a long scroll list costs one
    // pass over its children here and nothing per child during layout.
    private static (double FitHeight, bool Grows) Measure(Widget widget, UiNode[] children) => widget switch
    {
        Widget.Column => (StackHeight(children), AnyGrows(children)),
        Widget.Section => (
            (2 * UiTheme.SectionPadding) + UiTheme.TitleLine + (children.Length > 0 ? UiTheme.Gap + StackHeight(children) : 0),
            AnyGrows(children)),
        Widget.Row => (Tallest(children), AnyGrows(children)),
        Widget.Scroll => (UiTheme.ScrollNaturalHeight, true),
        Widget.Text text => (UiTheme.LineHeight(text.Role), false),
        Widget.Button => (UiTheme.ButtonHeight, false),
        Widget.TextField textField => (FieldNode.BoxTop(textField) + UiTheme.FieldBoxHeight, false),
        Widget.ListItem item => (item.Detail is null ? UiTheme.ListItemHeight : UiTheme.ListItemDetailHeight, false),
        Widget.Error => (UiTheme.ErrorHeight, false),
        _ => throw new UnreachableException(),
    };

    private static double StackHeight(UiNode[] children)
    {
        if (children.Length == 0)
        {
            return 0;
        }

        var height = UiTheme.Gap * (children.Length - 1);
        for (var i = 0; i < children.Length; i++)
        {
            height += children[i].FitHeight;
        }

        return height;
    }

    private static double Tallest(UiNode[] children)
    {
        var tallest = 0d;
        for (var i = 0; i < children.Length; i++)
        {
            tallest = Math.Max(tallest, children[i].FitHeight);
        }

        return tallest;
    }

    private static bool AnyGrows(UiNode[] children)
    {
        for (var i = 0; i < children.Length; i++)
        {
            if (children[i].Grows)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>A scroll container: one vertical offset over children at fixed offsets.</summary>
internal sealed class ScrollNode : UiNode
{
    public ScrollNode(Widget.Scroll widget, UiNode? parent, int indexInParent, string path, double offset, Func<UiNode, UiNode[]> buildChildren)
        : base(widget, parent, indexInParent, focusIndex: null, buildChildren)
    {
        Path = path;
        Offset = offset;

        var children = Children;
        var tops = new double[children.Length];
        var y = 0d;
        for (var i = 0; i < children.Length; i++)
        {
            if (i > 0)
            {
                y += children[i - 1].FitHeight + Gap(children[i - 1], children[i]);
            }

            tops[i] = y;
        }

        ChildTops = tops;
        ContentHeight = children.Length == 0 ? 0 : y + children[^1].FitHeight;
    }

    /// <summary>The child indexes from the root to this container, joined by '/'.</summary>
    public string Path { get; }

    /// <summary>Each child's top edge, measured from the top of the content.</summary>
    public double[] ChildTops { get; }

    public double ContentHeight { get; }

    public double Offset { get; set; }

    /// <summary>The first child laid out in the last pass.</summary>
    public int FirstVisible { get; set; }

    /// <summary>One past the last child laid out in the last pass.</summary>
    public int EndVisible { get; set; }

    /// <summary>The largest offset in a scrollport <paramref name="viewportHeight"/> px high.</summary>
    public double MaxOffset(double viewportHeight) => Math.Max(0, ContentHeight - viewportHeight);

    // List rows sit flush so their separators form one list; anything else keeps the stack gap.
    private static double Gap(UiNode above, UiNode below) =>
        above.Widget is Widget.ListItem && below.Widget is Widget.ListItem ? 0 : UiTheme.Gap;
}

/// <summary>A text field and the value it shows when it does not have focus.</summary>
internal sealed class FieldNode : UiNode
{
    public FieldNode(Widget.TextField widget, UiNode? parent, int indexInParent, int focusIndex)
        : base(widget, parent, indexInParent, focusIndex, NoChildren)
    {
        Field = widget;
        Value = FieldValue.SingleLine(widget.Value);
    }

    public Widget.TextField Field { get; }

    public FieldKey FieldKey => Field.FieldKey;

    /// <summary>The tree's value on one line, or the text edited in the field since that tree arrived.</summary>
    public string Value { get; set; }

    /// <summary>The distance from the top of a field to its box: the label's line when it has a label.</summary>
    public static double BoxTop(Widget.TextField field) =>
        field.Label.Length > 0 ? UiTheme.CaptionLine + UiTheme.FieldLabelGap : 0;
}
