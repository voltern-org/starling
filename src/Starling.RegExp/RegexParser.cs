// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace Starling.RegExp;

/// <summary>
/// ES2024/ES2025 §22.2.1 regex pattern parser. Source string → AST. Throws
/// <see cref="RegexSyntaxException"/> with a message suitable for surfacing as
/// a JS SyntaxError on any grammar violation.
///
/// Early errors enforced here (§22.2.1.1 Static Semantics: Early Errors):
///   • Duplicate GroupSpecifier names that can both participate (i.e. within the
///     same Disjunction alternative). ES2025 allows the same name across
///     separate alternatives — <c>/(?&lt;a&gt;x)|(?&lt;a&gt;y)/</c> — but not
///     within one — <c>/(?&lt;a&gt;x)(?&lt;a&gt;y)/</c>.
///   • Malformed GroupSpecifier / GroupName (must be a RegExpIdentifierName:
///     empty, numeric-leading, punctuator, non-ID code points, lone surrogate,
///     <c>\u</c>-escapes that decode to non-ID code points, etc.).
///   • <c>\k&lt;name&gt;</c> referencing an undefined group (when the pattern
///     contains any named group, or in Unicode mode). In non-Unicode mode with
///     no named groups, <c>\k</c> is an IdentityEscape (Annex B).
///   • Invalid braced quantifier range (<c>min &gt; max</c>) and
///     InvalidBracedQuantifier in Atom position (<c>/{2}/</c>).
///   • Lookbehind is never quantifiable; lookahead is not quantifiable under the
///     <c>u</c>/<c>v</c> flags.
/// </summary>
public sealed class RegexParser
{
    private readonly string _src;
    // Modifier groups change IgnoreCase, Multiline and DotAll for their body.
    private RegexFlags _flags;
    private readonly bool _unicode;
    private int _i;
    private int _captureCount;
    private bool _hasNamedGroups;
    // \k<name> references seen during the parse; validated against the full set
    // of defined GroupNames once parsing completes (so forward references work).
    private readonly List<string> _namedRefs = new();
    // Names that the *enclosing* alternatives have already bound and that can
    // still participate alongside any name we bind from here on. Reset per
    // alternative branch by ParseAlternation.
    private readonly HashSet<string> _activeNames = new();
    public int CaptureCount => _captureCount;

    /// <summary>True when the pattern has a modifier group, even one that
    /// compiles to no instructions.</summary>
    public bool HasModifiers { get; private set; }
    public Dictionary<string, int> NamedCaptures { get; } = new();

    /// <summary>Group name of each capture index (index 0 and unnamed groups
    /// are null). Duplicate names in separate alternatives share a name.</summary>
    public List<string?> GroupNames { get; } = [null];

    public RegexParser(string src, RegexFlags flags)
    {
        _src = src ?? string.Empty;
        _flags = flags;
        _unicode = (flags & (RegexFlags.Unicode | RegexFlags.UnicodeSets)) != 0;
    }

    public RegexNode Parse()
    {
        // First pass — count capture groups so backreferences can validate, and
        // pre-scan for the existence of any named group (drives the Annex B
        // \k IdentityEscape rule).
        _captureCount = CountCaptures(_src, out _hasNamedGroups);
        var node = ParseAlternation();
        if (_i != _src.Length)
        {
            throw new RegexSyntaxException($"Unexpected character at index {_i}");
        }
        // §22.2.1.1 — every \k<name> must reference a GroupName defined somewhere
        // in the enclosing Pattern (forward references are permitted, so this is
        // validated only after the whole pattern — and all its GroupSpecifiers —
        // has been parsed).
        foreach (var r in _namedRefs)
        {
            if (!NamedCaptures.ContainsKey(r))
            {
                throw new RegexSyntaxException($"Invalid named backreference: {r}");
            }
        }

        return node;
    }

    private static int CountCaptures(string src, out bool hasNamed)
    {
        var n = 0;
        hasNamed = false;
        for (var i = 0; i < src.Length; i++)
        {
            var c = src[i];
            if (c == '\\') { i++; continue; }
            if (c == '[')
            {
                while (++i < src.Length && src[i] != ']')
                {
                    if (src[i] == '\\')
                    {
                        i++;
                    }
                }
                continue;
            }
            if (c == '(')
            {
                if (i + 1 < src.Length && src[i + 1] == '?')
                {
                    if (i + 2 < src.Length && src[i + 2] == '<')
                    {
                        if (i + 3 < src.Length && (src[i + 3] == '=' || src[i + 3] == '!'))
                        {
                            continue; // lookbehind, not a capture
                        }
                        // named capture
                        n++;
                        hasNamed = true;
                    }
                    continue;
                }
                n++;
            }
        }
        return n;
    }

    private RegexNode ParseAlternation()
    {
        // Each alternative gets a fresh view of which named groups are "active"
        // and could collide with a duplicate. Group names bound in one branch
        // do NOT conflict with the same name in a sibling branch (ES2025), so we
        // snapshot/restore _activeNames around each alternative.
        var outer = new HashSet<string>(_activeNames);
        var bound = new HashSet<string>(outer);
        var alts = new List<RegexNode>();

        _activeNames.Clear();
        _activeNames.UnionWith(outer);
        alts.Add(ParseSequence());
        bound.UnionWith(_activeNames);

        while (_i < _src.Length && _src[_i] == '|')
        {
            _i++;
            _activeNames.Clear();
            _activeNames.UnionWith(outer);
            alts.Add(ParseSequence());
            bound.UnionWith(_activeNames);
        }

        // A name bound in any branch can participate alongside the sequential
        // siblings of the whole disjunction.
        _activeNames.Clear();
        _activeNames.UnionWith(bound);
        return alts.Count == 1 ? alts[0] : new AlternationNode(alts);
    }

    private RegexNode ParseSequence()
    {
        var items = new List<RegexNode>();
        while (_i < _src.Length)
        {
            var c = _src[_i];
            if (c == '|' || c == ')')
            {
                break;
            }

            var atom = ParseAtom();
            atom = MaybeQuantify(atom);
            items.Add(atom);
        }
        if (items.Count == 0)
        {
            return new EmptyNode();
        }

        if (items.Count == 1)
        {
            return items[0];
        }

        return new SequenceNode(items);
    }

    private RegexNode MaybeQuantify(RegexNode atom)
    {
        if (_i >= _src.Length)
        {
            return atom;
        }

        var c = _src[_i];
        int min, max;
        switch (c)
        {
            case '*': _i++; min = 0; max = -1; break;
            case '+': _i++; min = 1; max = -1; break;
            case '?': _i++; min = 0; max = 1; break;
            case '{':
                {
                    var save = _i;
                    if (!TryParseBrace(out min, out max))
                    {
                        _i = save;
                        return atom;
                    }
                    break;
                }
            default: return atom;
        }
        // §22.2.1: a Term of the form Assertion Quantifier is only allowed for
        // QuantifiableAssertion (the Annex-B lookahead form), and never under
        // the u/v flag. Lookbehind is never quantifiable.
        if (atom is LookaroundNode look)
        {
            if (look.Behind)
            {
                throw new RegexSyntaxException("Lookbehind assertion is not quantifiable");
            }

            if (_unicode)
            {
                throw new RegexSyntaxException("Assertion is not quantifiable under the u/v flag");
            }
        }
        bool greedy = true;
        if (_i < _src.Length && _src[_i] == '?')
        {
            greedy = false;
            _i++;
        }
        return new QuantifierNode(atom, min, max, greedy);
    }

    private bool TryParseBrace(out int min, out int max)
    {
        min = 0; max = 0;
        var i = _i;
        if (i >= _src.Length || _src[i] != '{')
        {
            return false;
        }

        i++;
        var start = i;
        while (i < _src.Length && _src[i] >= '0' && _src[i] <= '9')
        {
            i++;
        }

        if (i == start)
        {
            return false;
        }

        if (!int.TryParse(_src[start..i], out min))
        {
            min = int.MaxValue;
        }

        if (i < _src.Length && _src[i] == '}')
        {
            max = min;
            _i = i + 1;
            return true;
        }
        if (i < _src.Length && _src[i] == ',')
        {
            i++;
            var maxStart = i;
            while (i < _src.Length && _src[i] >= '0' && _src[i] <= '9')
            {
                i++;
            }

            if (i < _src.Length && _src[i] == '}')
            {
                if (maxStart == i)
                {
                    max = -1;
                }
                else if (!int.TryParse(_src[maxStart..i], out max))
                {
                    max = int.MaxValue;
                }

                if (max != -1 && max < min)
                {
                    throw new RegexSyntaxException("Numbers out of order in {} quantifier");
                }

                _i = i + 1;
                return true;
            }
        }
        return false;
    }

