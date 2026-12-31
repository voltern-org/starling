// SPDX-License-Identifier: Apache-2.0
using System.Text;

namespace Starling.Common.Text;

/// <summary>The strong bidirectional classes L, R and AL of Unicode UAX #9.</summary>
public static class BidiStrong
{
    /// <summary>True for R or AL, false for L, and null for all other classes.</summary>
    public static bool? IsRightToLeft(char c) => char.IsSurrogate(c) ? null : Direction(c);

    // Each change point packs the first scalar in a range above the low
    // two bits. The generated table and the Blood scanner share this format.
    private static bool? Direction(int scalar)
    {
        if (scalar < 128)
        {
            return scalar is >= 'A' and <= 'Z' or >= 'a' and <= 'z' ? false : null;
        }

        var changes = BidiStrongData.Changes;
        var low = 0;
        var high = changes.Length;
        while (low + 1 < high)
        {
            var mid = (low + high) / 2;
            if ((changes[mid] >> 2) <= scalar)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        return (changes[low] & 3) switch
        {
            1 => false,
            2 => true,
            _ => null,
        };
    }

    internal static bool? FirstStrong(ReadOnlySpan<char> text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (Direction(rune.Value) is { } result)
            {
                return result;
            }
        }
        return null;
    }

    /// <summary>The direction of the nearest strong character before
    /// <paramref name="offset"/>, or the first strong character after it.
    /// Null when the text has no strong character.</summary>
    public static bool? IsRightToLeftAt(ReadOnlySpan<char> text, int offset)
    {
        var at = Math.Clamp(offset, 0, text.Length);
        if (at > 0 && at < text.Length && char.IsSurrogatePair(text[at - 1], text[at]))
        {
            at++;
        }

        var before = text[..at];
        while (!before.IsEmpty)
        {
            Rune.DecodeLastFromUtf16(before, out var rune, out var consumed);
            if (Direction(rune.Value) is { } result)
            {
                return result;
            }
            before = before[..^consumed];
        }

        return FirstStrong(text[at..]);
    }
}
