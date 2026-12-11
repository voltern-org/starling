using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Starling.RegExp;
using NetRegex = System.Text.RegularExpressions.Regex;

namespace Starling.Js.Runtime.Regex;

/// <summary>
/// The .NET backend: delegates matching to
/// <see cref="System.Text.RegularExpressions"/> for the translatable subset of
/// JS patterns, falling back to the Pike VM per pattern for anything outside
/// that subset.
/// </summary>
/// <remarks>
/// Correctness contract: the Pike VM form is the source of truth. The caller
/// always compiles it first (so JS early-error <c>SyntaxError</c>s and capture
/// metadata are identical), then hands it here. We translate only patterns we
/// can prove behave the same under <c>RegexOptions.ECMAScript</c>; if
/// construction throws or the pattern is not translatable we return
/// <c>null</c> and the caller keeps the Pike VM. The .NET path must never throw
/// a different JS-visible error than the Pike VM would.
/// </remarks>
public sealed partial class DotNetRegexMatcher : IRegexMatcher
{
    private readonly NetRegex _regex;
    private readonly bool _sticky;

    // A faster pattern that matches _regex on inputs containing none of
    // _useExactWhen. Two rewrites qualify: leaving '.' as '.', which .NET
    // scans with a vectorized search, and leaving \b / \B as .NET's
    // word-boundary scanner. The lookaround form of \b is several times
    // slower than that scanner. Null when neither rewrite applies.
    private readonly string? _fastSource;
    private readonly SearchValues<char>? _useExactWhen;
    private NetRegex? _fastRegex;
    private InputScan? _lastScan;

    // '.' excludes \n, \r, U+2028 and U+2029. .NET's '.' excludes only \n.
    private static readonly SearchValues<char> s_otherLineTerminators =
        SearchValues.Create("\r\u2028\u2029");

    // .NET's ECMAScript \b treats U+0130 as a word character. JS does not.
    // With u and i, JS also treats U+017F and U+212A as word characters,
    // and that scanner does not.
    private static readonly SearchValues<char> s_wordDiff =
        SearchValues.Create("\u0130");

    private static readonly SearchValues<char> s_wordDiffUnicodeIgnoreCase =
        SearchValues.Create("\u0130\u017F\u212A");

    private static readonly SearchValues<char> s_lineAndWord =
        SearchValues.Create("\r\u2028\u2029\u0130");

    private static readonly SearchValues<char> s_lineAndWordUnicodeIgnoreCase =
        SearchValues.Create("\r\u2028\u2029\u0130\u017F\u212A");

    /// <summary>Whether <see cref="Input"/> must run the exact pattern.</summary>
    private sealed record InputScan(string Input, bool UseExact);

    // JS group index (0-based array over groups 0..CaptureCount) → resolver.
    // .NET numbers named groups after unnamed; JS numbers strictly
    // left-to-right. We resolve each JS index by .NET group NAME for named
    // groups and by .NET positional number for unnamed groups, so
    // Group(jsIndex) always returns the JS-correct capture.
    private readonly int[] _groupNumber;

    // Metadata mirrors the Pike VM form exactly (the source of truth).
    private readonly string _source;
    private readonly RegexFlags _flags;
    private readonly int _captureCount;
    private readonly IReadOnlyDictionary<string, int> _namedCaptures;

    public string Source => _source;
    public RegexFlags Flags => _flags;
    public int CaptureCount => _captureCount;
    public IReadOnlyDictionary<string, int> NamedCaptures => _namedCaptures;
    public IReadOnlyList<string?> GroupNames { get; }

    /// <summary>Delegate a literal whole-string replace to System.Text's
    /// single-pass <see cref="NetRegex.Replace(string,string)"/> — the same
    /// optimized split path, avoiding a per-match <c>Match</c> allocation.
    /// Disabled for sticky regexes (Replace scans forward rather than anchoring
    /// at lastIndex). The replacement is literal (no <c>$</c>), so .NET performs
    /// no substitution and matches JS semantics exactly.</summary>
    public string? TryReplaceLiteral(string input, string literalReplacement, bool global)
    {
        if (_sticky)
        {
            return null;
        }

        return global
            ? RegexFor(input).Replace(input, literalReplacement)
            : RegexFor(input).Replace(input, literalReplacement, 1);
    }

    private DotNetRegexMatcher(NetRegex regex, string? fastSource, SearchValues<char>? useExactWhen, bool sticky, string[] groupKey, CompiledRegex pikeForm)
    {
        _regex = regex;
        _fastSource = fastSource;
        _useExactWhen = useExactWhen;
        _sticky = sticky;
        _groupNumber = new int[groupKey.Length];
        for (var i = 0; i < groupKey.Length; i++)
        {
            _groupNumber[i] = regex.GroupNumberFromName(groupKey[i]);
        }

        _source = pikeForm.Source;
        _flags = pikeForm.Flags;
        _captureCount = pikeForm.CaptureCount;
        _namedCaptures = pikeForm.NamedCaptures;
        GroupNames = pikeForm.GroupNames;
    }

