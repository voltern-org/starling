// SPDX-License-Identifier: Apache-2.0

using System.Collections.Frozen;

namespace Starling.RegExp;

/// <summary>Canonicalize (ECMA-262 §22.2.2.7.3) and the sets of characters
/// that share one canonical value, which a case-insensitive class needs: it
/// matches a character when any member canonicalizes to the same value.</summary>
internal static class RegexCanonicalize
{
    private static readonly Lazy<FrozenDictionary<int, int[]>> s_unicodeClasses = new(() => BuildUnicodeClasses());
    private static readonly Lazy<FrozenDictionary<int, int[]>> s_legacyClasses = new(() => BuildLegacyClasses());

    /// <summary>Under u or v, the simple case folding of <paramref name="cp"/>.
    /// Otherwise the uppercase of the code unit, kept as is when the full
    /// uppercase is longer or would map a non-ASCII character into ASCII.</summary>
    public static int Canonicalize(int cp, bool unicode)
    {
        // ASCII letters fold within ASCII in both tables: simple case folding
        // maps A-Z to a-z, and toUppercase maps a-z to A-Z.
        if ((uint)cp < 0x80)
        {
            if (unicode)
            {
                return cp is >= 'A' and <= 'Z' ? cp + 32 : cp;
            }

            return cp is >= 'a' and <= 'z' ? cp - 32 : cp;
        }

        if (unicode)
        {
            return Lookup(UnicodeCaseData.SimpleFolding, cp);
        }

        var upper = Lookup(UnicodeCaseData.SimpleUppercase, cp);
        return cp >= 0x80 && upper < 0x80 ? cp : upper;
    }

    /// <summary>Every character whose canonical value equals that of
    /// <paramref name="cp"/>, including <paramref name="cp"/>; empty when no
    /// other character shares it.</summary>
    public static int[] Equivalents(int cp, bool unicode)
    {
        var classes = unicode ? s_unicodeClasses.Value : s_legacyClasses.Value;
        return classes.TryGetValue(Canonicalize(cp, unicode), out var members) ? members : [];
    }

    private static int Lookup(int[] pairs, int cp)
    {
        var lo = 0;
        var hi = pairs.Length / 2 - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            var key = pairs[mid * 2];
            if (cp < key)
            {
                hi = mid - 1;
            }
            else if (cp > key)
            {
                lo = mid + 1;
            }
            else
            {
                return pairs[mid * 2 + 1];
            }
        }

        return cp;
    }

    private static FrozenDictionary<int, int[]> BuildUnicodeClasses()
    {
        var groups = new Dictionary<int, List<int>>();
        var pairs = UnicodeCaseData.SimpleFolding;
        for (var i = 0; i < pairs.Length; i += 2)
        {
            Add(groups, pairs[i + 1], pairs[i]);
        }

        // A folding target folds to itself, so it belongs to its own class.
        foreach (var (target, members) in groups)
        {
            members.Add(target);
        }

        return groups.ToFrozenDictionary(g => g.Key, g => g.Value.ToArray());
    }

    private static FrozenDictionary<int, int[]> BuildLegacyClasses()
    {
        var groups = new Dictionary<int, List<int>>();
        for (var cp = 0; cp <= 0xFFFF; cp++)
        {
            Add(groups, Canonicalize(cp, unicode: false), cp);
        }

        return groups.Where(g => g.Value.Count > 1).ToFrozenDictionary(g => g.Key, g => g.Value.ToArray());
    }

    private static void Add(Dictionary<int, List<int>> groups, int canonical, int cp)
    {
        if (!groups.TryGetValue(canonical, out var members))
        {
            members = [];
            groups.Add(canonical, members);
        }

        members.Add(cp);
    }
}
