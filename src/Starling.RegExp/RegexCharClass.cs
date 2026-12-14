// SPDX-License-Identifier: Apache-2.0

using System.Buffers;

namespace Starling.RegExp;

/// <summary>
/// A character class: a union of (lo, hi) UTF-16 code unit ranges, with
/// optional negation. Supports the ES2024 predefined classes (\d, \w, \s) and
/// the small unicode-property whitelist documented in B4-1.
/// </summary>
public sealed class RegexCharClass
{
    private readonly List<(int Lo, int Hi)> _ranges;
    public bool Negated { get; }
    public bool CaseInsensitive { get; }

    public RegexCharClass(List<(int Lo, int Hi)> ranges, bool negated, bool caseInsensitive)
    {
        _ranges = CopyNormalizedRanges(ranges);
        Negated = negated;
        CaseInsensitive = caseInsensitive;
        (_asciiLo, _asciiHi) = AsciiBitmap(unicode: false);
        (_asciiLoU, _asciiHiU) = caseInsensitive ? AsciiBitmap(unicode: true) : (_asciiLo, _asciiHi);
    }

    // Membership of code points 0-127, negation included, for each
    // canonicalization (u/v or not). Bit n of Lo is code point n; of Hi, 64+n.
    private readonly ulong _asciiLo, _asciiHi, _asciiLoU, _asciiHiU;
    private long[]? _rangeHints;

    private (ulong Lo, ulong Hi) AsciiBitmap(bool unicode)
    {
        ulong lo = 0, hi = 0;
        foreach (var (rangeLo, rangeHi) in _ranges)
        {
            if (rangeLo >= 128)
            {
                break;
            }

            for (var cp = rangeLo; cp <= rangeHi && cp < 128; cp++)
            {
                SetBit(ref lo, ref hi, cp);
            }
        }

        if (CaseInsensitive)
        {
            for (var cp = 0; cp < 128; cp++)
            {
                if (!HasBit(lo, hi, cp) && ContainsEquivalent(cp, unicode))
                {
                    SetBit(ref lo, ref hi, cp);
                }
            }
        }

        return Negated ? (~lo, ~hi) : (lo, hi);
    }

    private static void SetBit(ref ulong lo, ref ulong hi, int cp)
    {
        if (cp < 64)
        {
            lo |= 1UL << cp;
        }
        else
        {
            hi |= 1UL << (cp - 64);
        }
    }

    private static bool HasBit(ulong lo, ulong hi, int cp) =>
        ((cp < 64 ? lo >> cp : hi >> (cp - 64)) & 1) != 0;

    // Exclude case folding: an ASCII range can also match non-ASCII input.
    internal SearchValues<char>? CreateAsciiSearch()
    {
        if (Negated || CaseInsensitive || _ranges.Count == 0 || _ranges[^1].Hi >= 128)
        {
            return null;
        }

        Span<char> values = stackalloc char[128];
        int count = 0;
        for (int cp = 0; cp < 128; cp++)
        {
            if (HasBit(_asciiLo, _asciiHi, cp))
            {
                values[count++] = (char)cp;
            }
        }

        return SearchValues.Create(values[..count]);
    }

    /// <summary>Copies this class's (already coalesced) ranges into
    /// <paramref name="dest"/>; a negated class copies its complement. Used by
    /// the v-flag set-expression parser, which does its algebra on raw range
    /// lists.</summary>
    public void CopyRangesInto(List<(int Lo, int Hi)> dest)
    {
        if (!Negated)
        {
            dest.AddRange(_ranges);
            return;
        }

        var cursor = 0;
        foreach (var (lo, hi) in _ranges)
        {
            if (lo > cursor)
            {
                dest.Add((cursor, lo - 1));
            }

            cursor = hi + 1;
        }

        if (cursor <= 0x10FFFF)
        {
            dest.Add((cursor, 0x10FFFF));
        }
    }

    internal static List<(int Lo, int Hi)> CopyNormalizedRanges(List<(int Lo, int Hi)> source)
    {
        // Property tables are shared and already ordered. Keep one owned copy.
        var ranges = new List<(int Lo, int Hi)>(source);
        if (ranges.Count < 2)
        {
            return ranges;
        }

        for (var i = 1; i < ranges.Count; i++)
        {
            if (ranges[i].Lo < ranges[i - 1].Lo)
            {
                ranges.Sort(static (a, b) => a.Lo.CompareTo(b.Lo));
                break;
            }
        }

        var written = 0;
        var current = ranges[0];
        for (var i = 1; i < ranges.Count; i++)
        {
            var next = ranges[i];
            if (next.Lo <= current.Hi + 1)
            {
                current.Hi = Math.Max(current.Hi, next.Hi);
            }
            else
            {
                ranges[written++] = current;
                current = next;
            }
        }
        ranges[written++] = current;
        ranges.RemoveRange(written, ranges.Count - written);
        return ranges;
    }

    /// <summary><paramref name="unicode"/>: the pattern has the u or v flag,
    /// which selects how a case-insensitive class canonicalizes.</summary>
    public bool Contains(int codePoint, bool unicode)
    {
        if ((uint)codePoint < 128)
        {
            var bits = codePoint < 64
                ? (unicode ? _asciiLoU : _asciiLo) >> codePoint
                : (unicode ? _asciiHiU : _asciiHi) >> (codePoint - 64);
            return (bits & 1) != 0;
        }

        return ContainsSlow(codePoint, unicode);
    }