    private RegexNode ParseAtom()
    {
        var c = _src[_i];
        switch (c)
        {
            case '.':
                _i++;
                return new AnyNode((_flags & RegexFlags.DotAll) != 0);
            case '^':
                _i++;
                return new AnchorNode(AnchorKind.StartOfInput);
            case '$':
                _i++;
                return new AnchorNode(AnchorKind.EndOfInput);
            case '(':
                return ParseGroup();
            case '[':
                return ParseClassOrSet();
            case '\\':
                return ParseEscape();
            case '*':
            case '+':
            case '?':
            case '|':
                throw new RegexSyntaxException($"Unexpected '{c}' at index {_i}");
            case '{':
                {
                    // §22.2.1 (Annex B B.1.2): a `{` that *would* form a valid
                    // BracedQuantifier here has nothing to quantify, which is an
                    // InvalidBracedQuantifier — a SyntaxError in BOTH Annex-B and
                    // non-Annex-B environments (e.g. `/{2}/`, `/{2,}/`,
                    // `/{2,3}/`). A `{` that does NOT form a quantifier (e.g.
                    // `a{`, `{x}`) is an ExtendedPatternChar literal in non-u
                    // mode; under u/v the strict grammar rejects it.
                    var save = _i;
                    if (TryParseBrace(out _, out _))
                    {
                        _i = save;
                        throw new RegexSyntaxException($"Nothing to repeat at index {_i}");
                    }
                    _i = save;
                    if (_unicode)
                    {
                        throw new RegexSyntaxException($"Lone quantifier brace '{{' at index {_i}");
                    }

                    goto default;
                }
            case '}':
            case ']':
                // Annex B §B.1.2: with neither the `u` nor `v` flag, `}` `]` that
                // don't close a class are ExtendedPatternCharacters — ordinary
                // literals. Real-world bundles depend on this. Under
                // Unicode/UnicodeSets the strict grammar applies and they remain
                // a SyntaxError.
                if (_unicode)
                {
                    throw new RegexSyntaxException($"Unexpected '{c}' at index {_i}");
                }

                goto default;
            default:
                {
                    _i++;
                    int cp = c;
                    if (char.IsHighSurrogate(c) && _i < _src.Length && char.IsLowSurrogate(_src[_i])
                        && _unicode)
                    {
                        cp = char.ConvertToUtf32(c, _src[_i]);
                        _i++;
                    }
                    return new LiteralNode(cp);
                }
        }
    }

    private RegexNode ParseGroup()
    {
        // We're at '('. Consume it.
        _i++;
        int? capture = null;
        string? name = null;
        bool isLookaround = false;
        bool lookBehind = false;
        bool negative = false;
        if (_i < _src.Length && _src[_i] == '?')
        {
            _i++;
            if (_i >= _src.Length)
            {
                throw new RegexSyntaxException("Unterminated group");
            }

            var ch = _src[_i];
            switch (ch)
            {
                case ':': _i++; break;
                case '=': _i++; isLookaround = true; lookBehind = false; negative = false; break;
                case '!': _i++; isLookaround = true; lookBehind = false; negative = true; break;
                case '<':
                    {
                        _i++;
                        if (_i < _src.Length && (_src[_i] == '=' || _src[_i] == '!'))
                        {
                            isLookaround = true;
                            lookBehind = true;
                            negative = _src[_i] == '!';
                            _i++;
                        }
                        else
                        {
                            // Named capture: GroupSpecifier = `?<` RegExpIdentifierName `>`.
                            name = ParseGroupName();
                            // §22.2.1.1 — two GroupSpecifiers with the same name
                            // that can both participate are an early error. Names
                            // active in the current alternative chain conflict.
                            if (!_activeNames.Add(name))
                            {
                                throw new RegexSyntaxException($"Duplicate capture group name: {name}");
                            }

                            capture = ++_currentCapture;
                            // Keep first index for a name; duplicates across
                            // alternatives share the name but get distinct slots.
                            NamedCaptures.TryAdd(name, capture.Value);
                            GroupNames.Add(name);
                        }
                        break;
                    }
                case 'i' or 'm' or 's' or '-':
                    return ParseModifierGroup();
                default:
                    throw new RegexSyntaxException($"Invalid group qualifier (?{ch} at index {_i})");
            }
        }
        else
        {
            capture = ++_currentCapture;
            GroupNames.Add(null);
        }
        var inner = ParseAlternation();
        if (_i >= _src.Length || _src[_i] != ')')
        {
            throw new RegexSyntaxException("Unterminated group");
        }

        _i++;
        if (isLookaround)
        {
            return new LookaroundNode(lookBehind, negative, inner);
        }

        return new GroupNode(capture, name, inner);
    }

    /// <summary>RegExp modifiers: <c>(?</c> flags [<c>-</c> flags] <c>:</c>
    /// Disjunction <c>)</c>, with <c>_i</c> just past <c>(?</c>. Early errors:
    /// a flag other than i, m, s; a flag twice; both lists empty.</summary>
    private ModifierNode ParseModifierGroup()
    {
        HasModifiers = true;
        var add = ParseModifierFlags(RegexFlags.None);
        var remove = RegexFlags.None;
        if (_i < _src.Length && _src[_i] == '-')
        {
            _i++;
            remove = ParseModifierFlags(add);
            if (add == RegexFlags.None && remove == RegexFlags.None)
            {
                throw new RegexSyntaxException("Invalid regular expression modifiers: (?-:");
            }
        }

        if (_i >= _src.Length || _src[_i] != ':')
        {
            throw new RegexSyntaxException($"Invalid group qualifier at index {_i}");
        }

        _i++;
        var outer = _flags;
        _flags = (_flags | add) & ~remove;
        var inner = ParseAlternation();
        _flags = outer;
        if (_i >= _src.Length || _src[_i] != ')')
        {
            throw new RegexSyntaxException("Unterminated group");
        }

        _i++;
        return new ModifierNode(add, remove, inner);
    }

    private RegexFlags ParseModifierFlags(RegexFlags seen)
    {
        var flags = RegexFlags.None;
        while (_i < _src.Length)
        {
            var flag = _src[_i] switch
            {
                'i' => RegexFlags.IgnoreCase,
                'm' => RegexFlags.Multiline,
                's' => RegexFlags.DotAll,
                _ => RegexFlags.None,
            };
            if (flag == RegexFlags.None)
            {
                break;
            }

            if (((flags | seen) & flag) != 0)
            {
                throw new RegexSyntaxException($"Repeated regular expression modifier '{_src[_i]}'");
            }

            flags |= flag;
            _i++;
        }

        return flags;
    }

    /// <summary>Parses a GroupName body: a RegExpIdentifierName followed by
    /// <c>&gt;</c>. <c>_i</c> must point just past the opening <c>&lt;</c>.
    /// Throws on any malformed name (empty, bad start/continue code point, lone
    /// surrogate, unterminated, etc.).</summary>
    private string ParseGroupName()
    {
        var name = ParseRegExpIdentifierName();
        if (_i >= _src.Length || _src[_i] != '>')
        {
            throw new RegexSyntaxException("Invalid or unterminated capture group name");
        }

        _i++; // consume '>'
        return name;
    }

    /// <summary>§22.2.1 RegExpIdentifierName. Consumes a single identifier-like
    /// name and returns its StringValue (with <c>\u</c> escapes resolved).
    /// Throws on an empty name or any code point that is not a valid
    /// IdentifierStart / IdentifierPart.</summary>
    private string ParseRegExpIdentifierName()
    {
        var sb = new System.Text.StringBuilder();
        var first = true;
        while (_i < _src.Length)
        {
            var c = _src[_i];
            if (c == '>')
            {
                break; // GroupName terminator handled by caller
            }

            int cp;
            if (c == '\\')
            {
                // RegExpIdentifierStart/Part allows a `\u` UnicodeEscapeSequence.
                if (_i + 1 >= _src.Length || _src[_i + 1] != 'u')
                {
                    throw new RegexSyntaxException("Invalid escape in capture group name");
                }

                _i += 2; // past "\u"
                cp = ParseNameUnicodeEscapeSequence();
            }
            else
            {
                cp = c;
                if (char.IsHighSurrogate(c) && _i + 1 < _src.Length && char.IsLowSurrogate(_src[_i + 1]))
                {
                    cp = char.ConvertToUtf32(c, _src[_i + 1]);
                    _i += 2;
                }
                else
                {
                    // A lone surrogate (or any other char) is taken as-is and
                    // validated below; lone surrogates are not ID code points.
                    _i++;
                }
            }

            if (first)
            {
                if (cp != '$' && cp != '_' && !IsIdStartCp(cp))
                {
                    throw new RegexSyntaxException("Invalid capture group name: bad start character");
                }

                first = false;
            }
            else
            {
                if (cp != '$' && cp != '‌' && cp != '‍' && !IsIdPartCp(cp))
                {
                    throw new RegexSyntaxException("Invalid capture group name: bad continuation character");
                }
            }
            sb.Append(char.ConvertFromUtf32(cp));
        }
        if (sb.Length == 0)
        {
            throw new RegexSyntaxException("Empty capture group name");
        }

        return sb.ToString();
    }

