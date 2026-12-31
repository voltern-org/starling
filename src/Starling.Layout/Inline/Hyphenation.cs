// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Layout.Inline;

// Keep all break offsets relative to the complete word. Rechecking the
// remaining suffix as a new word can invent breaks at the new left edge.
internal sealed class Hyphenation(string word, int[] offsets, string? mark, int limit, double following = 0)
{
    internal string Word { get; } = word;
    internal int[] Offsets { get; } = offsets;
    internal string? Mark { get; } = mark;
    internal int Limit { get; } = limit;
    internal double Following { get; } = following;
    internal int Start { get; set; }
    internal int Next { get; set; }

    internal Hyphenation Restart() => new(Word, Offsets, Mark, Limit, Following);

    // CSS Text 3 §5.6. Cursive letters retain their joining forms
    // across a soft break even if the inserted mark is not cursive.
    internal bool JoinsAt(int index)
    {
        if (index <= 0 || index >= Word.Length || Word[index - 1] < '\u0300' || Word[index] < '\u0300')
        {
            return false;
        }
        var left = CursiveJoining.Of(Word.AsSpan(0, index));
        return left.IsCursive && left.ConnectsTo(CursiveJoining.Of(Word.AsSpan(index)));
    }

    internal static Hyphenation? Create(TextBox owner, ComputedStyle? block, string word, string? source, int consecutive)
    {
        var style = owner.Style ?? block;
        var mode = style?.Get(PropertyId.Hyphens) as CssKeyword;
        if (mode?.Name == "none" || word.Length < 2 || (source is null && mode?.Name != "auto"))
        {
            return null;
        }

        var limit = Count(block?.Get(PropertyId.HyphenateLimitLines), int.MaxValue);
        if (consecutive >= limit)
        {
            return null;
        }

        var minimum = 5;
        var before = 2;
        var after = 2;
        if (source is null)
        {
            var language = owner.TextNode?.ParentNode as Element ?? owner.Element ?? owner.Parent?.Element;
            if (language is null || !IsEnglish(HtmlLanguage.Resolve(language)))
            {
                return null;
            }

            var limits = style?.Get(PropertyId.HyphenateLimitChars);
            if (limits is CssValueList { Values: [var total, var left, ..] } list)
            {
                minimum = Count(total, 5);
                before = Count(left, 2);
                after = list.Values.Count == 3 ? Count(list.Values[2], 2) : before;
            }
            else
            {
                minimum = Count(limits, 5);
            }
            if (word.Length < minimum || word.Length - before < after)
            {
                return null;
            }
        }

        var text = source ?? word;
        var points = new byte[text.Length + 1];
#if STARLING_BLOOD_ENGINE
        var native = source is null
            ? AmericanEnglish.Index is { } index && Starling.Codecs.BloodNative.TryHyphenPoints(
                text, AmericanEnglish.Patterns, index, points, minimum, before, after)
            : Starling.Codecs.BloodNative.TryHyphenPoints(text, [], [], points, minimum, before, after);
        if (!native)
        {
            Array.Clear(points);
            FindPoints(text, points, source is not null, minimum, before, after);
        }
#else
        FindPoints(text, points, source is not null, minimum, before, after);
#endif
        var count = points.AsSpan(1, word.Length - 1).Count((byte)1);
        if (count == 0)
        {
            return null;
        }

        var offsets = new int[count];
        var next = 0;
        for (var i = 1; i < word.Length; i++)
        {
            if (points[i] == 1 && !char.IsLowSurrogate(word[i]) && CharUnicodeInfo.GetUnicodeCategory(word, i)
                is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark))
            {
                offsets[next++] = i;
            }
        }
        if (next == 0)
        {
            return null;
        }
        var mark = (style?.Get(PropertyId.HyphenateCharacter) as CssString)?.Value;
        return new Hyphenation(word, next == count ? offsets : offsets[..next], mark, limit);

        static int Count(CssValue? value, int fallback)
            => value is CssNumber number ? (int)Math.Clamp(number.Value, 0, int.MaxValue) : fallback;

