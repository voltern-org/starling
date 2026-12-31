// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.PropertiesValues;
using Starling.Css.Tokenizer;

namespace Starling.Css.Values;

internal sealed record FunctionParameter(string Name, string Type, CustomPropertySyntax Syntax, CssComponentValue[]? Default);

// CSS Functions 1 §§2–3. Function parameters use the same syntax as
// registered custom properties, with type() around a union or "*".
internal sealed record CustomFunction(string Name, FunctionParameter[] Parameters, string Type,
    CustomPropertySyntax Syntax, AtRule Source)
{
    internal static CustomFunction? Parse(AtRule at)
    {
        if (!at.HasBlock || !at.Name.Equals("function", StringComparison.OrdinalIgnoreCase)
            || at.Prelude is not [CssFunction signature, ..] || !signature.Name.StartsWith("--", StringComparison.Ordinal))
        {
            return null;
        }
        var result = CustomPropertySyntax.Universal;
        var type = "*";
        if (at.Prelude.Count != 1)
        {
            if (at.Prelude is not [_, CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var returns } }, ..]
                || !returns.Equals("returns", StringComparison.OrdinalIgnoreCase)
                || !ReadType([.. at.Prelude.Skip(2)], out type, out result))
            {
                return null;
            }
        }

        var arguments = new ComponentValues(signature.Values);
        var parameters = new List<FunctionParameter>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var cursor = 0;
        do
        {
            var argument = Trim(arguments.ReadArgument(ref cursor));
            if (argument.Length == 0 && parameters.Count == 0 && cursor > arguments.Length)
            {
                break;
            }
            if (argument is not [CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }, ..]
                || name.Length <= 2 || !name.StartsWith("--", StringComparison.Ordinal) || !names.Add(name))
            {
                return null;
            }
            var colon = 1;
            while (colon < argument.Length && argument[colon] is not CssTokenValue { Token.Type: CssTokenType.Colon })
            {
                colon++;
            }
            var typeTokens = Trim(new ComponentValues(argument), 1, colon);
            var syntax = CustomPropertySyntax.Universal;
            var typeName = "*";
            if (typeTokens.Length != 0 && !ReadType(typeTokens, out typeName, out syntax))
            {
                return null;
            }
            CssComponentValue[]? fallback = null;
            if (colon < argument.Length)
            {
                fallback = Trim(new ComponentValues(argument), colon + 1);
                if (!ValidArguments(fallback, 1) || !CssAttrArgument.ValidReferences(fallback))
                {
                    return null;
                }
                if (fallback is [CssSimpleBlock { StartToken: CssTokenType.LeftBrace } block])
                {
                    fallback = Trim(new ComponentValues(block.Values));
                }
                if (!CssValueParser.ContainsSubstitutionFunction(fallback) && PropertyRegistry.CssWideKeyword(fallback) is null
                    && !syntax.Matches(fallback))
                {
                    return null;
                }
            }
            parameters.Add(new(name, typeName, syntax, fallback));
        } while (cursor <= arguments.Length);
        return new CustomFunction(signature.Name, [.. parameters], type, result, at);
    }

    private static bool ReadType(CssComponentValue[] values, out string type, out CustomPropertySyntax syntax)
    {
        syntax = CustomPropertySyntax.Universal;
        var wrapped = values is [CssFunction function] && function.Name.Equals("type", StringComparison.OrdinalIgnoreCase);
        var input = wrapped ? ((CssFunction)values[0]).Values : values;
        type = CssomText.Verbatim(input).Trim();
        if (!wrapped && (type == "*" || type.Contains('|')) || !CustomPropertySyntax.TryParse(type, out var parsed))
        {
            return false;
        }
        syntax = parsed;
        if (type.Contains('|'))
        {
            type = string.Join(" | ", type.Split('|', StringSplitOptions.TrimEntries));
        }
        return true;
    }

    internal static CssComponentValue[] Trim(ComponentValues values, int start = 0, int end = -1)
    {
        if (end < 0)
        {
            end = values.Length;
        }
        while (start < end && values[start] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            start++;
        }
        while (end > start && values[end - 1] is CssTokenValue { Token.Type: CssTokenType.Whitespace })
        {
            end--;
        }
        var result = new CssComponentValue[end - start];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = values[start + i];
        }
        return result;
    }

    internal static bool ValidArguments(IReadOnlyList<CssComponentValue> values, int max = int.MaxValue)
    {
        if (values.Count == 0)
        {
            return true;
        }
        Span<int> slots = values.Count <= 64 ? stackalloc int[values.Count] : new int[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            slots[i] = values[i] switch
            {
                CssTokenValue { Token.Type: CssTokenType.Whitespace } => ' ',
                CssTokenValue { Token.Type: CssTokenType.Colon } => ':',
                CssTokenValue { Token.Type: CssTokenType.Comma } => ',',
                CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var ident } } when ident.StartsWith("--", StringComparison.Ordinal) => 'n',
                CssSimpleBlock { StartToken: CssTokenType.LeftBrace } block => ValidBlock(block.Values) ? 'b' : '!',
                _ => Forbidden(values[i]) ? '!' : 'a',
            };
        }
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssFunctionArguments(slots, max) is { } native)
        {
            return native;
        }
#endif
        var argument = 0;
        var state = 0;
        foreach (var kind in slots)
        {
            if (kind == ' ')
            {
                continue;
            }
            if (kind == ',')
            {
                if (state == 0)
                {
                    return false;
                }
                argument++;
                state = 0;
                continue;
            }
            if (argument >= max || state == 3 || state == 1 && kind == ':' || kind == '!' || state != 0 && kind == 'b')
            {
                return false;
            }
            state = kind == 'b' ? 3 : state == 0 && kind == 'n' ? 1 : 2;
        }
        return state != 0 || argument == 0;
    }

    internal static bool ValidBlock(IReadOnlyList<CssComponentValue> values)
    {
        var any = false;
        for (var i = 0; i < values.Count; i++)
        {
            if (Forbidden(values[i]))
            {
                return false;
            }
            any |= values[i] is not CssTokenValue { Token.Type: CssTokenType.Whitespace };
        }
        return any;
    }

    private static bool Forbidden(CssComponentValue item)
        => item is CssTokenValue { Token: { Type: CssTokenType.Semicolon } or { Type: CssTokenType.Delim, Delimiter: '!' } };
}