    private bool ContainsSlow(int codePoint, bool unicode)
    {
        bool hit = ContainsExact(codePoint) || (CaseInsensitive && ContainsEquivalent(codePoint, unicode));
        return Negated ? !hit : hit;
    }

    private bool ContainsExact(int codePoint)
    {
        const int hintCount = 64;
        if (_ranges.Count < hintCount || codePoint < 128)
        {
            return FindRange(codePoint) >= 0;
        }

        // Memoize one interval per slot, or ~codePoint for a miss. A class can
        // serve several programs, so publish both endpoints in one atomic write.
        var hints = _rangeHints ??= new long[hintCount];
        ref long slot = ref hints[codePoint & (hintCount - 1)];
        long hint = Volatile.Read(ref slot);
        if (codePoint >= (int)(hint >> 32) && codePoint <= (int)hint)
        {
            return true;
        }

        if (~hint == codePoint)
        {
            return false;
        }

        int index = FindRange(codePoint);
        if (index < 0)
        {
            Volatile.Write(ref slot, ~codePoint);
            return false;
        }

        var range = _ranges[index];
        Volatile.Write(ref slot, ((long)range.Lo << 32) | (uint)range.Hi);
        return true;
    }

    private bool ContainsEquivalent(int codePoint, bool unicode)
    {
        foreach (var member in RegexCanonicalize.Equivalents(codePoint, unicode))
        {
            if (ContainsExact(member))
            {
                return true;
            }
        }

        return false;
    }

    private int FindRange(int codePoint)
    {
        // _ranges is sorted and coalesced; binary search keeps large
        // property tables (hundreds of ranges) cheap on the match path.
        var lo = 0;
        var hi = _ranges.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            var r = _ranges[mid];
            if (codePoint < r.Lo)
            {
                hi = mid - 1;
            }
            else if (codePoint > r.Hi)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return -1;
    }

    // ---------------- Builders for predefined classes ----------------

    private static readonly List<(int, int)> _digits = new() { ('0', '9') };
    private static readonly List<(int, int)> _word = new() { ('0', '9'), ('A', 'Z'), ('_', '_'), ('a', 'z') };
    private static readonly List<(int, int)> _whitespace = new()
    {
        (0x09, 0x0D), (0x20, 0x20), (0xA0, 0xA0), (0x1680, 0x1680),
        (0x2000, 0x200A), (0x2028, 0x2029), (0x202F, 0x202F),
        (0x205F, 0x205F), (0x3000, 0x3000), (0xFEFF, 0xFEFF),
    };

    public static List<(int, int)> Digits() => _digits;
    public static List<(int, int)> Word() => _word;
    public static List<(int, int)> Whitespace() => _whitespace;

    public static bool IsWordChar(int cp)
    {
        if (cp >= '0' && cp <= '9')
        {
            return true;
        }

        if (cp >= 'A' && cp <= 'Z')
        {
            return true;
        }

        if (cp == '_')
        {
            return true;
        }

        if (cp >= 'a' && cp <= 'z')
        {
            return true;
        }

        return false;
    }

    public static bool IsLineTerminator(int cp) =>
        cp == 0x0A || cp == 0x0D || cp == 0x2028 || cp == 0x2029;

    public static bool IsWhitespace(int cp)
    {
        foreach (var (lo, hi) in Whitespace())
        {
            if (cp >= lo && cp <= hi)
            {
                return true;
            }
        }

        return false;
    }

    // ---------------- Unicode property tables ----------------

    /// <summary>Cache of decoded property range lists, keyed by the exact
    /// escape spelling ("Script=Latin", "gc=Lu", "Alphabetic", ...). The
    /// lists are shared and must not be mutated by callers.</summary>
    private static readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<(int, int)>> _propertyCache
        = new(System.StringComparer.Ordinal);

    /// <summary>Resolves a Unicode property spelling to its code point
    /// ranges. Property names and values are case-sensitive. Returns false
    /// for names the tables do not know, which the parser reports as a
    /// SyntaxError.</summary>
    public static bool TryGetPropertyRanges(string name, out List<(int, int)> ranges)
    {
        lock (_propertyCache)
        {
            return _propertyCache.TryGetValue(name, out ranges!) || LoadPropertyRanges(name, out ranges);
        }
    }

    internal static bool TryGetPropertyRanges(ReadOnlySpan<char> name, out List<(int, int)> ranges)
    {
        lock (_propertyCache)
        {
            var keys = _propertyCache.GetAlternateLookup<ReadOnlySpan<char>>();
            return keys.TryGetValue(name, out ranges!) || LoadPropertyRanges(name.ToString(), out ranges);
        }
    }

    private static bool LoadPropertyRanges(string name, out List<(int, int)> ranges)
    {
        if (!UnicodePropertyData.TryGetRanges(name, out var pairs, out var start, out var count))
        {
            ranges = null!;
            return false;
        }

        ranges = new List<(int, int)>(count);
        for (var i = 0; i < count; i++)
        {
            ranges.Add((pairs[(start + i) * 2], pairs[(start + i) * 2 + 1]));
        }

        _propertyCache[name] = ranges;
        return true;
    }

    /// <summary>Range lookup for names known to exist (sequence-property
    /// sub-patterns). Unknown names return an empty list.</summary>
    public static System.Collections.Generic.List<(int, int)> GetPropertyRanges(string name)
    {
        if (TryGetPropertyRanges(name, out var ranges))
        {
            return ranges;
        }

        return new System.Collections.Generic.List<(int, int)>();
    }
}
