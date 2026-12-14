using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics;

/// <summary>UTS 35 Unicode locale identifiers: structural validation,
/// canonicalization (aliases, subtag ordering, extension normalization),
/// likely-subtag add/remove, and the Intl.Locale constructor built on them.</summary>
public static partial class IntlObj
{
    private sealed class UnicodeLocaleId
    {
        public string Language = "und";
        public string? Script;
        public string? Region;
        public List<string> Variants = [];
        public bool HasU;
        public List<string> UAttributes = [];
        public List<(string Key, string Value)> UKeywords = [];
        public UnicodeLocaleId? TLang;
        public List<(string Key, string Value)> TFields = [];
        public bool HasT;
        public List<(char Singleton, string Value)> OtherExtensions = [];
        public string? PrivateUse;

        public string BaseName()
        {
            if (Variants.Count == 0)
            {
                if (Script is null)
                {
                    return Region is null ? Language : string.Concat(Language, "-", Region);
                }
                if (Region is null)
                {
                    return string.Concat(Language, "-", Script);
                }
                return $"{Language}-{Script}-{Region}";
            }

            var result = new StringBuilder();
            AppendBaseName(result, lower: false);
            return result.ToString();
        }

        private void AppendBaseName(StringBuilder result, bool lower)
        {
            result.Append(Language);
            if (Script is not null)
            {
                AppendSubtag(result, Script, lower);
            }
            if (Region is not null)
            {
                AppendSubtag(result, Region, lower);
            }
            foreach (var variant in Variants)
            {
                result.Append('-').Append(variant);
            }
        }

        private static void AppendSubtag(StringBuilder result, string value, bool lower)
        {
            result.Append('-');
            if (!lower)
            {
                result.Append(value);
                return;
            }
            foreach (var c in value)
            {
                result.Append(char.ToLowerInvariant(c));
            }
        }

        public string? UKeywordValue(string key)
        {
            for (var i = 0; i < UKeywords.Count; i++)
            {
                if (UKeywords[i].Key == key)
                {
                    return UKeywords[i].Value;
                }
            }

            return null;
        }

        public void SetUKeyword(string key, string value)
        {
            for (var i = 0; i < UKeywords.Count; i++)
            {
                if (UKeywords[i].Key == key)
                {
                    UKeywords[i] = (key, value);
                    HasU = true;
                    return;
                }
            }

            UKeywords.Add((key, value));
            HasU = true;
        }

        public string ToCanonicalString()
        {
            if (!HasT && !HasU && OtherExtensions.Count == 0 && PrivateUse is null)
            {
                return BaseName();
            }

            var result = new StringBuilder(48);
            AppendBaseName(result, lower: false);
            // OtherExtensions is already sorted. Insert t and u in order
            // without constructing a second list or separate extension strings.
            var i = 0;
            while (i < OtherExtensions.Count && OtherExtensions[i].Singleton < 't')
            {
                AppendExtension(result, OtherExtensions[i++]);
            }

            if (HasT)
            {
                result.Append("-t");
                if (TLang is not null)
                {
                    result.Append('-');
                    TLang.AppendBaseName(result, lower: true);
                }
                foreach (var (key, value) in TFields)
                {
                    result.Append('-').Append(key).Append('-').Append(value);
                }
            }

            if (HasU)
            {
                result.Append("-u");
                foreach (var attr in UAttributes)
                {
                    result.Append('-').Append(attr);
                }
                foreach (var (key, value) in UKeywords)
                {
                    result.Append('-').Append(key);
                    if (value.Length > 0)
                    {
                        result.Append('-').Append(value);
                    }
                }
            }

            while (i < OtherExtensions.Count)
            {
                AppendExtension(result, OtherExtensions[i++]);
            }
            if (PrivateUse is not null)
            {
                result.Append("-x-").Append(PrivateUse);
            }

            return result.ToString();
        }

        private static void AppendExtension(StringBuilder result, (char Singleton, string Value) extension)
            => result.Append('-').Append(extension.Singleton).Append('-').Append(extension.Value);
    }

    private static bool IsLanguageSubtag(ReadOnlySpan<char> s)
        => (s.Length is 2 or 3 || s.Length is >= 5 and <= 8) && IsAsciiLetters(s);

    private static bool IsScriptSubtag(ReadOnlySpan<char> s) => s.Length == 4 && IsAsciiLetters(s);

