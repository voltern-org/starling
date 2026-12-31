// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Dom;
using Starling.Dom.Editing;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Scroll;

namespace Starling.Engine;

/// <summary>A laid-out text control and its scroll offset: maps its <see cref="TextControlLines"/>
/// between value offsets, the control's border box and the viewport. Paint, pointer input,
/// caret movement and caret scrolling all read the control through this.</summary>
/// <remarks>With a measured scrollport, the control scrolls as a box. Otherwise the session
/// keeps the horizontal offset of the text.</remarks>
internal sealed class TextControlGeometry
{
    private readonly ScrollStateStore? _scroll;
    private readonly double _textScrollX;

    private TextControlGeometry(Box box, TextControlLayout layout, ScrollStateStore? scroll, double textScrollX)
    {
        Box = box;
        Layout = layout;
        _scroll = scroll;
        ScrollsAsBox = scroll is not null && scroll.TryGet(box.Element!, out _);
        _textScrollX = textScrollX;
        (RunLeft, RunTop) = RunOrigin(box, layout.Text);
    }

    public Box Box { get; }

    public TextControlLayout Layout { get; }

    public TextControlLines Lines => Layout.Lines;

    public Element Control => Box.Element!;

    /// <summary>True when the control is a scroll container; otherwise only its text scrolls.</summary>
    public bool ScrollsAsBox { get; }

    /// <summary>The control's scroll offset.</summary>
    public (double X, double Y) Scroll => ScrollsAsBox ? _scroll!.GetOffset(Control) : (_textScrollX, 0);

    /// <summary>The height of the content box, the part of the lines a page of scrolling shows.</summary>
    public double VisibleHeight => Math.Max(0, Box.Frame.Height - Box.Border.Vertical - Box.Padding.Vertical);

    /// <summary>The origin of the coordinates of <see cref="Lines"/>, the content box of the box that
    /// holds the value run, relative to the control's content box.</summary>
    public double RunLeft { get; }

    /// <inheritdoc cref="RunLeft"/>
    public double RunTop { get; }

    private double VisibleWidth => Math.Max(0, Box.Frame.Width - Box.Border.Horizontal - Box.Padding.Horizontal);

    /// <summary>The laid-out text control box of <paramref name="control"/> in the tree under
    /// <paramref name="root"/>, or null when it has none. <paramref name="textScrollX"/> is how far
    /// the text of a control that does not scroll as a box is scrolled.</summary>
    public static TextControlGeometry? Find(Box root, Element control, ScrollStateStore? scroll, double textScrollX = 0)
    {
        var pending = new Stack<Box>();
        pending.Push(root);
        while (pending.TryPop(out var box))
        {
            if (ReferenceEquals(box.Element, control))
            {
                return box.TextControl is { } layout ? new TextControlGeometry(box, layout, scroll, textScrollX) : null;
            }

            for (var i = box.Children.Count - 1; i >= 0; i--)
            {
                pending.Push(box.Children[i]);
            }
        }

        return null;
    }

    /// <summary>The caret at <paramref name="offset"/> relative to the control's border-box
    /// origin, with the scroll offset applied.</summary>
    public Rect CaretInBorderBox(int offset, CaretAffinity affinity, double width)
    {
        var caret = Lines.CaretRect(offset, affinity);
        var (scrollX, scrollY) = Scroll;
        return new Rect(ContentLeft + RunLeft + CaretLeft(caret.X, width) - scrollX, ContentTop + RunTop + caret.Y - scrollY, width, caret.Height);
    }

    // An input's scroll extent ends at the last glyph. Keep a caret on that boundary
    // inside the editing area without moving an off-screen caret into view.
    public double CaretLeft(double x, double width)
    {
        if (Box.ScrollsInput && ScrollsAsBox)
        {
            var edge = Scroll.X + VisibleWidth - RunLeft;
            if (x <= edge && x + width > edge)
            {
                return Math.Max(0, edge - width);
            }
        }
        return x;
    }

    /// <summary>The caret position under the viewport point (<paramref name="x"/>,
    /// <paramref name="y"/>), or null when the control is seen edge-on there.</summary>
    public (int Offset, CaretAffinity Affinity)? PositionAtViewportPoint(double x, double y)
    {
        if (!new BoxGeometry(_scroll).ToViewport(Box).TryMapBack(x, y, out var localX, out var localY))
        {
            return null;
        }

        var (scrollX, scrollY) = Scroll;
        return Lines.PositionAt(localX - ContentLeft - RunLeft + scrollX, localY - ContentTop - RunTop + scrollY);
    }

    /// <summary>The scroll offset that brings the caret at <paramref name="offset"/> into the
    /// content box with the least movement. Text that scrolls alone also stops scrolling where
    /// its widest line and the caret end.</summary>
    public (double X, double Y) ScrollToShow(int offset, CaretAffinity affinity, double caretWidth)
    {
        var caret = Lines.CaretRect(offset, affinity);
        var (x, y) = Scroll;
        y = TextEditing.Reveal(y, RunTop + caret.Y, RunTop + caret.Bottom, VisibleHeight);
        x = TextEditing.Reveal(x, RunLeft + caret.X, RunLeft + caret.X + caretWidth, VisibleWidth);
        if (!ScrollsAsBox)
        {
            x = Math.Min(x, Math.Max(0, RunLeft + TextRight() + caretWidth - VisibleWidth));
        }

        return (x, y);
    }

    private double TextRight()
    {
        var right = 0d;
        foreach (var line in Lines.Lines)
        {
            right = Math.Max(right, line.XOf(line.End));
        }

        return right;
    }

    private double ContentLeft => Box.Border.Left + Box.Padding.Left;

    private double ContentTop => Box.Border.Top + Box.Padding.Top;

    // A blockified control wraps its run in anonymous blocks.
    private static (double Left, double Top) RunOrigin(Box control, TextBox run)
    {
        var left = 0d;
        var top = 0d;
        for (var box = run.Parent; box is not null && !ReferenceEquals(box, control); box = box.Parent)
        {
            left += box.Frame.X + box.Border.Left + box.Padding.Left;
            top += box.Frame.Y + box.Border.Top + box.Padding.Top;
        }

        return (left, top);
    }
}
