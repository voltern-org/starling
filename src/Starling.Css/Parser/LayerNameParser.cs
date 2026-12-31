// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;

namespace Starling.Css.Parser;

/// <summary>CSS Cascade 5 §6.4.2. An import or a layer block takes a
/// single dotted name. A statement can declare a list of names.</summary>
internal static class LayerNameParser
{
    private const byte Ident = 1;
    private const byte Period = 2;
    private const byte Comma = 3;
    private const byte Space = 4;

    internal static IReadOnlyList<string>? Parse(AtRule layer)
        => Parse(layer.Prelude, list: !layer.HasBlock, anonymous: layer.HasBlock);

    internal static string? ParseImport(IReadOnlyList<CssComponentValue> values)
        => Parse(values, list: false, anonymous: false) is [var name] ? name : null;

    private static string[]? Parse(IReadOnlyList<CssComponentValue> values, bool list, bool anonymous)
    {
        Span<byte> kinds = values.Count <= 128 ? stackalloc byte[values.Count] : new byte[values.Count];
        for (var i = 0; i < kinds.Length; i++)
        {
            kinds[i] = values[i] switch
            {
                CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } } when !PropertyRegistry.IsCssWideKeyword(name) => Ident,
                CssTokenValue { Token: { Type: CssTokenType.Delim, Delimiter: '.' } } => Period,
                CssTokenValue { Token.Type: CssTokenType.Comma } => Comma,
                CssTokenValue { Token.Type: CssTokenType.Whitespace } => Space,
                _ => 0,
            };
        }

        if (anonymous && !kinds.ContainsAnyExcept(Space))
        {
            return [];
        }

        var count = CountNames(kinds, list);
        if (count <= 0)
        {
            return null;
        }

        var names = new string[count];
        var index = 0;
        var current = new StringBuilder();
        for (var i = 0; i < kinds.Length; i++)
        {
            switch (kinds[i])
            {
                case Ident:
                    current.Append(SelectorSerializer.SerializeIdent(((CssTokenValue)values[i]).Token.Value));
                    break;
                case Period:
                    current.Append('.');
                    break;
                case Comma:
                    names[index++] = current.ToString();
                    current.Clear();
                    break;
            }
        }

        names[index] = current.ToString();
        return names;
    }

    private static int CountNames(ReadOnlySpan<byte> kinds, bool list)
    {
#if STARLING_BLOOD_ENGINE
        var count = Starling.Codecs.BloodNative.CssLayerNames(kinds, list ? 2 : 1);
        if (count != 0)
        {
            return count;
        }
#endif
        var names = 0;
        kinds = kinds.Trim(Space);
        while (!kinds.IsEmpty)
        {
            if (kinds[0] != Ident)
            {
                return -1;
            }

            names++;
            kinds = kinds[1..];
            while (kinds is [Period, Ident, ..])
            {
                kinds = kinds[2..];
            }

            kinds = kinds.TrimStart(Space);
            if (kinds.IsEmpty)
            {
                return names;
            }

            if (!list || kinds[0] != Comma)
            {
                return -1;
            }

            kinds = kinds[1..].TrimStart(Space);
        }

        return -1;
    }
}
