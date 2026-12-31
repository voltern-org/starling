// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Css.FontLoading;

/// <summary>A named alternate resolved to an OpenType feature for one family.
/// The tag contains four ASCII bytes, most significant byte first.</summary>
public readonly record struct FontAlternate(string Family, uint Tag, uint Index);

internal sealed class FontAlternates
{
    private readonly Dictionary<string, Dictionary<(FontFeatureGroup Group, string Name), ImmutableArray<uint>>> _families
        = new(StringComparer.OrdinalIgnoreCase);

    // Definitions arrive in cascade order. A later entry of the same name
    // replaces its whole set of indexes without changing other names.
    internal FontAlternates(IEnumerable<FontFeatureValues> definitions)
    {
        foreach (var definition in definitions)
        {
            foreach (var family in definition.Families)
            {
                if (!_families.TryGetValue(family, out var names))
                {
                    _families.Add(family, names = []);
                }

                for (var i = 1; i < definition.Blocks.Length; i++)
                {
                    if (definition.Blocks[i] is not { } values)
                    {
                        continue;
                    }

                    foreach (var (name, indexes) in values)
                    {
                        names[((FontFeatureGroup)i, name)] = indexes;
                    }
                }
            }
        }
    }

    internal ImmutableArray<FontAlternate> Resolve(CssValue families, CssValue alternates)
    {
        if (_families.Count == 0)
        {
            return [];
        }

        var result = ImmutableArray.CreateBuilder<FontAlternate>();
        if (families is CssValueList list)
        {
            foreach (var family in list.Values)
            {
                ResolveFamily(family, alternates, result);
            }
        }
        else
        {
            ResolveFamily(families, alternates, result);
        }

        return result.DrainToImmutable();
    }

    private void ResolveFamily(CssValue family, CssValue alternates, ImmutableArray<FontAlternate>.Builder result)
    {
        var name = family switch
        {
            CssString quoted => quoted.Value,
            CssKeyword word when !FontFamilyValueParser.IsGenericFamilyKeyword(word.Name) => word.Name,
            _ => null,
        };
        if (name is null || !_families.TryGetValue(name, out var definitions))
        {
            return;
        }

        if (alternates is CssValueList list)
        {
            foreach (var item in list.Values)
            {
                Apply(item);
            }
        }
        else
        {
            Apply(alternates);
        }

        void Apply(CssValue value)
        {
            if (value is not CssFunctionValue function)
            {
                return;
            }

            var group = FontFeatureValues.GroupOf(function.Name);
            foreach (var argument in function.Arguments)
            {
                if (argument is not CssKeyword alias || !definitions.TryGetValue((group, alias.Ident), out var indexes))
                {
                    continue;
                }

                if (group == FontFeatureGroup.Styleset)
                {
                    foreach (var index in indexes)
                    {
                        if (Tag(group, index) is > 0 and var tag)
                        {
                            result.Add(new FontAlternate(name, (uint)tag, 1));
                        }
                    }
                }
                else if (Tag(group, indexes[0]) is > 0 and var tag)
                {
                    var setting = group == FontFeatureGroup.CharacterVariant
                        ? indexes.Length == 2 ? indexes[1] : 1u
                        : indexes[0];
                    result.Add(new FontAlternate(name, (uint)tag, setting));
                    if (group == FontFeatureGroup.Swash)
                    {
                        result.Add(new FontAlternate(name, (uint)OpenTypeSettings.Tag("cswh"), setting));
                    }
                }
            }
        }
    }

    private static int Tag(FontFeatureGroup group, uint index)
    {
#if STARLING_BLOOD_ENGINE
        var native = Starling.Codecs.BloodNative.CssFontAlternate((int)group, (int)Math.Min(index, int.MaxValue));
        if (native != 0)
        {
            return native;
        }
#endif
        return group switch
        {
            FontFeatureGroup.Swash => OpenTypeSettings.Tag("swsh"),
            FontFeatureGroup.Stylistic => OpenTypeSettings.Tag("salt"),
            FontFeatureGroup.Ornaments => OpenTypeSettings.Tag("ornm"),
            FontFeatureGroup.Annotation => OpenTypeSettings.Tag("nalt"),
            FontFeatureGroup.CharacterVariant when index is >= 1 and <= 99 => Numbered("cv00", index),
            FontFeatureGroup.Styleset when index is >= 1 and <= 20 => Numbered("ss00", index),
            _ => -1,
        };

        static int Numbered(string prefix, uint index) => OpenTypeSettings.Tag(prefix) + (int)(index / 10 * 256 + index % 10);
    }
}