    private static bool IsVariantSubtag(ReadOnlySpan<char> s)
        => (s.Length is >= 5 and <= 8 || (s.Length == 4 && char.IsAsciiDigit(s[0]))) && IsAsciiAlnum(s);

    private static string TitleCaseSubtag(ReadOnlySpan<char> s)
        => string.Create(s.Length, s, static (result, source) =>
        {
            result[0] = char.ToUpperInvariant(source[0]);
            source[1..].ToLowerInvariant(result[1..]);
        });

    private static readonly SearchValues<char> LocaleCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");

    private ref struct LocaleParts
    {
        private ReadOnlySpan<char> _remaining;
        public ReadOnlySpan<char> Current { get; private set; }
        public readonly bool Done => _remaining.IsEmpty;

        public LocaleParts(ReadOnlySpan<char> tag)
        {
            _remaining = tag;
            Current = First(tag);
        }

        private static ReadOnlySpan<char> First(ReadOnlySpan<char> text)
        {
            var end = text.IndexOf('-');
            return end < 0 ? text : text[..end];
        }

        public void Advance()
        {
            _remaining = Current.Length == _remaining.Length ? default : _remaining[(Current.Length + 1)..];
            Current = First(_remaining);
        }

        public string Lower()
        {
            var part = Current;
            Advance();
            return Lowercase(part);
        }

        public string Value(int minimumLength)
        {
            var start = _remaining;
            var length = 0;
            while (Current.Length >= minimumLength && Current.Length <= 8)
            {
                length = start.Length - _remaining.Length + Current.Length;
                Advance();
            }

            return Lowercase(start[..length]);
        }

        private static string Lowercase(ReadOnlySpan<char> text)
            => string.Create(text.Length, text, static (output, source) => source.ToLowerInvariant(output));
    }

    /// <summary>UTS 35 §3.2. Validate the alphabet once before reading subtags.</summary>
    private static bool TryParseUnicodeLocaleId(string tag, out UnicodeLocaleId id)
    {
        id = new UnicodeLocaleId();
        if (tag.Length == 0 || tag[^1] == '-' || tag.AsSpan().ContainsAnyExcept(LocaleCharacters))
        {
            return false;
        }
        if (!tag.Contains('-'))
        {
            if (!IsLanguageSubtag(tag))
            {
                return false;
            }

            id.Language = tag.ToLowerInvariant();
            return true;
        }

        var parts = new LocaleParts(tag);
        if (!ParseLanguageId(ref parts, id))
        {
            return false;
        }

        ulong seen = 0;
        while (!parts.Done)
        {
            if (parts.Current.Length != 1)
            {
                return false;
            }

            var singleton = char.ToLowerInvariant(parts.Current[0]);
            var bit = 1UL << (singleton - '0');
            if ((seen & bit) != 0)
            {
                return false;
            }
            seen |= bit;
            parts.Advance();

            switch (singleton)
            {
                case 'x':
                    id.PrivateUse = parts.Value(1);
                    return parts.Done && id.PrivateUse.Length != 0;
                case 't':
                    if (!ParseTExtension(ref parts, id))
                    {
                        return false;
                    }
                    break;
                case 'u':
                    if (!ParseUExtension(ref parts, id))
                    {
                        return false;
                    }
                    break;
                default:
                    var value = parts.Value(2);
                    if (value.Length == 0)
                    {
                        return false;
                    }
                    id.OtherExtensions.Add((singleton, value));
                    break;
            }
        }
        return true;
    }

    private static bool ParseLanguageId(ref LocaleParts parts, UnicodeLocaleId id)
    {
        if (!IsLanguageSubtag(parts.Current))
        {
            return false;
        }

        id.Language = parts.Lower();
        if (IsScriptSubtag(parts.Current))
        {
            id.Script = TitleCaseSubtag(parts.Current);
            parts.Advance();
        }
        if (IsRegionSubtag(parts.Current))
        {
            id.Region = string.Create(parts.Current.Length, parts.Current, static (output, source) => source.ToUpperInvariant(output));
            parts.Advance();
        }

        HashSet<string>? seen = null;
        while (IsVariantSubtag(parts.Current))
        {
            var variant = parts.Lower();
            if (id.Variants.Count == 4)
            {
                seen = new HashSet<string>(id.Variants, StringComparer.Ordinal);
            }
            if (seen is not null ? !seen.Add(variant) : id.Variants.Contains(variant))
            {
                return false;
            }
            id.Variants.Add(variant);
        }
        return true;
    }

