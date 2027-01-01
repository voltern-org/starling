// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Css.Properties;
using Starling.Css.Values;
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
    private readonly InputTextGeometry? _input;

    private TextControlGeometry(Box box, TextControlLayout layout, ScrollStateStore? scroll, double textScrollX)
    {
        Box = box;
        Layout = layout;
        _scroll = scroll;
        ScrollsAsBox = scroll is not null && scroll.TryGet(box.Element!, out _);
        _textScrollX = textScrollX;
        if (box.ScrollsInput)
        {
            var input = InputTextGeometry.For(box, layout);
            _input = input;
            (RunLeft, RunTop) = (input.RunLeft, input.RunTop);
        }
        else
        {
            (RunLeft, RunTop) = layout.RunOrigin(box);
        }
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
                return ForBox(box, scroll, textScrollX);
            }

            for (var i = box.Children.Count - 1; i >= 0; i--)
            {
                pending.Push(box.Children[i]);
            }
        }

        return null;
    }

    internal static TextControlGeometry? ForBox(Box box, ScrollStateStore? scroll, double textScrollX = 0)
        => box.TextControl is { } layout ? new TextControlGeometry(box, layout, scroll, textScrollX) : null;

    // Without a measured scrollport the frame resolver scrolls the run when it paints.
    internal void RevealCaret()
    {
        if (!ScrollsAsBox)
        {
            return;
        }

        var collapsed = Control.SelectionStart == Control.SelectionEnd;
        var focus = Control.SelectionDirection == "backward" ? Control.SelectionStart : Control.SelectionEnd;
        var affinity = collapsed ? HtmlFormControls.SelectionAffinity(Control) : CaretAffinity.Downstream;
        var (x, y) = ScrollToShow(focus, affinity, TextControlLayout.CaretWidth);
        if ((x, y) != Scroll)
        {
            _scroll!.Write(Control, x, y);
        }
    }

    /// <summary>The caret at <paramref name="offset"/> relative to the control's border-box
    /// origin, with the scroll offset applied.</summary>
    public Rect CaretInBorderBox(int offset, CaretAffinity affinity, double width)
    {
        var caret = Lines.CaretRect(offset, affinity);
        var (scrollX, scrollY) = Scroll;
        var local = new Rect(CaretLeft(caret.X, width), caret.Y, width, caret.Height);
        var rect = _input?.ToPhysical(local) ?? local;
        return rect with { X = ContentLeft + RunLeft + rect.X - scrollX, Y = ContentTop + RunTop + rect.Y - scrollY };
    }

    // An input's scroll extent ends at the last glyph. Keep a caret on that boundary
    // inside the editing area without moving an off-screen caret into view.
    public double CaretLeft(double x, double width)
    {
        x = CaretPosition(x);
        if (_input is { } input && ScrollsAsBox)
        {
            var (scrollX, scrollY) = Scroll;
            var edge = input.ToLogical(scrollX + VisibleWidth - RunLeft,
                scrollY + (input.Transform.B < 0 ? 0 : VisibleHeight) - RunTop).X;
            if (x <= edge && x + width > edge)
            {
                return Math.Max(0, edge - width);
            }
        }
        return x;
    }

    // A paragraph boundary follows the base direction even when the last
    // run has the opposite direction.
    private double CaretPosition(double x)
    {
        if (_input is not null && Box.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" })
        {
            var line = Lines.Lines[0];
            var end = line.XOf(line.End);
            return x == end ? 0 : x == 0 ? end : x;
        }
        return x;
    }

    /// <summary>The caret position under the viewport point (<paramref name="x"/>,
    /// <paramref name="y"/>), or null when the control is seen edge-on there.</summary>
    public (int Offset, CaretAffinity Affinity)? PositionAtViewportPoint(double x, double y)
    {
        if (!new BoxGeometry(_scroll, false).ToViewport(Box).TryMapBack(x, y, out var localX, out var localY))
        {
            return null;
        }

        var (scrollX, scrollY) = Scroll;
        localX += scrollX - ContentLeft - RunLeft;
        localY += scrollY - ContentTop - RunTop;
        if (_input is { } input)
        {
            (localX, localY) = input.ToLogical(localX, localY);
        }
        return Lines.PositionAt(localX, localY);
    }

    /// <summary>The scroll offset that brings the caret at <paramref name="offset"/> into the
    /// content box with the least movement. Text that scrolls alone also stops scrolling where
    /// its widest line and the caret end.</summary>
    public (double X, double Y) ScrollToShow(int offset, CaretAffinity affinity, double caretWidth)
    {
        var caret = Lines.CaretRect(offset, affinity);
        var (x, y) = Scroll;
        if (_input is { } input && ScrollsAsBox)
        {
            var rect = input.ToPhysical(new Rect(CaretPosition(caret.X), caret.Y, caretWidth, caret.Height));
            // Reveal works in nonnegative coordinates. In a reversed axis,
            // the leading scroll position can be negative.
            var low = input.Range.Min;
            return Box.VerticalInput
                ? (0, low + TextEditing.Reveal(y - low, RunTop + rect.Y - low, RunTop + rect.Bottom - low, VisibleHeight))
                : (low + TextEditing.Reveal(x - low, RunLeft + rect.X - low, RunLeft + rect.Right - low, VisibleWidth), 0);
        }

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

}
