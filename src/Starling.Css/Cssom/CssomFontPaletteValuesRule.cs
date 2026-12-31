// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.FontLoading;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

/// <summary>Read-only descriptors of an @font-palette-values rule (CSS Fonts 4 §9.2).</summary>
public sealed class CssomFontPaletteValuesRule : CssomRule
{
    private CssomFontPaletteValuesRule(AtRule source, string name)
    {
        CascadeRule = source;
        Name = name;
        foreach (var declaration in source.Declarations)
        {
            var descriptor = declaration.Name.ToLowerInvariant();
            if (declaration.Important || !PropertyGrammar.MatchesDescriptor("@font-palette-values", descriptor, declaration.Value))
            {
                continue;
            }

            var reader = FontValueReader.Over(declaration.Value);
            switch (descriptor)
            {
                case "font-family" when Families(reader) is { } families:
                    FontFamily = families;
                    break;
                case "base-palette" when reader.Next() is { } item:
                    BasePalette = item is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var keyword } }
                        ? keyword.ToLowerInvariant() : PaletteIndex(item);
                    break;
                case "override-colors" when Overrides(reader) is { } colors:
                    OverrideColors = colors;
                    break;
            }
        }
    }

    internal static CssomFontPaletteValuesRule? TryCreate(AtRule source)
    {
        var reader = FontValueReader.Over(source.Prelude);
        return reader.Next() is CssTokenValue { Token: { Type: CssTokenType.Ident, Value: var name } }
            && reader.AtEnd && name.StartsWith("--", StringComparison.Ordinal)
            ? new CssomFontPaletteValuesRule(source, name) : null;
    }

    public override ushort Type => 0;

    public string Name { get; }

    public string FontFamily { get; } = string.Empty;

    public string BasePalette { get; } = string.Empty;

    public string OverrideColors { get; } = string.Empty;

    internal override CssRule CascadeRule { get; }

    internal override string Serialize()
    {
        var text = new StringBuilder("@font-palette-values ").Append(SelectorSerializer.SerializeIdent(Name)).Append(" { ");
        if (FontFamily.Length > 0)
        {
            text.Append("font-family: ").Append(FontFamily).Append("; ");
        }
        if (BasePalette.Length > 0)
        {
            text.Append("base-palette: ").Append(BasePalette).Append("; ");
        }
        if (OverrideColors.Length > 0)
        {
            text.Append("override-colors: ").Append(OverrideColors).Append("; ");
        }
        return text.Append('}').ToString();
    }

    private static string? Families(FontValueReader reader)
    {
        var names = new StringBuilder();
        do
        {
            if (FontFaceDescriptorParser.ReadFamilyName(reader, allowGeneric: false) is not { } family)
            {
                return null;
            }
            if (names.Length > 0)
            {
                names.Append(", ");
            }
            names.Append(family.Serialized);
        } while (reader.TryComma());
        return reader.AtEnd ? names.ToString() : null;
    }

    private static string PaletteIndex(CssComponentValue item)
        => item is CssTokenValue number ? CssValueSerializer.SerializeNumber(number.Token.Number)
            : CalculationText.Specified([item]) ?? CssomText.Verbatim([item]);

    private static string? Overrides(FontValueReader reader)
    {
        var colors = new StringBuilder();
        do
        {
            // Resolving without an element leaves currentcolor, system
            // colors and mixes that use them symbolic. Only absolute
            // colors can supply a palette entry.
            if (reader.Next() is not { } index || reader.Next() is not { } color
                || CssValueParser.ParseComponentValue(color) is not CssColor)
            {
                return null;
            }
            if (colors.Length > 0)
            {
                colors.Append(", ");
            }
            colors.Append(PaletteIndex(index)).Append(' ').Append(ColorFunctionSerializer.Origin(color));
        } while (reader.TryComma());
        return reader.AtEnd ? colors.ToString() : null;
    }
}
