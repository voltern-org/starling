using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Media;

// MQ5 §2/§4: parse a `<media-query-list>` from a stream of CSS component values.
public sealed class MediaQueryParser
{
    private enum FeatureKind { Unknown, Media, Size, Style, Scroll }

    private readonly IReadOnlyList<CssComponentValue> _values;
    private int _position;
    private FeatureKind _kind = FeatureKind.Media;

    public MediaQueryParser(IReadOnlyList<CssComponentValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = values;
    }

    public static MediaQueryList ParseList(IReadOnlyList<CssComponentValue> values)
        => new MediaQueryParser(values).ParseList();

    internal bool TryReadContainerCondition(out string? name, out MediaCondition? condition)
    {
        _kind = FeatureKind.Size;
        name = null;
        condition = null;
        SkipWs();
        if (Current is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } } && !PeekIdentEquals("not"))
        {
            if (PeekIdentEquals("none") || PeekIdentEquals("and") || PeekIdentEquals("or") || PeekIdentEquals("default")
                || PeekIdentEquals("inherit") || PeekIdentEquals("initial") || PeekIdentEquals("unset")
                || PeekIdentEquals("revert") || PeekIdentEquals("revert-layer"))
            {
                return false;
            }

            name = ident;
            _position++;
            SkipWs();
            if (IsEnd || Current is CssTokenValue { Token.Type: CssTokenType.Comma })
            {
                return true;
            }
        }

        var negate = PeekIdentEquals("not");
        if (negate)
        {
            _position++;
            SkipWs();
        }

        if (Current is not (CssSimpleBlock { StartToken: CssTokenType.LeftParen } or CssFunction))
        {
            return false;
        }

        condition = negate ? new MediaConditionNot(ParseConditionInParens()) : ParseConditionAll();
        SkipWs();
        return IsEnd || Current is CssTokenValue { Token.Type: CssTokenType.Comma };
    }

    public MediaQueryList ParseList()
    {
        var queries = new List<MediaQuery>();
        SkipWs();
        if (IsEnd)
        {
            return MediaQueryList.All;
        }

        while (!IsEnd)
        {
            var query = ParseQuery();
            queries.Add(query);
            SkipWs();
            if (!ConsumeComma())
            {
                break;
            }

            SkipWs();
        }

        return queries.Count == 0 ? MediaQueryList.All : new MediaQueryList(queries);
    }

    private MediaQuery ParseQuery()
    {
        SkipWs();
        // Starts with `(` → condition-only (no media type).
        if (Current is CssSimpleBlock || Current is CssFunction)
        {
            var cond = ParseConditionAll();
            return new MediaQuery(MediaQueryModifier.None, null, cond);
        }

        var modifier = MediaQueryModifier.None;
        if (PeekIdentEquals("not"))
        {
            _position++;
            SkipWs();
            // `not` followed by `(` is condition-form
            if (Current is CssSimpleBlock or CssFunction)
            {
                var inner = ParseConditionInParens();
                // collect optional `and (...)` following.
                var parts = new List<MediaCondition> { inner };
                while (true)
                {
                    SkipWs();
                    if (!PeekIdentEquals("and"))
                    {
                        break;
                    }

                    _position++;
                    SkipWs();
                    parts.Add(ParseConditionInParens());
                }
                var aggregate = parts.Count == 1 ? parts[0] : new MediaConditionAnd(parts);
                return new MediaQuery(MediaQueryModifier.None, null, new MediaConditionNot(aggregate));
            }
            modifier = MediaQueryModifier.Not;
        }
        else if (PeekIdentEquals("only"))
        {
            _position++;
            SkipWs();
            modifier = MediaQueryModifier.Only;
        }

        string? mediaType = null;
        if (Current is CssTokenValue { Token.Type: CssTokenType.Ident } typeTok)
        {
            mediaType = typeTok.Token.Value.ToLowerInvariant();
            _position++;
        }

        MediaCondition? condition = null;
        SkipWs();
        if (PeekIdentEquals("and"))
        {
            _position++;
            SkipWs();
            var parts = new List<MediaCondition> { ParseConditionInParens() };
            while (true)
            {
                SkipWs();
                if (!PeekIdentEquals("and"))
                {
                    break;
                }

                _position++;
                SkipWs();
                parts.Add(ParseConditionInParens());
            }
            condition = parts.Count == 1 ? parts[0] : new MediaConditionAnd(parts);
        }

        return new MediaQuery(modifier, mediaType, condition);
    }

    // <media-condition> = <media-not> | <media-in-parens> [ <media-and>* | <media-or>* ]
    private MediaCondition ParseConditionAll()
    {
        SkipWs();
        if (PeekIdentEquals("not"))
        {
            _position++;
            SkipWs();
            return new MediaConditionNot(ParseConditionInParens());
        }

        var first = ParseConditionInParens();
        SkipWs();
        if (PeekIdentEquals("and"))
        {
            var parts = new List<MediaCondition> { first };
            while (PeekIdentEquals("and"))
            {
                _position++;
                SkipWs();
                parts.Add(ParseConditionInParens());
                SkipWs();
            }
            return new MediaConditionAnd(parts);
        }
        if (PeekIdentEquals("or"))
        {
            var parts = new List<MediaCondition> { first };
            while (PeekIdentEquals("or"))
            {
                _position++;
                SkipWs();
                parts.Add(ParseConditionInParens());
                SkipWs();
            }
            return new MediaConditionOr(parts);
        }
        return first;
    }

    private MediaCondition ParseConditionInParens()
    {
        SkipWs();
        if (Current is CssSimpleBlock { StartToken: CssTokenType.LeftParen } block)
        {
            _position++;
            // It can be either a nested condition or a feature.
            // If the inner content starts with `not`/`(` → nested condition.
            // Else → feature.
            return ParseInsideParens(block.Values, _kind);
        }

        if (Current is CssFunction fn)
        {
            _position++;
            if (_kind == FeatureKind.Size && fn.Name.Equals("scroll-state", StringComparison.OrdinalIgnoreCase))
            {
                return ParseInsideParens(fn.Values, FeatureKind.Scroll);
            }

            return _kind == FeatureKind.Size && fn.Name.Equals("style", StringComparison.OrdinalIgnoreCase)
                ? ParseInsideParens(fn.Values, FeatureKind.Style)
                : new MediaConditionFeature(new MediaFeatureBoolean("__unknown__"));
        }

        // Malformed — consume one token and yield an always-false feature.
        if (!IsEnd)
        {
            _position++;
        }

        return new MediaConditionFeature(new MediaFeatureBoolean("__unknown__"));
    }

    private static MediaCondition ParseInsideParens(IReadOnlyList<CssComponentValue> values, FeatureKind kind)
    {
        var sub = new MediaQueryParser(values) { _kind = kind };
        sub.SkipWs();
        // A function before a comparison is a threshold, not a nested query.
        if (sub.PeekIdentEquals("not") ||
            sub.Current is CssSimpleBlock { StartToken: CssTokenType.LeftParen } ||
            sub.Current is CssFunction && !(kind == FeatureKind.Size && sub.LooksLikeRangeContinuation(1)))
        {
            return sub.ParseConditionAll();
        }

        // Otherwise it must be a feature.
        if (kind == FeatureKind.Style)
        {
            return new MediaConditionFeature(sub.ParseStyleFeature());
        }

        var feature = sub.ParseFeature();
        sub.SkipWs();
        if (kind == FeatureKind.Scroll)
        {
            feature = feature switch
            {
                MediaFeatureBoolean boolean => new ContainerScrollFeature(boolean.Name, null),
                MediaFeaturePlain { Value: MediaFeatureIdent value } plain => new ContainerScrollFeature(plain.Name, value.Name),
                _ => new MediaFeatureBoolean("__unknown__"),
            };
        }

        return new MediaConditionFeature(sub.IsEnd ? feature : new MediaFeatureBoolean("__unknown__"));
    }

    private MediaFeature ParseStyleFeature()
    {
        if (Current is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }
            && name.StartsWith("--", StringComparison.Ordinal) && name.Length > 2)
        {
            _position++;
            SkipWs();
            if (IsEnd)
            {
                return new ContainerStyleFeature(name, null);
            }

            if (Current is CssTokenValue { Token.Type: CssTokenType.Colon })
            {
                var value = _values.Skip(_position + 1).ToList();
                if (!value.Any(static item => item is CssTokenValue { Token.Type: CssTokenType.Semicolon }))
                {
                    CssParser.TrimEdgeWhitespace(value);
                    CssParser.RemoveTrailingImportant(value);
                    CssParser.TrimEdgeWhitespace(value);
                    return new ContainerStyleFeature(name, value);
                }
            }
        }

        return new MediaFeatureBoolean("__unknown__");
    }

    private MediaFeature ParseFeature()
    {
        SkipWs();
        // Possibilities (MQ5 §4):
        //   ident                                  → boolean feature
        //   ident : value                          → plain (legacy) feature
        //   ident op value                         → range short form
        //   value op ident                         → range short form (reversed)
        //   value op ident op value                → range double form
        if (Current is CssTokenValue { Token.Type: CssTokenType.Ident } firstIdent)
        {
            var name = firstIdent.Token.Value.ToLowerInvariant();
            _position++;
            SkipWs();
            if (ConsumeColon())
            {
                SkipWs();
                var value = ParseFeatureValue();
                return new MediaFeaturePlain(name, value);
            }
            if (TryParseRangeOp(out var op))
            {
                SkipWs();
                var rhs = ParseFeatureValue();
                return new MediaFeatureRange(name, op, rhs, RangeOp.None, null);
            }
            return new MediaFeatureBoolean(name);
        }

        // value op ident [ op value ]?
        var lhs = ParseFeatureValue();
        SkipWs();
        if (!TryParseRangeOp(out var op1))
        {
            return new MediaFeatureBoolean("__unknown__");
        }

        SkipWs();
        if (Current is not CssTokenValue { Token.Type: CssTokenType.Ident } midIdent)
        {
            return new MediaFeatureBoolean("__unknown__");
        }

        var featureName = midIdent.Token.Value.ToLowerInvariant();
        _position++;
        SkipWs();
        if (!TryParseRangeOp(out var op2))
        {
            return new MediaFeatureRange(featureName, MediaQueryEvaluator.ReverseOp(op1), lhs, RangeOp.None, null);
        }

        // In a chained range both comparisons must run in the same direction.
        if (op1 == RangeOp.Equal || op2 == RangeOp.Equal ||
            (op1 is RangeOp.Less or RangeOp.LessOrEqual) != (op2 is RangeOp.Less or RangeOp.LessOrEqual))
        {
            return new MediaFeatureBoolean("__unknown__");
        }

        SkipWs();
        var rhs2 = ParseFeatureValue();
        return new MediaFeatureRange(featureName, op1, lhs, op2, rhs2);
    }

    // True only for range-op delimiters (the ident branch handles `:` itself).
    private bool LooksLikeRangeContinuation(int offset)
    {
        var i = _position + offset;
        while (i < _values.Count && _values[i] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            i++;
        }

        if (i >= _values.Count)
        {
            return false;
        }

        return _values[i] is CssTokenValue { Token.Type: CssTokenType.Delim, Token.Delimiter: '<' or '>' or '=' };
    }

    private bool TryParseRangeOp(out RangeOp op)
    {
        op = RangeOp.None;
        if (Current is not CssTokenValue { Token.Type: CssTokenType.Delim } tok)
        {
            return false;
        }

        var d = tok.Token.Delimiter;
        if (d is not ('<' or '>' or '='))
        {
            return false;
        }

        _position++;
        // check for `<=` or `>=`
        if (d is '<' or '>' && Current is CssTokenValue { Token.Type: CssTokenType.Delim, Token.Delimiter: '=' })
        {
            _position++;
            op = d == '<' ? RangeOp.LessOrEqual : RangeOp.GreaterOrEqual;
            return true;
        }
        op = d switch
        {
            '<' => RangeOp.Less,
            '>' => RangeOp.Greater,
            '=' => RangeOp.Equal,
            _ => RangeOp.None,
        };
        return true;
    }

    private MediaFeatureValue ParseFeatureValue()
    {
        if (_kind == FeatureKind.Size && Current is CssFunction function)
        {
            _position++;
            CssComponentValue[] tokens = [function];
            return CssValueParser.ContainsSubstitutionFunction(tokens)
                ? new ContainerSizeSubstitution(tokens)
                : new ContainerSizeExpression(CssValueParser.Parse(tokens));
        }

        if (Current is CssTokenValue tv)
        {
            var t = tv.Token;
            if (t.Type == CssTokenType.Dimension)
            {
                _position++;
                if (_kind == FeatureKind.Size && Enum.TryParse<CssLengthUnit>(t.Unit, ignoreCase: true, out var unit)
                    && !unit.IsAbsolute() && Enum.IsDefined(unit))
                {
                    return new ContainerSizeExpression(new CssLength(t.Number, unit));
                }

                return new MediaFeatureDimension(t.Number, t.Unit.ToLowerInvariant());
            }
            if (t.Type == CssTokenType.Number)
            {
                _position++;
                // check for ratio `n / m`
                SkipWs();
                if (Current is CssTokenValue { Token.Type: CssTokenType.Delim, Token.Delimiter: '/' })
                {
                    _position++;
                    SkipWs();
                    if (Current is CssTokenValue { Token.Type: CssTokenType.Number } denomTok)
                    {
                        _position++;
                        return new MediaFeatureRatio(t.Number, denomTok.Token.Number);
                    }
                }
                return new MediaFeatureNumber(t.Number);
            }
            if (t.Type == CssTokenType.Ident)
            {
                _position++;
                return new MediaFeatureIdent(t.Value.ToLowerInvariant());
            }
        }
        // unknown — yield a sentinel.
        if (!IsEnd)
        {
            _position++;
        }

        return new MediaFeatureIdent("__unknown__");
    }

    private bool ConsumeColon()
    {
        if (Current is CssTokenValue { Token.Type: CssTokenType.Colon })
        {
            _position++;
            return true;
        }
        return false;
    }

    internal bool ConsumeComma()
    {
        if (Current is CssTokenValue { Token.Type: CssTokenType.Comma })
        {
            _position++;
            return true;
        }
        return false;
    }

    private bool PeekIdentEquals(string name)
        => Current is CssTokenValue { Token.Type: CssTokenType.Ident } tok &&
           tok.Token.Value.Equals(name, StringComparison.OrdinalIgnoreCase);

    private void SkipWs()
    {
        while (Current is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            _position++;
        }
    }

    private CssComponentValue Current
        => _position < _values.Count ? _values[_position] : new CssTokenValue(new CssToken(CssTokenType.Eof));

    private bool IsEnd => _position >= _values.Count;
}
