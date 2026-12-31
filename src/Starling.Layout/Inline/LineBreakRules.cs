// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Inline;

internal enum CharacterWrapping { Normal = 0, KeepAll, BreakAll, Anywhere }

/// <summary>
/// Soft wrap opportunities inside a run of non-space text (CSS Text 3 §5.1,
/// UAX #14). Covers the hyphen break and the breaks around ideographs, kana
/// and Hangul, with the line-start and line-end prohibitions that hold under
/// <c>line-break: auto</c>. Classes this subset does not model never create a
/// break, so they keep the behavior a space-only breaker had.
/// </summary>
internal static class LineBreakRules
{
    public static CharacterWrapping CharacterWrappingFor(ComputedStyle? style)
        => style?.Get(PropertyId.LineBreak) is CssKeyword { Name: "anywhere" } ? CharacterWrapping.Anywhere
            : style?.Get(PropertyId.WordBreak) switch
            {
                CssKeyword { Name: "break-all" } => CharacterWrapping.BreakAll,
                CssKeyword { Name: "keep-all" } => CharacterWrapping.KeepAll,
                _ => CharacterWrapping.Normal,
            };

    // CSS Text 3 §§5.2–5.3: anywhere permits all typographic unit boundaries.
    // Break-all treats alphabetic and numeric units like ideographs while
    // retaining the existing prohibitions around punctuation.
    public static bool CanBreakAfterUnit(ReadOnlySpan<char> text, int unitStart, int next, CharacterWrapping wrapping)
        => next < text.Length && (wrapping == CharacterWrapping.Anywhere
            || IsBreakBetween(AsIdeographic(CodePointStartingAt(text, unitStart)), AsIdeographic(CodePointStartingAt(text, next))));

    private static BreakClass AsIdeographic(int codePoint)
    {
        var kind = Classify(codePoint);
        return kind == BreakClass.Alphabetic ? BreakClass.Ideographic : kind;
    }

    /// <summary>
    /// True when a soft wrap is allowed at <paramref name="index"/>, just after
    /// a U+002D HYPHEN-MINUS or a U+2010 HYPHEN. It is allowed before a letter.
    /// Before a digit, LB25 (HY × NU) keeps a minus sign with its number, but
    /// the tailoring browsers use allows the break when a letter or digit
    /// precedes the hyphen, as in "ABC-123". Other characters get no break,
    /// which keeps the no-break rules before closing punctuation and
    /// combining marks (LB9, LB13).
    /// </summary>
    public static bool IsBreakAfterHyphen(ReadOnlySpan<char> text, int index)
    {
        if (index <= 0 || index >= text.Length || text[index - 1] is not ('-' or '\u2010'))
        {
            return false;
        }

        var next = text[index];
        if (char.IsAsciiDigit(next))
        {
            return index >= 2 && char.IsAsciiLetterOrDigit(text[index - 2]);
        }

        return char.IsLetter(next);
    }

    /// <summary>
    /// True when a soft wrap is allowed between <c>text[index - 1]</c> and
    /// <c>text[index]</c> because one side is East Asian. With
    /// <paramref name="keepAll"/> (<c>word-break: keep-all</c>, CSS Text 3 §5.2)
    /// breaks between two letters or ideographs are suppressed, but breaks next
    /// to punctuation remain. Never splits a surrogate pair.
    /// </summary>
    public static bool IsEastAsianBreak(ReadOnlySpan<char> text, int index, bool keepAll)
    {
        if (index <= 0 || index >= text.Length)
        {
            return false;
        }

        var next = text[index];
        var previous = text[index - 1];

        // Every break this rule set allows has an East Asian character on one
        // side, and all of them are at or above U+1100.
        if (next < FirstEastAsian && previous < FirstEastAsian)
        {
            return false;
        }

        if (char.IsLowSurrogate(next))
        {
            return false;
        }

        var beforeCodePoint = CodePointEndingAt(text, index - 1);
        var afterCodePoint = CodePointStartingAt(text, index);

        // Small kana and the prolonged sound mark are letters too, although
        // their break class is WideNoStart.
        if (keepAll && IsLetterOrDigit(beforeCodePoint) && IsLetterOrDigit(afterCodePoint))
        {
            return false;
        }

        return IsBreakBetween(Classify(beforeCodePoint), Classify(afterCodePoint));
    }

