// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Dom.Editing;
using Starling.Layout.Box;
using Starling.Layout.Scroll;
using Starling.Paint.DisplayList;
using PaintRect = Starling.Layout.Rect;

namespace Starling.Engine;

/// <summary>Resolves the document selection, the active composition and the caret to the boxes
/// and fragment extents the painter marks.</summary>
internal sealed class EditingPaintResolver
{
    private const double CaretWidth = TextControlLayout.CaretWidth;

    // [Spec] CSS Pseudo 4 §3.6 leaves the default highlight colors to the user agent.
    private static readonly SelectionStyle DefaultSelection = new(new CssColor(30, 144, 255, 102), null, null);

    // The default highlight while the page does not have focus: grey, as in Chrome and Firefox.
    private static readonly SelectionStyle InactiveSelection = new(new CssColor(200, 200, 200, 153), null, null);

    private readonly StyleEngine _style;
    private readonly SelectionStyle _default;
    private readonly Dictionary<Element, SelectionStyle> _styles = new(ReferenceEqualityComparer.Instance);

    private EditingPaintResolver(StyleEngine style, SelectionStyle defaultStyle)
    {
        _style = style;
        _default = defaultStyle;
    }

    /// <summary>The marks to paint, or null when there is no selection, composition or visible caret.
    /// <paramref name="controlScrollX"/> is how far the text of the focused text control was scrolled in
    /// the last frame, when the control does not scroll as a box.
    /// <paramref name="boxes"/>, when given, finds the boxes of the selected nodes without a walk over the tree.</summary>
    public static EditingPaint? Resolve(BlockBox root, Document document, StyleEngine style, ScrollStateStore scroll, bool caretVisible,
        double controlScrollX, CaretGeometry.BoxLookup? boxes = null)
    {
        var resolver = new EditingPaintResolver(style, HtmlFocus.HasFocus(document) ? DefaultSelection : InactiveSelection);
        var text = new Dictionary<TextBox, IReadOnlyList<TextMark>>(ReferenceEqualityComparer.Instance);
        var replaced = new Dictionary<Box, SelectionStyle>(ReferenceEqualityComparer.Instance);
        CaretPaint? caret = null;
        ControlTextScroll? textScroll = null;

        var selection = document.Selection;
        var range = selection.RangeCount == 0 ? null : selection.GetRangeAt(0);
        var composition = document.Editor.CompositionRange;
        var host = range is { Collapsed: true } && caretVisible && composition is null ? EditingHost.ForInput(document) : null;
        if ((range is { Collapsed: false } || host is not null || composition is not null))
        {
            var geometry = boxes is null ? new CaretGeometry(root) : new CaretGeometry(root, boxes);
            if (range is { Collapsed: false })
            {
                resolver.MarkSelectedNodes(geometry, boxes, range, text, replaced);
                if (boxes is null)
                {
                    resolver.MarkReplaced(root, range, replaced);
                }
            }

            if (composition is not null)
            {
                MarkComposition(geometry, composition, text);
            }

            if (host is not null && selection.FocusNode is { } focus
                && geometry.Locate(new DomPoint(focus, selection.FocusOffset), document.Editor.FocusAffinity) is { } located)
            {
                var rect = located.Rect;
                caret = new CaretPaint(located.Owner,
                    new PaintRect(rect.X - located.OwnerX, rect.Y - located.OwnerY, CaretWidth, rect.Height),
                    CaretColor(located.Owner.Style));
            }
        }

        if (document.FocusedElement is { } focused && HtmlFormControls.IsTextControl(focused))
        {
            if (TextControlGeometry.Find(root, focused, scroll, controlScrollX) is { } control)
            {
                resolver.MarkTextControl(control, caretVisible, text, ref caret, ref textScroll);
            }
        }

        return text.Count == 0 && replaced.Count == 0 && caret is null && textScroll is null
            ? null
            : new EditingPaint { Text = text, Replaced = replaced, Caret = caret, ControlScroll = textScroll };
    }

