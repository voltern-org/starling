// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Layout;

namespace Starling.Ui;

public sealed partial class UiView
{
    /// <summary>
    /// Presses the primary button at a point. Focus moves to the button, text field or actionable list
    /// item there, or is cleared when the point holds none. In a text field the press places the caret
    /// at the nearest grapheme cluster boundary, or selects the word there on a second click and the
    /// whole value on a third and later click (<paramref name="clickCount"/> 2 and 3 or more). With
    /// <paramref name="extend"/> (Shift) a press in the field that already has focus extends the selection
    /// from its anchor. A drag that follows extends the selection by the unit the press selected, until
    /// <see cref="PointerUp"/>. Any press cancels a composition first, as <see cref="SetMarkedText"/> with
    /// empty text does.
    /// </summary>
    /// <returns>The action to deliver, or null when the press hit nothing actionable.</returns>
    public UiAction? PointerDown(double x, double y, int clickCount, bool extend)
    {
        (_focus as FocusState.Field)?.Editor.Cancel();
        EnsureLayout();
        var hit = HitTest(_root, x, y);
        if (hit?.FocusIndex is null)
        {
            ClearFocus();
            return null;
        }

        var hadFocus = IsFocused(hit);
        FocusOn(hit);
        if (_focus is not FocusState.Field { Node: { Placed: { } placed } field, Editor: var editor })
        {
            return Activate(hit.Widget);
        }

        var text = editor.State.Text;
        var (start, end) = TextEditing.UnitAround(text, OffsetAt(field, placed.Bounds, editor, x), UnitFor(clickCount));
        if (extend && hadFocus)
        {
            var anchor = editor.State.Anchor;
            editor.Press(TextEditState.SelectUnits(text, anchor, anchor, start, end), new DragAnchor(anchor, anchor, UnitFor(clickCount)));
        }
        else
        {
            editor.Press(TextEditState.Create(text, start, end), new DragAnchor(start, end, UnitFor(clickCount)));
        }

        return new UiAction.FieldFocused(field.FieldKey);
    }

    /// <summary>Moves the pointer. While a press in a text field is held, the selection extends to the unit
    /// under the pointer.</summary>
    /// <returns>Whether the selection changed.</returns>
    public bool PointerMove(double x, double y)
    {
        if (_focus is not FocusState.Field { Node: var field, Editor: { Drag: { } drag } editor })
        {
            return false;
        }

        EnsureLayout();
        if (field.Placed is not { } placed)
        {
            return false;
        }

        var text = editor.State.Text;
        var (start, end) = TextEditing.UnitAround(text, OffsetAt(field, placed.Bounds, editor, x), drag.Unit);
        var selection = TextEditState.SelectUnits(text, drag.Start, drag.End, start, end);
        if (selection.Anchor == editor.State.Anchor && selection.Focus == editor.State.Focus)
        {
            return false;
        }

        editor.DragTo(selection);

        return true;
    }

    /// <summary>Releases the primary button, ending any drag selection.</summary>
    public void PointerUp() => (_focus as FocusState.Field)?.Editor.EndDrag();