    /// <summary>
    /// True when a soft wrap is allowed between two words that meet with no
    /// space between them, such as the texts of adjacent inline boxes. The
    /// rules are those of a break inside one run that can wrap. Both words
    /// must be non-empty.
    /// </summary>
    public static bool IsBreakBetweenWords(string before, string after, CharacterWrapping wrapping)
    {
        if (wrapping is CharacterWrapping.BreakAll or CharacterWrapping.Anywhere)
        {
            if (char.IsAscii(before[^1]) && char.IsAscii(after[0]))
            {
                return wrapping == CharacterWrapping.Anywhere
                    || IsBreakBetween(AsIdeographic(before[^1]), AsIdeographic(after[0]));
            }

            var joinedUnits = string.Concat(before, after);
            var start = 0;
            var next = 0;
            while (next < before.Length)
            {
                start = next;
                next += StringInfo.GetNextTextElementLength(joinedUnits.AsSpan(start));
            }

            return next == before.Length && CanBreakAfterUnit(joinedUnits, start, next, wrapping);
        }

        // Two code units on each side hold a surrogate pair, and the character
        // before a hyphen that the digit rule reads.
        Span<char> joined = stackalloc char[4];
        var beforeTail = before.AsSpan(Math.Max(0, before.Length - 2));
        var afterHead = after.AsSpan(0, Math.Min(2, after.Length));
        beforeTail.CopyTo(joined);
        afterHead.CopyTo(joined[beforeTail.Length..]);
        var text = joined[..(beforeTail.Length + afterHead.Length)];

        return IsBreakAfterHyphen(text, beforeTail.Length)
            || IsEastAsianBreak(text, beforeTail.Length, wrapping == CharacterWrapping.KeepAll);
    }

    /// <summary>
    /// The pair rules. A break is never allowed before a character that may
    /// not start a line (LB13, LB21 with CJ resolved to NS per LB1) or
    /// after one that may not end a line (LB14). Otherwise it is allowed when
    /// an ideograph or a wide punctuation mark is on the side that permits it
    /// (LB31); narrow pairs such as "a,b" or "f(x)" keep their behavior.
    /// </summary>
    private static bool IsBreakBetween(BreakClass before, BreakClass after)
    {
        if (after is BreakClass.Unclassified or BreakClass.NoStart or BreakClass.WideNoStart)
        {
            return false;
        }

        if (before is BreakClass.Unclassified or BreakClass.Opening or BreakClass.WideOpening)
        {
            return false;
        }

        return before is BreakClass.Ideographic or BreakClass.WideNoStart
            || after is BreakClass.Ideographic or BreakClass.WideOpening;
    }

    private static bool IsLetterOrDigit(int codePoint)
        => Rune.IsValid(codePoint) && Rune.IsLetterOrDigit(new Rune(codePoint));

