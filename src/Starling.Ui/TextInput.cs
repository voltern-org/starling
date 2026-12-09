// SPDX-License-Identifier: Apache-2.0
using Starling.Layout;

namespace Starling.Ui;

/// <summary>
/// A range of a text field's text in UTF-16 code units, as an <c>NSRange</c> gives it. Ranges from a host
/// are clamped into the text, a negative <paramref name="Length"/> counts as 0, and an end inside a
/// surrogate pair moves back to the pair's start.
/// </summary>
public readonly record struct TextRange(int Start, int Length)
{
    public int End => Start + Length;

    internal TextRange ClampTo(string text)
    {
        var start = Math.Clamp(Start, 0, text.Length);
        var end = start + Math.Clamp(Length, 0, text.Length - start);
        start = OffSurrogate(text, start);
        end = OffSurrogate(text, end);

        return new TextRange(start, end - start);
    }

    private static int OffSurrogate(string text, int offset) =>
        offset > 0 && offset < text.Length && char.IsLowSurrogate(text[offset]) && char.IsHighSurrogate(text[offset - 1])
            ? offset - 1
            : offset;
}

/// <summary>What an input method asks of the focused text field. Offsets are UTF-16 code units in the
/// text shown, marked text included.</summary>
public sealed record TextInputState
{
    /// <summary>The focused field's key.</summary>
    public required FieldKey FieldKey { get; init; }

    public required int Length { get; init; }

    public required TextRange Selection { get; init; }

    /// <summary>The marked text's range, or null when no composition is in progress.</summary>
    public required TextRange? Marked { get; init; }

    /// <summary>
    /// The selection's rectangle in view CSS px after the field's horizontal scroll, one line high, or a
    /// caret-wide rectangle at the caret when the selection is empty. It is not clipped to the field. Null
    /// when the field is scrolled out of view.
    /// </summary>
    public required Rect? SelectionBounds { get; init; }
}