    /// <summary>Build a .NET-backed matcher from the already-compiled Pike VM
    /// form, or return <c>null</c> when the pattern is not translatable (caller
    /// falls back to the Pike VM). Never throws a JS-visible error.</summary>
    internal static IRegexMatcher? TryCreate(CompiledRegex pikeForm)
    {
        var source = pikeForm.Source;
        var flags = pikeForm.Flags;

        // .NET keeps a group's value from an earlier loop iteration; JS clears
        // it at the start of each iteration.
        // Duplicate group names: .NET merges them into one group. Modifier
        // groups: .NET inline options differ from (?ims-ims:…).
        if (pikeForm.Program.ResetsLoopCaptures || pikeForm.HasModifiers || HasDuplicateNames(pikeForm)
            || !IsTranslatable(source, flags, pikeForm.CaptureCount, pikeForm.NamedCaptures.Count > 0))
        {
            return null;
        }

        var names = pikeForm.GroupNames;
        var rewritten = RewriteForDotNet(source, flags, names, FastForm.None);
        if (rewritten is null)
        {
            return null;
        }

        // ECMAScript cannot be combined with Singleline or IgnoreCase. DotAll
        // and ignore-case are rewritten into the pattern instead.
        // Compiled emits the matcher. IsDynamicCodeSupported is the guard the
        // NativeAOT compiler recognizes, so this branch is dropped there and
        // the interpreter remains. Where the runtime cannot compile the IL,
        // .NET treats Compiled as a no-op.
        var options = RegexOptions.ECMAScript | RegexOptions.CultureInvariant;
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            if (RuntimeFeature.IsDynamicCodeCompiled)
            {
                options |= RegexOptions.Compiled;
            }
        }

        NetRegex regex;
        try
        {
            regex = new NetRegex(rewritten, options);
        }
        catch (ArgumentException)
        {
            // RegexOptions.ECMAScript rejects some constructs and bad-for-.NET
            // patterns throw here (RegexParseException derives from
            // ArgumentException). Fall back to the Pike VM rather than
            // surfacing a non-JS error.
            return null;
        }

        var groupKey = BuildGroupKey(pikeForm);
        var sticky = (flags & RegexFlags.Sticky) != 0;
        var fast = RewriteForDotNet(source, flags, names, FastForm.BareDot | FastForm.NativeBoundary);
        string? fastSource = null;
        SearchValues<char>? useExactWhen = null;
        if (fast is not null && fast != rewritten)
        {
            var boundaryOnly = RewriteForDotNet(source, flags, names, FastForm.NativeBoundary);
            var dotOnly = RewriteForDotNet(source, flags, names, FastForm.BareDot);
            if (boundaryOnly is not null && dotOnly is not null)
            {
                bool scanLines = fast != boundaryOnly;
                bool scanWord = fast != dotOnly;
                if (scanLines || scanWord)
                {
                    bool unicodeIgnoreCase = (flags & (RegexFlags.Unicode | RegexFlags.UnicodeSets)) != 0
                        && (flags & RegexFlags.IgnoreCase) != 0;
                    fastSource = fast;
                    useExactWhen = SlowInputChars(scanLines, scanWord, unicodeIgnoreCase);
                }
            }
        }

