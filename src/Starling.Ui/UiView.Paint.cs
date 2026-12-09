// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Ui;

public sealed partial class UiView
{
    private static readonly CornerRadii ControlRadii = CornerRadii.Uniform(UiTheme.ControlRadius, UiTheme.ControlRadius, UiTheme.ControlRadius, UiTheme.ControlRadius);
    private static readonly CornerRadii SectionRadii = CornerRadii.Uniform(UiTheme.SectionRadius, UiTheme.SectionRadius, UiTheme.SectionRadius, UiTheme.SectionRadius);
    private static readonly CornerRadii FocusRadii = CornerRadii.Uniform(
        UiTheme.ControlRadius + UiTheme.FocusOutset,
        UiTheme.ControlRadius + UiTheme.FocusOutset,
        UiTheme.ControlRadius + UiTheme.FocusOutset,
        UiTheme.ControlRadius + UiTheme.FocusOutset);

    private static readonly CornerRadii ThumbRadii = CornerRadii.Uniform(
        UiTheme.ScrollbarWidth / 2,
        UiTheme.ScrollbarWidth / 2,
        UiTheme.ScrollbarWidth / 2,
        UiTheme.ScrollbarWidth / 2);

    /// <summary>Lays out if needed and returns a new display list for the whole view.</summary>
    /// <param name="caretShown">Whether the caret blink is in its visible phase. The host owns the blink
    /// clock; the caret is drawn only when this is true and the focused text field has no selection.</param>
    public PaintList BuildDisplayList(bool caretShown)
    {
        EnsureLayout();
        var list = new PaintList();
        list.Add(new FillRect(new Rect(0, 0, _width, _height), UiTheme.Background, FillRectPixelAlignment.SnapToDevicePixels));
        Emit(_root, list, caretShown);

        return list;
    }

    private void Emit(UiNode node, PaintList list, bool caretShown)
    {
        if (BoundsNow(node) is not { } bounds)
        {
            return;
        }

        switch (node.Widget)
        {
            case Widget.Column or Widget.Row:
                EmitChildren(node.Children, list, caretShown);
                break;
            case Widget.Section:
                list.Add(new StrokeRoundedRect(bounds, SectionRadii, UiTheme.Separator, 1));
                DrawLine(node.Primary, _title, bounds.X + UiTheme.SectionPadding, bounds.Y + UiTheme.SectionPadding, UiTheme.Ink, list);
                EmitChildren(node.Children, list, caretShown);
                break;
            case Widget.Scroll:
                EmitScroll((ScrollNode)node, bounds, list, caretShown);
                break;
            case Widget.Text text:
                DrawLine(node.Primary, FontFor(text.Role), bounds.X, bounds.Y, text.Role == TextRole.Caption ? UiTheme.Muted : UiTheme.Ink, list);
                break;
            case Widget.Button button:
                EmitButton(node, button, bounds, list);
                break;
            case Widget.TextField textField:
                EmitField((FieldNode)node, textField, bounds, list, caretShown);
                break;
            case Widget.ListItem item:
                EmitListItem(node, item, bounds, list);
                break;
            case Widget.Error:
                list.Add(new FillRoundedRect(bounds, ControlRadii, UiTheme.ErrorFill));
                DrawLine(node.Primary, _body, bounds.X + UiTheme.ErrorInset, bounds.Y + ((bounds.Height - _body.LineHeight) / 2), UiTheme.ErrorInk, list);
                break;
        }
    }

    private void EmitChildren(UiNode[] children, PaintList list, bool caretShown)
    {
        for (var i = 0; i < children.Length; i++)
        {
            Emit(children[i], list, caretShown);
        }
    }

    private void EmitScroll(ScrollNode node, Rect bounds, PaintList list, bool caretShown)
    {
        list.Add(new PushClip(bounds, CornerRadii.None));
        for (var i = node.FirstVisible; i < node.EndVisible; i++)
        {
            Emit(node.Children[i], list, caretShown);
        }

        list.Add(PopClip.Instance);

        var maxOffset = node.MaxOffset(bounds.Height);
        if (maxOffset > 0 && bounds.Height > 0)
        {
            var thumb = Math.Max(UiTheme.ScrollbarMinThumb, bounds.Height * bounds.Height / node.ContentHeight);
            thumb = Math.Min(thumb, bounds.Height);
            var y = bounds.Y + ((bounds.Height - thumb) * node.Offset / maxOffset);
            var x = bounds.Right - UiTheme.ScrollbarInset - UiTheme.ScrollbarWidth;
            list.Add(new FillRoundedRect(new Rect(x, y, UiTheme.ScrollbarWidth, thumb), ThumbRadii, UiTheme.Scrollbar));
        }
    }

