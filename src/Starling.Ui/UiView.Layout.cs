// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Layout;

namespace Starling.Ui;

public sealed partial class UiView
{
    // Fit heights come from structure alone, never from shaping, so a long scroll list costs one
    // pass over its children here and nothing per child during layout.
    private void Measure(UiNode node)
    {
        var children = node.Children;
        switch (node.Widget)
        {
            case Widget.Column:
                node.FitHeight = StackHeight(children);
                node.Grows = AnyGrows(children);
                break;
            case Widget.Section:
                node.FitHeight = (2 * UiTheme.SectionPadding) + UiTheme.TitleLine
                    + (children.Length > 0 ? UiTheme.Gap + StackHeight(children) : 0);
                node.Grows = AnyGrows(children);
                break;
            case Widget.Row:
                var tallest = 0d;
                for (var i = 0; i < children.Length; i++)
                {
                    tallest = Math.Max(tallest, children[i].FitHeight);
                }

                node.FitHeight = tallest;
                node.Grows = AnyGrows(children);
                break;
            case Widget.Scroll:
                MeasureScroll((ScrollNode)node);
                break;
            case Widget.Text text:
                node.FitHeight = FontFor(text.Role).LineHeight;
                break;
            case Widget.Button:
                node.FitHeight = UiTheme.ButtonHeight;
                break;
            case Widget.TextField textField:
                node.FitHeight = FieldBoxTop(textField) + UiTheme.FieldBoxHeight;
                break;
            case Widget.ListItem item:
                node.FitHeight = item.Detail is null ? UiTheme.ListItemHeight : UiTheme.ListItemDetailHeight;
                break;
            case Widget.Error:
                node.FitHeight = UiTheme.ErrorHeight;
                break;
        }
    }

    private static void MeasureScroll(ScrollNode node)
    {
        var children = node.Children;
        var tops = new double[children.Length];
        var y = 0d;
        for (var i = 0; i < children.Length; i++)
        {
            if (i > 0)
            {
                y += children[i - 1].FitHeight + ScrollGap(children[i - 1], children[i]);
            }

            tops[i] = y;
        }

        node.ChildTops = tops;
        node.ContentHeight = children.Length == 0 ? 0 : y + children[^1].FitHeight;
        node.FitHeight = UiTheme.ScrollNaturalHeight;
        node.Grows = true;
    }

    // List rows sit flush so their separators form one list; anything else keeps the stack gap.
    private static double ScrollGap(UiNode above, UiNode below) =>
        above.Widget is Widget.ListItem && below.Widget is Widget.ListItem ? 0 : UiTheme.Gap;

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

    private static double FieldBoxTop(Widget.TextField field) =>
        field.Label.Length > 0 ? UiTheme.CaptionLine + UiTheme.FieldLabelGap : 0;

    private static Rect FieldBox(UiNode node)
    {
        var bounds = node.Bounds;
        var top = FieldBoxTop((Widget.TextField)node.Widget);

        return new Rect(bounds.X, bounds.Y + top, bounds.Width, UiTheme.FieldBoxHeight);
    }

    private static Rect FieldContent(UiNode node)
    {
        var box = FieldBox(node);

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
        node.Bounds = bounds;
        node.Generation = _generation;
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
                var value = ((FieldNode)node).Value;
                var shown = value.Length > 0 ? value : textField.Placeholder;
                node.Secondary = Line(node.Secondary, _body, shown, FieldContent(node).Width);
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
        node.Offset = Math.Clamp(node.Offset, 0, node.MaxOffset);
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
        if (node.NaturalWidth < 0)
        {
            var label = TextFitter.Fit(_measurer, _button, ((Widget.Button)node.Widget).Label, double.PositiveInfinity);
            node.Primary = label;
            node.NaturalWidth = label.Run.Advance + (2 * UiTheme.ButtonPadding);
        }

        return node.NaturalWidth;
    }

    private TextLine Line(TextLine cached, UiFont font, string text, double width)
    {
        width = Math.Max(0, width);

        return cached.IsSet && cached.Fits(text, width) ? cached : TextFitter.Fit(_measurer, font, text, width);
    }

    private static Rect Inset(Rect rect, double inset) =>
        new(rect.X + inset, rect.Y + inset, Math.Max(0, rect.Width - (2 * inset)), Math.Max(0, rect.Height - (2 * inset)));
}