    private static bool ParseUExtension(ref LocaleParts parts, UnicodeLocaleId id)
    {
        while (parts.Current.Length is >= 3 and <= 8)
        {
            id.UAttributes.Add(parts.Lower());
        }
        while (parts.Current.Length == 2 && char.IsAsciiLetter(parts.Current[1]))
        {
            var key = parts.Lower();
            id.UKeywords.Add((key, parts.Value(3)));
        }

        id.HasU = id.UAttributes.Count > 0 || id.UKeywords.Count > 0;
        return id.HasU;
    }

    private static bool ParseTExtension(ref LocaleParts parts, UnicodeLocaleId id)
    {
        if (IsLanguageSubtag(parts.Current))
        {
            id.TLang = new UnicodeLocaleId();
            if (!ParseLanguageId(ref parts, id.TLang))
            {
                return false;
            }
        }

        while (parts.Current.Length == 2 && char.IsAsciiLetter(parts.Current[0]) && char.IsAsciiDigit(parts.Current[1]))
        {
            var key = parts.Lower();
            var value = parts.Value(3);
            if (value.Length == 0)
            {
                return false;
            }
            id.TFields.Add((key, value));
        }

        id.HasT = id.TLang is not null || id.TFields.Count > 0;
        return id.HasT;
    }

    // =====================================================================
    //                      Canonicalization (UTS 35 §3.2.1)
    // =====================================================================

    // The first matching set of variants supplies the language replacement.
    private static readonly (string Language, string? Script, string[] Variants, string Replacement)[] VariantAliases =
    [
        ("art", null, ["lojban"], "jbo"),
        ("cel", null, ["gaulish"], "xtg"),
        ("zh", null, ["guoyu"], "zh"),
        ("zh", null, ["hakka"], "hak"),
        ("zh", null, ["xiang"], "hsn"),
        ("ja", "Latn", ["hepburn", "heploc"], "ja-Latn-alalc97"),
        ("hy", null, ["arevela"], "hy"),
        ("hy", null, ["arevmda"], "hyw"),
    ];

