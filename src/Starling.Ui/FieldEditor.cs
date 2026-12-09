// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;

namespace Starling.Ui;

/// <summary>The unit a pointer press selected, which a drag keeps whole while it extends from it.</summary>
internal readonly record struct DragAnchor(int Start, int End, SelectionUnit Unit);

/// <summary>
/// The text and selection a focused field shows: either its value, or its value with an input method's
/// marked text spliced in. Offsets are UTF-16 code units.
/// </summary>
internal abstract class FieldEdit
{
    private FieldEdit(TextEditState state)
    {
        State = state;
    }

    /// <summary>The text shown and its selection. While composing, the selection lies inside the marked text.</summary>
    public TextEditState State { get; }

    public sealed class Idle(TextEditState state) : FieldEdit(state);

    public sealed class Composing : FieldEdit
    {
        private Composing(TextEditState before, TextEditState state, TextRange marked)
            : base(state)
        {
            Before = before;
            Marked = marked;
        }

        /// <summary>The value and selection from before the composition began; a cancel restores them.</summary>
        public TextEditState Before { get; }

        /// <summary>The marked text's range in <see cref="FieldEdit.State"/>'s text. It is never empty.</summary>
        public TextRange Marked { get; }

        /// <summary>
        /// <paramref name="current"/>'s text with [<paramref name="start"/>, <paramref name="end"/>) replaced by
        /// the non-empty <paramref name="marked"/>, which becomes the marked text, and the selection placed at
        /// <paramref name="selection"/> inside it, clamped into it and moved off surrogate pairs.
        /// </summary>
        public static Composing Splice(TextEditState before, string current, int start, int end, string marked, TextRange selection)
        {
            var text = string.Concat(current.AsSpan(0, start), marked, current.AsSpan(end));
            var inner = selection.ClampTo(marked);

            return new Composing(
                before,
                TextEditState.Create(text, start + inner.Start, start + inner.End),
                new TextRange(start, marked.Length));
        }
    }
}

/// <summary>
/// The editing state of the text field that has focus: its text and selection, any input-method
/// composition in it, the drag a press in it started, and how far its text scrolls left.
/// </summary>
internal sealed class FieldEditor
{
    private FieldText? _shaped;
    private bool _revealPending = true;
    private double _revealedWidth = double.NaN;

    public FieldEditor(TextEditState state)
    {
        Edit = new FieldEdit.Idle(state);
    }

    public FieldEdit Edit { get; private set; }

    /// <summary>The text shown and its selection, marked text included.</summary>
    public TextEditState State => Edit.State;

    /// <summary>The value and selection with no marked text: the state from before any composition.</summary>
    public TextEditState Committed => Edit is FieldEdit.Composing composing ? composing.Before : Edit.State;

    /// <summary>The unit pressed by a press whose pointer is still down, or null.</summary>
    public DragAnchor? Drag { get; private set; }

    /// <summary>How far the text is shifted left within the content rectangle, in CSS px.</summary>
    public double Scroll { get; private set; }

    /// <summary>A keyboard edit, move or selection, or a commit: it ends any composition and drag.</summary>
    public void Set(TextEditState state)
    {
        Edit = new FieldEdit.Idle(state);
        Drag = null;
        _revealPending = true;
    }

    /// <summary>Starts or updates a composition. A drag ends, so it cannot move the selection out of the marked text.</summary>
    public void Compose(FieldEdit.Composing composing)
    {
        Edit = composing;
        Drag = null;
        _revealPending = true;
    }

    /// <summary>Ends any composition and restores the value and selection it began with.</summary>
    public void Cancel()
    {
        if (Edit is FieldEdit.Composing composing)
        {
            Set(composing.Before);
        }
    }

    public void Press(TextEditState state, DragAnchor drag)
    {
        Edit = new FieldEdit.Idle(state);
        Drag = drag;
        _revealPending = true;
    }

    public void DragTo(TextEditState state)
    {
        Edit = new FieldEdit.Idle(state);
        _revealPending = true;
    }

    public void EndDrag() => Drag = null;

    /// <summary>
    /// Takes the value a new tree gives the field. A value equal to the committed text keeps the selection,
    /// scroll and any composition. Any other value cancels a composition and replaces the text, and each end
    /// of the selection is clamped into it and moved back to a grapheme cluster boundary.
    /// </summary>
    public void Adopt(string value)
    {
        if (string.Equals(value, Committed.Text, StringComparison.Ordinal))
        {
            return;
        }

        Cancel();
        Set(TextEditState.Create(value, Snap(value, State.Anchor), Snap(value, State.Focus)));
    }

    /// <summary>The shaped text and caret stops of the current text, shaped again only when it changes.</summary>
    public FieldText Shaped(FieldShaper shaper)
    {
        if (_shaped is null || !ReferenceEquals(_shaped.Text, State.Text))
        {
            _shaped = shaper.Shape(State.Text);
        }

        return _shaped;
    }

    /// <summary>
    /// Brings the caret into a content rectangle <paramref name="width"/> px wide after the selection or
    /// the width changed. The scroll never passes the end of the text plus the caret, so it returns to 0
    /// whenever the text fits.
    /// </summary>
    public void Settle(FieldText shaped, double width)
    {
        if (_revealPending || width != _revealedWidth)
        {
            var caret = shaped.XOf(State.Focus);
            Scroll = TextEditing.Reveal(Scroll, caret, caret + UiTheme.CaretWidth, width);
            _revealPending = false;
            _revealedWidth = width;
        }

        Scroll = Math.Min(Scroll, Math.Max(0, shaped.Width + UiTheme.CaretWidth - width));
    }

    private static int Snap(string text, int offset)
    {
        var clamped = Math.Clamp(offset, 0, text.Length);

        return GraphemeBreaks.IsBoundary(text, clamped) ? clamped : GraphemeBreaks.Preceding(text, clamped);
    }
}
