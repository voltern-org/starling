// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;

namespace Starling.Dom;

// CSS Text 4 §2.1. Rendered DOM text and glyph layout must share the
// same casing, width, kana and mathematical italic mappings.
[Flags]
internal enum TransformMode
{
    None = 0,
    Uppercase = 1,
    Lowercase = 2,
    Capitalize = 3,
    Case = 3,
    FullWidth = 4,
    FullSizeKana = 8,
    MathAuto = 16,
    FixedLength = 32,
    Normalize = 64,
    Narrow = 128,
    Turkic = 256,
    Lithuanian = 512,
    Dutch = 768,
    Greek = 1024,
    Language = 1792,
    InsideWord = 2048,
    CasedBefore = 4096,
    CasedAfter = 8192,
    CollapseSpaces = 16384,
    PreserveBreaks = 32768,
    SegmentBreaks = 65536,
    WideBefore = 131072,
    ZeroWidthBefore = 262144,
    WideAfter = 524288,
    ZeroWidthAfter = 1048576,
}

internal static class CharacterTransform
{
    internal static TransformMode Keyword(ReadOnlySpan<char> name) => name switch
    {
        "uppercase" => TransformMode.Uppercase,
        "lowercase" => TransformMode.Lowercase,
        "capitalize" => TransformMode.Capitalize,
        "full-width" => TransformMode.FullWidth,
        "full-size-kana" => TransformMode.FullSizeKana,
        "math-auto" => TransformMode.MathAuto,
        _ => TransformMode.None,
    };

    internal static TransformMode Language(Element? element)
    {
        if (element is null)
        {
            return TransformMode.None;
        }
        var tag = HtmlLanguage.Resolve(element).AsSpan();
        if (tag.Length < 2 || tag.Length > 2 && tag[2] != '-')
        {
            return TransformMode.None;
        }
        var language = tag[..2];
        if (language.Equals("tr", StringComparison.OrdinalIgnoreCase) || language.Equals("az", StringComparison.OrdinalIgnoreCase))
        {
            return TransformMode.Turkic;
        }
        if (language.Equals("lt", StringComparison.OrdinalIgnoreCase))
        {
            return TransformMode.Lithuanian;
        }
        if (language.Equals("nl", StringComparison.OrdinalIgnoreCase))
        {
            return TransformMode.Dutch;
        }
        return language.Equals("el", StringComparison.OrdinalIgnoreCase) ? TransformMode.Greek : TransformMode.None;
    }

    internal static TransformMode Context(ReadOnlySpan<char> adjacent, bool before)
    {
        for (var i = 0; i < adjacent.Length;)
        {
            var code = (int)(before ? adjacent[^(i + 1)] : adjacent[i]);
            i++;
            if (before && char.IsLowSurrogate((char)code) && i < adjacent.Length && char.IsHighSurrogate(adjacent[^(i + 1)]))
            {
                code = char.ConvertToUtf32(adjacent[^(i + 1)], (char)code);
                i++;
            }
            else if (!before && char.IsHighSurrogate((char)code) && i < adjacent.Length && char.IsLowSurrogate(adjacent[i]))
            {
                code = char.ConvertToUtf32((char)code, adjacent[i++]);
            }

            var flags = Properties(code);
            if ((flags & 2) != 0)
            {
                continue;
            }
            if ((flags & 1) != 0)
            {
                return before ? TransformMode.CasedBefore | TransformMode.InsideWord : TransformMode.CasedAfter;
            }
            return before && (flags & 32) != 0 ? TransformMode.InsideWord : TransformMode.None;
        }
        return TransformMode.None;
    }