        static bool IsEnglish(string language)
            => language.Equals("en", StringComparison.OrdinalIgnoreCase) || language.StartsWith("en-", StringComparison.OrdinalIgnoreCase);
    }

    // Load the dictionary only when English automatic hyphenation is needed.
    private static class AmericanEnglish
    {
        internal static readonly byte[] Patterns = Load();

        private static byte[] Load()
        {
            using var stream = typeof(Hyphenation).Assembly.GetManifestResourceStream("Starling.Layout.hyph-en-us.tex")!;
            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            return data;
        }

#if STARLING_BLOOD_ENGINE
        internal static readonly ushort[]? Index = BuildIndex();

        private static ushort[]? BuildIndex()
        {
            var index = new ushort[28 * 28 + Patterns.Length];
            return Starling.Codecs.BloodNative.TryHyphenIndex(Patterns, index) ? index : null;
        }
#endif
    }

    // The portable engine has no native library. Build its lookup lazily
    // from the same data, including the explicit exception list.
    private static class PortablePatterns
    {
        internal static readonly FrozenDictionary<string, byte[]> Weights;
        internal static readonly FrozenDictionary<string, byte[]> Exceptions;
        internal static readonly int Longest;

        static PortablePatterns()
        {
            var weights = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var exceptions = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var inExceptions = false;
            foreach (var line in Encoding.ASCII.GetString(AmericanEnglish.Patterns).AsSpan().EnumerateLines())
            {
                if (line.StartsWith("\\hyphenation{", StringComparison.Ordinal))
                {
                    inExceptions = true;
                }
                if (line.IsEmpty || line[0] is '%' or '\\' or '}')
                {
                    continue;
                }
                var key = new StringBuilder(line.Length);
                var scores = new byte[line.Length + 1];
                foreach (var c in line)
                {
                    if (char.IsAsciiDigit(c) || c == '-')
                    {
                        scores[key.Length] = c == '-' ? (byte)1 : (byte)(c - '0');
                    }
                    else
                    {
                        key.Append(c);
                    }
                }
                (inExceptions ? exceptions : weights)[key.ToString()] = scores;
                Longest = Math.Max(Longest, key.Length);
            }
            Weights = weights.ToFrozenDictionary(StringComparer.Ordinal);
            Exceptions = exceptions.ToFrozenDictionary(StringComparer.Ordinal);
        }
    }

    private static void FindPoints(string text, Span<byte> points, bool manual, int minimum, int before, int after)
    {
        if (manual)
        {
            var offset = 0;
            foreach (var c in text)
            {
                if (c == '\u00ad')
                {
                    points[offset] = 1;
                }
                else
                {
                    offset++;
                }
            }
            return;
        }

        var start = 0;
        var end = text.Length;
        while (start < end && IsPunctuation(text[start]))
        {
            start++;
        }
        while (end > start && IsPunctuation(text[end - 1]))
        {
            end--;
        }
        if (end - start < minimum || end - start - before < after)
        {
            return;
        }
        foreach (var c in text.AsSpan(start, end - start))
        {
            if (!char.IsAsciiLetter(c))
            {
                return;
            }
        }

        var word = string.Create(end - start + 2, (text, start, end), static (letters, state) =>
        {
            letters[0] = letters[^1] = '.';
            state.text.AsSpan(state.start, state.end - state.start).ToLowerInvariant(letters[1..^1]);
        });
        var exceptions = PortablePatterns.Exceptions.GetAlternateLookup<ReadOnlySpan<char>>();
        if (exceptions.TryGetValue(word.AsSpan(1, end - start), out var exception))
        {
            exception.AsSpan(0, end - start).CopyTo(points[start..]);
        }
        else
        {
            var patterns = PortablePatterns.Weights.GetAlternateLookup<ReadOnlySpan<char>>();
            for (var i = 0; i < word.Length - 1; i++)
            {
                var longest = Math.Min(word.Length - i, PortablePatterns.Longest);
                for (var n = 2; n <= longest; n++)
                {
                    if (patterns.TryGetValue(word.AsSpan(i, n), out var scores))
                    {
                        for (var k = 0; k <= n; k++)
                        {
                            var at = i + k - 1;
                            if (at > 0 && at < end - start)
                            {
                                points[start + at] = Math.Max(points[start + at], scores[k]);
                            }
                        }
                    }
                }
            }
        }
        for (var i = start + 1; i < end; i++)
        {
            points[i] = i - start < before || end - i < after ? (byte)0 : (byte)(points[i] & 1);
        }

        static bool IsPunctuation(char c) => c is (>= '!' and <= '/') or (>= ':' and <= '@') or (>= '[' and <= '\u0060')
            or (>= '{' and <= '~') or (>= '\u2018' and <= '\u201f') or '«' or '»';
    }
}