    private static bool IsIdStartCp(int cp)
    {
        if (cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
        {
            return false;
        }

        var cat = CharUnicodeInfo.GetUnicodeCategory(char.ConvertFromUtf32(cp), 0);
        return cat is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
            or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter
            or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber;
    }

    private static bool IsIdPartCp(int cp)
    {
        if (cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
        {
            return false;
        }

        if (IsIdStartCp(cp))
        {
            return true;
        }

        var cat = CharUnicodeInfo.GetUnicodeCategory(char.ConvertFromUtf32(cp), 0);
        return cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation;
    }

    private int _currentCapture;

    private RegexNode ParseClassOrSet()
    {
        if ((_flags & RegexFlags.UnicodeSets) != 0)
        {
            return ParseClassSet();
        }

        return ParseClass();
    }

    // ---------------------------------------------------------------------
    //           §22.2.1 ClassSetExpression (the v flag grammar)
    // ---------------------------------------------------------------------

    private readonly record struct ClassSet(List<(int Lo, int Hi)> Ranges, List<string> Strings, List<RegexNode> Patterns)
    {
        public static ClassSet Empty() => new(new List<(int, int)>(), new List<string>(), new List<RegexNode>());
    }

    private RegexNode ParseClassSet()
    {
        _i++; // '['
        var negated = false;
        if (_i < _src.Length && _src[_i] == '^')
        {
            negated = true;
            _i++;
        }

        var set = ParseClassSetExpression();
        if (_i >= _src.Length || _src[_i] != ']')
        {
            throw new RegexSyntaxException("Unterminated character class");
        }

        _i++; // ']'
        if (negated && set.Strings.Count > 0)
        {
            // MayContainStrings: a complemented class may not match strings.
            throw new RegexSyntaxException("Negated character class may not contain strings under the v flag");
        }

        if (negated && set.Patterns.Count > 0)
        {
            throw new RegexSyntaxException("Negated character class may not contain strings under the v flag");
        }

        var caseInsensitive = (_flags & RegexFlags.IgnoreCase) != 0;
        var klassNode = new CharClassNode(new RegexCharClass(set.Ranges, negated, caseInsensitive));
        if (set.Strings.Count == 0 && set.Patterns.Count == 0)
        {
            return klassNode;
        }

        // Members match longest first, counted in code points. A property of
        // strings has members of many lengths, so it splits by length around
        // the explicit strings: longer than all of them, then each length
        // down to two next to the strings of that length.
        var alts = new List<RegexNode>();
        var strings = set.Strings.Where(x => x.Length > 0).GroupBy(CodePointLength).OrderByDescending(g => g.Key).ToList();
        if (set.Patterns.Count > 0 && strings.Count > 0)
        {
            var patterns = new AlternationNode(set.Patterns);
            var longest = strings[0].Key;
            alts.Add(new SpanCheckNode(patterns, new QuantifierNode(new AnyNode(DotAll: true), longest + 1, -1, Greedy: true), Negative: false));
            for (var length = longest; length >= 2; length--)
            {
                foreach (var group in strings.Where(g => g.Key == length))
                {
                    alts.AddRange(group.Select(StringNode));
                }

                alts.Add(new SpanCheckNode(new QuantifierNode(new AnyNode(DotAll: true), length, length, Greedy: true), patterns, Negative: false));
            }

            alts.Add(new SpanCheckNode(new AnyNode(DotAll: true), patterns, Negative: false));
        }
        else
        {
            alts.AddRange(set.Patterns);
            foreach (var group in strings)
            {
                alts.AddRange(group.Select(StringNode));
            }
        }

        if (set.Ranges.Count > 0 || !negated)
        {
            alts.Add(klassNode);
        }

        // The empty string is the shortest member, so it matches last.
        if (set.Strings.Contains(""))
        {
            alts.Add(new EmptyNode());
        }

        return new AlternationNode(alts);
    }

    private ClassSet ParseClassSetExpression()
    {
        // ClassSetRange (a-b) is only valid in a ClassUnion, but the FIRST
        // operand can begin one — `[a-z--b]` parses `a-z` before seeing the
        // subtraction operator.
        var first = ParseClassSetOperand(allowRange: true);
        if (PeekDoubledPunctuator("&&"))
        {
            // ClassIntersection
            while (PeekDoubledPunctuator("&&"))
            {
                _i += 2;
                var next = ParseClassSetOperand();
                first = Intersect(first, next);
            }

            return first;
        }

        if (PeekDoubledPunctuator("--"))
        {
            // ClassSubtraction
            while (PeekDoubledPunctuator("--"))
            {
                _i += 2;
                var next = ParseClassSetOperand();
                first = Subtract(first, next);
            }

            return first;
        }

        // ClassUnion — operands and ranges until ']' / operator.
        while (_i < _src.Length && _src[_i] != ']')
        {
            if (PeekDoubledPunctuator("&&") || PeekDoubledPunctuator("--"))
            {
                throw new RegexSyntaxException("Mixed class set operators require explicit nesting under the v flag");
            }

            var operand = ParseClassSetOperand(allowRange: true, existing: first);
            first = UnionSets(first, operand);
        }

        return first;
    }

    private bool PeekDoubledPunctuator(string op)
        => _i + 1 < _src.Length && _src[_i] == op[0] && _src[_i + 1] == op[1];

    private static readonly string DoubledPunctuators = "&!#$%*+,.:;<=>?@^`~";

    private ClassSet ParseClassSetOperand(bool allowRange = false, ClassSet existing = default)
    {
        _ = existing;
        if (_i >= _src.Length)
        {
            throw new RegexSyntaxException("Unterminated character class");
        }

        var c = _src[_i];
        if (c == '[')
        {
            // NestedClass — full sub-expression with its own negation.
            _i++;
            var negated = false;
            if (_i < _src.Length && _src[_i] == '^')
            {
                negated = true;
                _i++;
            }

            var inner = ParseClassSetExpression();
            if (_i >= _src.Length || _src[_i] != ']')
            {
                throw new RegexSyntaxException("Unterminated nested character class");
            }

            _i++;
            if (negated)
            {
                if (inner.Strings.Count > 0)
                {
                    throw new RegexSyntaxException("Negated character class may not contain strings under the v flag");
                }

                if (FoldsClassSets)
                {
                    return SubtractSets(CanonicalCharacters(), inner);
                }

                var complement = ClassSet.Empty();
                AddNegatedRanges(complement.Ranges, inner.Ranges);
                return complement;
            }

            return inner;
        }

        if (c == '\\' && _i + 1 < _src.Length && _src[_i + 1] == 'q')
        {
            // ClassStringDisjunction \q{a|bc|...}
            _i += 2;
            if (_i >= _src.Length || _src[_i] != '{')
            {
                throw new RegexSyntaxException("Invalid \\q escape: missing '{'");
            }

            _i++;
            var result = ClassSet.Empty();
            var sb = new System.Text.StringBuilder();
            while (_i < _src.Length && _src[_i] != '}')
            {
                if (_src[_i] == '|')
                {
                    CommitQString(result, sb);
                    _i++;
                    continue;
                }

                int cp;
                if (_src[_i] == '\\')
                {
                    cp = ParseClassSetCharacterEscape();
                }
                else
                {
                    cp = _src[_i];
                    _i++;
                    if (char.IsHighSurrogate((char)cp) && _i < _src.Length && char.IsLowSurrogate(_src[_i]))
                    {
                        cp = char.ConvertToUtf32((char)cp, _src[_i]);
                        _i++;
                    }
                }

                sb.Append(char.ConvertFromUtf32(cp));
            }

            if (_i >= _src.Length)
            {
                throw new RegexSyntaxException("Unterminated \\q{ escape");
            }

            CommitQString(result, sb);
            _i++; // '}'
            return FoldsClassSets ? FoldOperand(result, complement: false) : result;
        }

        if (c == '\\' && _i + 1 < _src.Length && (_src[_i + 1] == 'p' || _src[_i + 1] == 'P'))
        {
            var negatedProp = _src[_i + 1] == 'P';
            var propStart = _i;
            _i += 2;
            // Properties of STRINGS (sequence properties) are v-flag-only and
            // may not be complemented (\P{RGI_Emoji} is a SyntaxError).
            if (TryPeekSequenceProperty(out var seqName))
            {
                if (negatedProp)
                {
                    throw new RegexSyntaxException($"\\P{{{seqName}}}: a property of strings may not be complemented");
                }

                SkipPropertyBraces();
                var setSeq = ClassSet.Empty();
                if (seqName == "Emoji_Keycap_Sequence")
                {
                    // Finite (12 members) — enumerate as strings so the class
                    // set algebra (&& and --) works on it.
                    foreach (var ch in "0123456789#*")
                    {
                        setSeq.Strings.Add(ch + "\uFE0F\u20E3");
                    }
                }
                else
                {
                    setSeq.Patterns.Add(BuildSequenceProperty(seqName));
                }

                return setSeq;
            }

            _ = propStart;
            var klass = ParsePropertyEscape(negatedProp && !FoldsClassSets);
            var setP = ClassSet.Empty();
            klass.CopyRangesInto(setP.Ranges);
            return FoldsClassSets ? FoldOperand(setP, negatedProp) : setP;
        }

        if (c == '\\' && _i + 1 < _src.Length && _src[_i + 1] is 'd' or 'D' or 'w' or 'W' or 's' or 'S')
        {
            var escCh = _src[_i + 1];
            _i += 2;
            var setE = ClassSet.Empty();
            if (FoldsClassSets)
            {
                AddClassEscapeRanges(setE.Ranges, char.ToLowerInvariant(escCh));
                return FoldOperand(setE, char.IsUpper(escCh));
            }

            AddClassEscapeRanges(setE.Ranges, escCh);
            return setE;
        }

        // ClassSetCharacter (possibly a range a-b when allowRange).
        var lo = ParseClassSetCharacter();
        if (allowRange && _i + 1 < _src.Length && _src[_i] == '-' && _src[_i + 1] != ']' && _src[_i + 1] != '-')
        {
            _i++; // '-'
            var hi = ParseClassSetCharacter();
            if (hi < lo)
            {
                throw new RegexSyntaxException("Range out of order in character class");
            }

            var setR = ClassSet.Empty();
            setR.Ranges.Add((lo, hi));
            return FoldsClassSets ? FoldOperand(setR, complement: false) : setR;
        }

        var single = ClassSet.Empty();
        single.Ranges.Add((lo, lo));
        return FoldsClassSets ? FoldOperand(single, complement: false) : single;
    }

    private static void CommitQString(ClassSet result, System.Text.StringBuilder sb)
    {
        var str = sb.ToString();
        sb.Clear();
        if (str.Length == 0)
        {
            result.Strings.Add(str);
            return;
        }

        var cpCount = 0;
        var idx = 0;
        while (idx < str.Length)
        {
            idx += char.IsSurrogatePair(str, idx) ? 2 : 1;
            cpCount++;
        }

        if (cpCount == 1)
        {
            var cp = char.ConvertToUtf32(str, 0);
            result.Ranges.Add((cp, cp));
        }
        else
        {
            result.Strings.Add(str);
        }
    }

    private int ParseClassSetCharacter()
    {
        var c = _src[_i];
        if (c == '\\')
        {
            return ParseClassSetCharacterEscape();
        }

        // ClassSetSyntaxCharacter must be escaped; a doubled punctuator here is
        // a SyntaxError.
        if (c is '(' or ')' or '[' or '{' or '}' or '/' or '|' or '-')
        {
            throw new RegexSyntaxException($"Unescaped '{c}' in a v-flag character class");
        }

        if (_i + 1 < _src.Length && _src[_i + 1] == c && DoubledPunctuators.Contains(c))
        {
            throw new RegexSyntaxException($"Doubled punctuator '{c}{c}' in a v-flag character class");
        }

        _i++;
        if (char.IsHighSurrogate(c) && _i < _src.Length && char.IsLowSurrogate(_src[_i]))
        {
            var cp = char.ConvertToUtf32(c, _src[_i]);
            _i++;
            return cp;
        }

        return c;
    }

    private int ParseClassSetCharacterEscape()
    {
        // Consumes the backslash + escape, returning one code point.
        _i++; // '\\'
        if (_i >= _src.Length)
        {
            throw new RegexSyntaxException("Trailing backslash in character class");
        }

        var esc = _src[_i];
        switch (esc)
        {
            case 'n': _i++; return '\n';
            case 'r': _i++; return '\r';
            case 't': _i++; return '\t';
            case 'f': _i++; return '\f';
            case 'v': _i++; return '\v';
            case 'b': _i++; return '\b';
            case '0': _i++; return 0;
            case 'x': _i++; return ParseHex(2);
            case 'u': _i++; return ParseUnicodeEscapeSequence();
            case 'c': _i++; return ParseControlChar();
            default:
                if (esc is '^' or '$' or '\\' or '.' or '*' or '+' or '?' or '(' or ')'
                    or '[' or ']' or '{' or '}' or '|' or '/' or '-'
                    or '&' or '!' or '#' or '%' or ',' or ':' or ';' or '<' or '=' or '>' or '@' or '`' or '~' or 'q')
                {
                    _i++;
                    return esc == 'q'
                        ? throw new RegexSyntaxException("\\q is only valid as a class string disjunction")
                        : esc;
                }

                throw new RegexSyntaxException($"Invalid escape '\\{esc}' in a v-flag character class");
        }
    }

    private void AddClassEscapeRanges(List<(int, int)> ranges, char esc)
    {
        switch (esc)
        {
            case 'd': ranges.Add(('0', '9')); break;
            case 'D': AddNegatedRanges(ranges, new List<(int, int)> { ('0', '9') }); break;
            case 'w': ranges.AddRange(WordCharacters()); break;
            case 'W': AddNegatedRanges(ranges, WordCharacters()); break;
            case 's': AddWhitespaceRanges(ranges); break;
            case 'S':
                var ws = new List<(int, int)>();
                AddWhitespaceRanges(ws);
                AddNegatedRanges(ranges, ws);
                break;
        }
    }

    private static void AddWhitespaceRanges(List<(int, int)> ranges)
    {
        ranges.Add(('\t', '\r'));
        ranges.Add((' ', ' '));
        ranges.Add((0x00A0, 0x00A0));
        ranges.Add((0x1680, 0x1680));
        ranges.Add((0x2000, 0x200A));
        ranges.Add((0x2028, 0x2029));
        ranges.Add((0x202F, 0x202F));
        ranges.Add((0x205F, 0x205F));
        ranges.Add((0x3000, 0x3000));
        ranges.Add((0xFEFF, 0xFEFF));
    }

    private static ClassSet UnionSets(ClassSet a, ClassSet b)
    {
        a.Ranges.AddRange(b.Ranges);
        a.Strings.AddRange(b.Strings);
        a.Patterns.AddRange(b.Patterns);
        return a;
    }

    /// <summary>ClassIntersection. A property of strings is a pattern, not a
    /// list: its one-code-point members join the ranges and each known string
    /// is tested against it, so only its longer members stay patterns, and
    /// only when both sides have them (MayContainStrings).</summary>
    private ClassSet Intersect(ClassSet a, ClassSet b)
    {
        if (a.Patterns.Count == 0 && b.Patterns.Count == 0)
        {
            return IntersectSets(a, b);
        }

        var result = IntersectSets(WithSingles(a), WithSingles(b));
        AddStringsIn(result, a.Strings, b, keep: true);
        AddStringsIn(result, b.Strings, a, keep: true);
        if (a.Patterns.Count > 0 && b.Patterns.Count > 0)
        {
            result.Patterns.Add(new SpanCheckNode(PatternsNode(a), PatternsNode(b), Negative: false));
        }

        return result;
    }

    /// <summary>ClassSubtraction; see <see cref="Intersect"/>. Only the left
    /// side's patterns can leave longer members (MayContainStrings).</summary>
    private ClassSet Subtract(ClassSet a, ClassSet b)
    {
        if (a.Patterns.Count == 0 && b.Patterns.Count == 0)
        {
            return SubtractSets(a, b);
        }

        var result = SubtractSets(WithSingles(a), WithSingles(b));
        result.Strings.Clear();
        AddStringsIn(result, a.Strings.Where(x => !b.Strings.Contains(x)), b, keep: false);
        if (a.Patterns.Count > 0)
        {
            result.Patterns.Add(new SpanCheckNode(PatternsNode(a), MembersNode(b), Negative: true));
        }

        return result;
    }

    /// <summary>The set with the one-code-point members of its patterns added
    /// to its ranges.</summary>
    private ClassSet WithSingles(ClassSet set)
    {
        var result = ClassSet.Empty();
        result.Ranges.AddRange(set.Ranges);
        result.Strings.AddRange(set.Strings);
        var singles = ClassSet.Empty();
        foreach (var pattern in set.Patterns)
        {
            singles.Ranges.AddRange(SingleCodePoints(pattern));
        }

        result.Ranges.AddRange(FoldsClassSets ? FoldOperand(singles, complement: false).Ranges : singles.Ranges);
        return result;
    }

    /// <summary>The code points that <paramref name="node"/> matches on their
    /// own, for the node shapes that properties of strings and set
    /// operations build.</summary>
    private static List<(int Lo, int Hi)> SingleCodePoints(RegexNode node)
    {
        switch (node)
        {
            case LiteralNode lit:
                return [(lit.CodePoint, lit.CodePoint)];
            case CharClassNode { Klass.Negated: false } klass:
                {
                    var ranges = new List<(int Lo, int Hi)>();
                    klass.Klass.CopyRangesInto(ranges);
                    return ranges;
                }
            case AlternationNode alt:
                {
                    var ranges = new List<(int Lo, int Hi)>();
                    foreach (var alternative in alt.Alternatives)
                    {
                        ranges.AddRange(SingleCodePoints(alternative));
                    }

                    return ranges;
                }
            case SequenceNode { Items.Count: 1 } seq:
                return SingleCodePoints(seq.Items[0]);
            case SpanCheckNode span:
                {
                    var main = ClassSet.Empty();
                    main.Ranges.AddRange(SingleCodePoints(span.Main));
                    var other = ClassSet.Empty();
                    other.Ranges.AddRange(SingleCodePoints(span.Other));
                    return (span.Negative ? SubtractSets(main, other) : IntersectSets(main, other)).Ranges;
                }
            default:
                return [];
        }
    }

    /// <summary>Adds each string that <paramref name="set"/>'s patterns match
    /// in full (<paramref name="keep"/>) or do not match.</summary>
    private void AddStringsIn(ClassSet result, IEnumerable<string> strings, ClassSet set, bool keep)
    {
        RegexProgram? program = null;
        foreach (var str in strings)
        {
            if (result.Strings.Contains(str))
            {
                continue;
            }

            var matches = false;
            if (set.Patterns.Count > 0)
            {
                program ??= new RegexCompiler(_flags & ~(RegexFlags.Global | RegexFlags.Sticky | RegexFlags.Multiline), 0,
                    new Dictionary<string, int>(), [null]).Compile(new SequenceNode(
                        [new AnchorNode(AnchorKind.StartOfInput), PatternsNode(set), new AnchorNode(AnchorKind.EndOfInput)]));
                matches = new RegexPikeVm(program, _flags).Exec(str, 0) is not null;
            }

            if (matches == keep)
            {
                result.Strings.Add(str);
            }
        }
    }

    private static AlternationNode PatternsNode(ClassSet set) => new(set.Patterns);

    /// <summary>A node that matches one member of <paramref name="set"/>,
    /// the longest first.</summary>
    private AlternationNode MembersNode(ClassSet set)
    {
        var alts = new List<RegexNode>(set.Patterns);
        var empty = false;
        foreach (var str in set.Strings.OrderByDescending(x => x.Length))
        {
            if (str.Length == 0)
            {
                empty = true;
                continue;
            }

            alts.Add(StringNode(str));
        }

        alts.Add(new CharClassNode(new RegexCharClass(set.Ranges, negated: false, (_flags & RegexFlags.IgnoreCase) != 0)));
        if (empty)
        {
            alts.Add(new EmptyNode());
        }

        return new AlternationNode(alts);
    }

    private static int CodePointLength(string str)
    {
        var count = 0;
        for (var idx = 0; idx < str.Length; idx += char.IsSurrogatePair(str, idx) ? 2 : 1)
        {
            count++;
        }

        return count;
    }

    private static RegexNode StringNode(string str)
    {
        var parts = new List<RegexNode>();
        var idx = 0;
        while (idx < str.Length)
        {
            parts.Add(new LiteralNode(char.ConvertToUtf32(str, idx)));
            idx += char.IsSurrogatePair(str, idx) ? 2 : 1;
        }

        return parts.Count == 1 ? parts[0] : new SequenceNode(parts);
    }

    private static ClassSet IntersectSets(ClassSet a, ClassSet b)
    {
        var result = ClassSet.Empty();
        var normA = NormalizeRanges(a.Ranges);
        var normB = NormalizeRanges(b.Ranges);
        int i = 0, j = 0;
        while (i < normA.Count && j < normB.Count)
        {
            var lo = Math.Max(normA[i].Item1, normB[j].Item1);
            var hi = Math.Min(normA[i].Item2, normB[j].Item2);
            if (lo <= hi)
            {
                result.Ranges.Add((lo, hi));
            }

            if (normA[i].Item2 < normB[j].Item2)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        foreach (var str in a.Strings)
        {
            if (b.Strings.Contains(str))
            {
                result.Strings.Add(str);
            }
        }

        return result;
    }

    private static ClassSet SubtractSets(ClassSet a, ClassSet b)
    {
        var result = ClassSet.Empty();
        var normB = NormalizeRanges(b.Ranges);
        foreach (var (lo, hi) in NormalizeRanges(a.Ranges))
        {
            var cursor = lo;
            foreach (var (blo, bhi) in normB)
            {
                if (bhi < cursor || blo > hi)
                {
                    continue;
                }

                if (blo > cursor)
                {
                    result.Ranges.Add((cursor, blo - 1));
                }

                cursor = Math.Max(cursor, bhi + 1);
                if (cursor > hi)
                {
                    break;
                }
            }

            if (cursor <= hi)
            {
                result.Ranges.Add((cursor, hi));
            }
        }

        foreach (var str in a.Strings)
        {
            if (!b.Strings.Contains(str))
            {
                result.Strings.Add(str);
            }
        }

        return result;
    }

    /// <summary>§22.2.2.9 under v with i: each operand is MaybeSimpleCaseFolding
    /// of its characters, and a complement is taken within the characters that
    /// fold to themselves, so the set algebra works on canonical values.</summary>
    private bool FoldsClassSets => (_flags & (RegexFlags.UnicodeSets | RegexFlags.IgnoreCase))
        == (RegexFlags.UnicodeSets | RegexFlags.IgnoreCase);

    private static readonly Lazy<List<(int, int)>> s_canonicalCharacters = new(() =>
    {
        var all = ClassSet.Empty();
        all.Ranges.Add((0, 0x10FFFF));
        var folded = ClassSet.Empty();
        var pairs = UnicodeCaseData.SimpleFolding;
        for (var i = 0; i < pairs.Length; i += 2)
        {
            folded.Ranges.Add((pairs[i], pairs[i]));
        }

        return SubtractSets(all, folded).Ranges;
    });

    private static ClassSet CanonicalCharacters()
    {
        var set = ClassSet.Empty();
        set.Ranges.AddRange(s_canonicalCharacters.Value);
        return set;
    }

    private static ClassSet FoldOperand(ClassSet set, bool complement)
    {
        var norm = NormalizeRanges(set.Ranges);
        var sources = ClassSet.Empty();
        var folded = ClassSet.Empty();
        foreach (var str in set.Strings)
        {
            folded.Strings.Add(FoldString(str));
        }

        folded.Patterns.AddRange(set.Patterns);
        var pairs = UnicodeCaseData.SimpleFolding;
        for (var i = 0; i < pairs.Length; i += 2)
        {
            if (RangesContain(norm, pairs[i]))
            {
                sources.Ranges.Add((pairs[i], pairs[i]));
                folded.Ranges.Add((pairs[i + 1], pairs[i + 1]));
            }
        }

        var kept = ClassSet.Empty();
        kept.Ranges.AddRange(norm);
        folded.Ranges.AddRange(SubtractSets(kept, sources).Ranges);
        if (!complement)
        {
            return folded;
        }

        var result = SubtractSets(CanonicalCharacters(), folded);
        return result;
    }

    /// <summary>The string with each code point simple case folded, so equal
    /// strings under <c>v</c> with <c>i</c> compare equal.</summary>
    private static string FoldString(string str)
    {
        var sb = new System.Text.StringBuilder(str.Length);
        var idx = 0;
        while (idx < str.Length)
        {
            var cp = char.ConvertToUtf32(str, idx);
            sb.Append(char.ConvertFromUtf32(RegexCanonicalize.Canonicalize(cp, unicode: true)));
            idx += char.IsSurrogatePair(str, idx) ? 2 : 1;
        }

        return sb.ToString();
    }

    private static bool RangesContain(List<(int, int)> sorted, int cp)
    {
        var lo = 0;
        var hi = sorted.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            if (cp < sorted[mid].Item1)
            {
                hi = mid - 1;
            }
            else if (cp > sorted[mid].Item2)
            {
                lo = mid + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    private static List<(int, int)> NormalizeRanges(List<(int Lo, int Hi)> ranges)
    {
        var sorted = new List<(int, int)>(ranges);
        sorted.Sort((x, y) => x.Item1.CompareTo(y.Item1));
        var merged = new List<(int, int)>();
        foreach (var r in sorted)
        {
            if (merged.Count > 0 && r.Item1 <= merged[^1].Item2 + 1)
            {
                merged[^1] = (merged[^1].Item1, Math.Max(merged[^1].Item2, r.Item2));
            }
            else
            {
                merged.Add(r);
            }
        }

        return merged;
    }

    private static readonly string[] SequenceProperties =
    [
        "RGI_Emoji", "Basic_Emoji", "Emoji_Keycap_Sequence",
        "RGI_Emoji_Modifier_Sequence", "RGI_Emoji_Flag_Sequence",
        "RGI_Emoji_Tag_Sequence", "RGI_Emoji_ZWJ_Sequence",
    ];

    private bool TryPeekSequenceProperty(out string name)
    {
        name = "";
        if (_i >= _src.Length || _src[_i] != '{')
        {
            return false;
        }

        var end = _i + 1;
        while (end < _src.Length && _src[end] != '}')
        {
            end++;
        }

        if (end >= _src.Length)
        {
            return false;
        }

        var candidate = _src[(_i + 1)..end].ToString();
        foreach (var p in SequenceProperties)
        {
            if (string.Equals(p, candidate, StringComparison.Ordinal))
            {
                name = candidate;
                return true;
            }
        }

        return false;
    }

    private void SkipPropertyBraces()
    {
        // _i is at '{'; consume through '}'.
        while (_i < _src.Length && _src[_i] != '}')
        {
            _i++;
        }

        _i++; // '}'
    }

    /// <summary>UTS #51 sequence properties as sub-patterns. Built from the
    /// component char properties rather than the RGI enumeration: keycaps and
    /// flag/tag/modifier sequences are exact grammars; ZWJ sequences use the
    /// structural grammar (emoji joined by ZWJ), which matches every RGI
    /// sequence (and some non-RGI ones — an accepted approximation).</summary>
    private RegexNode BuildSequenceProperty(string name)
    {
        RegexNode CharSet(string prop) => new CharClassNode(
            new RegexCharClass(RegexCharClass.GetPropertyRanges(prop), negated: false, caseInsensitive: false));
        RegexNode Lit(int cp) => new LiteralNode(cp);
        RegexNode Seq(params RegexNode[] parts) => new SequenceNode(parts);
        RegexNode Alt(params RegexNode[] alts) => new AlternationNode(alts);
        // emoji presentation unit: an Emoji_Presentation char, or any Emoji
        // char followed by VS16 (FE0F), or a modifier-base + skin tone.
        // emoji presentation unit: modifier-base + skin tone, any Emoji char
        // + VS16, or an Emoji_Presentation char — excluding a bare skin-tone
        // modifier, which never stands alone in an RGI sequence.
        RegexNode PresentationMinusModifiers()
        {
            var ranges = new List<(int, int)>();
            foreach (var (lo, hi) in RegexCharClass.GetPropertyRanges("Emoji_Presentation"))
            {
                if (hi < 0x1F3FB || lo > 0x1F3FF)
                {
                    ranges.Add((lo, hi));
                    continue;
                }

                if (lo < 0x1F3FB)
                {
                    ranges.Add((lo, 0x1F3FA));
                }

                if (hi > 0x1F3FF)
                {
                    ranges.Add((0x1F400, hi));
                }
            }

            return new CharClassNode(new RegexCharClass(ranges, negated: false, caseInsensitive: false));
        }

        RegexNode EmojiUnit() => Alt(
            Seq(CharSet("Emoji_Modifier_Base"), CharSet("Emoji_Modifier")),
            Seq(CharSet("Emoji"), Lit(0xFE0F)),
            PresentationMinusModifiers());

        switch (name)
        {
            case "Emoji_Keycap_Sequence":
                return Seq(new CharClassNode(new RegexCharClass(
                    new List<(int, int)> { ('0', '9'), ('#', '#'), ('*', '*') }, negated: false, caseInsensitive: false)),
                    Lit(0xFE0F), Lit(0x20E3));
            case "RGI_Emoji_Flag_Sequence":
                return Seq(new CharClassNode(new RegexCharClass(
                        new List<(int, int)> { (0x1F1E6, 0x1F1FF) }, negated: false, caseInsensitive: false)),
                    new CharClassNode(new RegexCharClass(
                        new List<(int, int)> { (0x1F1E6, 0x1F1FF) }, negated: false, caseInsensitive: false)));
            case "RGI_Emoji_Tag_Sequence":
                return Seq(Lit(0x1F3F4),
                    new QuantifierNode(new CharClassNode(new RegexCharClass(
                        new List<(int, int)> { (0xE0020, 0xE007E) }, negated: false, caseInsensitive: false)), 1, -1, Greedy: true),
                    Lit(0xE007F));
            case "RGI_Emoji_Modifier_Sequence":
                return Seq(CharSet("Emoji_Modifier_Base"), CharSet("Emoji_Modifier"));
            case "Basic_Emoji":
                return Alt(
                    Seq(CharSet("Emoji"), Lit(0xFE0F)),
                    CharSet("Emoji_Presentation"));
            case "RGI_Emoji_ZWJ_Sequence":
                return Seq(EmojiUnit(),
                    new QuantifierNode(Seq(Lit(0x200D), EmojiUnit()), 1, -1, Greedy: true));
            default: // RGI_Emoji — union of all the above, longest-ish first
                return Alt(
                    Seq(EmojiUnit(), new QuantifierNode(Seq(Lit(0x200D), EmojiUnit()), 1, -1, Greedy: true)),
                    Seq(Lit(0x1F3F4),
                        new QuantifierNode(new CharClassNode(new RegexCharClass(
                            new List<(int, int)> { (0xE0020, 0xE007E) }, negated: false, caseInsensitive: false)), 1, -1, Greedy: true),
                        Lit(0xE007F)),
                    Seq(new CharClassNode(new RegexCharClass(
                            new List<(int, int)> { (0x1F1E6, 0x1F1FF) }, negated: false, caseInsensitive: false)),
                        new CharClassNode(new RegexCharClass(
                            new List<(int, int)> { (0x1F1E6, 0x1F1FF) }, negated: false, caseInsensitive: false))),
                    Seq(new CharClassNode(new RegexCharClass(
                            new List<(int, int)> { ('0', '9'), ('#', '#'), ('*', '*') }, negated: false, caseInsensitive: false)),
                        Lit(0xFE0F), Lit(0x20E3)),
                    Seq(CharSet("Emoji_Modifier_Base"), CharSet("Emoji_Modifier")),
                    Seq(CharSet("Emoji"), Lit(0xFE0F)),
                    CharSet("Emoji_Presentation"));
        }
    }

    private CharClassNode ParseClass()
    {
        _i++; // '['
        bool negated = false;
        if (_i < _src.Length && _src[_i] == '^')
        {
            negated = true; _i++;
        }
        var ranges = new List<(int, int)>();
        var nestedKlasses = new List<RegexCharClass>();
        while (_i < _src.Length && _src[_i] != ']')
        {

            // §22.2.1 (u/v): in a NonemptyClassRanges, a ClassAtom that is a
            // CharacterClassEscape (\d \w \s …) cannot be an endpoint of a `-`
            // range. Track whether the just-parsed atom was such an escape.
            var loWasClassEscape = NextClassAtomIsClassEscape();
            var lo = ParseClassAtom(ranges, nestedKlasses);
            if (_i + 1 < _src.Length && _src[_i] == '-' && _src[_i + 1] != ']')
            {
                // Lookahead: is the next atom a class escape too?
                var dashAt = _i;
                _i++; // '-'
                var hiWasClassEscape = NextClassAtomIsClassEscape();
                var hi = ParseClassAtom(ranges, nestedKlasses);
                if (_unicode && (loWasClassEscape || hiWasClassEscape))
                {
                    throw new RegexSyntaxException("Invalid character class range with a class escape endpoint");
                }

                if (lo.HasValue && hi.HasValue)
                {
                    if (hi.Value < lo.Value)
                    {
                        throw new RegexSyntaxException("Range out of order in character class");
                    }

                    ranges.Add((lo.Value, hi.Value));
                }
                else
                {
                    // Treat as literal '-' between escapes that produced ranges already
                    if (lo.HasValue)
                    {
                        ranges.Add((lo.Value, lo.Value));
                    }

                    ranges.Add(('-', '-'));
                    if (hi.HasValue)
                    {
                        ranges.Add((hi.Value, hi.Value));
                    }

                    _ = dashAt;
                }
            }
            else if (lo.HasValue)
            {
                ranges.Add((lo.Value, lo.Value));
            }
        }
        if (_i >= _src.Length)
        {
            throw new RegexSyntaxException("Unterminated character class");
        }

        _i++; // ']'
        // Merge nested class escapes into ranges; a complemented one adds its
        // complement up to U+10FFFF. The outer class applies case folding.
        foreach (var nested in nestedKlasses)
        {
            nested.CopyRangesInto(ranges);
        }
        var caseInsensitive = (_flags & RegexFlags.IgnoreCase) != 0;
        return new CharClassNode(new RegexCharClass(ranges, negated, caseInsensitive));
    }

    /// <summary>Non-consuming peek: does the class atom at the current position
    /// begin a CharacterClassEscape (<c>\d \D \w \W \s \S \p{…} \P{…}</c>)?</summary>
    private bool NextClassAtomIsClassEscape()
    {
        if (_i + 1 >= _src.Length || _src[_i] != '\\')
        {
            return false;
        }

        return _src[_i + 1] is 'd' or 'D' or 'w' or 'W' or 's' or 'S' or 'p' or 'P';
    }

    private int? ParseClassAtom(List<(int, int)> ranges, List<RegexCharClass> nested)
    {
        if (_src[_i] == '\\')
        {
            // Escape inside class
            _i++;
            if (_i >= _src.Length)
            {
                throw new RegexSyntaxException("Trailing backslash in class");
            }

            var esc = _src[_i];
            switch (esc)
            {
                case 'd': _i++; foreach (var r in RegexCharClass.Digits()) { ranges.Add(r); } return null;
                case 'D': _i++; AddNegatedRanges(ranges, RegexCharClass.Digits()); return null;
                case 'w': _i++; ranges.AddRange(WordCharacters()); return null;
                case 'W': _i++; AddNegatedRanges(ranges, WordCharacters()); return null;
                case 's': _i++; foreach (var r in RegexCharClass.Whitespace()) { ranges.Add(r); } return null;
                case 'S': _i++; AddNegatedRanges(ranges, RegexCharClass.Whitespace()); return null;
                case 'p':
                case 'P':
                    _i++;
                    if (!_unicode)
                    {
                        return esc;
                    }

                    nested.Add(ParsePropertyEscape(esc == 'P'));
                    return null;
                case 'n': _i++; return '\n';
                case 'r': _i++; return '\r';
                case 't': _i++; return '\t';
                case 'v': _i++; return '\v';
                case 'f': _i++; return '\f';
                case '0':
                    if (!_unicode)
                    {
                        return ParseLegacyOctal();
                    }

                    _i++;
                    if (_i < _src.Length && _src[_i] >= '0' && _src[_i] <= '9')
                    {
                        throw new RegexSyntaxException("\\0 may not be followed by another digit under u/v flag");
                    }

                    return 0;
                case >= '1' and <= '7' when !_unicode:
                    return ParseLegacyOctal();
                case 'b': _i++; return 0x08; // backspace in class
                case 'x':
                    _i++;
                    // Annex B: outside u/v, \x without two hex digits is an
                    // IdentityEscape for the literal 'x'.
                    if (!_unicode && !HasHexDigits(2))
                    {
                        return 'x';
                    }

                    return ParseHex(2);
                case 'u': _i++; return !_unicode && !HasHexDigits(4) ? 'u' : ParseUnicodeEscapeSequence();
                case 'c':
                    // Annex B ClassControlLetter: a digit or '_' after \c is
                    // read as a control letter; any other character leaves
                    // the backslash as a literal and the 'c' as the next atom.
                    if (!_unicode && _i + 1 < _src.Length && !IsAsciiLetter(_src[_i + 1]))
                    {
                        if (_src[_i + 1] is (>= '0' and <= '9') or '_')
                        {
                            _i += 2;
                            return _src[_i - 1] % 32;
                        }

                        return '\\';
                    }

                    _i++;
                    return ParseControlChar();
                default:
                    // §22.2.1 (u/v): only IdentityEscape characters
                    // (SyntaxCharacter or '/') may be escaped. A letter/digit
                    // identity escape is a SyntaxError under u/v.
                    if (_unicode && !IsClassIdentityEscape(esc))
                    {
                        throw new RegexSyntaxException($"Invalid escape '\\{esc}' in character class under u/v flag");
                    }

                    _i++;
                    return esc;
            }
        }
        else
        {
            int cp = _src[_i];
            _i++;
            if (_unicode && char.IsHighSurrogate((char)cp) && _i < _src.Length && char.IsLowSurrogate(_src[_i]))
            {
                cp = char.ConvertToUtf32((char)cp, _src[_i]);
                _i++;
            }
            return cp;
        }
    }

    private static bool IsClassIdentityEscape(char c)
        // IdentityEscape :: SyntaxCharacter | '/' (the chars that must be
        // escaped). Also '-' is a valid ClassEscape under u/v.
        => c is '^' or '$' or '\\' or '.' or '*' or '+' or '?' or '(' or ')'
            or '[' or ']' or '{' or '}' or '|' or '/' or '-';

    private static void AddNegatedRanges(List<(int, int)> dest, List<(int, int)> src)
    {
        // Add the complement of src ranges to dest, over the full code point
        // space (astral input only arrives under u/v, where it matters).
        src.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        int cursor = 0;
        foreach (var (lo, hi) in src)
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

    /// <summary>Caller must have already consumed the leading 'p'/'P'; we
    /// expect <c>_i</c> to point at the opening brace.</summary>
    private RegexCharClass ParsePropertyEscape(bool negated)
    {
        if (_i >= _src.Length || _src[_i] != '{')
        {
            throw new RegexSyntaxException("Invalid \\p escape: missing '{'");
        }

        _i++;
        var start = _i;
        while (_i < _src.Length && _src[_i] != '}')
        {
            _i++;
        }

        if (_i >= _src.Length)
        {
            throw new RegexSyntaxException("Unterminated \\p{ escape");
        }

        var raw = _src[start.._i].ToString();
        _i++;
        // UnicodePropertyValueExpression: either Name=Value (only the three
        // enumerated properties admit values) or a lone binary/GC name. Both
        // sides are case-sensitive.
        var eq = raw.IndexOf('=');
        if (eq >= 0)
        {
            var lhs = raw[..eq];
            if (lhs is not ("General_Category" or "gc" or "Script" or "sc" or "Script_Extensions" or "scx"))
            {
                throw new RegexSyntaxException($"Unknown Unicode property name: {lhs}");
            }
        }

        if (!RegexCharClass.TryGetPropertyRanges(raw, out var baseRanges))
        {
            throw new RegexSyntaxException($"Unsupported Unicode property: {raw}");
        }

        return EscapeClass(baseRanges, negated, (_flags & RegexFlags.IgnoreCase) != 0);
    }

    private RegexCharClass WordClass(bool negated)
    {
        if (!_unicode || (_flags & RegexFlags.IgnoreCase) == 0)
        {
            return new RegexCharClass(RegexCharClass.Word(), negated, caseInsensitive: false);
        }

        return EscapeClass(WordCharacters(), negated, caseInsensitive: true);
    }

    /// <summary>§22.2.2.9.4 WordCharacters: under u/v with i, U+017F and
    /// U+212A canonicalize into [A-Za-z0-9_] and are word characters.</summary>
    private List<(int, int)> WordCharacters()
    {
        var ranges = new List<(int, int)>(RegexCharClass.Word());
        if (_unicode && (_flags & RegexFlags.IgnoreCase) != 0)
        {
            ranges.Add((0x017F, 0x017F));
            ranges.Add((0x212A, 0x212A));
        }

        return ranges;
    }

    /// <summary>Under u with i, a complemented escape such as <c>\W</c> or
    /// <c>\P{…}</c> is the set of all other characters, and a character
    /// matches when one of its case variants is in that set.</summary>
    private RegexCharClass EscapeClass(List<(int, int)> ranges, bool negated, bool caseInsensitive)
    {
        // Under v, §22.2.2.9 folds the base set before it complements it,
        // which is what the negated case-insensitive class computes.
        if (!negated || !caseInsensitive || (_flags & RegexFlags.UnicodeSets) != 0)
        {
            return new RegexCharClass(ranges, negated, caseInsensitive);
        }

        var complement = new List<(int, int)>();
        new RegexCharClass(ranges, negated: true, caseInsensitive: false).CopyRangesInto(complement);
        return new RegexCharClass(complement, negated: false, caseInsensitive: true);
    }

    private RegexNode ParseEscape()
    {
        _i++; // consume '\'
        if (_i >= _src.Length)
        {
            throw new RegexSyntaxException("Trailing backslash");
        }

        var c = _src[_i];
        switch (c)
        {
            case 'b': _i++; return new AnchorNode(AnchorKind.WordBoundary);
            case 'B': _i++; return new AnchorNode(AnchorKind.NonWordBoundary);
            case 'd': _i++; return new CharClassNode(new RegexCharClass(RegexCharClass.Digits(), false, false));
            case 'D': _i++; return new CharClassNode(new RegexCharClass(RegexCharClass.Digits(), true, false));
            case 'w': _i++; return new CharClassNode(WordClass(negated: false));
            case 'W': _i++; return new CharClassNode(WordClass(negated: true));
            case 's': _i++; return new CharClassNode(new RegexCharClass(RegexCharClass.Whitespace(), false, false));
            case 'S': _i++; return new CharClassNode(new RegexCharClass(RegexCharClass.Whitespace(), true, false));
            case 'p' or 'P' when !_unicode:
                _i++;
                return new LiteralNode(c);
            case 'p':
            case 'P':
                {
                    var negated = c == 'P';
                    _i++;
                    // v-flag: a property of STRINGS at pattern level compiles
                    // to its sequence sub-pattern; \P over one is an error.
                    if ((_flags & RegexFlags.UnicodeSets) != 0 && TryPeekSequenceProperty(out var seqName))
                    {
                        if (negated)
                        {
                            throw new RegexSyntaxException($"\\P{{{seqName}}}: a property of strings may not be complemented");
                        }

                        SkipPropertyBraces();
                        return BuildSequenceProperty(seqName);
                    }

                    var klass = ParsePropertyEscape(negated);
                    return new CharClassNode(klass);
                }
            case 'n': _i++; return new LiteralNode('\n');
            case 'r': _i++; return new LiteralNode('\r');
            case 't': _i++; return new LiteralNode('\t');
            case 'v': _i++; return new LiteralNode('\v');
            case 'f': _i++; return new LiteralNode('\f');
            case '0':
                if (!_unicode)
                {
                    return new LiteralNode(ParseLegacyOctal());
                }

                _i++;
                if (_i < _src.Length && _src[_i] >= '0' && _src[_i] <= '9')
                {
                    throw new RegexSyntaxException("\\0 may not be followed by another digit under u/v flag");
                }

                return new LiteralNode(0);
            case 'x':
                _i++;
                if (!_unicode && !HasHexDigits(2))
                {
                    return new LiteralNode('x');
                }

                return new LiteralNode(ParseHex(2));
            case 'u': _i++; return new LiteralNode(!_unicode && !HasHexDigits(4) ? 'u' : ParseUnicodeEscapeSequence());
            case 'c':
                // Annex B ExtendedAtom: \c without a control letter is a
                // literal backslash, and the 'c' is read as the next atom.
                if (!_unicode && (_i + 1 >= _src.Length || !IsAsciiLetter(_src[_i + 1])))
                {
                    return new LiteralNode('\\');
                }

                _i++;
                return new LiteralNode(ParseControlChar());
            case 'k':
                {
                    // Annex B (non-u): \k is only a named backreference when the
                    // pattern actually contains a named group; otherwise it is an
                    // IdentityEscape for the literal 'k'. Under u/v it is always a
                    // named backreference (so a malformed/dangling \k is an error).
                    if (!_unicode && !_hasNamedGroups)
                    {
                        _i++;
                        return new LiteralNode('k');
                    }
                    _i++;
                    if (_i >= _src.Length || _src[_i] != '<')
                    {
                        throw new RegexSyntaxException("\\k must be followed by <name>");
                    }

                    _i++;
                    var name = ParseRegExpIdentifierName();
                    if (_i >= _src.Length || _src[_i] != '>')
                    {
                        throw new RegexSyntaxException("Unterminated \\k<name>");
                    }

                    _i++; // '>'
                    // Defer the "is defined" check to end-of-parse so forward
                    // references like /\k<a>(?<a>x)/ are accepted.
                    _namedRefs.Add(name);
                    return new NamedBackrefNode(name);
                }
            default:
                if (c >= '1' && c <= '9')
                {
                    var start = _i;
                    while (_i < _src.Length && _src[_i] >= '0' && _src[_i] <= '9')
                    {
                        _i++;
                    }

                    // A long digit run is never a valid group number.
                    var isGroup = int.TryParse(_src.AsSpan(start, _i - start), out var n) && n <= _captureCount;
                    if (!isGroup)
                    {
                        // §22.2.1.1: under u/v a DecimalEscape must name an
                        // existing group. Annex B reads it as a legacy octal
                        // escape, or \8 and \9 as identity escapes.
                        if (_unicode)
                        {
                            throw new RegexSyntaxException($"Invalid backreference \\{_src[start.._i]}: only {_captureCount} group(s)");
                        }

                        _i = start;
                        if (c <= '7')
                        {
                            return new LiteralNode(ParseLegacyOctal());
                        }

                        _i++;
                        return new LiteralNode(c);
                    }

                    return new BackrefNode(n);
                }
                // IdentityEscape: under u/v only SyntaxCharacters and '/' may be
                // escaped; an alphanumeric identity escape is a SyntaxError.
                if (_unicode && !IsIdentityEscape(c))
                {
                    throw new RegexSyntaxException($"Invalid escape '\\{c}' under u/v flag");
                }

                _i++;
                return new LiteralNode(c);
        }
    }

    private static bool IsIdentityEscape(char c)
        => c is '^' or '$' or '\\' or '.' or '*' or '+' or '?' or '(' or ')'
            or '[' or ']' or '{' or '}' or '|' or '/';

    private bool HasHexDigits(int count)
    {
        if (_i + count > _src.Length)
        {
            return false;
        }

        for (var k = 0; k < count; k++)
        {
            var c = _src[_i + k];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
            {
                return false;
            }
        }
        return true;
    }

    private int ParseHex(int digits)
    {
        if (_i + digits > _src.Length)
        {
            throw new RegexSyntaxException("Invalid hex escape");
        }

        var hex = _src.Substring(_i, digits);
        if (!int.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var v))
        {
            throw new RegexSyntaxException("Invalid hex escape");
        }

        _i += digits;
        return v;
    }

    private int ParseUnicodeEscapeSequence()
    {
        var cp = ParseUnicodeEscape(out var braced);
        if (_unicode && !braced && IsLeadSurrogate(cp) && TryConsumeTrailingSurrogateEscape(out var trail))
        {
            return char.ConvertToUtf32((char)cp, (char)trail);
        }

        return cp;
    }

    /// <summary>RegExpIdentifierName escapes always parse with [+UnicodeMode]
    /// (§22.2.1): \u{…} and paired \uD…\uD… are legal in a group name even
    /// when the pattern has neither the u nor v flag.</summary>
    private int ParseNameUnicodeEscapeSequence()
    {
        var cp = ParseUnicodeEscape(out var braced, forceUnicode: true);
        if (!braced && IsLeadSurrogate(cp) && TryConsumeTrailingSurrogateEscape(out var trail))
        {
            return char.ConvertToUtf32((char)cp, (char)trail);
        }

        return cp;
    }

    private int ParseUnicodeEscape(out bool braced, bool forceUnicode = false)
    {
        // \u{HHHH...} (u flag) or \uHHHH
        braced = false;
        if ((_unicode || forceUnicode) && _i < _src.Length && _src[_i] == '{')
        {
            braced = true;
            _i++;
            var start = _i;
            while (_i < _src.Length && _src[_i] != '}')
            {
                _i++;
            }

            if (_i >= _src.Length)
            {
                throw new RegexSyntaxException("Unterminated \\u{ escape");
            }

            var hex = _src[start.._i];
            if (hex.Length == 0
                || !int.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var v))
            {
                throw new RegexSyntaxException("Invalid \\u{ escape");
            }
            // §22.2.1 — CodePoint must be <= 0x10FFFF.
            if (v > 0x10FFFF)
            {
                throw new RegexSyntaxException("\\u{} code point out of range");
            }

            _i++; // '}'
            return v;
        }
        return ParseHex(4);
    }

    private bool TryConsumeTrailingSurrogateEscape(out int trail)
    {
        trail = 0;
        if (_i + 5 >= _src.Length || _src[_i] != '\\' || _src[_i + 1] != 'u')
        {
            return false;
        }

        if (!TryParseFixedHex(_i + 2, out var value) || !IsTrailSurrogate(value))
        {
            return false;
        }

        _i += 6;
        trail = value;
        return true;
    }

    private bool TryParseFixedHex(int start, out int value)
    {
        value = 0;
        if (start + 4 > _src.Length)
        {
            return false;
        }

        for (var j = 0; j < 4; j++)
        {
            var digit = HexValue(_src[start + j]);
            if (digit < 0)
            {
                return false;
            }

            value = (value << 4) | digit;
        }
        return true;
    }

    private static bool IsLeadSurrogate(int cp) => cp >= 0xD800 && cp <= 0xDBFF;

    private static bool IsTrailSurrogate(int cp) => cp >= 0xDC00 && cp <= 0xDFFF;

    private static int HexValue(char c)
    {
        if (c >= '0' && c <= '9')
        {
            return c - '0';
        }

        if (c >= 'a' && c <= 'f')
        {
            return c - 'a' + 10;
        }

        if (c >= 'A' && c <= 'F')
        {
            return c - 'A' + 10;
        }

        return -1;
    }

    /// <summary>Annex B LegacyOctalEscapeSequence, read at <c>_i</c>: up to
    /// three octal digits with a value of at most 0o377.</summary>
    private int ParseLegacyOctal()
    {
        var value = _src[_i++] - '0';
        if (_i < _src.Length && IsOctalDigit(_src[_i]))
        {
            var first = value;
            value = (value * 8) + (_src[_i++] - '0');
            if (first <= 3 && _i < _src.Length && IsOctalDigit(_src[_i]))
            {
                value = (value * 8) + (_src[_i++] - '0');
            }
        }

        return value;
    }

    private static bool IsOctalDigit(char c) => c is >= '0' and <= '7';

    private static bool IsAsciiLetter(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    private int ParseControlChar()
    {
        if (_i >= _src.Length)
        {
            throw new RegexSyntaxException("Invalid \\c escape");
        }

        var c = _src[_i];
        if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
        {
            _i++;
            return c % 32;
        }
        // Without u/v the callers read the Annex B forms first, so this is the
        // u/v SyntaxError, or a \c that ends an unterminated class.
        throw new RegexSyntaxException("Invalid \\c escape");
    }
}

public sealed class RegexSyntaxException : System.Exception
{
    public RegexSyntaxException() { }
    public RegexSyntaxException(string message) : base(message) { }
    public RegexSyntaxException(string message, System.Exception innerException) : base(message, innerException) { }
}
