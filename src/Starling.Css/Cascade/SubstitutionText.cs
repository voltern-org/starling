// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Cascade;

/// <summary>
/// The text of a custom property value after <c>var()</c> substitution. The
/// authored text around each reference and the text of each substituted value
/// keep their comments and white space, and an empty comment separates two
/// pieces whose edge tokens would otherwise tokenize as one (CSS Syntax 3 §9).
/// </summary>
internal static class SubstitutionText
{
    /// <summary>
    /// <paramref name="source"/> with each <c>var()</c> replaced by the text of
    /// the value <paramref name="values"/> holds for its name, or by its
    /// fallback when <paramref name="values"/> holds none. Null when a
    /// reference has neither, or when the text has another substitution
    /// function.
    /// </summary>
    public static string? Substitute(string source, IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>?> values)
    {
        var output = new Output(source.Length);
        return TryAppend(source, values, ref output) ? output.Text.ToString() : null;
    }

    private static bool TryAppend(
        string source,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>?> values,
        ref Output output)
    {
        var tokens = CssTokenizer.TokenizeWithOffsets(source);
        var copied = 0;
        for (var i = 0; i < tokens.Count && tokens[i].Type != CssTokenType.Eof; i++)
        {
            if (tokens[i].Type != CssTokenType.Function || !CssValueParser.IsSubstitutionFunction(tokens[i].Value))
            {
                continue;
            }

            if (!tokens[i].Value.Equals("var", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var close = MatchingClose(tokens, i);
            output.Append(tokens, copied, i);
            if (!TryAppendReference(tokens, i, close, values, ref output))
            {
                return false;
            }

            copied = close + 1;
            i = close;
        }

        output.Append(tokens, copied, tokens.Count - 1);
        return true;
    }

    private static bool TryAppendReference(
        CssTokenList tokens,
        int function,
        int close,
        IReadOnlyDictionary<string, IReadOnlyList<CssComponentValue>?> values,
        ref Output output)
    {
        var name = function + 1;
        while (name < close && tokens[name].Type == CssTokenType.Whitespace)
        {
            name++;
        }

        // A dynamically constructed name is available only from the
        // substituted tokens. Replaying its fallback would change the result.
        if (name < close && tokens[name].Type is CssTokenType.Function or CssTokenType.LeftBrace)
        {
            return false;
        }
        if (name < close && tokens[name].Type == CssTokenType.Ident
            && values.TryGetValue(tokens[name].Value, out var value) && value is not null)
        {
            output.Append(value is SourcedComponentValues sourced ? sourced.Text : ComputedStyle.SerializeCustomProperty(value).Trim());
            return true;
        }

        var comma = name;
        while (comma < close && tokens[comma].Type != CssTokenType.Comma)
        {
            comma = tokens[comma].Type is CssTokenType.Function or CssTokenType.LeftParen or CssTokenType.LeftSquare or CssTokenType.LeftBrace
                ? MatchingClose(tokens, comma) + 1
                : comma + 1;
        }

        if (comma >= close)
        {
            return false;
        }

        var fallback = tokens.Source.AsSpan(tokens.Start(comma + 1)..tokens.Start(close)).Trim();
        if (fallback.IsEmpty)
        {
            return true;
        }

        // A fallback is substituted independently before joining the surrounding tokens.
        var substituted = new Output(fallback.Length);
        if (!TryAppend(fallback.ToString(), values, ref substituted))
        {
            return false;
        }

        output.Append(substituted.Text.ToString());
        return true;
    }

    // The index of the token that closes the block or function opened at
    // `open`, or the last token before EOF when the source leaves it open.
    private static int MatchingClose(CssTokenList tokens, int open)
    {
        var depth = 0;
        for (var i = open; i < tokens.Count; i++)
        {
            switch (tokens[i].Type)
            {
                case CssTokenType.Function or CssTokenType.LeftParen or CssTokenType.LeftSquare or CssTokenType.LeftBrace:
                    depth++;
                    break;
                case CssTokenType.RightParen or CssTokenType.RightSquare or CssTokenType.RightBrace:
                    if (--depth == 0)
                    {
                        return i;
                    }

                    break;
                case CssTokenType.Eof:
                    return i - 1;
            }
        }

        return tokens.Count - 1;
    }

    // Keep the last token across joins, including intervening comment-only
    // pieces. A whitespace token breaks adjacency on either side.
    private struct Output(int capacity)
    {
        public StringBuilder Text { get; } = new(capacity);
        private CssToken? _last;
        private int _unfinished = -1;
        private bool _cachedUnclosed;
        private string? _cached;
        private CssToken _firstToken;
        private CssToken _lastToken;

        public void Append(CssTokenList tokens, int start, int end)
        {
            var offset = start == 0 ? 0 : tokens.Start(start);
            var limit = end == tokens.Count - 1 ? tokens.Source.Length : tokens.Start(end);
            if (limit <= offset)
            {
                return;
            }

            var piece = tokens.Source.AsSpan(offset, limit - offset);
            var first = start < end ? tokens[start] : new CssToken(CssTokenType.Eof);
            Join(piece, first, start < end ? tokens[end - 1] : first);
        }

        public void Append(string piece)
        {
            if (piece.Length == 0)
            {
                return;
            }

            if (!ReferenceEquals(_cached, piece))
            {
                var tokenizer = new CssTokenizer(piece);
                _cached = piece;
                _firstToken = _lastToken = tokenizer.NextToken();
                while (tokenizer.NextToken() is { Type: not CssTokenType.Eof } token)
                {
                    _lastToken = token;
                }
                _cachedUnclosed = tokenizer.HasUnclosedToken;
            }

            Join(piece, _firstToken, _lastToken, _cachedUnclosed);
        }

        private void Join(ReadOnlySpan<char> piece, CssToken first, CssToken last, bool unclosed = false)
        {
            if (_last is { } previous && NeedsComment(previous, first))
            {
                Text.Append("/**/");
            }

            int start = Text.Length;
            Text.Append(piece);

            // A trailing escape can absorb a character or whitespace from
            // the next piece. The opening of a comment token can also span
            // a join. Retokenize only the affected pieces in these cases.
            if (_unfinished >= 0)
            {
                var combined = Text.ToString(_unfinished, Text.Length - _unfinished);
                var tokenizer = new CssTokenizer(combined);
                last = new CssToken(CssTokenType.Eof);
                while (tokenizer.NextToken() is { Type: not CssTokenType.Eof } token)
                {
                    last = token;
                }
                start = _unfinished;
                unclosed = tokenizer.HasUnclosedToken;
                piece = combined;
            }

            _unfinished = unclosed || CanContinue(piece) ? start : -1;

            if (last.Type != CssTokenType.Eof)
            {
                _last = last.Type == CssTokenType.Whitespace ? null : last;
            }
        }

        private static bool CanContinue(ReadOnlySpan<char> text)
        {
            if (text[^1] == '<' || text.EndsWith("<!") || text.EndsWith("<!-"))
            {
                return true;
            }

            int i = text.Length - 1;
            while (i >= 0 && text.Length - i <= 6 && char.IsAsciiHexDigit(text[i]))
            {
                i--;
            }
            return i >= 0 && text[i] == '\\';
        }
    }

    // CSS Syntax 3 §9: the pairs of adjacent tokens that need a comment
    // between them to serialize as two tokens.
    internal static bool NeedsComment(CssToken first, CssToken second)
    {
        var name = second.Type is CssTokenType.Ident or CssTokenType.Function or CssTokenType.Url or CssTokenType.BadUrl;
        var numeric = second.Type is CssTokenType.Number or CssTokenType.Percentage or CssTokenType.Dimension;
        var hyphen = second is { Type: CssTokenType.Delim, Delimiter: '-' };
        var cdc = second.Type == CssTokenType.Cdc;
        return first.Type switch
        {
            CssTokenType.Ident => name || hyphen || numeric || cdc || second.Type == CssTokenType.LeftParen,
            CssTokenType.AtKeyword or CssTokenType.Hash or CssTokenType.Dimension => name || hyphen || numeric || cdc,
            CssTokenType.Number => name || numeric || cdc || second is { Type: CssTokenType.Delim, Delimiter: '%' },
            CssTokenType.Delim => first.Delimiter switch
            {
                '#' or '-' => name || hyphen || numeric || cdc,
                '@' => name || hyphen || cdc,
                '.' or '+' => numeric,
                '/' => second is { Type: CssTokenType.Delim, Delimiter: '*' },
                _ => false,
            },
            _ => false,
        };
    }
}
