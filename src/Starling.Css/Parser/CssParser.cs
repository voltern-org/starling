using System.Diagnostics;
using Starling.Common.Diagnostics;
using Starling.Css.Tokenizer;

namespace Starling.Css.Parser;

public sealed class CssParser
{
    private readonly IReadOnlyList<CssToken> _tokens;
    private readonly string _source;
    // The consumers of the parsed tree recurse into it. Past this depth a
    // block or function stays a run of tokens, and a rule has no contents.
    internal const int MaxNestingDepth = 128;

    private int _position;
    private int _declarationCount;
    private int _blockDepth;
    private int _ruleDepth;

    public CssParser(string source)
        : this(source, CssTokenizer.TokenizeWithOffsets(source))
    {
    }

    public CssParser(string source, IReadOnlyList<CssToken> tokens)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(tokens);
        _source = source;
        _tokens = tokens;
    }

    public static StyleSheet ParseStyleSheet(string source, StyleOrigin origin = StyleOrigin.Author)
        => new CssParser(source).ParseStyleSheet(origin);

    public StyleSheet ParseStyleSheet(StyleOrigin origin = StyleOrigin.Author)
    {
        using var _ = StarlingTelemetry.Span("css", "parse");
        try
        {
            Activity.Current?.SetTag("css.source_bytes", _source.Length);
            var rules = ConsumeRuleList(topLevel: true);
            Activity.Current?.SetTag("css.rules", rules.Count);
            Activity.Current?.SetTag("css.declarations", _declarationCount);
            StarlingTelemetry.Counter("css.parses", 1);
            return new(_source, rules, origin);
        }
        catch (Exception ex)
        {
            Activity.Current?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    // CSS Style Attributes §3. The input has no enclosing block, so a
    // stray closing brace cannot terminate the list.
    public IReadOnlyList<CssDeclaration> ParseDeclarationList()
    {
        var declarations = new List<CssDeclaration>();
        while (!IsEnd)
        {
            SkipWhitespaceAndSemicolons();
            if (IsEnd)
            {
                break;
            }

            if (Current.Type != CssTokenType.Ident || PeekNonWhitespace(1).Type != CssTokenType.Colon)
            {
                SkipInvalidStyleItem();
                continue;
            }

            var declaration = ConsumeDeclaration(standalone: true);
            if (!HasInvalidToken(declaration.Value))
            {
                declarations.Add(declaration);
            }
        }

        return declarations;
    }

    internal static bool HasInvalidToken(IReadOnlyList<CssComponentValue> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is CssTokenValue { Token.Type: CssTokenType.RightBrace or CssTokenType.RightSquare
                or CssTokenType.RightParen or CssTokenType.BadString or CssTokenType.BadUrl })
            {
                return true;
            }
        }

        return false;
    }

    private void SkipInvalidStyleItem(bool inDescriptorList = false)
    {
        var stopAtBlock = inDescriptorList || Current.Type == CssTokenType.AtKeyword;
#if STARLING_BLOOD_ENGINE
        // Recovery alone needs the token kinds. Limit lookahead so an
        // invalid prefix cannot make each error scan the rest of the sheet.
        Span<byte> kinds = stackalloc byte[Math.Min(256, _tokens.Count - _position)];
        for (var i = 0; i < kinds.Length; i++)
        {
            kinds[i] = _tokens[_position + i].Type switch
            {
                CssTokenType.Semicolon => 1,
                CssTokenType.LeftBrace => 2,
                CssTokenType.RightBrace => 3,
                CssTokenType.LeftSquare => 4,
                CssTokenType.RightSquare => 5,
                CssTokenType.LeftParen or CssTokenType.Function => 6,
                CssTokenType.RightParen => 7,
                CssTokenType.Eof => 8,
                _ => 0,
            };
        }

        var skip = Starling.Codecs.BloodNative.CssDeclarationRecovery(kinds, inDescriptorList ? 3 : stopAtBlock ? 2 : 1);
        if (skip > 0 && skip <= kinds.Length)
        {
            _position += skip;
            return;
        }
#endif
        while (!IsEnd && !(inDescriptorList && Current.Type == CssTokenType.RightBrace) && !ConsumeIf(CssTokenType.Semicolon))
        {
            var block = stopAtBlock && Current.Type == CssTokenType.LeftBrace;
            ConsumeComponentValue();
            if (block)
            {
                break;
            }
        }
    }

    /// <summary>CSS Syntax 3 §5.3.10 "parse a list of component values". Whitespace
    /// tokens are kept. A stray closing token stays a token of its own.</summary>
    public IReadOnlyList<CssComponentValue> ParseComponentValueList()
        => ConsumeComponentValuesUntil(preserveWhitespace: true, CssTokenType.Eof);

    private (IReadOnlyList<CssDeclaration> Declarations, IReadOnlyList<CssRule> NestedRules) ParseDeclarationsAndNested(bool allowNesting)
    {
        var declarations = new List<CssDeclaration>();
        var nestedRules = new List<CssRule>();

        // CSS Syntax 3 §5.5.4: declarations that follow a nested rule form a
        // nested declarations rule in place, so they keep their source order.
        List<CssDeclaration>? trailing = null;
        while (!IsEnd && Current.Type != CssTokenType.RightBrace)
        {
            SkipWhitespaceAndSemicolons();
            if (Current.Type == CssTokenType.Eof || Current.Type == CssTokenType.RightBrace)
            {
                break;
            }

            if (allowNesting && Current.Type == CssTokenType.AtKeyword)
            {
                // Nested at-rule inside a style rule.
                FlushTrailing();
                nestedRules.Add(ConsumeAtRule(RuleContext.StyleRuleBlock));
                trailing = [];
                continue;
            }

            if (Current.Type == CssTokenType.Ident && PeekNonWhitespace(1).Type == CssTokenType.Colon &&
                (Current.Value.StartsWith("--", StringComparison.Ordinal) || !LooksLikeNestedRuleStart()))
            {
                (trailing ?? declarations).Add(ConsumeDeclaration());
                continue;
            }

            if (allowNesting && LooksLikeNestedRuleStart())
            {
                if (ConsumeQualifiedRule(insideBlock: true) is { } nestedRule)
                {
                    FlushTrailing();
                    nestedRules.Add(nestedRule);
                    trailing = [];
                }

                continue;
            }

            if (allowNesting)
            {
                ConsumeUntil(CssTokenType.Semicolon, CssTokenType.RightBrace);
            }
            else
            {
                SkipInvalidStyleItem(inDescriptorList: true);
            }
        }

        FlushTrailing();
        return (declarations, nestedRules);

        void FlushTrailing()
        {
            if (trailing is { Count: > 0 })
            {
                nestedRules.Add(NestedDeclarationsRule(trailing));
                trailing = [];
            }
        }
    }

    // A nested style rule's prelude can be a `&`-prefixed selector, a combinator, an ident type selector,
    // a class/id/`*`/`[`/`:` start, or arbitrary tokens followed by `{`. The simplest test that catches
    // all of these and excludes declarations is: scan forward to the next `{` or `;` at depth 0; if `{` wins,
    // it's a rule.
    private bool LooksLikeNestedRuleStart()
    {
        var depth = 0;
        for (var i = _position; i < _tokens.Count; i++)
        {
            var t = _tokens[i].Type;
            if (t is CssTokenType.LeftParen or CssTokenType.Function or CssTokenType.LeftSquare)
            {
                depth++;
            }
            else if (t == CssTokenType.RightParen || t == CssTokenType.RightSquare)
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0)
            {
                if (t == CssTokenType.LeftBrace)
                {
                    return true;
                }

                if (t == CssTokenType.Semicolon || t == CssTokenType.RightBrace || t == CssTokenType.Eof)
                {
                    return false;
                }
            }
        }
        return false;
    }

    private List<CssRule> ConsumeRuleList(bool topLevel)
    {
        var rules = new List<CssRule>();
        while (!IsEnd)
        {
            SkipWhitespaceAndSemicolons();
            if (Current.Type == CssTokenType.Eof || (!topLevel && Current.Type == CssTokenType.RightBrace))
            {
                break;
            }

            if (topLevel && Current.Type is CssTokenType.Cdo or CssTokenType.Cdc)
            {
                _position++;
                continue;
            }

            if (Current.Type == CssTokenType.AtKeyword)
            {
                var atRule = ConsumeAtRule(topLevel ? RuleContext.Stylesheet : RuleContext.AtRuleBlock);
                // CSS Syntax 3 §8.1: @charset is not a real at-rule. The decode
                // layer may honor a leading @charset, but it never appears in the
                // CSSOM rule list — drop it here so cssRules excludes it.
                if (!atRule.Name.Equals("charset", StringComparison.OrdinalIgnoreCase))
                {
                    rules.Add(atRule);
                }

                continue;
            }

            if (ConsumeQualifiedRule(insideBlock: !topLevel) is { } rule)
            {
                rules.Add(rule);
            }
        }

        return rules;
    }

    private AtRule ConsumeAtRule(RuleContext context)
    {
        var name = Current.Value;
        _position++;
        // CSS Syntax 3 §5.5.2: inside a block, an unmatched `}` ends the at-rule and is
        // left for the enclosing block, so the rules after that block still parse.
        // CSS Cascade 5 §6.4.2 disallows whitespace around a layer name's periods.
        var keepWhitespace = name.Equals("layer", StringComparison.OrdinalIgnoreCase);
        var prelude = context == RuleContext.Stylesheet
            ? ConsumeComponentValuesUntil(keepWhitespace, CssTokenType.Semicolon, CssTokenType.LeftBrace)
            : ConsumeComponentValuesUntil(keepWhitespace, CssTokenType.Semicolon, CssTokenType.LeftBrace, CssTokenType.RightBrace);
        if (Current.Type == CssTokenType.Semicolon)
        {
            _position++;
            return new AtRule(name, prelude, [], []) { HasBlock = false };
        }

        if (Current.Type != CssTokenType.LeftBrace)
        {
            return new AtRule(name, prelude, [], []) { HasBlock = false };
        }

        _position++;
        if (_ruleDepth == MaxNestingDepth)
        {
            SkipBlockContents();
            ConsumeIf(CssTokenType.RightBrace);
            return new AtRule(name, prelude, [], []) { HasBlock = true };
        }

        _ruleDepth++;
        var rule = ConsumeAtRuleBlock(name, prelude, context);
        _ruleDepth--;
        return rule;
    }

    // The at-rule whose `{` was consumed, through its `}`.
    private AtRule ConsumeAtRuleBlock(string name, List<CssComponentValue> prelude, RuleContext context)
    {
        // @font-face (CSS Fonts 3 §4), @counter-style (CSS Counter Styles 3
        // §3) and @property (CSS Properties & Values API 1 §2) all hold a
        // declaration list (their "descriptors") rather than nested rules.
        // Parse the body as declarations so the strongly-typed parsers
        // downstream see the descriptors.
        if (name.Equals("font-face", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("font-palette-values", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("counter-style", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("position-try", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("property", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("view-transition", StringComparison.OrdinalIgnoreCase))
        {
            var declarations = ParseDeclarationsAndNested(allowNesting: false).Declarations;
            ConsumeIf(CssTokenType.RightBrace);
            return new AtRule(name, prelude, [], declarations) { HasBlock = true };
        }

        // Both at-rules accept descriptors and child blocks of descriptors.
        if (context != RuleContext.StyleRuleBlock && (name.Equals("page", StringComparison.OrdinalIgnoreCase)
            || name.Equals("font-feature-values", StringComparison.OrdinalIgnoreCase)))
        {
            var (descriptors, children) = ParseDescriptorBody();
            ConsumeIf(CssTokenType.RightBrace);
            return new AtRule(name, prelude, children, descriptors) { HasBlock = true };
        }

        // CSS Nesting 1: when an at-rule (media/supports/layer) appears inside a style rule,
        // its body is a mix of declarations and nested rules, the same as the parent style rule.
        // We wrap bare declarations in a synthetic StyleRule with `&` as prelude so the
        // cascade walker treats them as applying to the parent selector.
        // CSS Cascade 6 §2.5: declarations directly in @scope apply as if in
        // a `:where(:scope)` rule, which `&` stands for there.
        if ((context == RuleContext.StyleRuleBlock && IsConditionalAtRule(name))
            || name.Equals("scope", StringComparison.OrdinalIgnoreCase)
            || name.Equals("function", StringComparison.OrdinalIgnoreCase))
        {
            var (decls, nested) = ParseDeclarationsAndNested(allowNesting: true);
            var combined = new List<CssRule>();
            if (decls.Count > 0)
            {
                combined.Add(NestedDeclarationsRule(decls));
            }

            combined.AddRange(nested);
            ConsumeIf(CssTokenType.RightBrace);
            return new AtRule(name, prelude, combined, []) { HasBlock = true };
        }

        var rules = ConsumeRuleList(topLevel: false);
        ConsumeIf(CssTokenType.RightBrace);
        return new AtRule(name, prelude, rules, []) { HasBlock = true };
    }

    private (IReadOnlyList<CssDeclaration> Descriptors, IReadOnlyList<CssRule> Children) ParseDescriptorBody()
    {
        var descriptors = new List<CssDeclaration>();
        var children = new List<CssRule>();
        while (!IsEnd && Current.Type != CssTokenType.RightBrace)
        {
            SkipWhitespaceAndSemicolons();
            if (Current.Type is CssTokenType.Eof or CssTokenType.RightBrace)
            {
                break;
            }

            if (Current.Type == CssTokenType.AtKeyword)
            {
                var name = Current.Value;
                _position++;
                var prelude = ConsumeComponentValuesUntil(preserveWhitespace: false, CssTokenType.Semicolon, CssTokenType.LeftBrace, CssTokenType.RightBrace);
                if (Current.Type != CssTokenType.LeftBrace)
                {
                    ConsumeIf(CssTokenType.Semicolon);
                    children.Add(new AtRule(name, prelude, [], []) { HasBlock = false });
                    continue;
                }

                _position++;
                var declarations = ParseDeclarationsAndNested(allowNesting: false).Declarations;
                ConsumeIf(CssTokenType.RightBrace);
                children.Add(new AtRule(name, prelude, [], declarations) { HasBlock = true });
                continue;
            }

            if (Current.Type == CssTokenType.Ident && PeekNonWhitespace(1).Type == CssTokenType.Colon)
            {
                descriptors.Add(ConsumeDeclaration());
                continue;
            }

            SkipInvalidStyleItem(inDescriptorList: true);
        }

        return (descriptors, children);
    }

    private static bool IsConditionalAtRule(string name)
        => name.Equals("media", StringComparison.OrdinalIgnoreCase)
        || name.Equals("supports", StringComparison.OrdinalIgnoreCase)
        || name.Equals("container", StringComparison.OrdinalIgnoreCase)
        || name.Equals("layer", StringComparison.OrdinalIgnoreCase);

    private static StyleRule NestedDeclarationsRule(IReadOnlyList<CssDeclaration> declarations)
    {
        var prelude = new List<CssComponentValue>
        {
            new CssTokenValue(new CssToken(CssTokenType.Delim, Delimiter: '&')),
        };
        return new StyleRule(prelude, declarations, null) { IsNestedDeclarations = true };
    }

    /// <summary>Returns null when a rule inside a block has no <c>{}</c> body, which
    /// CSS Syntax 3 §5.5.3 drops. The <c>}</c> that ended it stays unconsumed.</summary>
    private StyleRule? ConsumeQualifiedRule(bool insideBlock)
    {
        // CSS Syntax 3 §5.5.3: inside a block, an unmatched `}` ends the prelude, so declarations
        // in an unknown at-rule's block cannot swallow the block's `}` and the rules after it.
        var prelude = insideBlock
            ? ConsumeComponentValuesUntil(preserveWhitespace: true, CssTokenType.LeftBrace, CssTokenType.RightBrace, CssTokenType.Eof)
            : ConsumeComponentValuesUntil(preserveWhitespace: true, CssTokenType.LeftBrace, CssTokenType.Eof);
        if (Current.Type != CssTokenType.LeftBrace)
        {
            return insideBlock ? null : new StyleRule(prelude, [], null) { IsNestedDeclarations = false };
        }

        _position++;
        if (_ruleDepth == MaxNestingDepth)
        {
            SkipBlockContents();
            ConsumeIf(CssTokenType.RightBrace);
            return new StyleRule(prelude, [], null) { IsNestedDeclarations = false };
        }

        _ruleDepth++;
        var (declarations, nested) = ParseDeclarationsAndNested(allowNesting: true);
        _ruleDepth--;
        ConsumeIf(CssTokenType.RightBrace);
        return new StyleRule(prelude, declarations, nested.Count == 0 ? null : nested) { IsNestedDeclarations = false };
    }

    // Moves to the `}` that ends the block whose `{` was consumed, or to the end of the input.
    private void SkipBlockContents()
    {
        var open = 0;
        while (!IsEnd)
        {
            if (Current.Type is CssTokenType.LeftBrace or CssTokenType.LeftParen or CssTokenType.LeftSquare or CssTokenType.Function)
            {
                open++;
            }
            else if (Current.Type is CssTokenType.RightBrace or CssTokenType.RightParen or CssTokenType.RightSquare)
            {
                if (open == 0 && Current.Type == CssTokenType.RightBrace)
                {
                    return;
                }

                open = Math.Max(0, open - 1);
            }

            _position++;
        }
    }

    private CssDeclaration ConsumeDeclaration(bool standalone = false)
    {
        var name = Current.Value;
        _position++;
        SkipWhitespace();
        ConsumeIf(CssTokenType.Colon);
        // CSS Variables 1 §2, §4.1: a custom property's value is a token
        // stream that keeps its interior white space and serializes as the
        // author wrote it. The @property initial-value descriptor is such a
        // value too. Other declarations drop top-level white space.
        var keepsSource = name.StartsWith("--", StringComparison.Ordinal)
            || name.Equals("initial-value", StringComparison.OrdinalIgnoreCase)
            || name.Equals("result", StringComparison.OrdinalIgnoreCase);
        var valueStart = _position;
        var values = ConsumeComponentValuesUntil(
            preserveWhitespace: keepsSource,
            CssTokenType.Semicolon,
            standalone ? CssTokenType.Eof : CssTokenType.RightBrace);
        var valueEnd = _position;
        if (keepsSource)
        {
            TrimEdgeWhitespace(values);
        }

        var important = RemoveTrailingImportant(values);
        IReadOnlyList<CssComponentValue> value = values;
        if (keepsSource)
        {
            TrimEdgeWhitespace(values);
            if (SourceText(valueStart, important ? ImportantStart(valueEnd) : valueEnd) is { } text)
            {
                value = new SourcedComponentValues(values, text);
            }
        }

        ConsumeIf(CssTokenType.Semicolon);
        _declarationCount++;
        return new CssDeclaration(name, value, important);
    }

    // The source between two token indexes, white space trimmed, or null when
    // the tokens carry no offsets.
    private string? SourceText(int startIndex, int endIndex)
    {
        if (_tokens is not CssTokenList list)
        {
            return null;
        }

        return list.Source[list.Start(startIndex)..list.Start(endIndex)].Trim(CssWhitespace);
    }

    private static readonly char[] CssWhitespace = ['\t', '\n', '\f', '\r', ' '];

    // The index of the `!` of a trailing `!important` that ends before endIndex.
    private int ImportantStart(int endIndex)
    {
        var index = endIndex - 1;
        while (_tokens[index].Type != CssTokenType.Delim || _tokens[index].Delimiter != '!')
        {
            index--;
        }

        return index;
    }

    private void SkipWhitespace()
    {
        while (Current.Type == CssTokenType.Whitespace)
        {
            _position++;
        }
    }

    private List<CssComponentValue> ConsumeComponentValuesUntil(
        bool preserveWhitespace,
        params CssTokenType[] terminators)
        => ConsumeComponentValuesUntil([], preserveWhitespace, terminators);

    private List<CssComponentValue> ConsumeComponentValuesUntil(
        List<CssComponentValue> values,
        bool preserveWhitespace,
        params CssTokenType[] terminators)
    {
        // The brackets that are open in a run of tokens at the depth limit.
        // A terminator inside them does not end the list.
        var openInRun = 0;
        while (!IsEnd && (openInRun > 0 || !terminators.Contains(Current.Type)))
        {
            if (!preserveWhitespace && Current.Type == CssTokenType.Whitespace)
            {
                _position++;
                continue;
            }

            if (Current.Type == CssTokenType.Comma && values is SelectorArguments arguments && _tokens is CssTokenList tokens)
            {
                arguments.AddComma(tokens.Start(_position));
            }

            if (_blockDepth < MaxNestingDepth)
            {
                values.Add(ConsumeComponentValue());
                continue;
            }

            if (Current.Type is CssTokenType.LeftBrace or CssTokenType.LeftParen or CssTokenType.LeftSquare or CssTokenType.Function)
            {
                openInRun++;
            }
            else if (openInRun > 0 && Current.Type is CssTokenType.RightBrace or CssTokenType.RightParen or CssTokenType.RightSquare)
            {
                openInRun--;
            }

            values.Add(new CssTokenValue(Consume()));
        }

        return values;
    }

    private CssComponentValue ConsumeComponentValue()
    {
        if (Current.Type is CssTokenType.LeftBrace or CssTokenType.LeftParen or CssTokenType.LeftSquare)
        {
            return ConsumeSimpleBlock();
        }

        if (Current.Type == CssTokenType.Function)
        {
            return ConsumeFunction();
        }

        return new CssTokenValue(Consume());
    }

    private CssSimpleBlock ConsumeSimpleBlock()
    {
        var start = Consume().Type;
        var end = MatchingEnd(start);
        _blockDepth++;
        var values = ConsumeComponentValuesUntil(
            preserveWhitespace: true,
            end,
            CssTokenType.Eof);
        _blockDepth--;
        ConsumeIf(end);
        return new CssSimpleBlock(start, values);
    }

    private CssFunction ConsumeFunction()
    {
        var name = Consume().Value;
        var tokens = _tokens as CssTokenList;
        SelectorArguments? arguments = null;
        if (tokens is not null && (name.Equals("is", StringComparison.OrdinalIgnoreCase)
            || name.Equals("where", StringComparison.OrdinalIgnoreCase)
            || name.Equals("matches", StringComparison.OrdinalIgnoreCase)))
        {
            // The token after the opening parenthesis can skip comments.
            var start = tokens.Source.IndexOf('(', tokens.Start(_position - 1)) + 1;
            arguments = new SelectorArguments(tokens.Source, start);
        }

        _blockDepth++;
        var values = ConsumeComponentValuesUntil(
            arguments ?? new List<CssComponentValue>(),
            preserveWhitespace: true,
            CssTokenType.RightParen,
            CssTokenType.Eof);
        _blockDepth--;
        if (arguments is not null)
        {
            arguments.End = tokens!.Start(_position);
        }
        ConsumeIf(CssTokenType.RightParen);
        return new CssFunction(name, values);
    }

    // Only forgiving selector lists need their original spelling. Store
    // offsets of top-level commas and copy text only for an invalid item.
    internal sealed class SelectorArguments(string source, int start) : List<CssComponentValue>
    {
        private List<int>? _commas;
        public int End { private get; set; }

        public void AddComma(int offset) => (_commas ??= []).Add(offset);

        public string ItemText(int index)
        {
            var first = index == 0 ? start : _commas![index - 1] + 1;
            var last = _commas is not null && index < _commas.Count ? _commas[index] : End;
            return source.AsSpan(first, last - first).Trim(CssWhitespace).ToString();
        }
    }

    private void SkipWhitespaceAndSemicolons()
    {
        while (Current.Type is CssTokenType.Whitespace or CssTokenType.Semicolon)
        {
            _position++;
        }
    }

    private void ConsumeUntil(params CssTokenType[] terminators)
    {
        while (!IsEnd && !terminators.Contains(Current.Type))
        {
            _position++;
        }

        ConsumeIf(CssTokenType.Semicolon);
    }

    private bool ConsumeIf(CssTokenType type)
    {
        if (Current.Type != type)
        {
            return false;
        }

        _position++;
        return true;
    }

    private CssToken Consume() => _tokens[_position++];

    private CssToken PeekNonWhitespace(int offset)
    {
        var index = _position + offset;
        while (index < _tokens.Count && _tokens[index].Type == CssTokenType.Whitespace)
        {
            index++;
        }

        return index < _tokens.Count ? _tokens[index] : new CssToken(CssTokenType.Eof);
    }

    private CssToken Current
        => _position < _tokens.Count ? _tokens[_position] : new CssToken(CssTokenType.Eof);

    private bool IsEnd => Current.Type == CssTokenType.Eof;

    private static CssTokenType MatchingEnd(CssTokenType start) => start switch
    {
        CssTokenType.LeftBrace => CssTokenType.RightBrace,
        CssTokenType.LeftParen => CssTokenType.RightParen,
        CssTokenType.LeftSquare => CssTokenType.RightSquare,
        _ => CssTokenType.Eof,
    };

    internal static bool RemoveTrailingImportant(List<CssComponentValue> values)
    {
        if (values.Count < 2 ||
            values[^2] is not CssTokenValue { Token.Type: CssTokenType.Delim, Token.Delimiter: '!' } ||
            values[^1] is not CssTokenValue { Token.Type: CssTokenType.Ident } ident ||
            !ident.Token.Value.Equals("important", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        values.RemoveRange(values.Count - 2, 2);
        return true;
    }

    /// <summary>CSS Variables L1 §2: trim leading and trailing whitespace tokens
    /// from a preserved custom-property token stream (interior whitespace stays).</summary>
    internal static void TrimEdgeWhitespace(List<CssComponentValue> values)
    {
        while (values.Count > 0 && values[^1] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            values.RemoveAt(values.Count - 1);
        }

        while (values.Count > 0 && values[0] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            values.RemoveAt(0);
        }
    }

    private enum RuleContext
    {
        Stylesheet,
        AtRuleBlock,
        StyleRuleBlock,
    }
}
