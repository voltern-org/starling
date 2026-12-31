// SPDX-License-Identifier: Apache-2.0

using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Properties;

public static partial class PropertyRegistry
{
    // CSS Fonts 4 §7. A slot is an exclusive group in the grammar. Its
    // position determines both the longhand and the serialization order.
    private static int VariantSlot(string name)
    {
#if STARLING_BLOOD_ENGINE
        var native = Starling.Codecs.BloodNative.CssFontVariant(name);
        if (native != 0)
        {
            return native;
        }
#endif
        return name switch
        {
            "common-ligatures" or "no-common-ligatures" => 1,
            "discretionary-ligatures" or "no-discretionary-ligatures" => 2,
            "historical-ligatures" or "no-historical-ligatures" => 3,
            "contextual" or "no-contextual" => 4,
            "small-caps" or "all-small-caps" or "petite-caps" or "all-petite-caps" or "unicase" or "titling-caps" => 5,
            "stylistic" => 6,
            "historical-forms" => 7,
            "styleset" => 8,
            "character-variant" => 9,
            "swash" => 10,
            "ornaments" => 11,
            "annotation" => 12,
            "lining-nums" or "oldstyle-nums" => 13,
            "proportional-nums" or "tabular-nums" => 14,
            "diagonal-fractions" or "stacked-fractions" => 15,
            "ordinal" => 16,
            "slashed-zero" => 17,
            "jis78" or "jis83" or "jis90" or "jis04" or "simplified" or "traditional" => 18,
            "full-width" or "proportional-width" => 19,
            "ruby" => 20,
            "sub" or "super" => 21,
            "text" or "emoji" or "unicode" => 22,
            _ => -1,
        };
    }

    private static (int Start, int End) VariantSlots(PropertyId longhand) => longhand switch
    {
        PropertyId.FontVariantLigatures => (1, 4),
        PropertyId.FontVariantCaps => (5, 5),
        PropertyId.FontVariantAlternates => (6, 12),
        PropertyId.FontVariantNumeric => (13, 17),
        PropertyId.FontVariantEastAsian => (18, 20),
        PropertyId.FontVariantPosition => (21, 21),
        PropertyId.FontVariantEmoji => (22, 22),
        _ => throw new ArgumentOutOfRangeException(nameof(longhand)),
    };

    private static IEnumerable<PropertyDeclaration> ExpandVariant(string name, CssDeclaration declaration)
    {
        if (!TryGetDeclaredLonghands(name, out var ids))
        {
            yield break;
        }

        CssKeyword? reset = null;
        CssValue?[]? slots = null;
        foreach (var component in declaration.Value)
        {
            string spelling;
            CssValue value;
            switch (component)
            {
                case CssTokenValue { Token.Type: CssTokenType.Whitespace }:
                    continue;
                case CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var token } }:
                    spelling = token.ToLowerInvariant();
                    if (spelling is "normal" or "none" || IsCssWideKeyword(spelling))
                    {
                        reset = new CssKeyword(spelling);
                        continue;
                    }

                    value = new CssKeyword(spelling);
                    break;
                case CssFunction function:
                    spelling = function.Name.ToLowerInvariant();
                    // A feature value name is case-sensitive even when it
                    // looks like a color or a keyword.
                    var arguments = new List<CssValue>();
                    foreach (var part in function.Values)
                    {
                        if (part is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var argument } })
                        {
                            arguments.Add(new CssKeyword(argument));
                        }
                    }

                    value = new CssFunctionValue(spelling, arguments);
                    break;
                default:
                    yield break;
            }

            var slot = VariantSlot(spelling);
            if (slot is < 1 or > 22 || slots?[slot] is not null)
            {
                yield break;
            }

            (slots ??= new CssValue?[23])[slot] = value;
        }

        foreach (var id in ids)
        {
            CssValue? single = reset is { Name: "none" } && id != PropertyId.FontVariantLigatures ? null : reset;
            List<CssValue>? multiple = null;
            if (slots is not null)
            {
                var (start, end) = VariantSlots(id);
                for (var i = start; i <= end; i++)
                {
                    if (slots[i] is not { } entry)
                    {
                        continue;
                    }

                    if (single is null)
                    {
                        single = entry;
                    }
                    else
                    {
                        (multiple ??= [single]).Add(entry);
                    }
                }
            }

            var result = multiple is null ? single ?? InitialValue(id) : new CssValueList(multiple);
            yield return new PropertyDeclaration(id, result, declaration.Important);
        }
    }
}