    internal static TransformMode SegmentContext(ReadOnlySpan<char> adjacent, bool before)
    {
        adjacent = adjacent.Trim(" \t\r\n");
        if (adjacent.IsEmpty)
        {
            return TransformMode.None;
        }
        var i = before ? adjacent.Length - 1 : 0;
        if (i > 0 && char.IsLowSurrogate(adjacent[i]) && char.IsHighSurrogate(adjacent[i - 1]))
        {
            i--;
        }
        var c = Next(adjacent, ref i);
        return c == 0x200b ? before ? TransformMode.ZeroWidthBefore : TransformMode.ZeroWidthAfter
            : c >= 128 && Properties(c) >= 128 ? before ? TransformMode.WideBefore : TransformMode.WideAfter
            : TransformMode.None;
    }

    internal static string Apply(string source, TransformMode mode, List<int>? indices = null)
    {
        indices?.Clear();
        if (source.Length == 0)
        {
            return source;
        }
        if ((mode & TransformMode.MathAuto) != 0 && source.Length != 1)
        {
            mode &= ~TransformMode.MathAuto;
        }
        if ((mode & ~(TransformMode.FixedLength | TransformMode.Normalize)) == 0 &&
            ((mode & TransformMode.Normalize) == 0 || !source.AsSpan().ContainsAny("\r\v\f\u0085")))
        {
            if (indices is not null)
            {
                indices.EnsureCapacity(source.Length);
                for (var i = 0; i < source.Length; i++)
                {
                    indices.Add(i);
                }
            }
            return source;
        }

        // The common ASCII path and fixed-length editing path write directly
        // into the result. For other strings, measure before allocating.
        var length = (mode & TransformMode.FixedLength) != 0 ||
            (mode & (TransformMode.MathAuto | TransformMode.CollapseSpaces | TransformMode.SegmentBreaks)) == 0 && System.Text.Ascii.IsValid(source)
            ? source.Length : Convert(source, mode, [], []);
        if (indices is not null)
        {
            CollectionsMarshal.SetCount(indices, length);
        }
        return string.Create(length, (source, mode, indices), static (output, state) =>
        {
            var count = Convert(state.source, state.mode, output, CollectionsMarshal.AsSpan(state.indices));
            if (count != output.Length)
            {
                throw new InvalidOperationException("Text conversion and measurement disagree.");
            }
        });
    }

    private static int Convert(ReadOnlySpan<char> source, TransformMode mode, Span<char> output, Span<int> indices)
    {
#if STARLING_BLOOD_ENGINE
        if (Codecs.BloodNative.TextTransform(source, (int)mode, TextTransformData.Mapping, TextTransformData.Sequences,
            TextTransformData.Properties, output, indices) is { } count)
        {
            return count;
        }
#endif
        return Portable(source, mode, output, indices);
    }