    /// <summary>The selection and caret of a focused text control, drawn on the lines layout gave its
    /// value. A control that does not scroll as a box scrolls its text to keep the selection's focus
    /// inside its content box, as in Chrome and Firefox.</summary>
    private void MarkTextControl(TextControlGeometry control, bool caretVisible, Dictionary<TextBox, IReadOnlyList<TextMark>> marks,
        ref CaretPaint? caret, ref ControlTextScroll? textScroll)
    {
        var element = control.Control;
        var layout = control.Layout;
        var lines = control.Lines;
        var run = layout.Text;
        var length = HtmlFormControls.EditText(element).Length;
        var start = Math.Clamp(element.SelectionStart, 0, length);
        var end = Math.Clamp(element.SelectionEnd, start, length);
        if (start < end && !layout.ShowsPlaceholder)
        {
            var selected = new List<TextMark>();
            var style = StyleFor(element);
            for (var i = 0; i < run.Fragments.Count; i++)
            {
                var (fragmentStart, fragmentEnd) = layout.FragmentRange(i);
                var from = Math.Max(start, fragmentStart);
                var to = Math.Min(end, fragmentEnd);
                if (from >= to)
                {
                    continue;
                }

                var fragment = run.Fragments[i];
                var line = lines.Lines[lines.LineIndexAt(fragment.Y)];
                var right = to == fragmentEnd ? fragment.Width : line.XOf(to) - fragment.X;
                selected.Add(new TextMark.Selected(i, line.XOf(from) - fragment.X, right, style));
            }

            if (selected.Count > 0)
            {
                marks[run] = selected;
            }
        }
        else if (start == end && caretVisible)
        {
            var rect = lines.CaretRect(start, HtmlFormControls.SelectionAffinity(element));
            caret = new CaretPaint(run, new PaintRect(control.CaretLeft(rect.X, CaretWidth) - run.Frame.X, rect.Y - run.Frame.Y, CaretWidth, rect.Height),
                CaretColor(control.Box.Style));
        }

        if (!control.ScrollsAsBox)
        {
            var backward = string.Equals(element.SelectionDirection, "backward", StringComparison.Ordinal);
            var focus = backward ? start : end;
            var affinity = start == end ? HtmlFormControls.SelectionAffinity(element) : CaretAffinity.Downstream;
            textScroll = new ControlTextScroll(run, control.ScrollToShow(focus, affinity, CaretWidth).X);
        }
    }

    /// <summary>[Spec] CSS UI 4 §6.2: <c>caret-color: auto</c> is <c>currentcolor</c>.</summary>
    private static CssColor CaretColor(ComputedStyle? style)
        => style?.Get(PropertyId.CaretColor) as CssColor ?? style?.GetColor(PropertyId.Color) ?? CssColor.Black;

    private static void MarkComposition(CaretGeometry geometry, StaticRange composition, Dictionary<TextBox, IReadOnlyList<TextMark>> marks)
    {
        // An editing host composes inside one text node.
        if (composition.StartContainer is not Text composed)
        {
            return;
        }

        foreach (var placed in geometry.FragmentsOf(composed))
        {

            var end = ReferenceEquals(composition.EndContainer, placed.Text) ? composition.EndOffset : placed.Text.Length;
            if (Extent(placed, composition.StartOffset, end) is { } extent)
            {
                Add(marks, placed.Run, new TextMark.Composing(placed.Run.Index, extent.Left, extent.Right));
            }
        }
    }