        return new DotNetRegexMatcher(regex, fastSource, useExactWhen, sticky, groupKey, pikeForm);
    }

    // Characters that make the fast pattern disagree with JS. The exact
    // pattern runs when the input contains any of them.
    private static SearchValues<char> SlowInputChars(bool lineBreaks, bool wordDiff, bool unicodeIgnoreCase)
    {
        if (lineBreaks && wordDiff)
        {
            return unicodeIgnoreCase ? s_lineAndWordUnicodeIgnoreCase : s_lineAndWord;
        }

        if (wordDiff)
        {
            return unicodeIgnoreCase ? s_wordDiffUnicodeIgnoreCase : s_wordDiff;
        }

        return s_otherLineTerminators;
    }

    [Flags]
    private enum FastForm
    {
        None = 0,
        BareDot = 1,
        NativeBoundary = 2,
    }

    private static bool HasDuplicateNames(CompiledRegex pikeForm)
    {
        var named = 0;
        foreach (var name in pikeForm.GroupNames)
        {
            if (name is not null)
            {
                named++;
            }
        }

        return named != pikeForm.NamedCaptures.Count;
    }

    // Map JS group index (0..CaptureCount) to the key used to fetch the .NET
    // Match.Groups entry. JS numbers ALL groups strictly left-to-right; .NET
    // numbers UNNAMED groups first (1,2,...) and named groups after, but exposes
    // named groups by NAME. So:
    //   * named JS group  → its name (Match.Groups[name] works regardless of
    //                       .NET's internal numbering)
    //   * unnamed JS group → its 1-based position AMONG THE UNNAMED GROUPS, which
    //                        is exactly its .NET positional number
    // Index 0 is always the whole match ("0").
    private static string[] BuildGroupKey(CompiledRegex pikeForm)
    {
        int count = pikeForm.CaptureCount;
        var key = new string[count + 1];
        key[0] = "0";
        // Invert NamedCaptures (name → JS index) into JS index → name.
        var nameByIndex = new Dictionary<int, string>();
        foreach (var (name, idx) in pikeForm.NamedCaptures)
        {
            nameByIndex[idx] = name;
        }

        int unnamedSeq = 0; // .NET assigns unnamed groups numbers 1,2,... in order.
        for (int i = 1; i <= count; i++)
        {
            if (nameByIndex.TryGetValue(i, out var name))
            {
                key[i] = name;
            }
            else
            {
                unnamedSeq++;
                key[i] = unnamedSeq.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        return key;
    }

    /// <summary>Escapes that .NET reads differently from JS without u: \c
    /// without a letter, a short \u, legacy octal or out-of-range decimal
    /// escapes, the backreference forms \k, \&lt; and \' where JS has an
    /// identity escape, and a class escape beside '-', which .NET splices
    /// into a range.</summary>
    private static bool IsAnnexBEscape(string source, int at, bool inClass, int captureCount, bool hasNamedGroups)
    {
        char n = source[at];
        if (!inClass && (n is '<' or '\'' || (n == 'k' && !hasNamedGroups)))
        {
            return true;
        }

        if (inClass && n is 'd' or 'D' or 'w' or 'W')
        {
            return source[at - 2] == '-' || (at + 1 < source.Length && source[at + 1] == '-');
        }

        if (n == 'c')
        {
            return at + 1 >= source.Length || !char.IsAsciiLetter(source[at + 1]);
        }

        // An incomplete \x is the letter x in JS; .NET would read the hex
        // digits that follow, or a rewrite placed after them.
        if (n == 'x')
        {
            return at + 2 >= source.Length || !char.IsAsciiHexDigit(source[at + 1]) || !char.IsAsciiHexDigit(source[at + 2]);
        }

        if (n == 'u')
        {
            return at + 4 >= source.Length || !char.IsAsciiHexDigit(source[at + 1]) || !char.IsAsciiHexDigit(source[at + 2])
                || !char.IsAsciiHexDigit(source[at + 3]) || !char.IsAsciiHexDigit(source[at + 4]);
        }

        if (char.IsAsciiLetter(n))
        {
            // An identity escape such as \a or \e names a character in .NET.
            return !"bBdDwWsSfnrtvxkpP".Contains(n);
        }

        if (!char.IsAsciiDigit(n))
        {
            return false;
        }

        if (n == '0')
        {
            return at + 1 < source.Length && char.IsAsciiDigit(source[at + 1]);
        }

        if (inClass)
        {
            return true;
        }

        var end = at;
        while (end < source.Length && char.IsAsciiDigit(source[end]))
        {
            end++;
        }

        return !int.TryParse(source.AsSpan(at, end - at), out var group) || group > captureCount;
    }

    // ------------------------------------------------------------------
    //                       Translatability check
    // ------------------------------------------------------------------
    // Fall back to the Pike VM when a textual rewrite cannot match JS:
    //   * \p / \P, v-mode set syntax, and a code-point atom (. [^ \D \W \S,
    //     a non-BMP code unit, \u{…} above U+FFFF) under u/v
    //   * ignore-case together with a backreference, a non-ASCII literal, or
    //     a character class (class folding is range-sensitive)
    //   * Annex B identity escapes and a '-' beside \d \D \w \W in a class
    // \b / \B, dotAll, [] / [^], and ASCII ignore-case are rewritten below.
    private static bool IsTranslatable(string source, RegexFlags flags, int captureCount, bool hasNamedGroups)
    {
        bool unicode = (flags & (RegexFlags.Unicode | RegexFlags.UnicodeSets)) != 0;
        bool unicodeSets = (flags & RegexFlags.UnicodeSets) != 0;
        bool ignoreCase = (flags & RegexFlags.IgnoreCase) != 0;
        bool inClass = false;

        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            if (unicode && char.IsSurrogate(c))
            {
                return false;
            }

            if (ignoreCase && c > 0x7F)
            {
                return false;
            }

            if (c == '[' && !inClass)
            {
                // A class under ignore-case needs range-aware folding. Literals
                // are expanded; the class stays on the Pike VM.
                if (ignoreCase)
                {
                    return false;
                }

                int p = i + 1;
                if (p < source.Length && source[p] == '^' && unicode)
                {
                    return false;
                }

                // [] and [^] are rewritten; don't treat the closing ']' as a member.
                if (p < source.Length && source[p] == ']')
                {
                    i = p;
                    continue;
                }

                if (p + 1 < source.Length && source[p] == '^' && source[p + 1] == ']')
                {
                    i = p + 1;
                    continue;
                }

                inClass = true;
                continue;
            }

            if (c == ']' && inClass)
            {
                inClass = false;
                continue;
            }

            if (inClass && unicodeSets && (c == '[' || IsSetOperator(source, i)))
            {
                return false;
            }

            if (unicode && !inClass && c == '.')
            {
                return false;
            }

            if (c == '\\' && i + 1 < source.Length)
            {
                char n = source[i + 1];
                if (unicodeSets && n == 'q')
                {
                    return false;
                }

                if (n == 'u' && i + 2 < source.Length && source[i + 2] == '{')
                {
                    if (!unicode || !TryReadBracedHex(source, i + 3, out var cp, out var end) || cp > 0xFFFF
                        || (ignoreCase && cp > 0x7F))
                    {
                        return false;
                    }

                    i = end;
                    continue;
                }

                if (IsAnnexBEscape(source, i + 1, inClass, captureCount, hasNamedGroups))
                {
                    return false;
                }

                // \p{...} / \P{...} Unicode property escapes — not in ECMAScript mode.
                if (n is 'p' or 'P')
                {
                    return false;
                }

                // Under u/v these match a whole code point. A lone class of one
                // of them is the same set, so it is not one code unit either.
                if (unicode && n is 'D' or 'W' or 'S')
                {
                    return false;
                }

                // IgnoreCase would fold the backreference itself. JS folds only
                // the characters the referent matched.
                if (ignoreCase && !inClass
                    && (n is >= '1' and <= '9' || (n == 'k' && i + 2 < source.Length && source[i + 2] == '<')))
                {
                    return false;
                }

                if (ignoreCase && EscapeValueAboveAscii(source, i))
                {
                    return false;
                }

                // Skip the escaped char so a literal "\\" or "\p" inside text
                // is not double-scanned.
                i++;
                continue;
            }

            // A quantified group whose body can match empty via one path but
            // not another: JS's RepeatMatcher backtracks inside the empty
            // iteration, .NET aborts the loop. Detect the "nullable atom just
            // before ')' + quantifier" shape and keep those on the Pike VM.
            if ((c == '?' || c == '*' || c == '}') && i + 2 < source.Length && source[i + 1] == ')')
            {
                char after = source[i + 2];
                if (after == '*' || after == '+' || after == '?' || after == '{')
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsSetOperator(string source, int i)
        => i + 1 < source.Length && source[i] == source[i + 1] && source[i] is '&' or '-';

    private static bool EscapeValueAboveAscii(string source, int slash)
    {
        if (slash + 1 >= source.Length)
        {
            return false;
        }

        char n = source[slash + 1];
        if (n == 'x' && slash + 3 < source.Length && IsHex(source[slash + 2]) && IsHex(source[slash + 3]))
        {
            return ((Hex(source[slash + 2]) << 4) + Hex(source[slash + 3])) > 0x7F;
        }

        if (n == 'u' && slash + 5 < source.Length
            && IsHex(source[slash + 2]) && IsHex(source[slash + 3])
            && IsHex(source[slash + 4]) && IsHex(source[slash + 5]))
        {
            int value = (Hex(source[slash + 2]) << 12) + (Hex(source[slash + 3]) << 8)
                + (Hex(source[slash + 4]) << 4) + Hex(source[slash + 5]);
            return value > 0x7F;
        }

        return false;
    }

    // JS \s (WhiteSpace + LineTerminator), as .NET class contents.
    private const string JsWhitespaceSet =
        "\\t-\\r \\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000\\ufeff";

    // .NET's ECMAScript mode still diverges from JS on a few constructs:
    //   * \s is ASCII-only there, JS includes the Unicode spaces
    //   * \w / \b treat U+0130 as a word character
    //   * the NEGATED escapes (\S/\W/\D) match with Unicode tables
    //   * '.' excludes only \n, JS also excludes \r/\u2028/\u2029 (or, with
    //     dotAll and no u/v, matches every UTF-16 code unit)
    //   * '$' (non-multiline) also matches before a trailing \n
    //   * IgnoreCase folds U+212A to k; JS Canonicalize does not, unless u/v
    //   * named groups are numbered after unnamed groups
    // Rewrite those in one pass. Text appended for the exact \b / \B is
    // already the final .NET pattern: its ^ and $ must not be rewritten again.
    // <paramref name="fast"/> leaves '.' and \b / \B in the forms .NET scans
    // quickly. Callers use that text only when the input has none of the
    // characters that would make it disagree.
    // Returns null (fall back to the Pike VM) when a rewrite cannot be proven.
    private static string? RewriteForDotNet(string source, RegexFlags flags, System.Collections.Generic.IReadOnlyList<string?> groupNames, FastForm fast)
    {
        bool multiline = (flags & RegexFlags.Multiline) != 0;
        bool dotAll = (flags & RegexFlags.DotAll) != 0;
        bool unicode = (flags & (RegexFlags.Unicode | RegexFlags.UnicodeSets)) != 0;
        bool ignoreCase = (flags & RegexFlags.IgnoreCase) != 0;

        var sb = new System.Text.StringBuilder(source.Length + 16);
        bool inClass = false;
        int groupsOpened = 0;
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            if (c == '\\' && i + 1 < source.Length)
            {
                char n = source[i + 1];
                // Decimal escapes: a backward reference is renumbered onto
                // .NET's unnamed-first numbering. A forward reference, and an
                // in-class decimal (Annex B octal), stay on the Pike VM.
                if (n >= '1' && n <= '9')
                {
                    var num = 0;
                    var j = i + 1;
                    while (j < source.Length && source[j] >= '0' && source[j] <= '9')
                    {
                        num = (num * 10) + (source[j] - '0');
                        j++;
                    }

                    if (inClass || num > groupsOpened || num >= groupNames.Count)
                    {
                        return null;
                    }

                    var name = groupNames[num];
                    if (name is not null)
                    {
                        sb.Append(@"\k<").Append(name).Append('>');
                    }
                    else
                    {
                        sb.Append('\\');
                        sb.Append(UnnamedOrdinal(groupNames, num).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }

                    i = j - 1;
                    continue;
                }

                switch (n)
                {
                    case 's':
                        if (inClass)
                        {
                            sb.Append(JsWhitespaceSet);
                        }
                        else
                        {
                            sb.Append('[').Append(JsWhitespaceSet).Append(']');
                        }

                        i++;
                        continue;
                    case 'S':
                        if (inClass)
                        {
                            return null;
                        }

                        sb.Append("[^").Append(JsWhitespaceSet).Append(']');
                        i++;
                        continue;
                    case 'w':
                        // .NET's ECMAScript word class also matches U+0130.
                        var word = WordClassBody(unicode, ignoreCase);
                        sb.Append(inClass ? word : "[" + word + "]");
                        i++;
                        continue;
                    case 'W':
                        if (inClass)
                        {
                            return null;
                        }

                        sb.Append("[^").Append(WordClassBody(unicode, ignoreCase)).Append(']');
                        i++;
                        continue;
                    case 'D':
                        if (inClass)
                        {
                            return null;
                        }

                        sb.Append("[^0-9]");
                        i++;
                        continue;
                    case 'b':
                    case 'B':
                        if (inClass || (fast & FastForm.NativeBoundary) != 0)
                        {
                            // \b in a class is a backspace. Outside a class, the
                            // fast form is .NET's own \b scanner.
                            sb.Append('\\').Append(n);
                        }
                        else
                        {
                            sb.Append(WordBoundary(n == 'b', unicode, ignoreCase));
                        }

                        i++;
                        continue;
                    default:
                        if (n == 'u' && i + 2 < source.Length && source[i + 2] == '{')
                        {
                            if (!unicode || !TryReadBracedHex(source, i + 3, out var braced, out var end) || braced > 0xFFFF)
                            {
                                return null;
                            }

                            if (ignoreCase)
                            {
                                if (braced > 0x7F || !AppendFolded(sb, braced, unicode))
                                {
                                    return null;
                                }
                            }
                            else
                            {
                                AppendPatternAtom(sb, braced);
                            }

                            i = end;
                            continue;
                        }

                        if (ignoreCase && !inClass && TryReadFixedCharEscape(source, i, out var decoded, out var next))
                        {
                            if (decoded > 0x7F || !AppendFolded(sb, decoded, unicode))
                            {
                                return null;
                            }

                            i = next - 1;
                            continue;
                        }

                        sb.Append(c).Append(n);
                        i++;
                        continue;
                }
            }

            if (c == '(' && !inClass)
            {
                // Count capture groups seen so far: plain '(' and named
                // '(?<name>' (not lookbehinds '(?<=' / '(?<!').
                if (i + 1 >= source.Length || source[i + 1] != '?')
                {
                    groupsOpened++;
                }
                else if (i + 2 < source.Length && source[i + 2] == '<'
                    && (i + 3 >= source.Length || (source[i + 3] != '=' && source[i + 3] != '!')))
                {
                    groupsOpened++;
                }

                sb.Append(c);
                continue;
            }

            if (c == '[' && !inClass)
            {
                if (TryRewriteSpecialClass(source, i, unicode, ignoreCase, out var special, out var close))
                {
                    if (special is null)
                    {
                        return null;
                    }

                    sb.Append(special);
                    i = close;
                    continue;
                }

                inClass = true;
                sb.Append(c);
                continue;
            }

            if (c == ']' && inClass)
            {
                inClass = false;
                sb.Append(c);
                continue;
            }

            if (inClass && c == '-')
            {
                char neighbor = ClassEscapeBesideDash(source, i);
                if (neighbor is 'd' or 'D' or 'w' or 'W')
                {
                    return null;
                }

                if (neighbor is 's' or 'S')
                {
                    sb.Append(@"\-");
                    continue;
                }
            }

            if (!inClass && c == '.')
            {
                if (unicode)
                {
                    return null;
                }

                // ECMAScript | Singleline throws, so dotAll is a class of every
                // UTF-16 code unit. The same text is produced for the bare-dot
                // form, which disables that fast path (it would not match \n).
                if (dotAll)
                {
                    sb.Append(@"[\u0000-\uFFFF]");
                    continue;
                }

                if ((fast & FastForm.BareDot) == 0)
                {
                    sb.Append(@"[^\n\r\u2028\u2029]");
                    continue;
                }
            }

            if (!inClass && ignoreCase && char.IsAsciiLetter(c))
            {
                if (!AppendFolded(sb, c, unicode))
                {
                    return null;
                }

                continue;
            }

            if (!inClass && c == '$')
            {
                // JS $ never matches before a trailing \n the way .NET's does;
                // multiline breaks at all four LineTerminators, not just \n.
                sb.Append(multiline ? "(?=\\z|[\\n\\r\\u2028\\u2029])" : "\\z");
                continue;
            }

            if (!inClass && c == '^' && multiline)
            {
                sb.Append("(?<=\\A|[\\n\\r\\u2028\\u2029])");
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    // JS group N that is unnamed is its position among unnamed groups, which
    // is the number .NET assigns. Named group N is addressed by name.
    private static int UnnamedOrdinal(System.Collections.Generic.IReadOnlyList<string?> groupNames, int jsIndex)
    {
        var n = 0;
        for (var i = 1; i <= jsIndex; i++)
        {
            if (groupNames[i] is null)
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>§22.2.2.9.4 WordCharacters. U+017F and U+212A join the ASCII
    /// word set only when both a unicode flag and ignore-case are set.</summary>
    private static string WordClassBody(bool unicode, bool ignoreCase)
        => unicode && ignoreCase ? @"0-9A-Za-z_\u017F\u212A" : "0-9A-Za-z_";

    // Fixed-width lookaround. ^ and $ here are .NET anchors (no Multiline):
    // callers append this text and do not scan it again. \b is not
    // multiline-sensitive.
    private static string WordBoundary(bool boundary, bool unicode, bool ignoreCase)
    {
        var w = WordClassBody(unicode, ignoreCase);
        return boundary
            ? $"(?:(?<=^|[^{w}])(?=[{w}])|(?<=[{w}])(?=$|[^{w}]))"
            : $"(?:(?<=^|[^{w}])(?=$|[^{w}])|(?<=[{w}])(?=[{w}]))";
    }

    // [] , [^] , and a class whose only member is one class escape (optionally
    // negated). Returns false when <paramref name="open"/> is an ordinary class.
    // <paramref name="rewritten"/> is null when the form is recognized but not
    // one code unit under u/v.
    private static bool TryRewriteSpecialClass(string source, int open, bool unicode, bool ignoreCase, out string? rewritten, out int close)
    {
        rewritten = null;
        close = open;
        int i = open + 1;
        if (i >= source.Length)
        {
            return false;
        }

        if (source[i] == ']')
        {
            rewritten = "(?!)";
            close = i;
            return true;
        }

        bool neg = false;
        if (source[i] == '^')
        {
            neg = true;
            i++;
            if (i < source.Length && source[i] == ']')
            {
                close = i;
                rewritten = unicode ? null : @"[\u0000-\uFFFF]";
                return true;
            }
        }

        if (i + 2 < source.Length && source[i] == '\\' && source[i + 2] == ']'
            && source[i + 1] is 'd' or 'D' or 'w' or 'W' or 's' or 'S')
        {
            close = i + 2;
            rewritten = RewriteLoneClass(source[i + 1], neg, unicode, ignoreCase);
            return true;
        }

        return false;
    }

    private static string? RewriteLoneClass(char n, bool negated, bool unicode, bool ignoreCase)
    {
        bool complement = n is 'D' or 'W' or 'S';
        bool finalNeg = complement ^ negated;
        // A complemented set under u/v matches a code point, not one code unit.
        if (unicode && finalNeg)
        {
            return null;
        }

        string set = n is 'd' or 'D'
            ? "0-9"
            : n is 'w' or 'W'
                ? WordClassBody(unicode, ignoreCase)
                : JsWhitespaceSet;
        return finalNeg ? "[^" + set + "]" : "[" + set + "]";
    }

    private static char ClassEscapeBesideDash(string source, int dash)
    {
        if (dash >= 2 && source[dash - 2] == '\\'
            && source[dash - 1] is 'd' or 'D' or 'w' or 'W' or 's' or 'S')
        {
            return source[dash - 1];
        }

        if (dash + 2 < source.Length && source[dash + 1] == '\\'
            && source[dash + 2] is 'd' or 'D' or 'w' or 'W' or 's' or 'S')
        {
            return source[dash + 2];
        }

        return '\0';
    }

    // Canonicalize (§22.2.2.7.3). Equivalents includes cp, or is empty when
    // cp is alone. Never RegexOptions.IgnoreCase: that matches U+212A for k.
    private static bool AppendFolded(System.Text.StringBuilder sb, int cp, bool unicode)
    {
        var eqs = RegexCanonicalize.Equivalents(cp, unicode);
        if (eqs.Length == 0)
        {
            AppendPatternAtom(sb, cp);
            return true;
        }

        sb.Append('[');
        for (var i = 0; i < eqs.Length; i++)
        {
            if ((uint)eqs[i] > 0xFFFF)
            {
                return false;
            }

            AppendPatternAtom(sb, eqs[i]);
        }

        sb.Append(']');
        return true;
    }

    private static void AppendPatternAtom(System.Text.StringBuilder sb, int cp)
    {
        if (cp is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_')
        {
            sb.Append((char)cp);
            return;
        }

        sb.Append("\\u");
        sb.Append(cp.ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
    }

    private static bool TryReadFixedCharEscape(string source, int slash, out int cp, out int next)
    {
        cp = 0;
        next = slash;
        if (slash + 1 >= source.Length || source[slash] != '\\')
        {
            return false;
        }

        int at = slash + 1;
        char n = source[at];
        switch (n)
        {
            case 'n': cp = '\n'; next = at + 1; return true;
            case 'r': cp = '\r'; next = at + 1; return true;
            case 't': cp = '\t'; next = at + 1; return true;
            case 'f': cp = '\f'; next = at + 1; return true;
            case 'v': cp = '\v'; next = at + 1; return true;
            case 'x':
                if (at + 2 < source.Length && IsHex(source[at + 1]) && IsHex(source[at + 2]))
                {
                    cp = (Hex(source[at + 1]) << 4) + Hex(source[at + 2]);
                    next = at + 3;
                    return true;
                }

                return false;
            case 'u':
                if (at + 4 < source.Length && IsHex(source[at + 1]) && IsHex(source[at + 2])
                    && IsHex(source[at + 3]) && IsHex(source[at + 4]))
                {
                    cp = (Hex(source[at + 1]) << 12) + (Hex(source[at + 2]) << 8)
                        + (Hex(source[at + 3]) << 4) + Hex(source[at + 4]);
                    next = at + 5;
                    return true;
                }

                return false;
            case 'c':
                if (at + 1 < source.Length && char.IsAsciiLetter(source[at + 1]))
                {
                    cp = source[at + 1] % 32;
                    next = at + 2;
                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    private static bool TryReadBracedHex(string source, int start, out int cp, out int end)
    {
        cp = 0;
        end = start;
        int i = start;
        int value = 0;
        int digits = 0;
        while (i < source.Length && source[i] != '}')
        {
            if (!IsHex(source[i]) || digits >= 6)
            {
                return false;
            }

            value = (value << 4) + Hex(source[i]);
            digits++;
            i++;
        }

        if (digits == 0 || i >= source.Length || source[i] != '}')
        {
            return false;
        }

        cp = value;
        end = i;
        return true;
    }

    private static bool IsHex(char c) => Hex(c) >= 0;

    private static int Hex(char c)
        => c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            >= 'A' and <= 'F' => c - 'A' + 10,
            _ => -1,
        };

    /// <summary>The fast form when <paramref name="input"/> contains none of
    /// the characters that would make it disagree, else the exact form. The
    /// scan is cached for the last input, so a global loop over one string
    /// scans it once.</summary>
    private NetRegex RegexFor(string input)
    {
        if (_fastSource is null || _useExactWhen is null)
        {
            return _regex;
        }

        var scan = _lastScan;
        if (scan is null || !ReferenceEquals(scan.Input, input))
        {
            _lastScan = scan = new InputScan(input, input.AsSpan().ContainsAny(_useExactWhen));
        }

        return scan.UseExact ? _regex : (_fastRegex ??= new NetRegex(_fastSource, _regex.Options));
    }

    // ------------------------------------------------------------------
    //                       Exec
    // ------------------------------------------------------------------
    public IRegexMatch? Exec(string input, int start)
    {
        // Guard the same way the intrinsic already does before calling us.
        if (start < 0)
        {
            start = 0;
        }

        if (start > input.Length)
        {
            return null;
        }

        // Non-sticky: Match(input, start) scans forward from start, matching the
        // Pike VM contract. Sticky: scan, then reject unless anchored at start.
        var m = RegexFor(input).Match(input, start);
        if (!m.Success)
        {
            return null;
        }

        if (_sticky && m.Index != start)
        {
            return null;
        }

        return new DotNetRegexMatch(m, input, _groupNumber);
    }

    public bool ExecSpans(string input, int start, int[] spanBuffer, out int matchStart, out int matchEnd)
    {
        if (start < 0)
        {
            start = 0;
        }

        if (start > input.Length)
        {
            matchStart = -1;
            matchEnd = -1;
            return false;
        }

        if (_captureCount == 0)
        {
            // No groups to report: a ValueMatch gives the span without
            // allocating a Match. EnumerateMatches(span, startat) runs the same
            // scan as Match(string, startat), with anchors and lookbehind
            // relative to the whole input.
            foreach (var vm in RegexFor(input).EnumerateMatches(input, start))
            {
                if (_sticky && vm.Index != start)
                {
                    break;
                }

                spanBuffer[0] = matchStart = vm.Index;
                spanBuffer[1] = matchEnd = vm.Index + vm.Length;
                return true;
            }

            matchStart = -1;
            matchEnd = -1;
            return false;
        }

        var m = RegexFor(input).Match(input, start);
        if (!m.Success || (_sticky && m.Index != start))
        {
            matchStart = -1;
            matchEnd = -1;
            return false;
        }

        // Group 0 is the whole match.
        spanBuffer[0] = m.Index;
        spanBuffer[1] = m.Index + m.Length;
        var groups = m.Groups;
        for (int i = 1; i <= _captureCount; i++)
        {
            // _groupNumber routes JS index → .NET group number, the same
            // resolution Group/GroupSpan use, so the JS numbering stays correct.
            var g = groups[_groupNumber[i]];
            int si = i * 2;
            if (g is { Success: true })
            {
                spanBuffer[si] = g.Index;
                spanBuffer[si + 1] = g.Index + g.Length;
            }
            else
            {
                spanBuffer[si] = -1;
                spanBuffer[si + 1] = -1;
            }
        }
        matchStart = m.Index;
        matchEnd = m.Index + m.Length;
        return true;
    }
}

/// <summary>Maps a .NET <see cref="Match"/> onto the JS match shape, using the
/// JS-index → .NET-group key built at compile time.</summary>
public sealed class DotNetRegexMatch : IRegexMatch
{
    private readonly Match _match;
    private readonly string _input;
    private readonly int[] _groupNumber;

    internal DotNetRegexMatch(Match match, string input, int[] groupNumber)
    {
        _match = match;
        _input = input;
        _groupNumber = groupNumber;
    }

    public int Start => _match.Index;
    public int End => _match.Index + _match.Length;
    public string Input => _input;

    public string? Group(int i)
    {
        if (i == 0)
        {
            return _match.Value;
        }

        var g = ResolveGroup(i);
        return g is { Success: true } ? g.Value : null;
    }

    public (int Start, int End)? GroupSpan(int i)
    {
        if (i == 0)
        {
            return (_match.Index, _match.Index + _match.Length);
        }

        var g = ResolveGroup(i);
        return g is { Success: true } ? (g.Index, g.Index + g.Length) : null;
    }

    private Group? ResolveGroup(int jsIndex)
    {
        if (jsIndex < 0 || jsIndex >= _groupNumber.Length)
        {
            return null;
        }

        return _match.Groups[_groupNumber[jsIndex]];
    }
}
