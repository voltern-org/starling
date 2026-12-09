// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Layout;

namespace Starling.Ui;

public sealed partial class UiView
{
    private static Rect FieldBox(FieldNode node, Rect bounds) =>
        new(bounds.X, bounds.Y + FieldNode.BoxTop(node.Field), bounds.Width, UiTheme.FieldBoxHeight);

    private static Rect FieldContent(FieldNode node, Rect bounds)
    {
        var box = FieldBox(node, bounds);

        return new Rect(
            box.X + UiTheme.FieldInset,
            box.Y + ((UiTheme.FieldBoxHeight - UiTheme.BodyLine) / 2),
            Math.Max(0, box.Width - (2 * UiTheme.FieldInset)),
            UiTheme.BodyLine);
    }

    private UiFont FontFor(TextRole role) => role switch
    {
        TextRole.Body => _body,
        TextRole.Title => _title,
        TextRole.Caption => _caption,
        _ => throw new UnreachableException(),
    };

    // The node's rectangle when the latest layout pass placed it, or null when it is not on screen.
    private Rect? BoundsNow(UiNode node) =>
        node.Placed is { } placed && placed.Generation == _generation ? placed.Bounds : null;

    private void EnsureLayout()
    {
        if (!_layoutDirty)
        {
            return;
        }

        _generation++;
        var padding = UiTheme.ViewPadding;
        Place(_root, new Rect(padding, padding, Math.Max(0, _width - (2 * padding)), Math.Max(0, _height - (2 * padding))));
        _layoutDirty = false;
    }

    private void Place(UiNode node, Rect bounds)
    {
        node.Placed = new Placement(bounds, _generation);
        switch (node.Widget)
        {
            case Widget.Column:
                StackVertically(node.Children, bounds);
                break;
            case Widget.Section section:
                var inner = Inset(bounds, UiTheme.SectionPadding);
                node.Primary = Line(node.Primary, _title, section.Title, inner.Width);
                var bodyTop = UiTheme.TitleLine + UiTheme.Gap;
                StackVertically(node.Children, new Rect(inner.X, inner.Y + bodyTop, inner.Width, Math.Max(0, inner.Height - bodyTop)));
                break;
            case Widget.Row:
                StackHorizontally(node.Children, bounds);
                break;
            case Widget.Scroll:
                PlaceScroll((ScrollNode)node, bounds);
                break;
            case Widget.Text text:
                node.Primary = Line(node.Primary, FontFor(text.Role), text.Value, bounds.Width);
                break;
            case Widget.Button button:
                node.Primary = Line(node.Primary, _button, button.Label, bounds.Width - (2 * UiTheme.ButtonPadding));
                break;
            case Widget.TextField textField:
                node.Primary = Line(node.Primary, _caption, textField.Label, bounds.Width);
                var fieldNode = (FieldNode)node;
                var shown = fieldNode.Value.Length > 0 ? fieldNode.Value : textField.Placeholder;
                node.Secondary = Line(node.Secondary, _body, shown, FieldContent(fieldNode, bounds).Width);
                break;
            case Widget.ListItem item:
                var textWidth = bounds.Width - (2 * UiTheme.ListItemInset);
                node.Primary = Line(node.Primary, _body, item.Title, textWidth);
                if (item.Detail is not null)
                {
                    node.Secondary = Line(node.Secondary, _caption, item.Detail, textWidth);
                }

                break;
            case Widget.Error error:
                node.Primary = Line(node.Primary, _body, error.Message, bounds.Width - (2 * UiTheme.ErrorInset));
                break;
        }
    }

    /// <summary>
    /// Column rule: children that grow (scroll containers, and containers holding one) share the height
    /// left after the others take their fit height. Buttons fit their label and align to the start;
    /// everything else stretches across.
    /// </summary>
    private void StackVertically(UiNode[] children, Rect bounds)
    {
        if (children.Length == 0)
        {
            return;
        }

        var fixedHeight = UiTheme.Gap * (children.Length - 1);
        var growing = 0;
        for (var i = 0; i < children.Length; i++)
        {
            if (children[i].Grows)
            {
                growing++;
            }
            else
            {
                fixedHeight += children[i].FitHeight;
            }
        }

        var share = growing > 0 ? Math.Max(0, bounds.Height - fixedHeight) / growing : 0;
        var y = bounds.Y;
        for (var i = 0; i < children.Length; i++)
        {
            var child = children[i];
            var height = child.Grows ? share : child.FitHeight;
            Place(child, new Rect(bounds.X, y, CrossWidth(child, bounds.Width), height));
            y += height + UiTheme.Gap;
        }
    }

