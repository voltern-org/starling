// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Dom.Editing;

namespace Starling.Engine;

// Pointer selection. A primary press selects by its click count: a caret, then a word, then a paragraph. A drag
// with the button held extends that selection by the same unit, and Shift extends the existing selection.
public sealed partial class PageInput
{
    // The selection a primary-button drag extends, or null when no drag runs.
    private DragSelection? _drag;

    // The unit a press selected, which a drag keeps whole while it extends the selection.
    private abstract record DragSelection
    {
        private DragSelection()
        {
        }

        public sealed record InControl(Element Control, int Start, int End, SelectionUnit Unit) : DragSelection;

        public sealed record InDocument(Element Root, DomPoint Start, DomPoint End, SelectionUnit Unit) : DragSelection
        {
            public Element? Focus { get; } = Root.OwnerDocument?.FocusedElement;
            public int SelectionVersion { get; set; } = Root.OwnerDocument!.Selection.Version;
        }

        /// <summary>A press in a list box. <see cref="Before"/> holds each option's selectedness before the press.
        /// The options from <see cref="Anchor"/> to the one under the pointer take <see cref="AnchorState"/>; an
        /// <see cref="Additive"/> gesture keeps the others as they were. Anchor is -1 when the press was on no
        /// enabled option, so a drag selects nothing.</summary>
        public sealed record InListBox(Element Select, bool[] Before, int Anchor, bool AnchorState, bool Additive) : DragSelection;

        /// <summary>A press on the timeline of media controls: each move seeks along it.</summary>
        public sealed record Scrub(Element Media) : DragSelection;

        public sealed record Slider(Element Control, double Initial) : DragSelection
        {
            public bool Changed { get; set; }
        }

        public sealed record Switch(Element Control, Layout.SwitchControlLayout Layout, double Start, bool On) : DragSelection
        {
            public bool Crossed { get; set; }
            public Layout.SwitchClick Click { get; set; }
        }
    }

    // A primary press: focuses the editing host it lands in, then selects at the point by the click count, or
    // extends the selection with Shift. user-select none leaves the selection alone, and all selects the
    // element whole. A press on a form control other than a text control does not select.
    private void SelectFromPress(Element target, double x, double y, int clickCount, bool extend)
    {
        _drag = null;
        var unit = clickCount >= 3 ? SelectionUnit.Paragraph : clickCount == 2 ? SelectionUnit.Word : SelectionUnit.Character;
        if (HtmlFormControls.IsTextControl(target))
        {
            SelectInControl(target, x, y, unit, extend);
            return;
        }

        var document = _page().Document;
        var host = EditingHost.Of(target);
        if (host is not null && host.ParentNode is not Document && (document.FocusedElement is not { } focused || !host.Contains(focused)))
        {
            HtmlFocus.FocusFromUser(host, FocusTrigger.Pointer, Dispatch);
        }

        if (host is null && HtmlFormControls.IsFormControl(target))
        {
            return;
        }

        var userSelect = UsedUserSelect(target);
        if (userSelect == "none")
        {
            return;
        }

        if (userSelect == "all" && host is null)
        {
            var whole = OutermostSelectAll(target);
            if (FireSelectStart(whole))
            {
                document.Selection.SelectAllChildren(whole);
            }

            return;
        }

        var root = host ?? document.Body ?? document.DocumentElement;
        if (root is null || _hitTest(x, y) is not { } under || !root.Contains(under)
            || (host is not null && !ReferenceEquals(EditingHost.Of(under), host)))
        {
            return;
        }

        var scroll = _page().ScrollState.Root;
        if (CaretLayout().GetPositionFromPoint(root, x + scroll.OffsetX, y + scroll.OffsetY) is not { } position)
        {
            return;
        }

        var map = CaretMap.For(root);
        var (start, end) = UnitAround(map, map.Locate(position.Point), unit);
        var selection = document.Selection;
        if (extend && selection.AnchorNode is { } anchorNode && root.Contains(anchorNode))
        {
            var anchor = map.Locate(new DomPoint(anchorNode, selection.AnchorOffset));
            var focus = Before(start, anchor) ? start : end;
            var focusPoint = map.Point(focus);
            selection.SetBaseAndExtent(anchorNode, selection.AnchorOffset, focusPoint.Node, focusPoint.Offset);
            var startPoint = map.Point(Before(anchor, start) ? anchor : start);
            var endPoint = map.Point(Before(anchor, end) ? end : anchor);
            _drag = new DragSelection.InDocument(root, startPoint, endPoint, unit);
            return;
        }

        if (!FireSelectStart(position.Point.Node))
        {
            return;
        }

        var from = map.Point(start);
        var to = map.Point(end);
        if (unit == SelectionUnit.Character && host is not null)
        {
            document.Editor.CollapseTo(host, position);
        }
        else
        {
            selection.SetBaseAndExtent(from.Node, from.Offset, to.Node, to.Offset);
        }

        _drag = new DragSelection.InDocument(root, from, to, unit);
    }

    // A press in a focused text control selects in its value at the boundary nearest the pointer, measured
    // on the value as the last frame scrolled it.
    private void SelectInControl(Element control, double x, double y, SelectionUnit unit, bool extend)
    {
        if (!ReferenceEquals(_page().Document.FocusedElement, control) || ControlOffsetAt(control, x, y) is not { } offset)
        {
            return;
        }

        var value = HtmlFormControls.EditText(control);
        var (start, end) = TextEditing.UnitAround(value, offset, unit);
        if (extend)
        {
            var anchor = control.SelectionDirection == "backward" ? control.SelectionEnd : control.SelectionStart;
            SetControlSelection(control, value, anchor, anchor, start, end);
            _drag = new DragSelection.InControl(control, Math.Min(anchor, start), Math.Max(anchor, end), unit);
            return;
        }

        if (start == end && TextControlPositionAt(control, x, y) is { } position)
        {
            HtmlFormControls.CollapseSelectionFromUser(control, position.Offset, position.Affinity);
            RevealTextControlCaret(control);
        }
        else
        {
            HtmlFormControls.SetSelectionRange(control, start, end, "none");
        }

        _drag = new DragSelection.InControl(control, start, end, unit);
    }