    private void EmitButton(UiNode node, Widget.Button button, Rect bounds, PaintList list)
    {
        var (fill, ink) = button.Role switch
        {
            ButtonRole.Primary => (UiTheme.PrimaryFill, UiTheme.OnColor),
            ButtonRole.Destructive => (UiTheme.DestructiveFill, UiTheme.OnColor),
            ButtonRole.Normal => (UiTheme.NormalFill, UiTheme.Ink),
            _ => throw new UnreachableException(),
        };

        list.Add(new FillRoundedRect(bounds, ControlRadii, fill));
        if (button.Role == ButtonRole.Normal)
        {
            list.Add(new StrokeRoundedRect(bounds, ControlRadii, UiTheme.Border, 1));
        }

        if (node.Primary is { } line)
        {
            var x = bounds.X + Math.Max(UiTheme.ButtonPadding, (bounds.Width - LineAdvance(line, _button)) / 2);
            DrawLine(line, _button, x, bounds.Y + ((bounds.Height - _button.LineHeight) / 2), ink, list);
        }

        EmitFocus(node, bounds, list);
    }

    private void EmitField(FieldNode node, Widget.TextField field, Rect bounds, PaintList list, bool caretShown)
    {
        if (field.Label.Length > 0)
        {
            DrawLine(node.Primary, _caption, bounds.X, bounds.Y, UiTheme.Muted, list);
        }

        var box = FieldBox(node, bounds);
        list.Add(new FillRoundedRect(box, ControlRadii, UiTheme.FieldFill));
        list.Add(new StrokeRoundedRect(box, ControlRadii, UiTheme.Border, 1));

        var content = FieldContent(node, bounds);
        if (_focus is FocusState.Field { Editor: var editor } focused && ReferenceEquals(focused.Node, node))
        {
            EmitEditedText(node, field, editor, content, list, caretShown);
        }
        else
        {
            DrawLine(node.Secondary, _body, content.X, content.Y, node.Value.Length > 0 ? UiTheme.Ink : UiTheme.Muted, list);
        }

        EmitFocus(node, box, list);
    }

    // The focused field draws its whole text shifted by its scroll and clipped to the content rectangle,
    // with the selection behind it and the marked text's underline and the caret over it.
    private void EmitEditedText(FieldNode node, Widget.TextField field, FieldEditor editor, Rect content, PaintList list, bool caretShown)
    {
        var shaped = editor.Shaped(_fieldShaper);
        editor.Settle(shaped, content.Width);
        var state = editor.State;
        var origin = content.X - editor.Scroll;

        list.Add(new PushClip(content, CornerRadii.None));
        if (!state.IsCollapsed)
        {
            var start = shaped.XOf(state.Start);
            list.Add(new FillRect(new Rect(origin + start, content.Y, shaped.XOf(state.End) - start, content.Height), UiTheme.Selection, FillRectPixelAlignment.Preserve));
        }

        if (state.Text.Length > 0)
        {
            list.Add(new DrawText
            {
                Text = state.Text,
                X = origin,
                BaselineY = content.Y + _body.Baseline,
                FontSize = _body.Size,
                Color = UiTheme.Ink,
                Font = _body.Spec,
                Shaped = shaped.Run,
            });
        }
        else
        {
            node.Secondary = Line(node.Secondary, _body, field.Placeholder, content.Width);
            DrawLine(node.Secondary, _body, content.X, content.Y, UiTheme.Muted, list);
        }

        if (editor.Edit is FieldEdit.Composing { Marked: var marked })
        {
            var start = shaped.XOf(marked.Start);
            list.Add(new DrawTextDecoration
            {
                X = origin + start,
                Width = shaped.XOf(marked.End) - start,
                BaselineY = content.Y + _body.Baseline,
                FontSize = _body.Size,
                Color = UiTheme.Ink,
                Lines = TextDecorationLines.Underline,
                Style = TextDecorationStyleKind.Solid,
                Thickness = 1,
                UnderlineOffset = 0,
                Font = _body.Spec,
            });
        }

        if (state.IsCollapsed && caretShown)
        {
            list.Add(new FillRect(new Rect(origin + shaped.XOf(state.Focus), content.Y, UiTheme.CaretWidth, content.Height), UiTheme.Caret, FillRectPixelAlignment.SnapToDevicePixels));
        }

        list.Add(PopClip.Instance);
    }

