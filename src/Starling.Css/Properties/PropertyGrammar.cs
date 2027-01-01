// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Transforms;
using Starling.Css.Values;

namespace Starling.Css.Properties;

/// <summary>
/// Checks a declared value against its property's grammar (CSS Syntax 3 §8.2,
/// CSS Values 4 §2). The grammars come from the specifications through the
/// generated <see cref="PropertyGrammars"/>. Colors, transform functions and
/// basic shapes match only when the engine's own parser accepts them, and
/// types the engine does not implement never match.
/// </summary>
internal static class PropertyGrammar
{
    private static readonly ConcurrentDictionary<string, Compiled?> s_properties = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, GrammarNode?> s_types = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, GrammarNode?> s_descriptors = new(StringComparer.Ordinal);

    /// <summary>True when <paramref name="value"/> matches the grammar of
    /// <paramref name="property"/> (lowercase), or is one CSS-wide keyword.
    /// False for a property without a grammar.</summary>
    public static bool Matches(string property, IReadOnlyList<CssComponentValue> value)
    {
        var input = WithoutWhitespace(value);
        if (input is [CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } }])
        {
            if (IsCssWideKeyword(ident))
            {
                return true;
            }

            if (Compile(property) is { Keywords: { } keywords })
            {
                return keywords.Contains(ident);
            }
        }

        if (Compile(property) is not { } compiled)
        {
            return false;
        }

        if (compiled.Keywords is not null)
        {
            return false;
        }

        // Flexbox 1 §7.1: unitless zero is a factor until both factors are present.
        if (property == "flex" && input is [CssTokenValue { Token.Type: CssTokenType.Number },
            CssTokenValue { Token.Type: CssTokenType.Number }, CssTokenValue { Token.Type: CssTokenType.Number, Token.Number: not 0 }])
        {
            return false;
        }

        return AnchorQueries.Allowed(property, input) && OpenTypeSettings.ValidTags(property, input)
            && new Matcher(input, new Budget(), property).MatchAll(compiled.Node);
    }

    /// <summary>True when <paramref name="value"/> matches the grammar of
    /// descriptor <paramref name="descriptor"/> (lowercase) of
    /// <paramref name="atRule"/>, such as <c>@font-face</c>. Descriptors take
    /// no CSS-wide keywords. False for a descriptor without a grammar.</summary>
    public static bool MatchesDescriptor(string atRule, string descriptor, IReadOnlyList<CssComponentValue> value)
    {
        var grammar = s_descriptors.GetOrAdd(atRule + " " + descriptor, static key =>
            PropertyGrammars.Descriptors.TryGetValue(key, out var definition) ? WithCustomIdents(ValueGrammar.Parse(definition)) : null);
        return grammar is not null && AnchorQueries.Allowed("", value)
            && !TreeCounting.Contains(value) && !CssRandom.Contains(value) && OpenTypeSettings.ValidTags(descriptor, value)
            && new Matcher(WithoutWhitespace(value), new Budget(), descriptor).MatchAll(grammar);
    }

    /// <summary>The name of every property with a grammar.</summary>
    internal static IEnumerable<string> Properties => PropertyGrammars.Properties.Keys;

    private static Compiled? Compile(string property)
        => s_properties.GetOrAdd(property, static name =>
        {
            if (!PropertyGrammars.Properties.TryGetValue(name, out var definition))
            {
                return null;
            }

            var node = WithCustomIdents(ValueGrammar.Parse(definition));
            return new Compiled(node, KeywordSet(node));
        });

    private static GrammarNode? CompileType(string name)
        => s_types.GetOrAdd(name, static type =>
            PropertyGrammars.Types.TryGetValue(type, out var definition) ? WithCustomIdents(ValueGrammar.Parse(definition), type) : null);

    private static GrammarNode WithCustomIdents(GrammarNode node, string? type = null)
    {
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (type == "line-names")
        {
            // CSS Grid 2 §7.2: the grid-line keywords are reserved even
            // inside a track list's bracketed line names.
            keywords.Add("auto");
            keywords.Add("span");
        }
        else if (type == "single-transition-property")
        {
            keywords.Add("none");
        }

        CollectKeywords(node, keywords);
        return Rewrite(node, keywords.ToFrozenSet(StringComparer.OrdinalIgnoreCase));
    }

    private static void CollectKeywords(GrammarNode node, HashSet<string> keywords)
    {
        switch (node)
        {
            case KeywordNode keyword:
                keywords.Add(keyword.Keyword);
                break;
            case SequenceNode n:
                Array.ForEach(n.Items, i => CollectKeywords(i, keywords));
                break;
            case ChoiceNode n:
                Array.ForEach(n.Items, i => CollectKeywords(i, keywords));
                break;
            case AnyOfNode n:
                Array.ForEach(n.Items, i => CollectKeywords(i, keywords));
                break;
            case AllOfNode n:
                Array.ForEach(n.Items, i => CollectKeywords(i, keywords));
                break;
            case RepeatNode n:
                CollectKeywords(n.Item, keywords);
                break;
            case NonEmptyNode n:
                CollectKeywords(n.Item, keywords);
                break;
        }
    }

    private static GrammarNode Rewrite(GrammarNode node, FrozenSet<string> excluded) => node switch
    {
        TypeNode { Name: "custom-ident" } => new CustomIdentNode(excluded),
        SequenceNode n => new SequenceNode([.. n.Items.Select(i => Rewrite(i, excluded))]),
        ChoiceNode n => new ChoiceNode([.. n.Items.Select(i => Rewrite(i, excluded))]),
        AnyOfNode n => new AnyOfNode([.. n.Items.Select(i => Rewrite(i, excluded))]),
        AllOfNode n => new AllOfNode([.. n.Items.Select(i => Rewrite(i, excluded))]),
        RepeatNode n => n with { Item = Rewrite(n.Item, excluded) },
        NonEmptyNode n => new NonEmptyNode(Rewrite(n.Item, excluded)),
        FunctionNode n => n with { Arguments = Rewrite(n.Arguments, excluded) },
        BlockNode n => n with { Content = Rewrite(n.Content, excluded) },
        _ => node,
    };

    // A grammar of bare keywords matches by one set lookup.
    private static FrozenSet<string>? KeywordSet(GrammarNode node)
    {
        switch (node)
        {
            case KeywordNode keyword:
                return new[] { keyword.Keyword }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
            case ChoiceNode choice when choice.Items.All(i => i is KeywordNode):
                return choice.Items.Select(i => ((KeywordNode)i).Keyword).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
            default:
                return null;
        }
    }

    private sealed record Compiled(GrammarNode Node, FrozenSet<string>? Keywords);

    private static List<CssComponentValue> WithoutWhitespace(IReadOnlyList<CssComponentValue> values)
    {
        var list = new List<CssComponentValue>(values.Count);
        foreach (var value in values)
        {
            if (value is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                list.Add(value);
            }
        }

        return list;
    }

    private static bool IsCssWideKeyword(string ident)
        => PropertyRegistry.IsCssWideKeyword(ident);

    // Bounds the work of one declaration, as || and && groups backtrack
    // combinatorially, and the stack, as each matched value nests the
    // continuations of the rest.
    private sealed class Budget
    {
        private const int MaxDepth = 4_000;
        private int _steps = 50_000;

        public int Depth { get; set; }

        public bool Spend() => --_steps >= 0 && Depth < MaxDepth;
    }

    // Backtracking matcher: each step calls the continuation with the position
    // after what it matched, so a later failure retries earlier choices.
    private sealed class Matcher(List<CssComponentValue> input, Budget budget, string propertyName)
    {
        public bool MatchAll(GrammarNode node) => Match(node, 0, end => end == input.Count);

        private bool Match(GrammarNode node, int position, Func<int, bool> next)
        {
            if (!budget.Spend())
            {
                return false;
            }

            budget.Depth++;
            try
            {
                return MatchNode(node, position, next);
            }
            finally
            {
                budget.Depth--;
            }
        }

        private bool MatchNode(GrammarNode node, int position, Func<int, bool> next)
        {
            switch (node)
            {
                case KeywordNode keyword:
                    return position < input.Count && MatchesKeyword(input[position], keyword.Keyword) && next(position + 1);

                case LiteralNode literal:
                    return position < input.Count && MatchesLiteral(input[position], literal.Literal) && next(position + 1);

                case TypeNode type:
                    return MatchType(type, position, next);

                case CustomIdentNode customIdent:
                    return position < input.Count
                        && input[position] is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } }
                        && IsCustomIdent(ident)
                        && !customIdent.Excluded.Contains(ident)
                        && next(position + 1);

                case PropertyNode property:
                    return Compile(property.Property) is { } compiled && Match(compiled.Node, position, next);

                case FunctionNode function:
                    return position < input.Count
                        && input[position] is CssFunction { Name: var name } candidate
                        && name.Equals(function.Name, StringComparison.OrdinalIgnoreCase)
                        && MatchesWhole(function.Arguments, candidate.Values)
                        && (function.Name is not ("linear" or "steps") || Animations.TimingFunction.ValidStops(candidate))
                        && next(position + 1);

                case BlockNode block:
                    return position < input.Count
                        && input[position] is CssSimpleBlock simple
                        && simple.StartToken == BlockToken(block.Open)
                        && MatchesWhole(block.Content, simple.Values)
                        && next(position + 1);

                case SequenceNode sequence:
                    return MatchSequence(sequence.Items, 0, position, next);

                case ChoiceNode choice:
                    foreach (var item in choice.Items)
                    {
                        if (Match(item, position, next))
                        {
                            return true;
                        }
                    }

                    return false;

                case AllOfNode allOf:
                    return MatchUnordered(allOf.Items, 0, position, requireAll: true, next);

                case AnyOfNode anyOf:
                    return MatchUnordered(anyOf.Items, 0, position, requireAll: false, next);

                case RepeatNode repeat:
                    return repeat.Max > 32 && input.Count - position > 32
                        ? MatchLongRepeat(repeat, position, next)
                        : MatchRepeat(repeat, 0, position, next);

                case NonEmptyNode nonEmpty:
                    {
                        var start = position;
                        return Match(nonEmpty.Item, position, end => end > start && next(end));
                    }

                default:
                    return false;
            }
        }

        private bool MatchesWhole(GrammarNode grammar, IReadOnlyList<CssComponentValue> values)
            => grammar is SequenceNode { Items.Length: 0 }
                ? WithoutWhitespace(values).Count == 0
                : new Matcher(WithoutWhitespace(values), budget, propertyName).MatchAll(grammar);

        private bool MatchSequence(GrammarNode[] items, int index, int position, Func<int, bool> next)
        {
            if (index == items.Length)
            {
                return next(position);
            }

            if (items[index] is LiteralNode { Literal: ',' })
            {
                // CSS Values 4 §2.1. Only omit a separator at the edge of
                // the whole list or just after another separator. Bracketed
                // groups can share a separator with their enclosing list.
                if (position == 0 || position == input.Count || IsComma(input[position - 1]))
                {
                    return MatchSequence(items, index + 1, position, next);
                }

                return IsComma(input[position]) && position + 1 < input.Count && !IsComma(input[position + 1])
                    && MatchSequence(items, index + 1, position + 1, next);
            }

            return Match(items[index], position, end => MatchSequence(items, index + 1, end, next));

            static bool IsComma(CssComponentValue value)
                => value is CssTokenValue { Token.Type: CssTokenType.Comma };
        }

        private bool MatchUnordered(GrammarNode[] items, int used, int position, bool requireAll, Func<int, bool> next)
        {
            var full = (1 << items.Length) - 1;
            if (used == full)
            {
                return next(position);
            }

            for (var i = 0; i < items.Length; i++)
            {
                var bit = 1 << i;
                if ((used & bit) != 0)
                {
                    continue;
                }

                var start = position;
                if (Match(items[i], position, end => (end > start || requireAll) && MatchUnordered(items, used | bit, end, requireAll, next)))
                {
                    return true;
                }
            }

            return !requireAll && used != 0 && next(position);
        }

        private bool MatchRepeat(RepeatNode repeat, int count, int position, Func<int, bool> next)
        {
            if (count < repeat.Max)
            {
                var start = RepeatStart(repeat, count, position);
                if (start >= 0
                    && Match(repeat.Item, start, end => end > position && MatchRepeat(repeat, count + 1, end, next)))
                {
                    return true;
                }
            }

            return count >= repeat.Min && next(position);
        }

        private int RepeatStart(RepeatNode repeat, int count, int position)
        {
            if (!repeat.CommaSeparated || count == 0)
            {
                return position;
            }

            return position < input.Count && input[position] is CssTokenValue { Token.Type: CssTokenType.Comma }
                ? position + 1 : -1;
        }

        // A repeated group can hold many matcher frames for each item.
        // Keep the alternatives on an explicit stack for long lists. Try
        // longer matches first, then backtrack to the enclosing sequence.
        private bool MatchLongRepeat(RepeatNode repeat, int position, Func<int, bool> next)
        {
            var states = new List<(int Position, int Count, bool Accept)> { (position, 0, false) };
            var seen = new HashSet<(int Position, int Count)>();
            var count = 0;
            var exhausted = false;
            Func<int, bool> collect = Collect;
            while (states.Count > 0)
            {
                var state = states[^1];
                states.RemoveAt(states.Count - 1);
                position = state.Position;
                count = state.Count;
                if (state.Accept)
                {
                    if (next(position))
                    {
                        return true;
                    }
                    continue;
                }

                // Counts above the minimum are equivalent for an unbounded
                // repeat, except that a zero count needs no leading comma.
                var key = repeat.Max == int.MaxValue ? Math.Min(count, Math.Max(1, repeat.Min)) : count;
                if (!seen.Add((position, key)))
                {
                    continue;
                }

                if (count >= repeat.Min)
                {
                    states.Add((position, count, true));
                }

                var start = RepeatStart(repeat, count, position);
                if (count < repeat.Max && start >= 0 && start < input.Count)
                {
                    var first = states.Count;
                    Match(repeat.Item, start, collect);
                    if (exhausted)
                    {
                        return false;
                    }
                    if (states.Count > first + 1)
                    {
                        states.Reverse(first, states.Count - first);
                    }
                }
            }

            return false;

            bool Collect(int end)
            {
                if (end > position)
                {
                    if (!budget.Spend())
                    {
                        exhausted = true;
                        return true;
                    }
                    states.Add((end, count + 1, false));
                }
                return false;
            }
        }

        private bool MatchType(TypeNode type, int position, Func<int, bool> next)
        {
            switch (type.Name)
            {
                case "calc-size()":
                    return position < input.Count && input[position] is CssFunction function
                        && function.Name.Equals("calc-size", StringComparison.OrdinalIgnoreCase)
                        && ParsesAs(function, parsed => parsed is CssCalcSize size && size.ValidFor(propertyName))
                        && next(position + 1);

                // CSS Syntax 3 §8.2: one or more of any token but bad ones.
                case "declaration-value" or "any-value":
                    for (var end = input.Count; end > position; end--)
                    {
                        if (next(end))
                        {
                            return true;
                        }
                    }

                    return false;

                // CSS Syntax 3 §7.1: a <urange> is several tokens up to a
                // comma. Numeric tokens keep no representation, so the text is
                // rebuilt from their values, as the font loader reads it.
                case "unicode-range-token":
                    var text = new System.Text.StringBuilder();
                    for (var end = position; end < input.Count; end++)
                    {
                        if (input[end] is not CssTokenValue { Token: var token } || !AppendUrangeToken(text, token))
                        {
                            break;
                        }

                        if (Cssom.UrangeParser.Canonicalize(text.ToString()) is not null && next(end + 1))
                        {
                            return true;
                        }
                    }

                    return false;
            }

            if (NativeTypes.Contains(type.Name))
            {
                return position < input.Count && MatchesNative(type, input[position]) && next(position + 1);
            }

            return CompileType(type.Name) is { } grammar && Match(grammar, position, next);
        }
    }

    private static bool AppendUrangeToken(System.Text.StringBuilder text, CssToken token)
    {
        switch (token.Type)
        {
            case CssTokenType.Ident:
                text.Append(token.Value);
                return true;
            case CssTokenType.Delim when token.Delimiter is '+' or '-' or '?':
                text.Append(token.Delimiter);
                return true;
            case CssTokenType.Number or CssTokenType.Dimension when token.IsInteger:
                if (double.IsNegative(token.Number))
                {
                    text.Append('-');
                }
                else if (token.HasSign)
                {
                    text.Append('+');
                }

                text.Append(((long)Math.Abs(token.Number)).ToString(CultureInfo.InvariantCulture));
                text.Append(token.Unit);
                return true;
            default:
                return false;
        }
    }

    private static readonly FrozenSet<string> NativeTypes = new[]
    {
        "number", "integer", "length", "percentage", "angle", "time", "frequency", "resolution", "flex",
        "length-percentage", "angle-percentage", "time-percentage", "frequency-percentage", "dimension", "zero",
        "ident", "custom-ident", "dashed-ident", "string", "url",
        "hex-color", "color", "transform-function", "basic-shape",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static bool MatchesNative(TypeNode type, CssComponentValue value) => type.Name switch
    {
        "ident" => value is CssTokenValue { Token.Type: CssTokenType.Ident },
        "custom-ident" => value is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } } && IsCustomIdent(ident),
        "dashed-ident" => value is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var dashed } }
            && dashed.StartsWith("--", StringComparison.Ordinal),
        "string" => value is CssTokenValue { Token.Type: CssTokenType.String },
        "url" => IsUrl(value),
        "hex-color" => value is CssTokenValue { Token: { Type: CssTokenType.Hash, Value: var hex } } && ColorParser.TryParseHex(hex, out _),
        "color" => IsColor(value),
        "transform-function" => IsTransformFunction(value),
        "basic-shape" => IsBasicShape(value),
        _ => IsNumeric(type, value),
    };

    // CSS Values 4 §4.2: never a CSS-wide keyword or default.
    private static bool IsCustomIdent(string ident)
        => !IsCssWideKeyword(ident) && !ident.Equals("default", StringComparison.OrdinalIgnoreCase);

    private static bool MatchesKeyword(CssComponentValue value, string keyword)
    {
        if (value is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } })
        {
            return ident.Equals(keyword, StringComparison.OrdinalIgnoreCase);
        }

        return value is CssTokenValue { Token: { Type: CssTokenType.Number, Number: var number } }
            && double.TryParse(keyword, NumberStyles.Float, CultureInfo.InvariantCulture, out var literal)
            && number == literal;
    }

    private static bool MatchesLiteral(CssComponentValue value, char literal) => value switch
    {
        CssTokenValue { Token.Type: CssTokenType.Comma } => literal == ',',
        CssTokenValue { Token.Type: CssTokenType.Colon } => literal == ':',
        CssTokenValue { Token.Type: CssTokenType.Semicolon } => literal == ';',
        CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: var delimiter } } => delimiter == literal,
        _ => false,
    };

    private static CssTokenType BlockToken(char open) => open switch
    {
        '[' => CssTokenType.LeftSquare,
        '(' => CssTokenType.LeftParen,
        _ => CssTokenType.LeftBrace,
    };

    private static bool IsUrl(CssComponentValue value) => value switch
    {
        CssTokenValue { Token.Type: CssTokenType.Url } => true,
        CssFunction { Name: var name } function when name.Equals("url", StringComparison.OrdinalIgnoreCase)
            || name.Equals("src", StringComparison.OrdinalIgnoreCase)
            => WithoutWhitespace(function.Values) is [CssTokenValue { Token.Type: CssTokenType.String }, ..],
        _ => false,
    };

    internal static bool IsColor(CssComponentValue value)
    {
        switch (value)
        {
            case CssTokenValue { Token: { Type: CssTokenType.Hash, Value: var hex } }:
                return ColorParser.TryParseHex(hex, out _);
            case CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } }:
                return NamedColors.TryGet(ident, out _) || ColorKeywords.Contains(ident);
            case CssFunction { Name: var name } function when name.Equals("light-dark", StringComparison.OrdinalIgnoreCase):
                return WithoutWhitespace(function.Values) is [var light, CssTokenValue { Token.Type: CssTokenType.Comma }, var dark]
                    && IsColor(light) && IsColor(dark);
            case CssFunction function:
                return ParsesAs(function, static parsed => TreeCounting.Bind(parsed, null) is CssColor or CssColorExpression);
            default:
                return false;
        }
    }

    // CSS Color 4 §6.1 currentcolor and transparent, and §6.2 system colors.
    private static readonly FrozenSet<string> ColorKeywords = new[]
    {
        "currentcolor", "transparent",
        "accentcolor", "accentcolortext", "activetext", "buttonborder", "buttonface", "buttontext", "canvas", "canvastext",
        "field", "fieldtext", "graytext", "highlight", "highlighttext", "linktext", "mark", "marktext",
        "selecteditem", "selecteditemtext", "visitedtext",
        "activeborder", "activecaption", "appworkspace", "background", "buttonhighlight", "buttonshadow", "captiontext",
        "inactiveborder", "inactivecaption", "inactivecaptiontext", "infobackground", "infotext", "menu", "menutext",
        "scrollbar", "threeddarkshadow", "threedface", "threedhighlight", "threedlightshadow", "threedshadow", "window",
        "windowframe", "windowtext",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static bool IsTransformFunction(CssComponentValue value)
        => value is CssFunction function
            && ParsesAs(function, static parsed => TreeCounting.Bind(parsed, null) is CssFunctionValue fn && TransformParser.TryParseFunction(fn, out _));

    private static bool IsBasicShape(CssComponentValue value)
        => value is CssFunction function
            && ParsesAs(function, static parsed => CssBasicShapeParser.TryParseClipPath([parsed]) is { IsNone: false });

    // The value parsers throw on malformed math; that is a mismatch here.
    private static bool ParsesAs(CssFunction function, Func<CssValue, bool> accept)
    {
        try
        {
            return accept(CssValueParser.Parse([function]));
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsNumeric(TypeNode type, CssComponentValue value) => value switch
    {
        CssTokenValue { Token: var token } => IsNumericToken(type, token),
        CssFunction query when AnchorQueries.IsQuery(query.Name) => type.Name is "length" or "length-percentage"
            && ParsesAs(query, static value => value is CssAnchor or CssAnchorSize),
        CssFunction function when IsMathFunction(function.Name) => AcceptsCalcType(type.Name, CalcType(function, type.Name)),
        _ => false,
    };

    private static bool IsNumericToken(TypeNode type, CssToken token)
    {
        var name = type.Name;
        var typed = token.Type switch
        {
            CssTokenType.Number => name switch
            {
                "number" => true,
                "integer" => token.IsInteger,
                // CSS Values 4 §6.2: a zero length may omit its unit.
                "length" or "length-percentage" or "zero" => token.Number == 0,
                _ => false,
            },
            CssTokenType.Percentage => name is "percentage" or "length-percentage" or "angle-percentage"
                or "time-percentage" or "frequency-percentage",
            CssTokenType.Dimension => DimensionType(token.Unit) is { } unitType && name switch
            {
                "length" or "length-percentage" => unitType == NumericType.Length,
                "angle" or "angle-percentage" => unitType == NumericType.Angle,
                "time" or "time-percentage" => unitType == NumericType.Time,
                "frequency" or "frequency-percentage" => unitType == NumericType.Frequency,
                "resolution" => unitType == NumericType.Resolution,
                "flex" => unitType == NumericType.Flex,
                "dimension" => true,
                _ => false,
            },
            _ => false,
        };

        return typed && token.Number >= type.Min && token.Number <= type.Max;
    }

    private static NumericType? DimensionType(string unit)
    {
        if (CssLengthUnitExtensions.TryParse(unit, out _))
        {
            return NumericType.Length;
        }

        return unit.ToLowerInvariant() switch
        {
            "deg" or "grad" or "rad" or "turn" => NumericType.Angle,
            "s" or "ms" => NumericType.Time,
            "hz" or "khz" => NumericType.Frequency,
            "dpi" or "dpcm" or "dppx" or "x" => NumericType.Resolution,
            "fr" => NumericType.Flex,
            _ => null,
        };
    }

    private static bool IsMathFunction(string name)
        => CssValueParser.IsMathFunction(name.ToLowerInvariant());

    private static NumericType CalcType(CssFunction function, string slot)
    {
        try
        {
            return CalcEvaluator.FunctionType(function, slot == "length-percentage");
        }
        catch (FormatException)
        {
            return NumericType.Unknown;
        }
    }

    // CSS Values 4 §10.9: a math function's type must match the slot's type.
    private static bool AcceptsCalcType(string slot, NumericType type) => slot switch
    {
        "number" or "integer" => type == NumericType.Number,
        "length" => type == NumericType.Length,
        "percentage" => type == NumericType.Percentage,
        "length-percentage" => type is NumericType.Length or NumericType.Percentage or NumericType.LengthPercentage,
        "angle" => type == NumericType.Angle,
        "angle-percentage" => type is NumericType.Angle or NumericType.Percentage,
        "time" => type == NumericType.Time,
        "time-percentage" => type is NumericType.Time or NumericType.Percentage,
        "frequency" => type == NumericType.Frequency,
        "resolution" => type == NumericType.Resolution,
        "flex" => type == NumericType.Flex,
        "dimension" => type is not (NumericType.Number or NumericType.Unknown),
        _ => false,
    };
}