    // A pointer move with the primary button held extends the pressed selection to the unit under the pointer.
    private void ExtendDrag(double x, double y)
    {
        if (_drag is null || (_heldButtons & ButtonMask(MouseButton.Primary)) == 0)
        {
            return;
        }

        switch (_drag)
        {
            case DragSelection.InListBox listBox:
                ExtendListBoxDrag(listBox, x, y);
                break;
            case DragSelection.Scrub scrub:
                ExtendScrub(scrub, x, y);
                break;
            case DragSelection.Switch thumb:
                ExtendSwitchDrag(thumb, x, y);
                break;
            case DragSelection.Slider slider:
                ExtendSliderDrag(slider, x, y);
                break;
            case DragSelection.InControl control:
                if (!ReferenceEquals(_page().Document.FocusedElement, control.Control) || !control.Control.IsConnectedToDocument)
                {
                    _drag = null;
                    break;
                }

                if (ControlOffsetAt(control.Control, x, y) is { } offset)
                {
                    var value = HtmlFormControls.EditText(control.Control);
                    var (start, end) = TextEditing.UnitAround(value, offset, control.Unit);
                    SetControlSelection(control.Control, value, control.Start, control.End, start, end);
                }

                break;
            case DragSelection.InDocument drag:
                // Script may have moved focus or replaced the selection during pointermove.
                var document = _page().Document;
                if (!ReferenceEquals(document.FocusedElement, drag.Focus) || document.Selection.Version != drag.SelectionVersion
                    || !drag.Root.IsConnectedToDocument || !drag.Root.Contains(drag.Start.Node) || !drag.Root.Contains(drag.End.Node))
                {
                    _drag = null;
                    break;
                }

                var scroll = _page().ScrollState.Root;
                if (CaretLayout().GetPositionFromPoint(drag.Root, x + scroll.OffsetX, y + scroll.OffsetY) is not { } position)
                {
                    break;
                }

                var map = CaretMap.For(drag.Root);
                var (from, to) = UnitAround(map, map.Locate(position.Point), drag.Unit);
                var anchorStart = map.Locate(drag.Start);
                var anchorEnd = map.Locate(drag.End);
                var (baseStop, focusStop) = Before(from, anchorStart) ? (anchorEnd, from) : (anchorStart, Before(anchorEnd, to) ? to : anchorEnd);
                var basePoint = map.Point(baseStop);
                var focusPoint = map.Point(focusStop);
                document.Selection.SetBaseAndExtent(basePoint.Node, basePoint.Offset, focusPoint.Node, focusPoint.Offset);
                drag.SelectionVersion = document.Selection.Version;
                break;
        }
    }

    // Selects from the anchor unit [anchorStart, anchorEnd) to the unit [start, end), with the direction
    // pointing at the moving end.
    private static void SetControlSelection(Element control, string value, int anchorStart, int anchorEnd, int start, int end)
        => HtmlTextEditing.SetSelection(control, TextEditState.SelectUnits(value, anchorStart, anchorEnd, start, end));

    private int? ControlOffsetAt(Element control, double x, double y) => TextControlPositionAt(control, x, y)?.Offset;

    private static (CaretMap.Stop Start, CaretMap.Stop End) UnitAround(CaretMap map, CaretMap.Stop stop, SelectionUnit unit) => unit switch
    {
        SelectionUnit.Word => map.WordAround(stop),
        SelectionUnit.Paragraph => (map.ParagraphBoundary(stop, forward: false), map.ParagraphBoundary(stop, forward: true)),
        SelectionUnit.Character => (stop, stop),
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "A press selects by character, word or paragraph."),
    };

    private static bool Before(CaretMap.Stop a, CaretMap.Stop b)
        => a.Segment < b.Segment || (a.Segment == b.Segment && a.Position < b.Position);

    // [Selection API] selectstart fires, cancelable, where a new selection starts. Returns false when cancelled.
    private bool FireSelectStart(Node node) => _page().Document.Selection.FireSelectStart(node, Dispatch);

    // [CSS UI 4] §6.1 the used value of user-select: auto is contain on an editable element, and otherwise
    // takes none or all from the parent's used value, else text.
    private string UsedUserSelect(Element element)
    {
        var value = _page().Style.Compute(element).Get(PropertyId.UserSelect) is CssKeyword { Name: var name } ? name : "auto";
        if (value != "auto")
        {
            return value;
        }

        if (HtmlElementAttributes.IsContentEditable(element) || HtmlFormControls.IsTextControl(element))
        {
            return "contain";
        }

        var inherited = element.ParentElement is { } parent ? UsedUserSelect(parent) : "text";
        return inherited is "none" or "all" ? inherited : "text";
    }

    // The outermost element whose user-select is all, which a press selects whole.
    private Element OutermostSelectAll(Element element)
    {
        var whole = element;
        for (var current = element.ParentElement; current is not null && UsedUserSelect(current) == "all"; current = current.ParentElement)
        {
            whole = current;
        }

        return whole;
    }
}
