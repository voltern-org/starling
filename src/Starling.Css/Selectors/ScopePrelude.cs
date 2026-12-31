// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Selectors;

/// <summary>The optional start and end selector lists of an <c>@scope</c> rule.</summary>
internal readonly record struct ScopePrelude(SelectorList? Start, SelectorList? End)
{
    public static ScopePrelude Parse(IReadOnlyList<CssComponentValue> values, SelectorParseContext outer, bool forCssom)
    {
        CssSimpleBlock? start = null;
        CssSimpleBlock? end = null;
        var sawTo = false;
        foreach (var value in values)
        {
            switch (value)
            {
                case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                    break;
                case CssSimpleBlock { StartToken: CssTokenType.LeftParen } block when !sawTo && start is null:
                    start = block;
                    break;
                case CssTokenValue { Token: { Type: CssTokenType.Ident } token }
                    when !sawTo && token.Value.Equals("to", StringComparison.OrdinalIgnoreCase):
                    sawTo = true;
                    break;
                case CssSimpleBlock { StartToken: CssTokenType.LeftParen } block when sawTo && end is null:
                    end = block;
                    break;
                default:
                    throw new FormatException("Invalid @scope boundary.");
            }
        }
        if (sawTo && end is null)
        {
            throw new FormatException("Expected a parenthesized selector list after 'to'.");
        }

        // The start uses the containing style or scope rule. The limit uses
        // the new scope's root, including for a leading child combinator.
        var startList = start is null ? null : SelectorParser.ParseScopeBoundary(start.Values, outer, forCssom);
        var endList = end is null ? null : SelectorParser.ParseScopeBoundary(end.Values, outer.InScope(), forCssom);
        return new ScopePrelude(startList, endList);
    }
}
