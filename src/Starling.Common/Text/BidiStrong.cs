// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Text;

/// <summary>The strong bidirectional classes of UAX #9 for the Latin, Hebrew and Arabic-script ranges.</summary>
public static class BidiStrong
{
    /// <summary>True for a strong right-to-left character (R or AL), false for a strong left-to-right one, and
    /// null for a weak or neutral character or one outside the covered ranges.</summary>
    public static bool? IsRightToLeft(char c)
    {
        if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
        {
            return false;
        }

        // Hebrew and its presentation forms; Arabic, Syriac, Thaana, NKo, Samaritan and Mandaic; the Arabic
        // presentation forms A and B.
        if (c is (>= '\u0590' and <= '\u05FF') or (>= '\uFB1D' and <= '\uFB4F')
            or (>= '\u0600' and <= '\u08FF') or (>= '\uFB50' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFF'))
        {
            return true;
        }

        return null;
    }

    /// <summary>The direction of the text at <paramref name="offset"/>: that of the nearest strong character
    /// before it, else of the nearest one after it. Null when <paramref name="text"/> has no strong character.</summary>
    public static bool? IsRightToLeftAt(ReadOnlySpan<char> text, int offset)
    {
        var at = Math.Clamp(offset, 0, text.Length);
        for (var i = at - 1; i >= 0; i--)
        {
            if (IsRightToLeft(text[i]) is { } before)
            {
                return before;
            }
        }

        for (var i = at; i < text.Length; i++)
        {
            if (IsRightToLeft(text[i]) is { } after)
            {
                return after;
            }
        }

        return null;
    }
}