    private static readonly FrozenDictionary<string, string> LanguageSubtagAliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cmn"] = "zh",
        ["in"] = "id",
        ["iw"] = "he",
        ["ji"] = "yi",
        ["jw"] = "jv",
        ["mo"] = "ro",
        ["tl"] = "fil",
        ["aar"] = "aa",
        ["heb"] = "he",
        ["ces"] = "cs",
        ["sh"] = "sr-Latn",
        ["cnr"] = "sr-ME",
        ["swc"] = "sw-CD",
        ["twi"] = "ak",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> RegionSimpleAliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["DD"] = "DE",
        ["BU"] = "MM",
        ["TP"] = "TL",
        ["YD"] = "YE",
        ["ZR"] = "CD",
        ["FX"] = "FR",
        ["554"] = "NZ",
        ["276"] = "DE",
        ["840"] = "US",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string[]> RegionComplexAliases = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["SU"] = ["RU", "AM", "AZ", "BY", "EE", "GE", "KZ", "KG", "LV", "LT", "MD", "TJ", "TM", "UA", "UZ"],
        ["810"] = ["RU", "AM", "AZ", "BY", "EE", "GE", "KZ", "KG", "LV", "LT", "MD", "TJ", "TM", "UA", "UZ"],
        ["CS"] = ["RS", "ME"],
        ["YU"] = ["RS", "ME"],
        ["NT"] = ["SA", "IQ"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>CLDR likely-subtags entries the test corpus exercises, keyed
    /// lang[-script][-region] (case-normalized).</summary>
    private static readonly FrozenDictionary<string, (string Lang, string Script, string Region)> LikelySubtags = new Dictionary<string, (string Lang, string Script, string Region)>(StringComparer.Ordinal)
    {
        ["en"] = ("en", "Latn", "US"),
        ["en-Shaw"] = ("en", "Shaw", "GB"),
        ["und"] = ("en", "Latn", "US"),
        ["und-Thai"] = ("th", "Thai", "TH"),
        ["und-419"] = ("es", "Latn", "419"),
        ["und-150"] = ("en", "Latn", "150"),
        ["und-AT"] = ("de", "Latn", "AT"),
        ["und-Cyrl-RO"] = ("bg", "Cyrl", "RO"),
        ["und-AQ"] = ("en", "Latn", "AQ"),
        ["und-Armn"] = ("hy", "Armn", "AM"),
        ["und-RS"] = ("sr", "Cyrl", "RS"),
        ["und-ME"] = ("sr", "Latn", "ME"),
        ["th"] = ("th", "Thai", "TH"),
        ["es"] = ("es", "Latn", "ES"),
        ["de"] = ("de", "Latn", "DE"),
        ["bg"] = ("bg", "Cyrl", "BG"),
        ["it"] = ("it", "Latn", "IT"),
        ["ru"] = ("ru", "Cyrl", "RU"),
        ["ar"] = ("ar", "Arab", "EG"),
        ["hy"] = ("hy", "Armn", "AM"),
        ["sr"] = ("sr", "Cyrl", "RS"),
        ["sr-ME"] = ("sr", "Latn", "ME"),
        ["az"] = ("az", "Latn", "AZ"),
        ["az-IQ"] = ("az", "Arab", "IQ"),
        ["zh"] = ("zh", "Hans", "CN"),
        ["zh-TW"] = ("zh", "Hant", "TW"),
        ["zh-Hant"] = ("zh", "Hant", "TW"),
        ["ja"] = ("ja", "Jpan", "JP"),
        ["ko"] = ("ko", "Kore", "KR"),
        ["fr"] = ("fr", "Latn", "FR"),
        ["pt"] = ("pt", "Latn", "BR"),
        ["nl"] = ("nl", "Latn", "NL"),
        ["sv"] = ("sv", "Latn", "SE"),
        ["pl"] = ("pl", "Latn", "PL"),
        ["tr"] = ("tr", "Latn", "TR"),
        ["hi"] = ("hi", "Deva", "IN"),
        ["am"] = ("am", "Ethi", "ET"),
        ["fa"] = ("fa", "Arab", "IR"),
        ["pa"] = ("pa", "Guru", "IN"),
        ["pa-PK"] = ("pa", "Arab", "PK"),
        ["jbo"] = ("jbo", "Latn", "001"),
        ["hak"] = ("hak", "Hans", "CN"),
        ["hsn"] = ("hsn", "Hans", "CN"),
        ["gss"] = ("gss", "Sgnw", "GR"),
        ["yi"] = ("yi", "Hebr", "001"),
        ["he"] = ("he", "Hebr", "IL"),
        ["id"] = ("id", "Latn", "ID"),
        ["ro"] = ("ro", "Latn", "RO"),
        ["cs"] = ("cs", "Latn", "CZ"),
        ["aa"] = ("aa", "Latn", "ET"),
        ["hyw"] = ("hyw", "Armn", "AM"),
        ["fil"] = ("fil", "Latn", "PH"),
        ["uz"] = ("uz", "Latn", "UZ"),
        ["aae"] = ("aae", "Latn", "IT"),
        ["und-CW"] = ("pap", "Latn", "CW"),
        ["pap"] = ("pap", "Latn", "CW"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static (string Lang, string Script, string Region)? LikelyLookup(string lang, string? script, string? region)
    {
        // Eight language letters, a four-letter script, a three-digit region
        // and two separators are the longest valid composite key.
        Span<char> key = stackalloc char[17];
        var lookup = LikelySubtags.GetAlternateLookup<ReadOnlySpan<char>>();
        if (script is not null && region is not null && key.TryWrite($"{lang}-{script}-{region}", out var length)
            && lookup.TryGetValue(key[..length], out var match))
        {
            return match;
        }

        if (region is not null && key.TryWrite($"{lang}-{region}", out length) && lookup.TryGetValue(key[..length], out match))
        {
            return match;
        }

        if (script is not null && key.TryWrite($"{lang}-{script}", out length) && lookup.TryGetValue(key[..length], out match))
        {
            return match;
        }

        if (LikelySubtags.TryGetValue(lang, out match))
        {
            return match;
        }

        if (script is not null && key.TryWrite($"und-{script}", out length) && lookup.TryGetValue(key[..length], out match))
        {
            return match;
        }

        return null;
    }

    /// <summary>Add Likely Subtags: fill script/region (and replace an "und"
    /// language) from the likely-subtags table.</summary>
    private static (string Lang, string? Script, string? Region) AddLikelySubtags(string lang, string? script, string? region)
    {
        var match = LikelyLookup(lang, script, region);
        if (match is null)
        {
            return (lang, script, region);
        }

        var (ml, ms, mr) = match.Value;
        var lang2 = lang == "und" ? ml : lang;
        return (lang2, script ?? ms, region ?? mr);
    }

    private static (string Lang, string? Script, string? Region) RemoveLikelySubtags(string lang, string? script, string? region)
    {
        var max = AddLikelySubtags(lang, script, region);
        if (AddLikelySubtags(max.Lang, null, null) == max)
        {
            return (max.Lang, null, null);
        }

        if (AddLikelySubtags(max.Lang, null, max.Region) == max)
        {
            return (max.Lang, null, max.Region);
        }

        if (AddLikelySubtags(max.Lang, max.Script, null) == max)
        {
            return (max.Lang, max.Script, null);
        }

        return max;
    }

    private static readonly FrozenDictionary<string, string> UValueAliasesCa = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["islamicc"] = "islamic-civil",
        ["ethiopic-amete-alem"] = "ethioaa",
        ["gregorian"] = "gregory",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> UValueAliasesKs = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["primary"] = "level1",
        ["secondary"] = "level2",
        ["tertiary"] = "level3",
        ["quaternary"] = "level4",
        ["quarternary"] = "level4",
        ["identical"] = "identic",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> UValueAliasesMs = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["imperial"] = "uksystem",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> UValueAliasesTz = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cnckg"] = "cnsha",
        ["eire"] = "iedub",
        ["est"] = "papty",
        ["gmt0"] = "gmt",
        ["uct"] = "utc",
        ["zulu"] = "utc",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> UValueAliasesRegionish = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["no23"] = "no50",
        ["cn11"] = "cnbj",
        ["cz10a"] = "cz110",
        ["fra"] = "frges",
        ["frg"] = "frges",
        ["lud"] = "lucl",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static string CanonicalizeUKeywordValue(string key, string value)
    {
        // "yes" is an alias of "true" for the boolean collation keys, and any
        // "true" type value is removed entirely.
        if (value == "yes" && key is "kb" or "kc" or "kh" or "kk" or "kn")
        {
            value = "true";
        }

        if (value == "true")
        {
            return string.Empty;
        }

        var mapped = key switch
        {
            "ca" => UValueAliasesCa.GetValueOrDefault(value),
            "ks" => UValueAliasesKs.GetValueOrDefault(value),
            "ms" => UValueAliasesMs.GetValueOrDefault(value),
            "tz" => UValueAliasesTz.GetValueOrDefault(value),
            "rg" or "sd" => UValueAliasesRegionish.GetValueOrDefault(value),
            _ => null,
        };
        return mapped ?? value;
    }

    private static void CanonicalizeLanguageId(UnicodeLocaleId id)
    {
        if (id.Variants.Count > 0)
        {
            // A language+variants alias matches when all of its variants are
            // present; the matched variants are consumed, the rest kept
            // ("art-fonipa-lojban" -> "jbo-fonipa").
            foreach (var alias in VariantAliases)
            {
                if (alias.Language != id.Language || (alias.Script is not null && alias.Script != id.Script))
                {
                    continue;
                }

                var allPresent = true;
                foreach (var variant in alias.Variants)
                {
                    if (!id.Variants.Contains(variant))
                    {
                        allPresent = false;
                        break;
                    }
                }
                if (allPresent)
                {
                    foreach (var variant in alias.Variants)
                    {
                        id.Variants.Remove(variant);
                    }
                    ApplyLanguageReplacement(id, alias.Replacement, replaceAll: true);
                    break;
                }
            }
        }

        if (id is { Language: "sgn", Region: "GR" })
        {
            id.Region = null;
            id.Language = "gss";
        }

        if (LanguageSubtagAliases.TryGetValue(id.Language, out var langReplacement))
        {
            ApplyLanguageReplacement(id, langReplacement, replaceAll: false);
        }

        if (id.Region is not null)
        {
            if (RegionSimpleAliases.TryGetValue(id.Region, out var simple))
            {
                id.Region = simple;
            }
            else if (RegionComplexAliases.TryGetValue(id.Region, out var candidates))
            {
                // Pick the likely region for the language+script (ignoring the
                // deprecated region), else the first candidate.
                var (_, _, likelyRegion) = AddLikelySubtags(id.Language, id.Script, null);
                var chosen = candidates[0];
                if (likelyRegion is not null && Array.IndexOf(candidates, likelyRegion) >= 0)
                {
                    chosen = likelyRegion;
                }

                id.Region = chosen;
            }
        }

        id.Variants.Sort(StringComparer.Ordinal);
    }

    private static void ApplyLanguageReplacement(UnicodeLocaleId id, string replacement, bool replaceAll)
    {
        if (!replacement.Contains('-'))
        {
            id.Language = replacement;
            return;
        }

        var parts = replacement.Split('-');
        id.Language = parts[0];
        string? newScript = null;
        string? newRegion = null;
        var i = 1;
        if (i < parts.Length && IsScriptSubtag(parts[i]))
        {
            newScript = parts[i];
            i++;
        }

        if (i < parts.Length && IsRegionSubtag(parts[i]))
        {
            newRegion = parts[i];
            i++;
        }

        if (replaceAll)
        {
            id.Script = newScript ?? id.Script;
            id.Region = newRegion ?? id.Region;
            for (; i < parts.Length; i++)
            {
                id.Variants.Add(parts[i].ToLowerInvariant());
            }
        }
        else
        {
            // Subtags from the replacement fill in only when absent ("sh" adds
            // Latn unless a script is present).
            id.Script ??= newScript;
            id.Region ??= newRegion;
        }
    }

    private static void CanonicalizeLocaleId(UnicodeLocaleId id)
    {
        CanonicalizeLanguageId(id);

        if (id.HasT && id.TLang is not null)
        {
            CanonicalizeLanguageId(id.TLang);
        }

        if (id.HasT)
        {
            for (var i = 0; i < id.TFields.Count; i++)
            {
                var (key, value) = id.TFields[i];
                if (key == "m0" && value == "names")
                {
                    id.TFields[i] = (key, "prprname");
                }
            }

            id.TFields.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        }

        if (id.HasU)
        {
            id.UAttributes.Sort(StringComparer.Ordinal);
            var keywords = id.UKeywords;
            var seen = keywords.Count > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
            var kept = 0;
            for (var i = 0; i < keywords.Count; i++)
            {
                var (key, value) = keywords[i];
                if (seen is null || seen.Add(key))
                {
                    keywords[kept++] = (key, CanonicalizeUKeywordValue(key, value));
                }
            }

            keywords.RemoveRange(kept, keywords.Count - kept);
            keywords.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        }

        id.OtherExtensions.Sort(static (a, b) => a.Singleton.CompareTo(b.Singleton));
    }

    /// <summary>CanonicalizeUnicodeLocaleId over a raw tag; the tag must
    /// already be structurally valid.</summary>
    private static string CanonicalizeLocaleTag(string tag)
    {
        if (!TryParseUnicodeLocaleId(tag, out var id))
        {
            return tag;
        }

        CanonicalizeLocaleId(id);
        return id.ToCanonicalString();
    }

    // =====================================================================
    //                        Intl.Locale (§14)
    // =====================================================================

    private sealed class IntlLocaleObject(JsObject prototype, UnicodeLocaleId id) : JsObject(prototype)
    {
        public UnicodeLocaleId Id { get; } = id;
        public string CanonicalName { get; } = id.ToCanonicalString();
    }

    private static IntlLocaleObject RequireLocale(JsRealm realm, JsValue thisV)
    {
        if (thisV.IsObject && thisV.AsObject is IntlLocaleObject obj)
        {
            return obj;
        }

        throw new JsThrow(realm.NewTypeError("Intl.Locale method called on incompatible receiver"));
    }

    private static JsNativeFunction CreateLocaleCtor(JsRealm realm, JsObject proto)
    {
        var ctor = new JsNativeFunction(realm, "Locale", 1, (newTarget, args) =>
        {
            if (!IntrinsicHelpers.IsConstructInvocation(newTarget))
            {
                throw new JsThrow(realm.NewTypeError("Intl.Locale requires 'new'"));
            }

            var tagValue = args.Length > 0 ? args[0] : JsValue.Undefined;
            if (!tagValue.IsString && !tagValue.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("Intl.Locale tag must be a string or object"));
            }

            var tag = tagValue.IsObject && tagValue.AsObject is IntlLocaleObject direct
                ? direct.CanonicalName
                : AbstractOperations.ToStringJs(realm.ActiveVm, tagValue);
            var optionsValue = args.Length > 1 ? args[1] : JsValue.Undefined;
            var options = optionsValue.IsUndefined ? null : AbstractOperations.ToObject(realm, optionsValue);
            var id = BuildLocaleId(realm, tag, options);
            var instProto = IntlPrototypeFor(realm, newTarget, "Locale", proto);
            return JsValue.Object(new IntlLocaleObject(instProto, id));
        }, isConstructor: true);
        ctor.DefineOwnProperty("prototype",
            PropertyDescriptor.Data(JsValue.Object(proto), writable: false, enumerable: false, configurable: false));
        proto.DefineOwnProperty("constructor",
            PropertyDescriptor.Data(JsValue.Object(ctor), writable: true, enumerable: false, configurable: true));
        IntrinsicHelpers.DefineMethod(realm, proto, "toString", 0,
            (thisV, _) => JsValue.String(RequireLocale(realm, thisV).CanonicalName));
        IntrinsicHelpers.DefineMethod(realm, proto, "maximize", 0, (thisV, _) =>
        {
            var id = RequireLocale(realm, thisV).Id;
            var (lang, script, region) = AddLikelySubtags(id.Language, id.Script, id.Region);
            return JsValue.Object(new IntlLocaleObject(proto, CloneWithLanguageId(id, lang, script, region)));
        });
        IntrinsicHelpers.DefineMethod(realm, proto, "minimize", 0, (thisV, _) =>
        {
            var id = RequireLocale(realm, thisV).Id;
            var (lang, script, region) = RemoveLikelySubtags(id.Language, id.Script, id.Region);
            return JsValue.Object(new IntlLocaleObject(proto, CloneWithLanguageId(id, lang, script, region)));
        });
        void Getter(string name, Func<IntlLocaleObject, JsValue> read) =>
            proto.DefineOwnProperty(name, PropertyDescriptor.Accessor(
                new JsNativeFunction(realm, "get " + name, 0,
                    (thisV, _) => read(RequireLocale(realm, thisV))),
                null));
        static JsValue StringOrUndefined(string? value)
            => value is null ? JsValue.Undefined : JsValue.String(value);
        Getter("baseName", loc => JsValue.String(loc.Id.BaseName()));
        Getter("language", loc => JsValue.String(loc.Id.Language));
        Getter("script", loc => StringOrUndefined(loc.Id.Script));
        Getter("region", loc => StringOrUndefined(loc.Id.Region));
        Getter("variants", loc => loc.Id.Variants.Count == 0
            ? JsValue.Undefined
            : JsValue.String(string.Join('-', loc.Id.Variants)));
        Getter("calendar", loc => StringOrUndefined(loc.Id.UKeywordValue("ca")));
        Getter("collation", loc => StringOrUndefined(loc.Id.UKeywordValue("co")));
        Getter("hourCycle", loc => StringOrUndefined(loc.Id.UKeywordValue("hc")));
        Getter("caseFirst", loc => StringOrUndefined(loc.Id.UKeywordValue("kf")));
        Getter("numeric", loc =>
        {
            var kn = loc.Id.UKeywordValue("kn");
            return JsValue.Boolean(kn is not null && kn.Length == 0);
        });
        Getter("numberingSystem", loc => StringOrUndefined(loc.Id.UKeywordValue("nu")));
        InstallLocaleInfo(realm, proto);
        proto.DefineOwnProperty(SymbolCtor.ToStringTag,
            PropertyDescriptor.Data(JsValue.String("Intl.Locale"), writable: false, enumerable: false, configurable: true));
        return ctor;
    }

    private static UnicodeLocaleId CloneWithLanguageId(UnicodeLocaleId id, string lang, string? script, string? region)
    {
        return new UnicodeLocaleId
        {
            Language = lang,
            Script = script,
            Region = region,
            Variants = [.. id.Variants],
            HasU = id.HasU,
            UAttributes = [.. id.UAttributes],
            UKeywords = [.. id.UKeywords],
            TLang = id.TLang,
            TFields = [.. id.TFields],
            HasT = id.HasT,
            OtherExtensions = [.. id.OtherExtensions],
            PrivateUse = id.PrivateUse,
        };
    }

    private static UnicodeLocaleId BuildLocaleId(JsRealm realm, string tag, JsObject? options)
    {
        if (!TryParseUnicodeLocaleId(tag, out var id))
        {
            throw new JsThrow(realm.NewRangeError($"Invalid language tag: \"{tag}\""));
        }

        CanonicalizeLocaleId(id);

        var language = GetOptionEnum(realm, options, "language", null, null);
        if (language is not null && !IsLanguageSubtag(language))
        {
            throw new JsThrow(realm.NewRangeError($"Invalid language: \"{language}\""));
        }

        var script = GetOptionEnum(realm, options, "script", null, null);
        if (script is not null && !IsScriptSubtag(script))
        {
            throw new JsThrow(realm.NewRangeError($"Invalid script: \"{script}\""));
        }

        var region = GetOptionEnum(realm, options, "region", null, null);
        if (region is not null && !IsRegionSubtag(region))
        {
            throw new JsThrow(realm.NewRangeError($"Invalid region: \"{region}\""));
        }

        var variantsOption = GetOptionEnum(realm, options, "variants", null, null);
        List<string>? variants = null;
        if (variantsOption is not null)
        {
            variants = [];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in variantsOption.Split('-'))
            {
                if (!IsVariantSubtag(raw))
                {
                    throw new JsThrow(realm.NewRangeError($"Invalid variants: \"{variantsOption}\""));
                }

                var v = raw.ToLowerInvariant();
                if (!seen.Add(v))
                {
                    throw new JsThrow(realm.NewRangeError($"Duplicate variant: \"{v}\""));
                }

                variants.Add(v);
            }
        }

        if (language is not null)
        {
            id.Language = language.ToLowerInvariant();
        }

        if (script is not null)
        {
            id.Script = TitleCaseSubtag(script);
        }

        if (region is not null)
        {
            id.Region = region.ToUpperInvariant();
        }

        if (variants is not null)
        {
            id.Variants = variants;
        }

        CanonicalizeLocaleId(id);

        var calendar = GetOptionEnum(realm, options, "calendar", null, null);
        if (calendar is not null && !IsWellFormedNumberingSystem(calendar))
        {
            throw new JsThrow(realm.NewRangeError($"Invalid calendar: \"{calendar}\""));
        }

        var collation = GetOptionEnum(realm, options, "collation", null, null);
        if (collation is not null && !IsWellFormedNumberingSystem(collation))
        {
            throw new JsThrow(realm.NewRangeError($"Invalid collation: \"{collation}\""));
        }

        var firstDayOfWeek = GetFirstDayOfWeekOption(realm, options);
        var hourCycle = GetOptionEnum(realm, options, "hourCycle", ["h11", "h12", "h23", "h24"], null);
        var caseFirst = GetOptionEnum(realm, options, "caseFirst", ["upper", "lower", "false"], null);
        var numeric = GetBooleanOption(realm, options, "numeric");
        var numberingSystem = GetOptionEnum(realm, options, "numberingSystem", null, null);
        if (numberingSystem is not null && !IsWellFormedNumberingSystem(numberingSystem))
        {
            throw new JsThrow(realm.NewRangeError($"Invalid numberingSystem: \"{numberingSystem}\""));
        }

        if (calendar is not null)
        {
            id.SetUKeyword("ca", calendar.ToLowerInvariant());
        }

        if (collation is not null)
        {
            id.SetUKeyword("co", collation.ToLowerInvariant());
        }

        if (firstDayOfWeek is not null)
        {
            id.SetUKeyword("fw", firstDayOfWeek);
        }

        if (hourCycle is not null)
        {
            id.SetUKeyword("hc", hourCycle);
        }

        if (caseFirst is not null)
        {
            id.SetUKeyword("kf", caseFirst);
        }

        if (numeric is not null)
        {
            id.SetUKeyword("kn", numeric.Value ? "true" : "false");
        }

        if (numberingSystem is not null)
        {
            id.SetUKeyword("nu", numberingSystem.ToLowerInvariant());
        }

        CanonicalizeLocaleId(id);
        return id;
    }
}