    /// <summary>
    /// Inserts typed, pasted or committed text into the focused text field and places the caret after it.
    /// The text replaces the marked text while a composition is in progress, which ends it; otherwise it
    /// replaces <paramref name="replacement"/> when given, as an accent menu replaces the letter just
    /// typed, else the selection. Line breaks become spaces.
    /// </summary>
    /// <returns>The edit to deliver, or null when no text field has focus or the value equals the value
    /// before any composition.</returns>
    public UiAction? InsertText(string text, TextRange? replacement)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_focus is not FocusState.Field { Editor: var editor } field)
        {
            return null;
        }

        var state = editor.State;
        var target = editor.Edit switch
        {
            FieldEdit.Composing composing => composing.Marked,
            _ when replacement is { } range => range.ClampTo(state.Text),
            _ => new TextRange(state.Start, state.End - state.Start),
        };

        return Apply(field, TextEditState.Create(state.Text, target.Start, target.End).Insert(FieldValue.SingleLine(text), maxLength: null));
    }

    /// <summary>
    /// Shows an input method's uncommitted text in the focused text field as marked text. The first call
    /// of a composition takes the value and selection to restore on cancel, and replaces the selection;
    /// later calls replace the marked text. <paramref name="replacement"/>, a range of the text shown with
    /// marked text included, is replaced instead when given. <paramref name="selection"/> places the caret
    /// or selected clause inside <paramref name="text"/>. Empty <paramref name="text"/> cancels the
    /// composition. Line breaks become spaces.
    /// </summary>
    /// <remarks>No <see cref="UiAction.Edited"/> results until the text is committed.</remarks>
    public void SetMarkedText(string text, TextRange selection, TextRange? replacement)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_focus is not FocusState.Field { Editor: var editor })
        {
            return;
        }

        var marked = FieldValue.SingleLine(text);
        if (marked.Length == 0)
        {
            editor.Cancel();
            return;
        }

        var state = editor.State;
        var target = replacement is { } range
            ? range.ClampTo(state.Text)
            : editor.Edit is FieldEdit.Composing composing
                ? composing.Marked
                : new TextRange(state.Start, state.End - state.Start);
        editor.Compose(FieldEdit.Composing.Splice(editor.Committed, state.Text, target.Start, target.End, marked, selection));
    }

    /// <summary>Commits the marked text of the focused text field as it stands, keeping the selection.</summary>
    /// <returns>The edit to deliver, or null when nothing is marked or the value equals the value before
    /// the composition.</returns>
    public UiAction? UnmarkText()
    {
        if (_focus is not FocusState.Field { Node: var field, Editor: { Edit: FieldEdit.Composing composing } editor })
        {
            return null;
        }

        editor.Set(composing.State);

        return Changed(field.FieldKey, composing.Before.Text, composing.State.Text);
    }

    /// <summary>
    /// The focused text field's text, selection, marked text and selection rectangle, for a host answering
    /// an input method's queries. The rectangle follows every edit made so far, painted or not.
    /// </summary>
    /// <returns>The state, or null when no text field has focus.</returns>
    public TextInputState? GetTextInputState()
    {
        if (_focus is not FocusState.Field { Node: var field, Editor: var editor })
        {
            return null;
        }

        EnsureLayout();
        var state = editor.State;
        Rect? bounds = null;
        if (BoundsNow(field) is { } fieldBounds)
        {
            var content = FieldContent(field, fieldBounds);
            var shaped = editor.Shaped(_fieldShaper);
            editor.Settle(shaped, content.Width);
            var start = shaped.XOf(state.Start);
            var width = state.IsCollapsed ? UiTheme.CaretWidth : shaped.XOf(state.End) - start;
            bounds = new Rect(content.X - editor.Scroll + start, content.Y, width, content.Height);
        }

        return new TextInputState
        {
            FieldKey = field.FieldKey,
            Length = state.Text.Length,
            Selection = new TextRange(state.Start, state.End - state.Start),
            Marked = editor.Edit is FieldEdit.Composing composing ? composing.Marked : null,
            SelectionBounds = bounds,
        };
    }

    /// <summary>
    /// Deletes the selection in the focused text field, or when it is collapsed the text between the caret
    /// and where <paramref name="move"/> takes it: <see cref="CaretMove.Left"/> for Backspace,
    /// <see cref="CaretMove.Right"/> for Delete, and the word moves for word deletion. Does nothing while
    /// a composition is in progress, because the input method owns the keys then.
    /// </summary>
    /// <returns>The edit to deliver, or null when no text field has focus, a composition is in progress
    /// or nothing was deleted.</returns>
    public UiAction? DeleteText(CaretMove move) =>
        _focus is FocusState.Field { Editor: { Edit: FieldEdit.Idle } editor } field ? Apply(field, editor.State.Delete(move)) : null;

    /// <summary>Moves the caret of the focused text field. With <paramref name="extend"/> (Shift) the
    /// selection's anchor stays and its focus moves. Does nothing while a composition is in progress.</summary>
    /// <returns>Whether the selection changed.</returns>
    public bool MoveCaret(CaretMove move, bool extend) =>
        _focus is FocusState.Field { Editor: { Edit: FieldEdit.Idle } editor } && Select(editor, editor.State.Move(move, extend));

    /// <summary>Selects the whole value of the focused text field. Does nothing while a composition is in
    /// progress.</summary>
    /// <returns>Whether the selection changed.</returns>
    public bool SelectAll() =>
        _focus is FocusState.Field { Editor: { Edit: FieldEdit.Idle } editor } && Select(editor, editor.State.SelectAll());

    /// <summary>Submits the focused text field, as the Enter key does. Does nothing while a composition is
    /// in progress.</summary>
    /// <returns>The submission to deliver, or null when no text field has focus or a composition is in
    /// progress.</returns>
    public UiAction? Submit() =>
        _focus is FocusState.Field { Node: var field, Editor.Edit: FieldEdit.Idle } ? new UiAction.Submitted(field.FieldKey) : null;

    private static SelectionUnit UnitFor(int clickCount) => clickCount switch
    {
        >= 3 => SelectionUnit.Paragraph,
        2 => SelectionUnit.Word,
        _ => SelectionUnit.Character,
    };

    private static UiAction.Edited? Apply(FocusState.Field field, TextEditChange? change)
    {
        if (change is null)
        {
            return null;
        }

        var before = field.Editor.Committed.Text;
        field.Editor.Set(change.Result);

        return Changed(field.Node.FieldKey, before, change.Result.Text);
    }

    private static UiAction.Edited? Changed(FieldKey fieldKey, string before, string after) =>
        string.Equals(before, after, StringComparison.Ordinal) ? null : new UiAction.Edited(fieldKey, after);

    private static bool Select(FieldEditor editor, TextEditState selection)
    {
        var changed = selection.Anchor != editor.State.Anchor || selection.Focus != editor.State.Focus;
        editor.Set(selection);

        return changed;
    }

    private bool IsFocused(UiNode node) => _focus switch
    {
        FocusState.Component component => ReferenceEquals(component.Node, node),
        FocusState.Field field => ReferenceEquals(field.Node, node),
        _ => false,
    };

    private void FocusOn(UiNode node)
    {
        if (!IsFocused(node))
        {
            SetFocus(FocusState.On(node));
        }
    }

    private void ClearFocus() => SetFocus(FocusState.Nothing);

    // A text field that loses focus cancels any composition, keeps its text and drops the selection and scroll.
    private void SetFocus(FocusState next)
    {
        if (_focus is FocusState.Field { Node: var left, Editor: var editor })
        {
            editor.Cancel();
            if (!ReferenceEquals(left.Value, editor.State.Text))
            {
                left.Value = editor.State.Text;
                _layoutDirty = true;
            }
        }

        _focus = next;
    }

    // The caret stop nearest to view x, on the text as the last frame scrolled it: what the user sees.
    private int OffsetAt(FieldNode field, Rect bounds, FieldEditor editor, double x) =>
        editor.Shaped(_fieldShaper).OffsetAt(x - FieldContent(field, bounds).X + editor.Scroll);
}
