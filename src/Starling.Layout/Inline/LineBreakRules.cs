// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Inline;

internal enum CharacterWrapping { Normal = 0, KeepAll, BreakAll, Anywhere, NormalLoose, KeepAllLoose }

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
    {
        if (style?.Get(PropertyId.LineBreak) is CssKeyword { Name: "anywhere" })
        {
            return CharacterWrapping.Anywhere;
        }

        var loose = style?.Get(PropertyId.LineBreak) is CssKeyword { Name: "loose" };
        return style?.Get(PropertyId.WordBreak) switch
        {
            CssKeyword { Name: "break-all" } => CharacterWrapping.BreakAll,
            CssKeyword { Name: "keep-all" } => loose ? CharacterWrapping.KeepAllLoose : CharacterWrapping.KeepAll,
            _ => loose ? CharacterWrapping.NormalLoose : CharacterWrapping.Normal,
        };
    }

    // CSS Text 3 §§5.2–5.3: anywhere permits all typographic unit boundaries.
    // Break-all treats alphabetic and numeric units like ideographs while
    // retaining the existing prohibitions around punctuation.
    public static bool CanBreakAfterUnit(ReadOnlySpan<char> text, int unitStart, int next, CharacterWrapping wrapping)
        => next < text.Length && (wrapping == CharacterWrapping.Anywhere
            || IsBreakBetween(AsIdeographic(CodePointStartingAt(text, unitStart)), AsIdeographic(CodePointStartingAt(text, next))));

    private static BreakClass AsIdeographic(int codePoint)
    {
        var kind = Classify(codePoint);
        return kind is BreakClass.Alphabetic or BreakClass.ConditionalStarter ? BreakClass.Ideographic : kind;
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
    /// <c>text[index]</c>. With <c>word-break: keep-all</c> (CSS Text 3 §5.2)
    /// breaks between two letters or ideographs are suppressed, but breaks next
    /// to punctuation remain. With <c>line-break: loose</c>
    /// (CSS Text 3 §5.3) a conditional Japanese starter may begin a line.
    /// Never splits a surrogate pair.
    /// </summary>
    public static bool IsBreakBetweenCharacters(ReadOnlySpan<char> text, int index, CharacterWrapping wrapping)
    {
        if (index <= 0 || index >= text.Length)
        {
            return false;
        }

        var next = text[index];
        var previous = text[index - 1];

        // An ASCII pair has no break of its own unless one side is the
        // break-after vertical line. This keeps the common Latin case out of
        // the range searches.
        if (next < 0x80 && previous < 0x80 && next != '|' && previous != '|')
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
        // their break class is a conditional starter.
        if (wrapping is CharacterWrapping.KeepAll or CharacterWrapping.KeepAllLoose
            && IsLetterOrDigit(beforeCodePoint) && IsLetterOrDigit(afterCodePoint))
        {
            return false;
        }

        var before = Classify(beforeCodePoint);
        var after = Classify(afterCodePoint);
        if (wrapping is CharacterWrapping.NormalLoose or CharacterWrapping.KeepAllLoose)
        {
            if (before == BreakClass.ConditionalStarter)
            {
                before = BreakClass.Ideographic;
            }

            if (after == BreakClass.ConditionalStarter)
            {
                after = BreakClass.Ideographic;
            }
        }

        return IsBreakBetween(before, after);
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
            || IsBreakBetweenCharacters(text, beforeTail.Length, wrapping);
    }

    /// <summary>
    /// The pair rules. A break is never allowed before a character that may
    /// not start a line (LB7, LB13, LB21 with an unresolved CJ treated as NS)
    /// or after one that may not end a line (LB14). Otherwise it is allowed
    /// after an ideograph, a break-after character or a zero width space, or
    /// before an ideograph or opening punctuation (LB31); narrow pairs such as
    /// "a,b" or "f(x)" keep their behavior.
    /// </summary>
    private static bool IsBreakBetween(BreakClass before, BreakClass after)
    {
        if (after is BreakClass.Unclassified or BreakClass.NoStart or BreakClass.WideNoStart
            or BreakClass.ConditionalStarter or BreakClass.BreakAfter or BreakClass.ZeroWidth)
        {
            return false;
        }

        if (before is BreakClass.Unclassified or BreakClass.Opening or BreakClass.WideOpening)
        {
            return false;
        }

        return before is BreakClass.Ideographic or BreakClass.WideNoStart or BreakClass.ConditionalStarter
                or BreakClass.BreakAfter or BreakClass.ZeroWidth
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
        if (codePoint >= FirstConditionalStarter && FindRange(ConditionalStarterRanges, codePoint) is not null)
        {
            return BreakClass.ConditionalStarter;
        }

        if (codePoint >= FirstEastAsian && FindRange(Ranges, codePoint) is { } range)
        {
            return range.Class;
        }

        if (FindRange(ExtraRanges, codePoint) is { } extra)
        {
            return extra.Class;
        }

        switch (codePoint)
        {
            case ')' or ']' or '}' or '!' or '?' or ',' or '.' or ':' or ';' or '/':
                return BreakClass.NoStart;
            case '(' or '[' or '{':
                return BreakClass.Opening;
            case '|':
                return BreakClass.BreakAfter;
            case '\u200B':
                return BreakClass.ZeroWidth;
        }

        return IsLetterOrDigit(codePoint)
            ? BreakClass.Alphabetic
            : BreakClass.Unclassified;
    }

    private static Range? FindRange(Range[] ranges, int codePoint)
    {
        var low = 0;
        var high = ranges.Length - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            var range = ranges[mid];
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

    private const int FirstConditionalStarter = 0x3041;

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

        /// <summary>Small kana and the prolonged sound mark can start a line in loose mode.</summary>
        ConditionalStarter,

        /// <summary>BA: a break is allowed after it and not before it (LB21).</summary>
        BreakAfter,

        /// <summary>ZW: a zero width space allows a break after it (LB8).</summary>
        ZeroWidth,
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

    // Line_Break values of Unicode 17.0 for the CJ class. Checked before the
    // East Asian ranges, which resolve these code points to WideNoStart.
    private static readonly Range[] ConditionalStarterRanges =
    [
        new(0x3041, 0x3041, BreakClass.ConditionalStarter),
        new(0x3043, 0x3043, BreakClass.ConditionalStarter),
        new(0x3045, 0x3045, BreakClass.ConditionalStarter),
        new(0x3047, 0x3047, BreakClass.ConditionalStarter),
        new(0x3049, 0x3049, BreakClass.ConditionalStarter),
        new(0x3063, 0x3063, BreakClass.ConditionalStarter),
        new(0x3083, 0x3083, BreakClass.ConditionalStarter),
        new(0x3085, 0x3085, BreakClass.ConditionalStarter),
        new(0x3087, 0x3087, BreakClass.ConditionalStarter),
        new(0x308E, 0x308E, BreakClass.ConditionalStarter),
        new(0x3095, 0x3096, BreakClass.ConditionalStarter),
        new(0x30A1, 0x30A1, BreakClass.ConditionalStarter),
        new(0x30A3, 0x30A3, BreakClass.ConditionalStarter),
        new(0x30A5, 0x30A5, BreakClass.ConditionalStarter),
        new(0x30A7, 0x30A7, BreakClass.ConditionalStarter),
        new(0x30A9, 0x30A9, BreakClass.ConditionalStarter),
        new(0x30C3, 0x30C3, BreakClass.ConditionalStarter),
        new(0x30E3, 0x30E3, BreakClass.ConditionalStarter),
        new(0x30E5, 0x30E5, BreakClass.ConditionalStarter),
        new(0x30E7, 0x30E7, BreakClass.ConditionalStarter),
        new(0x30EE, 0x30EE, BreakClass.ConditionalStarter),
        new(0x30F5, 0x30F6, BreakClass.ConditionalStarter),
        new(0x30FC, 0x30FC, BreakClass.ConditionalStarter),
        new(0x31F0, 0x31FF, BreakClass.ConditionalStarter),
        new(0xFF67, 0xFF70, BreakClass.ConditionalStarter),
        new(0x1B132, 0x1B132, BreakClass.ConditionalStarter),
        new(0x1B150, 0x1B152, BreakClass.ConditionalStarter),
        new(0x1B155, 0x1B155, BreakClass.ConditionalStarter),
        new(0x1B164, 0x1B167, BreakClass.ConditionalStarter),
    ];

    // Line_Break values of Unicode 17.0 for the BA, HH and OP classes outside
    // the East Asian ranges above, which take precedence where the two tables
    // overlap. HH breaks like BA under LB12a and LB21. U+002D, U+0028, U+005B,
    // U+007B, U+007C, U+00AD, U+200B and U+0009 are handled by Classify or the
    // tokenizer.
    private static readonly Range[] ExtraRanges =
    [
        new(0x00A1, 0x00A1, BreakClass.Opening),
        new(0x00BF, 0x00BF, BreakClass.Opening),
        new(0x058A, 0x058A, BreakClass.BreakAfter),
        new(0x05BE, 0x05BE, BreakClass.BreakAfter),
        new(0x0964, 0x0965, BreakClass.BreakAfter),
        new(0x0E5A, 0x0E5B, BreakClass.BreakAfter),
        new(0x0F0B, 0x0F0B, BreakClass.BreakAfter),
        new(0x0F34, 0x0F34, BreakClass.BreakAfter),
        new(0x0F3A, 0x0F3A, BreakClass.Opening),
        new(0x0F3C, 0x0F3C, BreakClass.Opening),
        new(0x0F7F, 0x0F7F, BreakClass.BreakAfter),
        new(0x0F85, 0x0F85, BreakClass.BreakAfter),
        new(0x0FBE, 0x0FBF, BreakClass.BreakAfter),
        new(0x0FD2, 0x0FD2, BreakClass.BreakAfter),
        new(0x104A, 0x104B, BreakClass.BreakAfter),
        new(0x1361, 0x1361, BreakClass.BreakAfter),
        new(0x1400, 0x1400, BreakClass.BreakAfter),
        new(0x1680, 0x1680, BreakClass.BreakAfter),
        new(0x169B, 0x169B, BreakClass.Opening),
        new(0x16EB, 0x16ED, BreakClass.BreakAfter),
        new(0x1735, 0x1736, BreakClass.BreakAfter),
        new(0x17D4, 0x17D5, BreakClass.BreakAfter),
        new(0x17D8, 0x17D8, BreakClass.BreakAfter),
        new(0x17DA, 0x17DA, BreakClass.BreakAfter),
        new(0x1804, 0x1805, BreakClass.BreakAfter),
        new(0x1B4E, 0x1B4F, BreakClass.BreakAfter),
        new(0x1B5A, 0x1B5B, BreakClass.BreakAfter),
        new(0x1B5D, 0x1B60, BreakClass.BreakAfter),
        new(0x1B7D, 0x1B7F, BreakClass.BreakAfter),
        new(0x1C3B, 0x1C3F, BreakClass.BreakAfter),
        new(0x1C7E, 0x1C7F, BreakClass.BreakAfter),
        new(0x2000, 0x2006, BreakClass.BreakAfter),
        new(0x2008, 0x200A, BreakClass.BreakAfter),
        new(0x2010, 0x2010, BreakClass.BreakAfter),
        new(0x2012, 0x2013, BreakClass.BreakAfter),
        new(0x201A, 0x201A, BreakClass.Opening),
        new(0x201E, 0x201E, BreakClass.Opening),
        new(0x2027, 0x2027, BreakClass.BreakAfter),
        new(0x2045, 0x2045, BreakClass.Opening),
        new(0x2056, 0x2056, BreakClass.BreakAfter),
        new(0x2058, 0x205B, BreakClass.BreakAfter),
        new(0x205D, 0x205F, BreakClass.BreakAfter),
        new(0x207D, 0x207D, BreakClass.Opening),
        new(0x208D, 0x208D, BreakClass.Opening),
        new(0x2308, 0x2308, BreakClass.Opening),
        new(0x230A, 0x230A, BreakClass.Opening),
        new(0x2329, 0x2329, BreakClass.Opening),
        new(0x2768, 0x2768, BreakClass.Opening),
        new(0x276A, 0x276A, BreakClass.Opening),
        new(0x276C, 0x276C, BreakClass.Opening),
        new(0x276E, 0x276E, BreakClass.Opening),
        new(0x2770, 0x2770, BreakClass.Opening),
        new(0x2772, 0x2772, BreakClass.Opening),
        new(0x2774, 0x2774, BreakClass.Opening),
        new(0x27C5, 0x27C5, BreakClass.Opening),
        new(0x27E6, 0x27E6, BreakClass.Opening),
        new(0x27E8, 0x27E8, BreakClass.Opening),
        new(0x27EA, 0x27EA, BreakClass.Opening),
        new(0x27EC, 0x27EC, BreakClass.Opening),
        new(0x27EE, 0x27EE, BreakClass.Opening),
        new(0x2800, 0x2800, BreakClass.BreakAfter),
        new(0x2983, 0x2983, BreakClass.Opening),
        new(0x2985, 0x2985, BreakClass.Opening),
        new(0x2987, 0x2987, BreakClass.Opening),
        new(0x2989, 0x2989, BreakClass.Opening),
        new(0x298B, 0x298B, BreakClass.Opening),
        new(0x298D, 0x298D, BreakClass.Opening),
        new(0x298F, 0x298F, BreakClass.Opening),
        new(0x2991, 0x2991, BreakClass.Opening),
        new(0x2993, 0x2993, BreakClass.Opening),
        new(0x2995, 0x2995, BreakClass.Opening),
        new(0x2997, 0x2997, BreakClass.Opening),
        new(0x29D8, 0x29D8, BreakClass.Opening),
        new(0x29DA, 0x29DA, BreakClass.Opening),
        new(0x29FC, 0x29FC, BreakClass.Opening),
        new(0x2CFA, 0x2CFC, BreakClass.BreakAfter),
        new(0x2CFF, 0x2CFF, BreakClass.BreakAfter),
        new(0x2D70, 0x2D70, BreakClass.BreakAfter),
        new(0x2E0E, 0x2E15, BreakClass.BreakAfter),
        new(0x2E17, 0x2E17, BreakClass.BreakAfter),
        new(0x2E18, 0x2E18, BreakClass.Opening),
        new(0x2E19, 0x2E19, BreakClass.BreakAfter),
        new(0x2E22, 0x2E22, BreakClass.Opening),
        new(0x2E24, 0x2E24, BreakClass.Opening),
        new(0x2E26, 0x2E26, BreakClass.Opening),
        new(0x2E28, 0x2E28, BreakClass.Opening),
        new(0x2E2A, 0x2E2D, BreakClass.BreakAfter),
        new(0x2E30, 0x2E31, BreakClass.BreakAfter),
        new(0x2E33, 0x2E34, BreakClass.BreakAfter),
        new(0x2E3C, 0x2E3E, BreakClass.BreakAfter),
        new(0x2E40, 0x2E40, BreakClass.BreakAfter),
        new(0x2E41, 0x2E41, BreakClass.BreakAfter),
        new(0x2E42, 0x2E42, BreakClass.Opening),
        new(0x2E43, 0x2E4A, BreakClass.BreakAfter),
        new(0x2E4C, 0x2E4C, BreakClass.BreakAfter),
        new(0x2E4E, 0x2E4F, BreakClass.BreakAfter),
        new(0x2E55, 0x2E55, BreakClass.Opening),
        new(0x2E57, 0x2E57, BreakClass.Opening),
        new(0x2E59, 0x2E59, BreakClass.Opening),
        new(0x2E5B, 0x2E5B, BreakClass.Opening),
        new(0x2E5D, 0x2E5D, BreakClass.BreakAfter),
        new(0xA4FE, 0xA4FF, BreakClass.BreakAfter),
        new(0xA60D, 0xA60D, BreakClass.BreakAfter),
        new(0xA60F, 0xA60F, BreakClass.BreakAfter),
        new(0xA6F3, 0xA6F7, BreakClass.BreakAfter),
        new(0xA8CE, 0xA8CF, BreakClass.BreakAfter),
        new(0xA92E, 0xA92F, BreakClass.BreakAfter),
        new(0xA9C7, 0xA9C9, BreakClass.BreakAfter),
        new(0xA9CF, 0xA9CF, BreakClass.BreakAfter),
        new(0xAA40, 0xAA42, BreakClass.BreakAfter),
        new(0xAA44, 0xAA4B, BreakClass.BreakAfter),
        new(0xAA5D, 0xAA5F, BreakClass.BreakAfter),
        new(0xAAF0, 0xAAF1, BreakClass.BreakAfter),
        new(0xABEB, 0xABEB, BreakClass.BreakAfter),
        new(0xFD3F, 0xFD3F, BreakClass.Opening),
        new(0x10100, 0x10102, BreakClass.BreakAfter),
        new(0x1039F, 0x1039F, BreakClass.BreakAfter),
        new(0x103D0, 0x103D0, BreakClass.BreakAfter),
        new(0x10857, 0x10857, BreakClass.BreakAfter),
        new(0x1091F, 0x1091F, BreakClass.BreakAfter),
        new(0x10A50, 0x10A57, BreakClass.BreakAfter),
        new(0x10AF0, 0x10AF5, BreakClass.BreakAfter),
        new(0x10B39, 0x10B3F, BreakClass.BreakAfter),
        new(0x10D6E, 0x10D6E, BreakClass.BreakAfter),
        new(0x10EAD, 0x10EAD, BreakClass.BreakAfter),
        new(0x10ED0, 0x10ED0, BreakClass.BreakAfter),
        new(0x11047, 0x11048, BreakClass.BreakAfter),
        new(0x110BE, 0x110C1, BreakClass.BreakAfter),
        new(0x11140, 0x11143, BreakClass.BreakAfter),
        new(0x111C5, 0x111C6, BreakClass.BreakAfter),
        new(0x111C8, 0x111C8, BreakClass.BreakAfter),
        new(0x111DD, 0x111DF, BreakClass.BreakAfter),
        new(0x11238, 0x11239, BreakClass.BreakAfter),
        new(0x1123B, 0x1123C, BreakClass.BreakAfter),
        new(0x112A9, 0x112A9, BreakClass.BreakAfter),
        new(0x1133D, 0x1133D, BreakClass.BreakAfter),
        new(0x1135D, 0x1135D, BreakClass.BreakAfter),
        new(0x1144B, 0x1144E, BreakClass.BreakAfter),
        new(0x1145A, 0x1145B, BreakClass.BreakAfter),
        new(0x115C2, 0x115C3, BreakClass.BreakAfter),
        new(0x115C9, 0x115D7, BreakClass.BreakAfter),
        new(0x11641, 0x11642, BreakClass.BreakAfter),
        new(0x1173C, 0x1173E, BreakClass.BreakAfter),
        new(0x11944, 0x11946, BreakClass.BreakAfter),
        new(0x11A41, 0x11A44, BreakClass.BreakAfter),
        new(0x11A9A, 0x11A9C, BreakClass.BreakAfter),
        new(0x11AA1, 0x11AA2, BreakClass.BreakAfter),
        new(0x11C41, 0x11C45, BreakClass.BreakAfter),
        new(0x11EF2, 0x11EF2, BreakClass.BreakAfter),
        new(0x11EF7, 0x11EF8, BreakClass.BreakAfter),
        new(0x11F43, 0x11F44, BreakClass.BreakAfter),
        new(0x11FFF, 0x11FFF, BreakClass.BreakAfter),
        new(0x12470, 0x12474, BreakClass.BreakAfter),
        new(0x13258, 0x1325A, BreakClass.Opening),
        new(0x13286, 0x13286, BreakClass.Opening),
        new(0x13288, 0x13288, BreakClass.Opening),
        new(0x13379, 0x13379, BreakClass.Opening),
        new(0x1342F, 0x1342F, BreakClass.Opening),
        new(0x13437, 0x13437, BreakClass.Opening),
        new(0x1343C, 0x1343C, BreakClass.Opening),
        new(0x1343E, 0x1343E, BreakClass.Opening),
        new(0x145CE, 0x145CE, BreakClass.Opening),
        new(0x16A6E, 0x16A6F, BreakClass.BreakAfter),
        new(0x16AF5, 0x16AF5, BreakClass.BreakAfter),
        new(0x16B37, 0x16B39, BreakClass.BreakAfter),
        new(0x16B44, 0x16B44, BreakClass.BreakAfter),
        new(0x16D6E, 0x16D6F, BreakClass.BreakAfter),
        new(0x16E97, 0x16E98, BreakClass.BreakAfter),
        new(0x1BC9F, 0x1BC9F, BreakClass.BreakAfter),
        new(0x1DA87, 0x1DA8A, BreakClass.BreakAfter),
        new(0x1E95E, 0x1E95F, BreakClass.Opening),
    ];
}
