// SPDX-License-Identifier: Apache-2.0
using Starling.Layout;

namespace Starling.Ui;

/// <summary>
/// The layout record of one widget. Fit height and growth depend only on structure, so the tree
/// computes them once when it is built; bounds and text are filled by each layout pass.
/// </summary>
internal class UiNode
{
    public UiNode(Widget widget, UiNode? parent, int indexInParent, int? focusIndex)
    {
        Widget = widget;
        Parent = parent;
        IndexInParent = indexInParent;
        FocusIndex = focusIndex;
    }

    public Widget Widget { get; }

    public UiNode? Parent { get; }

    public int IndexInParent { get; }

    public UiNode[] Children { get; set; } = [];

    /// <summary>The height the widget takes where it does not fill.</summary>
    public double FitHeight { get; set; }

    /// <summary>Whether the widget takes a share of a column's leftover height.</summary>
    public bool Grows { get; set; }

    public Rect Bounds { get; set; }

    /// <summary>The layout pass that last placed this node; an older value means it is not on screen.</summary>
    public int Generation { get; set; } = -1;

    /// <summary>The node's place in focus order, or null when it cannot take focus.</summary>
    public int? FocusIndex { get; }

    /// <summary>A button's width when its label is not cut, or -1 before it is measured.</summary>
    public double NaturalWidth { get; set; } = -1;

    public TextLine Primary { get; set; }

    public TextLine Secondary { get; set; }
}

/// <summary>A scroll container: one vertical offset over children at fixed offsets.</summary>
internal sealed class ScrollNode : UiNode
{
    public ScrollNode(Widget.Scroll widget, UiNode? parent, int indexInParent, string path)
        : base(widget, parent, indexInParent, focusIndex: null)
    {
        Path = path;
    }

    /// <summary>The child indexes from the root to this container, joined by '/'.</summary>
    public string Path { get; }

    /// <summary>Each child's top edge, measured from the top of the content.</summary>
    public double[] ChildTops { get; set; } = [];

    public double ContentHeight { get; set; }

    public double Offset { get; set; }

    public double MaxOffset => Math.Max(0, ContentHeight - Bounds.Height);

    /// <summary>The first child laid out in the last pass.</summary>
    public int FirstVisible { get; set; }

    /// <summary>One past the last child laid out in the last pass.</summary>
    public int EndVisible { get; set; }
}

/// <summary>A text field and the value it shows when it does not have focus.</summary>
internal sealed class FieldNode : UiNode
{
    public FieldNode(Widget.TextField widget, UiNode? parent, int indexInParent, int focusIndex)
        : base(widget, parent, indexInParent, focusIndex)
    {
        Value = FieldValue.SingleLine(widget.Value);
    }

    public FieldKey FieldKey => ((Widget.TextField)Widget).FieldKey;

    /// <summary>The tree's value on one line, or the text edited in the field since that tree arrived.</summary>
    public string Value { get; set; }
}