    private void EmitListItem(UiNode node, Widget.ListItem item, Rect bounds, PaintList list)
    {
        list.Add(new FillRect(new Rect(bounds.X, bounds.Bottom - 1, bounds.Width, 1), UiTheme.Separator, FillRectPixelAlignment.SnapToDevicePixels));

        var x = bounds.X + UiTheme.ListItemInset;
        if (item.Detail is null)
        {
            DrawLine(node.Primary, _body, x, bounds.Y + ((bounds.Height - _body.LineHeight) / 2), UiTheme.Ink, list);
        }
        else
        {
            var top = bounds.Y + ((bounds.Height - _body.LineHeight - UiTheme.DetailGap - _caption.LineHeight) / 2);
            DrawLine(node.Primary, _body, x, top, UiTheme.Ink, list);
            DrawLine(node.Secondary, _caption, x, top + _body.LineHeight + UiTheme.DetailGap, UiTheme.Muted, list);
        }

        EmitFocus(node, bounds, list);
    }

    private void EmitFocus(UiNode node, Rect target, PaintList list)
    {
        if (!IsFocused(node))
        {
            return;
        }

        if (InsideScroll(node))
        {
            // The scrollport clip would cut an outset ring, so the ring is drawn within the target.
            var half = UiTheme.FocusWidth / 2;
            var inner = new Rect(target.X + half, target.Y + half, Math.Max(0, target.Width - UiTheme.FocusWidth), Math.Max(0, target.Height - UiTheme.FocusWidth));
            list.Add(new StrokeRoundedRect(inner, ControlRadii, UiTheme.Focus, UiTheme.FocusWidth));
            return;
        }

        var outset = UiTheme.FocusOutset;
        var ring = new Rect(target.X - outset, target.Y - outset, target.Width + (2 * outset), target.Height + (2 * outset));
        list.Add(new StrokeRoundedRect(ring, FocusRadii, UiTheme.Focus, UiTheme.FocusWidth));
    }

    private static bool InsideScroll(UiNode node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is ScrollNode)
            {
                return true;
            }
        }

        return false;
    }

    private double LineAdvance(TextLine line, UiFont font) =>
        line.Run.Advance + (line.End == LineEnd.Ellipsis ? font.Ellipsis(_measurer).Advance : 0);

    private void DrawLine(TextLine? line, UiFont font, double x, double top, CssColor color, PaintList list)
    {
        if (line is null)
        {
            return;
        }

        var baseline = top + font.Baseline;
        if (line.End == LineEnd.Clipped)
        {
            list.Add(new PushClip(new Rect(x, top, line.Width, font.LineHeight), CornerRadii.None));
        }

        if (line.Text.Length > 0)
        {
            list.Add(new DrawText
            {
                Text = line.Text,
                X = x,
                BaselineY = baseline,
                FontSize = font.Size,
                Color = color,
                Font = font.Spec,
                Shaped = line.Run,
            });
        }

        if (line.End == LineEnd.Ellipsis)
        {
            list.Add(new DrawText
            {
                Text = TextFitter.EllipsisText,
                X = x + line.Run.Advance,
                BaselineY = baseline,
                FontSize = font.Size,
                Color = color,
                Font = font.Spec,
                Shaped = font.Ellipsis(_measurer),
            });
        }

        if (line.End == LineEnd.Clipped)
        {
            list.Add(PopClip.Instance);
        }
    }

    // The deepest focusable component or scroll container at the point. Only nodes placed by the
    // latest layout count, so rows scrolled out of view cannot be hit.
    private UiNode? HitTest(UiNode node, double x, double y)
    {
        if (BoundsNow(node) is not { } bounds || x < bounds.X || y < bounds.Y || x >= bounds.Right || y >= bounds.Bottom)
        {
            return null;
        }

        if (node is ScrollNode scroll)
        {
            for (var i = scroll.EndVisible - 1; i >= scroll.FirstVisible; i--)
            {
                var hit = HitTest(scroll.Children[i], x, y);
                if (hit is not null)
                {
                    return hit;
                }
            }

            return scroll;
        }

        var children = node.Children;
        for (var i = children.Length - 1; i >= 0; i--)
        {
            var hit = HitTest(children[i], x, y);
            if (hit is not null)
            {
                return hit;
            }
        }

        return node.FocusIndex is not null ? node : null;
    }
}
