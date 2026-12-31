// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Tokenizer;

namespace Starling.Css.Parser;

// CSS Namespaces 3 §2. An optional prefix followed by a single string or URL.
internal static class NamespaceRuleParser
{
    internal static bool TryParse(AtRule rule, out string prefix, out string uri)
    {
        prefix = string.Empty;
        uri = string.Empty;
        if (rule.HasBlock)
        {
            return false;
        }

        var index = 0;
        var value = Next(rule.Prelude, ref index);
        if (value is CssTokenValue { Token.Type: CssTokenType.Ident } ident)
        {
            prefix = ident.Token.Value;
            value = Next(rule.Prelude, ref index);
        }
        if (Next(rule.Prelude, ref index) is not null)
        {
            return false;
        }

        if (value is CssTokenValue { Token.Type: CssTokenType.Url or CssTokenType.String } token)
        {
            uri = token.Token.Value;
            return true;
        }

        index = 0;
        if (value is CssFunction fn && fn.Name.Equals("url", StringComparison.OrdinalIgnoreCase)
            && Next(fn.Values, ref index) is CssTokenValue { Token.Type: CssTokenType.String } text
            && Next(fn.Values, ref index) is null)
        {
            uri = text.Token.Value;
            return true;
        }
        return false;
    }

    private static CssComponentValue? Next(IReadOnlyList<CssComponentValue> values, ref int index)
    {
        while (index < values.Count)
        {
            var value = values[index++];
            if (value is not CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                return value;
            }
        }
        return null;
    }
}