    private static int Mapping(int code, int kind)
    {
        if (kind == 0)
        {
            return code;
        }
        var key = (kind << 21) + code;
        var table = TextTransformData.Mapping;
        var lo = 0;
        var hi = table.Length / 3;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            var i = mid * 3;
            if (key < table[i])
            {
                hi = mid;
            }
            else if (key > table[i + 1])
            {
                lo = mid + 1;
            }
            else
            {
                var value = table[i + 2];
                return value < 0 ? value : value + key - table[i];
            }
        }
        return code;
    }

    private static int Properties(int code)
    {
        var changes = TextTransformData.Properties;
        var lo = 0;
        var hi = changes.Length;
        while (lo + 1 < hi)
        {
            var mid = (lo + hi) / 2;
            if (changes[mid] >> 8 <= code)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }
        return changes[lo] & 255;
    }

    private static int Next(ReadOnlySpan<char> source, ref int index)
    {
        var c = source[index++];
        return char.IsHighSurrogate(c) && index < source.Length && char.IsLowSurrogate(source[index])
            ? char.ConvertToUtf32(c, source[index++]) : c;
    }

    private static int Above(ReadOnlySpan<char> source, int index)
    {
        while (index < source.Length)
        {
            var code = Next(source, ref index);
            var properties = Properties(code);
            if ((properties & 8) != 0)
            {
                return code;
            }
            if ((properties & 16) == 0)
            {
                break;
            }
        }
        return 0;
    }

    private static bool CasedAfter(ReadOnlySpan<char> source, int index, TransformMode mode)
    {
        while (index < source.Length)
        {
            var flags = Properties(Next(source, ref index));
            if ((flags & 2) == 0)
            {
                return (flags & 1) != 0;
            }
        }
        return (mode & TransformMode.CasedAfter) != 0;
    }

    private static int Portable(ReadOnlySpan<char> source, TransformMode mode, Span<char> output, Span<int> indices)
    {
        var casing = mode & TransformMode.Case;
        var width = (mode & TransformMode.Narrow) != 0 ? 7 : (mode & TransformMode.FullWidth) != 0 ? 4 : 0;
        var language = mode & TransformMode.Language;
        var fixedLength = (mode & TransformMode.FixedLength) != 0;
        var collapse = !fixedLength && (mode & TransformMode.CollapseSpaces) != 0;
        var segments = !fixedLength && (mode & TransformMode.SegmentBreaks) != 0;
        var space = false;
        var stressed = false;
        var wordStart = (mode & TransformMode.InsideWord) == 0;
        var cased = (mode & TransformMode.CasedBefore) != 0;
        var dutch = false;
        var greek = false;
        var dot = false;
        var written = 0;
        Span<int> scalars = stackalloc int[3];
        for (var i = 0; i < source.Length;)
        {
            var start = i;
            var c = Next(source, ref i);
            if (segments && c is ' ' or '\t' or '\n' or '\r')
            {
                var line = c is '\n' or '\r';
                while (i < source.Length && source[i] is ' ' or '\t' or '\n' or '\r')
                {
                    line |= source[i++] is '\n' or '\r';
                }
                if (line)
                {
                    var left = start == 0 ? mode & (TransformMode.WideBefore | TransformMode.ZeroWidthBefore)
                        : SegmentContext(source[..start], before: true);
                    var right = i == source.Length ? mode & (TransformMode.WideAfter | TransformMode.ZeroWidthAfter)
                        : SegmentContext(source[i..], before: false);
                    if (left == TransformMode.ZeroWidthBefore || right == TransformMode.ZeroWidthAfter ||
                        left == TransformMode.WideBefore && right == TransformMode.WideAfter)
                    {
                        continue;
                    }
                }
                c = ' ';
            }
            if (collapse)
            {
                if (c is ' ' or '\t' || (mode & TransformMode.PreserveBreaks) == 0 && c is '\n' or '\r')
                {
                    if (space)
                    {
                        continue;
                    }
                    space = true;
                    c = ' ';
                }
                else
                {
                    space = false;
                }
            }
            if ((mode & TransformMode.Normalize) != 0)
            {
                c = c switch { 13 => 32, 11 or 12 => c + 0x2400, 0x85 => 0x2424, _ => c };
            }
            var flags = casing == TransformMode.None ? 0 : Properties(c);
            var kind = casing == TransformMode.Capitalize && (!wordStart && !dutch || (flags & 32) == 0) ? TransformMode.None : casing;
            var upper = kind is TransformMode.Uppercase or TransformMode.Capitalize;
            var lower = kind == TransformMode.Lowercase;
            var skip = false;
            var count = 1;
            var a = c;
            if ((mode & TransformMode.MathAuto) != 0 && source.Length == 1)
            {
                a = Mapping(c, 6);
            }
            else if (language == TransformMode.Turkic && lower && c is 'I' or 'İ')
            {
                a = c == 'İ' || Above(source, i) == 0x307 ? 'i' : 'ı';
            }
            else if (language == TransformMode.Turkic && upper && c == 'i')
            {
                a = 'İ';
            }
            else if (c == 0x307 && dot && !fixedLength)
            {
                skip = true;
            }
            else if (language == TransformMode.Lithuanian && lower && !fixedLength && c is 'I' or 'J' or 'Į' && Above(source, i) != 0)
            {
                a = Mapping(c, 2);
                scalars[count++] = 0x307;
            }
            else if (language == TransformMode.Lithuanian && lower && !fixedLength && c is 'Ì' or 'Í' or 'Ĩ')
            {
                a = 'i';
                scalars[count++] = 0x307;
                scalars[count++] = c switch { 'Ì' => 0x300, 'Í' => 0x301, _ => 0x303 };
            }
            else if (c == 'Σ' && lower && cased && !CasedAfter(source, i, mode))
            {
                a = 'ς';
            }
            else if (language == TransformMode.Greek && kind == TransformMode.Uppercase && stressed && c is 'ι' or 'Ι' or 'υ' or 'Υ')
            {
                a = c is 'ι' or 'Ι' ? 'Ϊ' : 'Ϋ';
            }
            else if (language == TransformMode.Greek && kind == TransformMode.Uppercase && greek && !fixedLength && c is 0x300 or 0x301 or 0x342)
            {
                skip = true;
            }
            else
            {
                a = Mapping(c, (int)kind);
                if (language == TransformMode.Greek && kind == TransformMode.Uppercase && c is >= 0x370 and <= 0x3ff or >= 0x1f00 and <= 0x1fff)
                {
                    var tailored = Mapping(c, 8);
                    if (tailored != c && !(c == 'ή' && !cased && !CasedAfter(source, i, mode)))
                    {
                        a = tailored;
                    }
                }
            }
            if (casing != TransformMode.None)
            {
                if ((flags & 2) == 0)
                {
                    cased = (flags & 1) != 0;
                }
                if ((flags & 16) == 0 || (flags & 8) != 0)
                {
                    dot = language == TransformMode.Turkic && lower && c == 'I'
                        || language == TransformMode.Lithuanian && upper && (flags & 4) != 0;
                }
                if ((flags & 16) == 0)
                {
                    greek = c is >= 0x370 and <= 0x3ff or >= 0x1f00 and <= 0x1fff;
                    stressed = c is 'ά' or 'έ' or 'ή' or 'ί' or 'ό' or 'ύ' or 'ώ' or 'Ά' or 'Έ' or 'Ή' or 'Ί' or 'Ό' or 'Ύ' or 'Ώ';
                }
                else if (greek && c == 0x301)
                {
                    stressed = true;
                }
                dutch = language == TransformMode.Dutch && kind == TransformMode.Capitalize && c is 'I' or 'i'
                    && i < source.Length && source[i] is 'J' or 'j';
                if ((flags & 33) != 0)
                {
                    wordStart = false;
                }
                else if ((flags & 64) != 0)
                {
                    if (c is not (0x27 or 0x2019 or '.' or ':' or '·'))
                    {
                        wordStart = true;
                    }
                }
                else if ((flags & 2) == 0)
                {
                    wordStart = false;
                }
            }

            if (skip)
            {
                continue;
            }
            if (a < 0 && !fixedLength)
            {
                var expansion = TextTransformData.Sequences.Slice(-1 - a, 3);
                expansion.CopyTo(scalars);
                count = expansion[2] == 0 ? 2 : 3;
            }
            else
            {
                scalars[0] = a < 0 ? c : a;
            }

            foreach (var value in scalars[..count])
            {
                var scalar = Mapping(value, width);
                if ((mode & TransformMode.FullSizeKana) != 0)
                {
                    scalar = Mapping(scalar, 5);
                }
                if (fixedLength && scalar >= 0x10000 != (c >= 0x10000))
                {
                    scalar = c;
                }
                var pair = scalar >= 0x10000;
                if (!output.IsEmpty)
                {
                    output[written] = pair ? (char)(0xd800 + ((scalar - 0x10000) >> 10)) : (char)scalar;
                    if (pair)
                    {
                        output[written + 1] = (char)(0xdc00 + (scalar & 1023));
                    }
                }
                if (!indices.IsEmpty)
                {
                    indices[written] = start;
                    if (pair)
                    {
                        indices[written + 1] = i - start == 2 ? start + 1 : start;
                    }
                }
                written = checked(written + (pair ? 2 : 1));
            }
        }
        return written;
    }
}
