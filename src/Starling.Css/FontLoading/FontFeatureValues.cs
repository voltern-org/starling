// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;

namespace Starling.Css.FontLoading;

// CSS Fonts 4 §§6.9, 12.2. The order is also the serialization order.
internal enum FontFeatureGroup
{
    Unknown,
    Swash,
    Stylistic,
    Ornaments,
    Annotation,
    CharacterVariant,
    Styleset,
}

internal sealed class FontFeatureValues
{
    private static readonly string[] Names =
        ["", "swash", "stylistic", "ornaments", "annotation", "character-variant", "styleset"];

    internal readonly OrderedDictionary<string, ImmutableArray<uint>>?[] Blocks =
        new OrderedDictionary<string, ImmutableArray<uint>>?[Names.Length];

    private FontFeatureValues(IReadOnlyList<string> families) => Families = families;

    internal IReadOnlyList<string> Families { get; set; }

    internal string? Display { get; private set; }

    internal static string Name(FontFeatureGroup group) => Names[(int)group];

    internal static FontFeatureGroup GroupOf(string name)
    {
        for (var i = 1; i < Names.Length; i++)
        {
            if (Names[i].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return (FontFeatureGroup)i;
            }
        }

        return FontFeatureGroup.Unknown;
    }

    internal static int MaxIndexes(FontFeatureGroup group) => group switch
    {
        FontFeatureGroup.CharacterVariant => 2,
        FontFeatureGroup.Styleset => int.MaxValue,
        _ => 1,
    };

    internal static List<string>? ParseFamilies(IReadOnlyList<CssComponentValue> prelude)
    {
        var reader = FontValueReader.Over(prelude);
        var families = new List<string>();
        do
        {
            if (FontFaceDescriptorParser.ReadFamilyName(reader, allowGeneric: false) is not { } family)
            {
                return null;
            }

            families.Add(family.Name);
        } while (reader.TryComma());
        return reader.AtEnd ? families : null;
    }

    internal static FontFeatureValues? Parse(AtRule rule)
    {
        if (!rule.HasBlock || !rule.Name.Equals("font-feature-values", StringComparison.OrdinalIgnoreCase)
            || ParseFamilies(rule.Prelude) is not { } families)
        {
            return null;
        }

        var result = new FontFeatureValues(families);
        foreach (var descriptor in rule.Declarations)
        {
            if (!descriptor.Important && descriptor.Name.Equals("font-display", StringComparison.OrdinalIgnoreCase)
                && FontFaceDescriptorParser.Parse(FontFaceDescriptor.Display, descriptor.Value) is { } display)
            {
                result.Display = display;
            }
        }

        foreach (var child in rule.Rules)
        {
            if (child is not AtRule { HasBlock: true, Prelude.Count: 0 } block)
            {
                continue;
            }

            var group = GroupOf(block.Name);
            if (group == FontFeatureGroup.Unknown)
            {
                continue;
            }

            foreach (var declaration in block.Declarations)
            {
                if (!declaration.Important && Indexes(declaration.Value, MaxIndexes(group)) is { IsDefault: false } indexes)
                {
                    (result.Blocks[(int)group] ??= new(StringComparer.Ordinal))[declaration.Name] = indexes;
                }
            }
        }

        return result;
    }

    private static ImmutableArray<uint> Indexes(IReadOnlyList<CssComponentValue> values, int max)
    {
        var indexes = ImmutableArray.CreateBuilder<uint>(Math.Min(values.Count, max));
        foreach (var value in values)
        {
            if (value is CssTokenValue { Token.Type: CssTokenType.Whitespace })
            {
                continue;
            }

            if (indexes.Count == max || value is not CssTokenValue
                { Token: { Type: CssTokenType.Number, IsInteger: true, Number: >= 0 and <= uint.MaxValue and var number } })
            {
                return default;
            }

            indexes.Add((uint)number);
        }

        return indexes.Count == 0 ? default : indexes.DrainToImmutable();
    }
}
