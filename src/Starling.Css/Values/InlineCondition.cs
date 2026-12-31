// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

internal static class InlineCondition
{
    // CSS Values 5 §8.3. The declaration parser validates the outer
    // argument grammar only. Conditions need substitution before parsing.
    internal static bool ValidBranches(IReadOnlyList<CssComponentValue> input)
    {
        Span<byte> kinds = input.Count <= 128 ? stackalloc byte[input.Count] : new byte[input.Count];
        for (var i = 0; i < input.Count; i++)
        {
            kinds[i] = (byte)(input[i] switch
            {
                CssTokenValue { Token.Type: CssTokenType.Whitespace } => ' ',
                CssTokenValue { Token.Type: CssTokenType.Semicolon } => ';',
                CssTokenValue { Token.Type: CssTokenType.Colon } => ':',
                CssTokenValue { Token.Type: CssTokenType.Comma } => ',',
                CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '!' } } => '!',
                CssSimpleBlock { StartToken: CssTokenType.LeftBrace } block
                    => CustomFunction.ValidBlock(block.Values) ? 'b' : '!',
                _ => 'a',
            });
        }
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssIfSyntax(kinds) is { } valid)
        {
            return valid;
        }
#endif
        var value = false;
        var any = false;
        var content = false;
        var braced = false;
        foreach (char kind in kinds)
        {
            switch (kind)
            {
                case ' ':
                    continue;
                case ';' when value:
                    any = true;
                    value = content = braced = false;
                    break;
                case ':' when !value && content:
                    value = true;
                    content = braced = false;
                    break;
                case 'b' when !content:
                    content = braced = true;
                    break;
                case 'a' when !braced:
                case ':' when value && !braced:
                    content = true;
                    break;
                default:
                    return false;
            }
        }
        return value || any && !content;
    }
}
