// SPDX-License-Identifier: Apache-2.0
using System.Text;

namespace Starling.Common.Text;

/// <summary>[UAX #29] word boundaries, and the word stops that caret movement and word deletion use in text
/// controls and editing hosts. Offsets are UTF-16 indexes.</summary>
public static class WordBoundaries
{
    /// <summary>True when a word boundary falls at <paramref name="index"/>. Offsets inside a surrogate pair are
    /// never boundaries.</summary>
    public static bool IsBoundary(ReadOnlySpan<char> text, int index) => WordBreaks.IsBoundary(text, index);

    /// <summary>The start of the word at or before <paramref name="offset"/>: the caret skips non-word text
    /// backward, then moves to the start of the word it reaches, or to 0.</summary>
    public static int PreviousWordStart(string text, int offset)
    {
        var position = Math.Clamp(offset, 0, text.Length);
        while (position > 0)
        {
            var start = PreviousBoundary(text, position);
            if (IsWordSegment(text.AsSpan(start, position - start)))
            {
                return start;
            }

            position = start;
        }

        return 0;
    }

    /// <summary>The end of the word at or after <paramref name="offset"/>: the caret skips non-word text, then
    /// moves to the end of the word it reaches, or to the end of the text. macOS moves this way.</summary>
    public static int NextWordEnd(string text, int offset)
    {
        var position = Math.Clamp(offset, 0, text.Length);
        while (position < text.Length)
        {
            var end = NextBoundary(text, position);
            if (IsWordSegment(text.AsSpan(position, end - position)))
            {
                return end;
            }

            position = end;
        }

        return text.Length;
    }

    /// <summary>The start of the next word after <paramref name="offset"/>: the caret leaves the word,
    /// punctuation or line break it is at, then skips white space. Windows moves this way.</summary>
    public static int NextWordStart(string text, int offset)
    {
        var position = Math.Clamp(offset, 0, text.Length);
        if (position < text.Length && !IsSpaceSegment(text, position, out var end))
        {
            position = end;
        }

        while (position < text.Length && IsSpaceSegment(text, position, out var next))
        {
            position = next;
        }

        return position;
    }

    /// <summary>The word, or run of white space or punctuation, that a double-click at <paramref name="offset"/>
    /// selects: the segment that starts or holds it, or the segment before it when <paramref name="offset"/> is at
    /// the end of the text or ends a word that a non-word follows.</summary>
    public static (int Start, int End) SegmentAt(string text, int offset)
    {
        if (text.Length == 0)
        {
            return (0, 0);
        }

        var position = Math.Clamp(offset, 0, text.Length);
        var onBoundary = IsBoundary(text, position);
        if (position > 0 && onBoundary)
        {
            var before = PreviousBoundary(text, position);
            if (position == text.Length
                || (IsWordSegment(text.AsSpan(before, position - before)) && !IsWordSegment(text.AsSpan(position, NextBoundary(text, position) - position))))
            {
                return (before, position);
            }
        }

        return (onBoundary ? position : PreviousBoundary(text, position), NextBoundary(text, position));
    }

    // True when the segment at position is white space other than a line break. Returns the segment's end.
    private static bool IsSpaceSegment(string text, int position, out int end)
    {
        end = NextBoundary(text, position);
        return text[position] is not ('\n' or '\r') && Rune.IsWhiteSpace(At(text, position));
    }

    // The next word boundary after offset, or the end.
    private static int NextBoundary(ReadOnlySpan<char> text, int offset) => WordBreaks.Following(text, Math.Max(offset, 0));

    // The previous word boundary before offset, or 0.
    private static int PreviousBoundary(ReadOnlySpan<char> text, int offset) => WordBreaks.Preceding(text, offset);

    // A segment that holds a letter, digit or connector punctuation is a word, as Chrome and Firefox treat it.
    private static bool IsWordSegment(ReadOnlySpan<char> segment)
    {
        foreach (var rune in segment.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.ConnectorPunctuation)
            {
                return true;
            }
        }

        return false;
    }

    private static Rune At(ReadOnlySpan<char> text, int index)
        => Rune.DecodeFromUtf16(text[index..], out var rune, out _) == System.Buffers.OperationStatus.Done ? rune : Rune.ReplacementChar;
}