    private static int CodePointStartingAt(ReadOnlySpan<char> text, int index)
    {
        var c = text[index];
        if (char.IsHighSurrogate(c) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
        {
            return char.ConvertToUtf32(c, text[index + 1]);
        }

        return c;
    }

    private static int CodePointEndingAt(ReadOnlySpan<char> text, int index)
    {
        var c = text[index];
        if (char.IsLowSurrogate(c) && index >= 1 && char.IsHighSurrogate(text[index - 1]))
        {
            return char.ConvertToUtf32(text[index - 1], c);
        }

        return c;
    }

    internal static bool IsIdeographic(int codePoint)
        => codePoint >= FirstEastAsian && Classify(codePoint) == BreakClass.Ideographic;

    private static BreakClass Classify(int codePoint)
    {
        if (codePoint >= FirstEastAsian && FindRange(codePoint) is { } range)
        {
            return range.Class;
        }

        switch (codePoint)
        {
            case ')' or ']' or '}' or '!' or '?' or ',' or '.' or ':' or ';' or '/':
                return BreakClass.NoStart;
            case '(' or '[' or '{':
                return BreakClass.Opening;
        }

        return IsLetterOrDigit(codePoint)
            ? BreakClass.Alphabetic
            : BreakClass.Unclassified;
    }

    private static Range? FindRange(int codePoint)
    {
        var low = 0;
        var high = Ranges.Length - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            var range = Ranges[mid];
            if (codePoint < range.First)
            {
                high = mid - 1;
            }
            else if (codePoint > range.Last)
            {
                low = mid + 1;
            }
            else
            {
                return range;
            }
        }

        return null;
    }

    private const int FirstEastAsian = 0x1100;

    /// <summary>The UAX #14 classes this subset tells apart.</summary>
    private enum BreakClass : byte
    {
        /// <summary>Any class not modeled here, such as CM, QU, GL, PR or PO. No break on either side.</summary>
        Unclassified = 0,

        /// <summary>AL, HL and NU letters and digits outside the table.</summary>
        Alphabetic,

        /// <summary>ID, plus the Hangul classes H2, H3, JL, JV and JT, which break the same way.</summary>
        Ideographic,

        /// <summary>Narrow CL, CP, EX, IS and SY: ASCII closing and trailing punctuation.</summary>
        NoStart,

        /// <summary>East Asian CL, CP, NS, EX, IS, SY, CJ and BA, which may not start a line.</summary>
        WideNoStart,

        /// <summary>Narrow OP: ASCII opening brackets.</summary>
        Opening,

        /// <summary>East Asian OP, which may not end a line.</summary>
        WideOpening,
    }

    private readonly record struct Range(int First, int Last, BreakClass Class);

