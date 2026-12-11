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

    // The pattern with each JS '.' left as the .NET '.', which excludes only
    // \n. On an input without \r, U+2028 or U+2029 it matches exactly what
    // _regex does, and .NET scans a '.' loop with a vectorized search where
    // it tests the [^\n\r\u2028\u2029] class one character at a time.
    // Null when the pattern has no '.' to rewrite.
    private readonly string? _bareDotSource;
    private NetRegex? _bareDotRegex;
    private LineBreakScan? _lastShortScan;
    private LongLineBreakScan? _lastLongScan;

    private static readonly System.Buffers.SearchValues<char> s_otherLineTerminators =
        System.Buffers.SearchValues.Create("\r\u2028\u2029");

    /// <summary>Whether <see cref="Input"/> has a line terminator other than \n.</summary>
    private sealed record LineBreakScan(string Input, bool HasOther);

    /// <summary>A <see cref="LineBreakScan"/> for an input too long to keep
    /// alive: a cached matcher can outlive every RegExp object and input that
    /// used it.</summary>
    private sealed record LongLineBreakScan(WeakReference<string> Input, bool HasOther);

    // The longest input a matcher keeps alive for its scan cache.
    private const int MaxStrongScanLength = 4096;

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

    private DotNetRegexMatcher(NetRegex regex, string? bareDotSource, bool sticky, string[] groupKey, CompiledRegex pikeForm)
    {
        _regex = regex;
        _bareDotSource = bareDotSource;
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

        var rewritten = RewriteForDotNet(source, flags, pikeForm.NamedCaptures.Count > 0, bareDot: false);
        if (rewritten is null)
        {
            return null;
        }

        source = rewritten;

        var options = RegexOptions.ECMAScript | RegexOptions.CultureInvariant;
        if ((flags & RegexFlags.DotAll) != 0)
        {
            options |= RegexOptions.Singleline;
        }

        NetRegex regex;
        try
        {
            regex = new NetRegex(source, options);
        }
        catch (ArgumentException)
        {
            // RegexOptions.ECMAScript rejects some constructs (e.g. it cannot be
            // combined with certain features) and bad-for-.NET patterns throw
            // here (RegexParseException derives from ArgumentException). Fall back
            // to the Pike VM rather than surfacing a non-JS error.
            return null;
        }

        var groupKey = BuildGroupKey(pikeForm);
        var sticky = (flags & RegexFlags.Sticky) != 0;
        var bareDot = RewriteForDotNet(pikeForm.Source, flags, pikeForm.NamedCaptures.Count > 0, bareDot: true);
        return new DotNetRegexMatcher(regex, bareDot == source ? null : bareDot, sticky, groupKey, pikeForm);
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
    // Fall back to the Pike VM whenever any of these is present:
    //   * the u (Unicode) or v (UnicodeSets) flag
    //   * the i flag: .NET case equivalence is not JS Canonicalize, even for
    //     ASCII patterns (it matches U+212A KELVIN SIGN for k)
    //   * \p{ or \P{ property escapes
    //   * \b or \B outside a class (the .NET word class has U+0130 and U+0131)
    // These are the spots where .NET's ECMAScript mode and JS diverge.
    private static bool IsTranslatable(string source, RegexFlags flags, int captureCount, bool hasNamedGroups)
    {
        if ((flags & (RegexFlags.Unicode | RegexFlags.UnicodeSets | RegexFlags.IgnoreCase)) != 0)
        {
            return false;
        }

        bool inClass = false;

        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            if (c == '[' && !inClass)
            {
                // JS reads [] and [^] as an empty class and any character;
                // .NET takes the ']' as a class member.
                var first = i + 1 < source.Length && source[i + 1] == '^' ? i + 2 : i + 1;
                if (first < source.Length && source[first] == ']')
                {
                    return false;
                }

                inClass = true;
            }
            else if (c == ']')
            {
                inClass = false;
            }

            if (c == '\\' && i + 1 < source.Length)
            {
                char n = source[i + 1];
                if (IsAnnexBEscape(source, i + 1, inClass, captureCount, hasNamedGroups))
                {
                    return false;
                }

                // \p{...} / \P{...} Unicode property escapes — not in ECMAScript mode.
                if (n == 'p' || n == 'P')
                {
                    return false;
                }

                // .NET's \b and \B test its own word class, which also has
                // U+0130 and U+0131. In a class, \b is a backspace.
                if (!inClass && n is 'b' or 'B')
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

    // JS \s (WhiteSpace + LineTerminator), as .NET class contents.
    private const string JsWhitespaceSet =
        "\\t-\\r \\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000\\ufeff";

    // .NET's ECMAScript mode still diverges from JS on a few constructs:
    //   * \s is ASCII-only there, JS includes the Unicode spaces
    //   * the NEGATED escapes (\S/\W/\D) match with Unicode tables
    //   * '.' excludes only \n, JS also excludes \r/\u2028/\u2029
    //   * '$' (non-multiline) also matches before a trailing \n
    // Rewrite those to exact JS-semantics equivalents; return null (fall back
    // to the Pike VM) for the spots a textual rewrite cannot express safely.
    private static string? RewriteForDotNet(string source, RegexFlags flags, bool hasNamedGroups, bool bareDot)
    {
        bool multiline = (flags & RegexFlags.Multiline) != 0;
        bool dotAll = (flags & RegexFlags.DotAll) != 0;

        var sb = new System.Text.StringBuilder(source.Length + 16);
        bool inClass = false;
        int groupsOpened = 0;
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            if (c == '\\' && i + 1 < source.Length)
            {
                char n = source[i + 1];
                // Decimal escapes: fine for a backward reference, but .NET
                // resolves a forward/ambiguous \1 as octal where JS sees a
                // backreference, and in-class \1 is Annex B octal. Those two
                // stay on the Pike VM.
                if (n >= '1' && n <= '9')
                {
                    // .NET numbers named groups after the unnamed ones, so a
                    // numbered backreference can name a different group.
                    if (inClass || hasNamedGroups)
                    {
                        return null;
                    }

                    var num = 0;
                    var j = i + 1;
                    while (j < source.Length && source[j] >= '0' && source[j] <= '9')
                    {
                        num = num * 10 + (source[j] - '0');
                        j++;
                    }

                    if (num > groupsOpened)
                    {
                        return null;
                    }
                }

                switch (n)
                {
                    case 's':
                        if (inClass)
                        {
                            // A neighbouring '-' would splice the inserted set
                            // into a range; leave those to the Pike VM.
                            if ((i > 0 && source[i - 1] == '-') || (i + 2 < source.Length && source[i + 2] == '-'))
                            {
                                return null;
                            }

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
                        // .NET's ECMAScript word class also has U+0130 and U+0131.
                        sb.Append(inClass ? "0-9A-Za-z_" : "[0-9A-Za-z_]");
                        i++;
                        continue;
                    case 'W':
                        if (inClass)
                        {
                            return null;
                        }

                        sb.Append("[^0-9A-Za-z_]");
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
                    default:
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

            if (!inClass && c == '.' && !dotAll && !bareDot)
            {
                sb.Append("[^\\n\\r\\u2028\\u2029]");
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

    /// <summary>The bare-'.' form when <paramref name="input"/> has no line
    /// terminator other than \n, else the exact form. The scan is cached for
    /// the last input, so a global loop over one string scans it once.</summary>
    private NetRegex RegexFor(string input)
    {
        if (_bareDotSource is null)
        {
            return _regex;
        }

        bool hasOther;
        if (input.Length <= MaxStrongScanLength)
        {
            var scan = _lastShortScan;
            if (scan is null || !ReferenceEquals(scan.Input, input))
            {
                _lastShortScan = scan = new LineBreakScan(input, input.AsSpan().IndexOfAny(s_otherLineTerminators) >= 0);
            }

            hasOther = scan.HasOther;
        }
        else
        {
            var scan = _lastLongScan;
            if (scan is null || !scan.Input.TryGetTarget(out var last) || !ReferenceEquals(last, input))
            {
                _lastLongScan = scan = new LongLineBreakScan(new WeakReference<string>(input), input.AsSpan().IndexOfAny(s_otherLineTerminators) >= 0);
            }

            hasOther = scan.HasOther;
        }

        return hasOther ? _regex : (_bareDotRegex ??= new NetRegex(_bareDotSource, _regex.Options));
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
