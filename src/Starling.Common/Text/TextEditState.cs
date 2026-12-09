// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Text;

/// <summary>A caret movement in editable text.</summary>
public enum CaretMove
{
    Unknown = 0,

    /// <summary>To the previous extended grapheme cluster boundary.</summary>
    Left,

    /// <summary>To the next extended grapheme cluster boundary.</summary>
    Right,

    /// <summary>To the start of the text between line breaks.</summary>
    LineStart,

    /// <summary>To the end of the text between line breaks.</summary>
    LineEnd,

    /// <summary>To the start of the word at or before the caret.</summary>
    WordStartBackward,

    /// <summary>To the start of the next word, as on Windows and Linux.</summary>
    WordStartForward,

    /// <summary>To the end of the word at or after the caret, as on macOS.</summary>
    WordEndForward,
}

/// <summary>Editable text with a selection from <see cref="Anchor"/> to <see cref="Focus"/>. Offsets are
/// UTF-16 indexes within the text. The selection is backward when the focus comes before the anchor. An
/// offset may fall inside a grapheme cluster, as a script or an insertion beside a cluster can leave it;
/// moves and deletions step from there to whole cluster boundaries.</summary>
public sealed class TextEditState
{
    private TextEditState(string text, int anchor, int focus)
    {
        Text = text;
        Anchor = anchor;
        Focus = focus;
    }

    public string Text { get; }

    /// <summary>The end of the selection that stays when the selection extends.</summary>
    public int Anchor { get; }

    /// <summary>The end of the selection that moves when the selection extends; the caret.</summary>
    public int Focus { get; }

    public int Start => Math.Min(Anchor, Focus);

    public int End => Math.Max(Anchor, Focus);

    public bool IsCollapsed => Anchor == Focus;

    /// <summary>The state of <paramref name="text"/> with its anchor and focus clamped into the text.</summary>
    public static TextEditState Create(string text, int anchor, int focus)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new TextEditState(text, Math.Clamp(anchor, 0, text.Length), Math.Clamp(focus, 0, text.Length));
    }

    /// <summary>The selection a drag makes from the unit pressed first, [<paramref name="anchorStart"/>,
    /// <paramref name="anchorEnd"/>), to the unit under the pointer, [<paramref name="start"/>,
    /// <paramref name="end"/>): the pressed unit stays selected whole and the focus is the far end of the
    /// unit under the pointer.</summary>
    public static TextEditState SelectUnits(string text, int anchorStart, int anchorEnd, int start, int end)
        => start < anchorStart
            ? Create(text, anchorEnd, start)
            : Create(text, anchorStart, Math.Max(end, anchorEnd));

    /// <summary>The state after <paramref name="move"/>. Without <paramref name="extend"/> the selection
    /// collapses: a Left or Right move of a selection collapses it to its start or end, and other moves go
    /// from the focus. With <paramref name="extend"/> the focus moves and the anchor stays.</summary>
    public TextEditState Move(CaretMove move, bool extend)
    {
        if (!extend && !IsCollapsed && move is CaretMove.Left or CaretMove.Right)
        {
            var collapsed = move is CaretMove.Left ? Start : End;
            return new TextEditState(Text, collapsed, collapsed);
        }

        var moved = Target(move);
        return extend ? new TextEditState(Text, Anchor, moved) : new TextEditState(Text, moved, moved);
    }

    /// <summary>The whole text selected forward.</summary>
    public TextEditState SelectAll() => new(Text, 0, Text.Length);

    /// <summary>Replaces the selection with <paramref name="text"/>, cut to fit <paramref name="maxLength"/>
    /// UTF-16 units without splitting a surrogate pair. A null <paramref name="maxLength"/> sets no limit.
    /// Returns null when the edit changes nothing.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxLength"/> is negative.</exception>
    public TextEditChange? Insert(string text, int? maxLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        var fitted = FitMaxLength(maxLength, Text.Length - (End - Start), text);
        return IsCollapsed && fitted.Length == 0 ? null : Replace(Start, End, fitted);
    }

    /// <summary>Replaces the whole text with <paramref name="text"/>, cut to fit <paramref name="maxLength"/>
    /// as <see cref="Insert"/> cuts it. Returns null when the text stays the same.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxLength"/> is negative.</exception>
    public TextEditChange? ReplaceAll(string text, int? maxLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        var fitted = FitMaxLength(maxLength, 0, text);
        return string.Equals(fitted, Text, StringComparison.Ordinal) ? null : Replace(0, Text.Length, fitted);
    }

    /// <summary>Deletes the selection, or when it is collapsed the text between the caret and where
    /// <paramref name="move"/> takes it. Returns null when nothing is deleted.</summary>
    public TextEditChange? Delete(CaretMove move)
    {
        if (!IsCollapsed)
        {
            return DeleteSelection();
        }

        var target = Target(move);
        return target == Focus ? null : Replace(Math.Min(Focus, target), Math.Max(Focus, target), string.Empty);
    }

    /// <summary>Deletes the selection. Returns null when the selection is collapsed.</summary>
    public TextEditChange? DeleteSelection() => IsCollapsed ? null : Replace(Start, End, string.Empty);

    private TextEditChange Replace(int start, int end, string inserted)
    {
        var text = string.Concat(Text.AsSpan(0, start), inserted, Text.AsSpan(end));
        var caret = start + inserted.Length;
        return new TextEditChange(new TextEditState(text, caret, caret), inserted);
    }

    private int Target(CaretMove move) => move switch
    {
        CaretMove.Left => PreviousGrapheme(Text, Focus),
        CaretMove.Right => NextGrapheme(Text, Focus),
        CaretMove.LineStart => Focus == 0 ? 0 : Text.LastIndexOf('\n', Focus - 1) + 1,
        CaretMove.LineEnd => Text.IndexOf('\n', Focus) is var next and >= 0 ? next : Text.Length,
        CaretMove.WordStartBackward => WordBoundaries.PreviousWordStart(Text, Focus),
        CaretMove.WordStartForward => WordBoundaries.NextWordStart(Text, Focus),
        CaretMove.WordEndForward => WordBoundaries.NextWordEnd(Text, Focus),
        _ => Focus,
    };

    private static string FitMaxLength(int? maxLength, int keptLength, string text)
    {
        if (maxLength is not { } max)
        {
            return text;
        }

        ArgumentOutOfRangeException.ThrowIfNegative(max, nameof(maxLength));
        if (keptLength + text.Length <= max)
        {
            return text;
        }

        var room = Math.Max(0, max - keptLength);
        if (room > 0 && char.IsHighSurrogate(text[room - 1]))
        {
            room--;
        }

        return text[..room];
    }

    private static int PreviousGrapheme(string text, int offset)
        => offset <= 0 ? 0 : GraphemeBreaks.Preceding(text, offset);

    private static int NextGrapheme(string text, int offset)
        => offset >= text.Length ? text.Length : GraphemeBreaks.Following(text, offset);
}

/// <summary>The result of an edit of a <see cref="TextEditState"/>.</summary>
public sealed class TextEditChange
{
    internal TextEditChange(TextEditState result, string inserted)
    {
        Result = result;
        Inserted = inserted;
    }

    /// <summary>The edited text with a collapsed caret after the inserted text.</summary>
    public TextEditState Result { get; }

    /// <summary>The text that replaced the edited range after any length limit cut it; empty for a
    /// deletion.</summary>
    public string Inserted { get; }
}
