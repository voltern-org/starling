// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Text;

/// <summary>The unit a pointer press selects by its click count.</summary>
public enum SelectionUnit
{
    Unknown = 0,
    Character,
    Word,
    Paragraph,
}

/// <summary>Pure text-control editing rules that work on a value and offsets rather than on a
/// <see cref="TextEditState"/>.</summary>
public static class TextEditing
{
    /// <summary>Pasted text with CRLF and CR line breaks turned into line feeds. Single-line text replaces each
    /// line break with a space, as Chrome and Firefox do.</summary>
    public static string NormalizePaste(string text, bool singleLine)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return singleLine ? normalized.Replace('\n', ' ') : normalized;
    }

    /// <summary>The range a press at <paramref name="offset"/> selects in <paramref name="text"/>: the
    /// [UAX #29] word segment for <see cref="SelectionUnit.Word"/>, the text between line breaks for
    /// <see cref="SelectionUnit.Paragraph"/>, and the offset alone for <see cref="SelectionUnit.Character"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="unit"/> is not a named unit.</exception>
    public static (int Start, int End) UnitAround(string text, int offset, SelectionUnit unit)
    {
        ArgumentNullException.ThrowIfNull(text);
        switch (unit)
        {
            case SelectionUnit.Word:
                return WordBoundaries.SegmentAt(text, offset);
            case SelectionUnit.Paragraph:
                var start = offset == 0 ? 0 : text.LastIndexOf('\n', offset - 1) + 1;
                var end = text.IndexOf('\n', offset);
                return (start, end < 0 ? text.Length : end);
            case SelectionUnit.Character:
                return (offset, offset);
            default:
                throw new ArgumentOutOfRangeException(nameof(unit), unit, "A press selects by character, word or paragraph.");
        }
    }

    /// <summary>The scroll position along one axis that brings [<paramref name="start"/>,
    /// <paramref name="end"/>) into a view of <paramref name="size"/> with the least movement from
    /// <paramref name="position"/>. The start wins when the range is larger than the view, and the result is
    /// never negative.</summary>
    public static double Reveal(double position, double start, double end, double size)
    {
        if (end > position + size)
        {
            position = end - size;
        }

        return Math.Max(0, Math.Min(position, start));
    }
}