    /// <summary>Marks the text that <paramref name="range"/> holds, visiting only the nodes inside it,
    /// and with <paramref name="boxes"/> the whole replaced elements it holds.</summary>
    private void MarkSelectedNodes(CaretGeometry geometry, CaretGeometry.BoxLookup? boxes, DomRange range,
        Dictionary<TextBox, IReadOnlyList<TextMark>> marks, Dictionary<Box, SelectionStyle> replaced)
    {
        var stop = range.EndContainer is CharacterData ? NextInTree(range.EndContainer) : ChildOrNext(range.EndContainer, range.EndOffset);
        var node = range.StartContainer is CharacterData ? range.StartContainer : ChildOrNext(range.StartContainer, range.StartOffset);
        for (; node is not null && !ReferenceEquals(node, stop); node = NextInTree(node))
        {
            if (node is Text text)
            {
                var start = ReferenceEquals(range.StartContainer, text) ? range.StartOffset : 0;
                var end = ReferenceEquals(range.EndContainer, text) ? range.EndOffset : text.Length;
                foreach (var placed in geometry.FragmentsOf(text))
                {
                    if (Extent(placed, start, end) is { } extent && text.ParentElement is { } parent)
                    {
                        Add(marks, placed.Run, new TextMark.Selected(placed.Run.Index, extent.Left, extent.Right, StyleFor(parent)));
                    }
                }
            }
            else if (node is Element { ParentNode: { } parent } element && boxes?.ElementBox(element) is { Kind: BoxKind.Replaced } box)
            {
                var index = DomRange.IndexOf(element);
                if (range.IsPointInRange(parent, index) && range.IsPointInRange(parent, index + 1))
                {
                    replaced[box] = StyleFor(element);
                }
            }
        }
    }

    // The child at offset, or the node after the subtree of node in tree order when it has no such child.
    private static Node? ChildOrNext(Node node, int offset)
    {
        var child = node.FirstChild;
        for (var i = 0; child is not null && i < offset; i++)
        {
            child = child.NextSibling;
        }

        return child ?? NextAfterSubtree(node);
    }

    private static Node? NextInTree(Node node) => node.FirstChild ?? NextAfterSubtree(node);

    private static Node? NextAfterSubtree(Node node)
    {
        for (Node? current = node; current is not null; current = current.ParentNode)
        {
            if (current.NextSibling is { } next)
            {
                return next;
            }
        }

        return null;
    }

    /// <summary>The pen extent within a fragment of the DOM offsets [<paramref name="start"/>,
    /// <paramref name="end"/>) of its text node, or null when they miss the fragment.</summary>
    private static (double Left, double Right)? Extent(CaretGeometry.Placed placed, int start, int end)
    {
        var from = Math.Max(start, placed.DomStart);
        var to = Math.Min(end, placed.DomEnd);
        if (from >= to)
        {
            return null;
        }

        var bounds = SelectionModel.SubFragmentBounds(placed.Fragment, placed.CharOffset(from), placed.CharOffset(to));
        return bounds.Right > bounds.Left ? bounds : null;
    }

    private static void Add(Dictionary<TextBox, IReadOnlyList<TextMark>> marks, CaretGeometry.RunFragment run, TextMark mark)
    {
        if (marks.TryGetValue(run.Box, out var existing))
        {
            ((List<TextMark>)existing).Add(mark);
        }
        else
        {
            marks.Add(run.Box, new List<TextMark> { mark });
        }
    }

    // A replaced element is selected when the range holds the whole element.
    private void MarkReplaced(Box box, DomRange range, Dictionary<Box, SelectionStyle> replaced)
    {
        if (box.Kind == BoxKind.Replaced && box.Element is { ParentNode: { } parent } element)
        {
            var index = DomRange.IndexOf(element);
            if (range.IsPointInRange(parent, index) && range.IsPointInRange(parent, index + 1))
            {
                replaced[box] = StyleFor(element);
            }

            return;
        }

        foreach (var child in box.Children)
        {
            MarkReplaced(child, range, replaced);
        }
    }

    /// <summary>The <c>::selection</c> style of the nearest ancestor-or-self that an author rule
    /// styles, or the default highlight when none does.</summary>
    private SelectionStyle StyleFor(Element element)
    {
        if (_styles.TryGetValue(element, out var cached))
        {
            return cached;
        }

        SelectionStyle resolved;
        if (_style.HasAuthorPseudoElementRule(element, PseudoElement.Selection))
        {
            var pseudo = _style.ComputePseudoElement(element, PseudoElement.Selection, _style.Compute(element))!;
            resolved = new SelectionStyle(pseudo.GetColor(PropertyId.BackgroundColor), pseudo.GetColor(PropertyId.Color), pseudo);
        }
        else
        {
            resolved = element.ParentElement is { } parent ? StyleFor(parent) : _default;
        }

        _styles[element] = resolved;
        return resolved;
    }
}