    /// <summary>
    /// Row rule: buttons fit their label; every other child takes an equal share of the remaining
    /// width. Children are centered vertically; growing children take the row's full height.
    /// </summary>
    private void StackHorizontally(UiNode[] children, Rect bounds)
    {
        if (children.Length == 0)
        {
            return;
        }

        var fixedWidth = UiTheme.Gap * (children.Length - 1);
        var filling = 0;
        for (var i = 0; i < children.Length; i++)
        {
            if (children[i].Widget is Widget.Button)
            {
                fixedWidth += Math.Min(ButtonFitWidth(children[i]), bounds.Width);
            }
            else
            {
                filling++;
            }
        }

        var share = filling > 0 ? Math.Max(0, bounds.Width - fixedWidth) / filling : 0;
        var x = bounds.X;
        for (var i = 0; i < children.Length; i++)
        {
            var child = children[i];
            var width = child.Widget is Widget.Button ? Math.Min(ButtonFitWidth(child), bounds.Width) : share;
            var height = child.Grows ? bounds.Height : Math.Min(child.FitHeight, bounds.Height);
            Place(child, new Rect(x, bounds.Y + ((bounds.Height - height) / 2), width, height));
            x += width + UiTheme.Gap;
        }
    }

    /// <summary>
    /// Scroll rule: children stack at their fit height (growth is ignored inside a scroll container),
    /// and only those that intersect the scrollport are placed and shaped.
    /// </summary>
    private void PlaceScroll(ScrollNode node, Rect bounds)
    {
        node.Offset = Math.Clamp(node.Offset, 0, node.MaxOffset(bounds.Height));
        var children = node.Children;
        var tops = node.ChildTops;
        var top = node.Offset;
        var bottom = top + bounds.Height;

        var first = FirstEndingAfter(children, tops, top);
        var end = first;
        while (end < children.Length && tops[end] < bottom)
        {
            var child = children[end];
            Place(child, new Rect(bounds.X, bounds.Y + tops[end] - top, CrossWidth(child, bounds.Width), child.FitHeight));
            end++;
        }

        node.FirstVisible = first;
        node.EndVisible = end;
    }

    // Children's bottom edges never decrease, so a binary search finds the first one below the top.
    private static int FirstEndingAfter(UiNode[] children, double[] tops, double y)
    {
        var low = 0;
        var high = children.Length;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (tops[mid] + children[mid].FitHeight > y)
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }

        return low;
    }

    private double CrossWidth(UiNode child, double available) =>
        child.Widget is Widget.Button ? Math.Min(ButtonFitWidth(child), available) : available;

    // Measuring keeps the uncut line, so placing the button reuses it instead of shaping again.
    private double ButtonFitWidth(UiNode node)
    {
        if (node.NaturalWidth is { } measured)
        {
            return measured;
        }

        var label = TextFitter.Fit(_measurer, _button, ((Widget.Button)node.Widget).Label, double.PositiveInfinity);
        var width = label.Run.Advance + (2 * UiTheme.ButtonPadding);
        node.Primary = label;
        node.NaturalWidth = width;

        return width;
    }

    private TextLine Line(TextLine? cached, UiFont font, string text, double width)
    {
        width = Math.Max(0, width);

        return cached is not null && cached.Fits(text, width) ? cached : TextFitter.Fit(_measurer, font, text, width);
    }

    private static Rect Inset(Rect rect, double inset) =>
        new(rect.X + inset, rect.Y + inset, Math.Max(0, rect.Width - (2 * inset)), Math.Max(0, rect.Height - (2 * inset)));
}