    // Line_Break values of Unicode 17.0 for the East Asian blocks, mapped to
    // BreakClass and merged into sorted, non-overlapping ranges. Code points in
    // these blocks that are missing here are Unclassified or Alphabetic.
    private static readonly Range[] Ranges =
    [
        new(0x1100, 0x11FF, BreakClass.Ideographic),
        new(0x2E80, 0x2E99, BreakClass.Ideographic),
        new(0x2E9B, 0x2EF3, BreakClass.Ideographic),
        new(0x2F00, 0x2FD5, BreakClass.Ideographic),
        new(0x2FF0, 0x2FFF, BreakClass.Ideographic),
        new(0x3000, 0x3002, BreakClass.WideNoStart),
        new(0x3003, 0x3004, BreakClass.Ideographic),
        new(0x3005, 0x3005, BreakClass.WideNoStart),
        new(0x3006, 0x3007, BreakClass.Ideographic),
        new(0x3008, 0x3008, BreakClass.WideOpening),
        new(0x3009, 0x3009, BreakClass.WideNoStart),
        new(0x300A, 0x300A, BreakClass.WideOpening),
        new(0x300B, 0x300B, BreakClass.WideNoStart),
        new(0x300C, 0x300C, BreakClass.WideOpening),
        new(0x300D, 0x300D, BreakClass.WideNoStart),
        new(0x300E, 0x300E, BreakClass.WideOpening),
        new(0x300F, 0x300F, BreakClass.WideNoStart),
        new(0x3010, 0x3010, BreakClass.WideOpening),
        new(0x3011, 0x3011, BreakClass.WideNoStart),
        new(0x3012, 0x3013, BreakClass.Ideographic),
        new(0x3014, 0x3014, BreakClass.WideOpening),
        new(0x3015, 0x3015, BreakClass.WideNoStart),
        new(0x3016, 0x3016, BreakClass.WideOpening),
        new(0x3017, 0x3017, BreakClass.WideNoStart),
        new(0x3018, 0x3018, BreakClass.WideOpening),
        new(0x3019, 0x3019, BreakClass.WideNoStart),
        new(0x301A, 0x301A, BreakClass.WideOpening),
        new(0x301B, 0x301C, BreakClass.WideNoStart),
        new(0x301D, 0x301D, BreakClass.WideOpening),
        new(0x301E, 0x301F, BreakClass.WideNoStart),
        new(0x3020, 0x3029, BreakClass.Ideographic),
        new(0x3030, 0x3034, BreakClass.Ideographic),
        new(0x3036, 0x303A, BreakClass.Ideographic),
        new(0x303B, 0x303C, BreakClass.WideNoStart),
        new(0x303D, 0x303F, BreakClass.Ideographic),
        new(0x3041, 0x3041, BreakClass.WideNoStart),
        new(0x3042, 0x3042, BreakClass.Ideographic),
        new(0x3043, 0x3043, BreakClass.WideNoStart),
        new(0x3044, 0x3044, BreakClass.Ideographic),
        new(0x3045, 0x3045, BreakClass.WideNoStart),
        new(0x3046, 0x3046, BreakClass.Ideographic),
        new(0x3047, 0x3047, BreakClass.WideNoStart),
        new(0x3048, 0x3048, BreakClass.Ideographic),
        new(0x3049, 0x3049, BreakClass.WideNoStart),
        new(0x304A, 0x3062, BreakClass.Ideographic),
        new(0x3063, 0x3063, BreakClass.WideNoStart),
        new(0x3064, 0x3082, BreakClass.Ideographic),
        new(0x3083, 0x3083, BreakClass.WideNoStart),
        new(0x3084, 0x3084, BreakClass.Ideographic),
        new(0x3085, 0x3085, BreakClass.WideNoStart),
        new(0x3086, 0x3086, BreakClass.Ideographic),
        new(0x3087, 0x3087, BreakClass.WideNoStart),
        new(0x3088, 0x308D, BreakClass.Ideographic),
        new(0x308E, 0x308E, BreakClass.WideNoStart),
        new(0x308F, 0x3094, BreakClass.Ideographic),
        new(0x3095, 0x3096, BreakClass.WideNoStart),
        new(0x309B, 0x309E, BreakClass.WideNoStart),
        new(0x309F, 0x309F, BreakClass.Ideographic),
        new(0x30A0, 0x30A1, BreakClass.WideNoStart),
        new(0x30A2, 0x30A2, BreakClass.Ideographic),
        new(0x30A3, 0x30A3, BreakClass.WideNoStart),
        new(0x30A4, 0x30A4, BreakClass.Ideographic),
        new(0x30A5, 0x30A5, BreakClass.WideNoStart),
        new(0x30A6, 0x30A6, BreakClass.Ideographic),
        new(0x30A7, 0x30A7, BreakClass.WideNoStart),
        new(0x30A8, 0x30A8, BreakClass.Ideographic),
        new(0x30A9, 0x30A9, BreakClass.WideNoStart),
        new(0x30AA, 0x30C2, BreakClass.Ideographic),
        new(0x30C3, 0x30C3, BreakClass.WideNoStart),
        new(0x30C4, 0x30E2, BreakClass.Ideographic),
        new(0x30E3, 0x30E3, BreakClass.WideNoStart),
        new(0x30E4, 0x30E4, BreakClass.Ideographic),
        new(0x30E5, 0x30E5, BreakClass.WideNoStart),
        new(0x30E6, 0x30E6, BreakClass.Ideographic),
        new(0x30E7, 0x30E7, BreakClass.WideNoStart),
        new(0x30E8, 0x30ED, BreakClass.Ideographic),
        new(0x30EE, 0x30EE, BreakClass.WideNoStart),
        new(0x30EF, 0x30F4, BreakClass.Ideographic),
        new(0x30F5, 0x30F6, BreakClass.WideNoStart),
        new(0x30F7, 0x30FA, BreakClass.Ideographic),
        new(0x30FB, 0x30FE, BreakClass.WideNoStart),
        new(0x30FF, 0x30FF, BreakClass.Ideographic),
        new(0x3105, 0x312F, BreakClass.Ideographic),
        new(0x3131, 0x318E, BreakClass.Ideographic),
        new(0x3190, 0x31E5, BreakClass.Ideographic),
        new(0x31EF, 0x31EF, BreakClass.Ideographic),
        new(0x31F0, 0x31FF, BreakClass.WideNoStart),
        new(0x3200, 0x321E, BreakClass.Ideographic),
        new(0x3220, 0x3247, BreakClass.Ideographic),
        new(0x3250, 0x4DBF, BreakClass.Ideographic),
        new(0x4E00, 0xA014, BreakClass.Ideographic),
        new(0xA015, 0xA015, BreakClass.WideNoStart),
        new(0xA016, 0xA48C, BreakClass.Ideographic),
        new(0xA490, 0xA4C6, BreakClass.Ideographic),
        new(0xA960, 0xA97C, BreakClass.Ideographic),
        new(0xAC00, 0xD7A3, BreakClass.Ideographic),
        new(0xD7B0, 0xD7C6, BreakClass.Ideographic),
        new(0xD7CB, 0xD7FB, BreakClass.Ideographic),
        new(0xF900, 0xFAFF, BreakClass.Ideographic),
        new(0xFE10, 0xFE16, BreakClass.WideNoStart),
        new(0xFE17, 0xFE17, BreakClass.WideOpening),
        new(0xFE18, 0xFE18, BreakClass.WideNoStart),
        new(0xFE30, 0xFE34, BreakClass.Ideographic),
        new(0xFE35, 0xFE35, BreakClass.WideOpening),
        new(0xFE36, 0xFE36, BreakClass.WideNoStart),
        new(0xFE37, 0xFE37, BreakClass.WideOpening),
        new(0xFE38, 0xFE38, BreakClass.WideNoStart),
        new(0xFE39, 0xFE39, BreakClass.WideOpening),
        new(0xFE3A, 0xFE3A, BreakClass.WideNoStart),
        new(0xFE3B, 0xFE3B, BreakClass.WideOpening),
        new(0xFE3C, 0xFE3C, BreakClass.WideNoStart),
        new(0xFE3D, 0xFE3D, BreakClass.WideOpening),
        new(0xFE3E, 0xFE3E, BreakClass.WideNoStart),
        new(0xFE3F, 0xFE3F, BreakClass.WideOpening),
        new(0xFE40, 0xFE40, BreakClass.WideNoStart),
        new(0xFE41, 0xFE41, BreakClass.WideOpening),
        new(0xFE42, 0xFE42, BreakClass.WideNoStart),
        new(0xFE43, 0xFE43, BreakClass.WideOpening),
        new(0xFE44, 0xFE44, BreakClass.WideNoStart),
        new(0xFE45, 0xFE46, BreakClass.Ideographic),
        new(0xFE47, 0xFE47, BreakClass.WideOpening),
        new(0xFE48, 0xFE48, BreakClass.WideNoStart),
        new(0xFE49, 0xFE4F, BreakClass.Ideographic),
        new(0xFE50, 0xFE50, BreakClass.WideNoStart),
        new(0xFE51, 0xFE51, BreakClass.Ideographic),
        new(0xFE52, 0xFE52, BreakClass.WideNoStart),
        new(0xFE54, 0xFE57, BreakClass.WideNoStart),
        new(0xFE58, 0xFE58, BreakClass.Ideographic),
        new(0xFE59, 0xFE59, BreakClass.WideOpening),
        new(0xFE5A, 0xFE5A, BreakClass.WideNoStart),
        new(0xFE5B, 0xFE5B, BreakClass.WideOpening),
        new(0xFE5C, 0xFE5C, BreakClass.WideNoStart),
        new(0xFE5D, 0xFE5D, BreakClass.WideOpening),
        new(0xFE5E, 0xFE5E, BreakClass.WideNoStart),
        new(0xFE5F, 0xFE66, BreakClass.Ideographic),
        new(0xFE68, 0xFE68, BreakClass.Ideographic),
        new(0xFE6B, 0xFE6B, BreakClass.Ideographic),
        new(0xFF01, 0xFF01, BreakClass.WideNoStart),
        new(0xFF02, 0xFF03, BreakClass.Ideographic),
        new(0xFF06, 0xFF07, BreakClass.Ideographic),
        new(0xFF08, 0xFF08, BreakClass.WideOpening),
        new(0xFF09, 0xFF09, BreakClass.WideNoStart),
        new(0xFF0A, 0xFF0B, BreakClass.Ideographic),
        new(0xFF0C, 0xFF0C, BreakClass.WideNoStart),
        new(0xFF0D, 0xFF0D, BreakClass.Ideographic),
        new(0xFF0E, 0xFF0E, BreakClass.WideNoStart),
        new(0xFF0F, 0xFF19, BreakClass.Ideographic),
        new(0xFF1A, 0xFF1B, BreakClass.WideNoStart),
        new(0xFF1C, 0xFF1E, BreakClass.Ideographic),
        new(0xFF1F, 0xFF1F, BreakClass.WideNoStart),
        new(0xFF20, 0xFF3A, BreakClass.Ideographic),
        new(0xFF3B, 0xFF3B, BreakClass.WideOpening),
        new(0xFF3C, 0xFF3C, BreakClass.Ideographic),
        new(0xFF3D, 0xFF3D, BreakClass.WideNoStart),
        new(0xFF3E, 0xFF5A, BreakClass.Ideographic),
        new(0xFF5B, 0xFF5B, BreakClass.WideOpening),
        new(0xFF5C, 0xFF5C, BreakClass.Ideographic),
        new(0xFF5D, 0xFF5D, BreakClass.WideNoStart),
        new(0xFF5E, 0xFF5E, BreakClass.Ideographic),
        new(0xFF5F, 0xFF5F, BreakClass.WideOpening),
        new(0xFF60, 0xFF61, BreakClass.WideNoStart),
        new(0xFF62, 0xFF62, BreakClass.WideOpening),
        new(0xFF63, 0xFF65, BreakClass.WideNoStart),
        new(0xFF66, 0xFF66, BreakClass.Ideographic),
        new(0xFF67, 0xFF70, BreakClass.WideNoStart),
        new(0xFF71, 0xFF9D, BreakClass.Ideographic),
        new(0xFF9E, 0xFF9F, BreakClass.WideNoStart),
        new(0xFFA0, 0xFFBE, BreakClass.Ideographic),
        new(0xFFC2, 0xFFC7, BreakClass.Ideographic),
        new(0xFFCA, 0xFFCF, BreakClass.Ideographic),
        new(0xFFD2, 0xFFD7, BreakClass.Ideographic),
        new(0xFFDA, 0xFFDC, BreakClass.Ideographic),
        new(0xFFE2, 0xFFE4, BreakClass.Ideographic),
        new(0x1B000, 0x1B122, BreakClass.Ideographic),
        new(0x1B132, 0x1B132, BreakClass.WideNoStart),
        new(0x1B150, 0x1B152, BreakClass.WideNoStart),
        new(0x1B155, 0x1B155, BreakClass.WideNoStart),
        new(0x1B164, 0x1B167, BreakClass.WideNoStart),
        new(0x1B170, 0x1B2FB, BreakClass.Ideographic),
        new(0x20000, 0x2FFFD, BreakClass.Ideographic),
        new(0x30000, 0x3FFFD, BreakClass.Ideographic),
    ];
}
