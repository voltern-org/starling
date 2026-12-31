// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Text;

internal readonly record struct FontFeature(uint Tag, uint Index)
{
    public bool Enabled => Index != 0;
}

internal static class FontFeatures
{
    private static ReadOnlySpan<PropertyId> Variants =>
    [
        PropertyId.FontVariantLigatures, PropertyId.FontVariantCaps,
        PropertyId.FontVariantAlternates, PropertyId.FontVariantNumeric,
        PropertyId.FontVariantEastAsian, PropertyId.FontVariantPosition,
    ];

    internal static ImmutableArray<FontFeature> FromStyle(ComputedStyle style, out bool disableKerning)
    {
        SortedDictionary<uint, uint>? tags = null;
        foreach (var property in Variants)
        {
            var value = style.Get(property);
            if (value is CssValueList list)
            {
                foreach (var item in list.Values)
                {
                    AddVariant(ref tags, item);
                }
            }
            else if (property == PropertyId.FontVariantLigatures && value is CssKeyword { Name: "none" })
            {
                (tags ??= [])[Tag("liga")] = 0;
                tags[Tag("clig")] = 0;
                tags[Tag("dlig")] = 0;
                tags[Tag("hlig")] = 0;
                tags[Tag("calt")] = 0;
            }
            else
            {
                AddVariant(ref tags, value);
            }
        }

        // CSS Fonts 4 §7.2. Explicit settings override high-level features.
        if (style.Get(PropertyId.FontKerning) is CssKeyword { Name: "none" or "normal" } kerning)
        {
            (tags ??= [])[Tag("kern")] = kerning.Name == "normal" ? 1u : 0u;
        }

        ApplyExplicitSettings(ref tags, style.Get(PropertyId.FontFeatureSettings));
        return Freeze(tags, out disableKerning);
    }

    // The chosen family can differ from the first name of the stack.
    // Apply only that family's aliases, below explicit property settings.
    internal static FontSpec ApplyAlternates(FontSpec spec, string family)
    {
        SortedDictionary<uint, uint>? tags = null;
        foreach (var alternate in spec.NamedAlternates)
        {
            if (alternate.Family.Equals(family, StringComparison.OrdinalIgnoreCase))
            {
                (tags ??= [])[alternate.Tag] = alternate.Index;
            }
        }

        if (tags is null)
        {
            return spec;
        }

        foreach (var feature in spec.Features)
        {
            tags[feature.Tag] = feature.Index;
        }

        return spec with { Features = Freeze(tags, out _) };
    }

    internal static FontSpec ForEmphasis(FontSpec spec)
    {
        var tags = new SortedDictionary<uint, uint>();
        foreach (var feature in spec.Features)
        {
            tags[feature.Tag] = feature.Index;
        }
        tags[Tag("ruby")] = 1;
        return spec with { Features = Freeze(tags, out _) };
    }

    internal static ImmutableArray<FontFeature> ApplyDefaults(CssValue defaults,
        ImmutableArray<FontFeature> properties, out bool disableKerning)
    {
        SortedDictionary<uint, uint>? tags = null;
        ApplyExplicitSettings(ref tags, defaults);
        foreach (var property in properties)
        {
            (tags ??= [])[property.Tag] = property.Index;
        }

        return Freeze(tags, out disableKerning);
    }

    private static ImmutableArray<FontFeature> Freeze(SortedDictionary<uint, uint>? tags, out bool disableKerning)
    {
        disableKerning = false;
        if (tags is null)
        {
            return [];
        }

        var features = ImmutableArray.CreateBuilder<FontFeature>(tags.Count);
        foreach (var (tag, index) in tags)
        {
            if (tag == Tag("kern"))
            {
                disableKerning = index == 0;
            }
            features.Add(new FontFeature(tag, index));
        }
        return features.MoveToImmutable();
    }

    private static void ApplyExplicitSettings(ref SortedDictionary<uint, uint>? tags, CssValue value)
    {
        if (value is CssString { Value.Length: 4 } single)
        {
            (tags ??= [])[Tag(single.Value)] = 1;
        }
        else if (value is CssValueList list)
        {
            var items = list.Values;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is CssString { Value.Length: 4 } tag)
                {
                    var index = i + 1 == items.Count ? 1u : items[i + 1] switch
                    {
                        CssKeyword { Name: "off" } => 0u,
                        CssNumber number => uint.CreateSaturating(number.Value),
                        _ => 1u,
                    };
                    (tags ??= [])[Tag(tag.Value)] = index;
                }
            }
        }
    }

    internal static ImmutableArray<FontFeature> FromVariant(string keyword)
    {
        var pair = VariantTags(keyword);
        return pair switch
        {
            <= 0 => [],
            <= uint.MaxValue => [new((uint)pair, 1)],
            _ => [new(unchecked((uint)pair), 1), new((uint)(pair >> 32), 1)],
        };
    }

    private static void AddVariant(ref SortedDictionary<uint, uint>? tags, CssValue value)
    {
        if (value is not CssKeyword { Name: not ("normal" or "none") and var keyword })
        {
            return;
        }

        var enabled = !keyword.StartsWith("no-", StringComparison.Ordinal);
        var pair = VariantTags(enabled ? keyword : keyword.AsSpan(3));
        if (pair > 0)
        {
            (tags ??= [])[unchecked((uint)pair)] = enabled ? 1u : 0u;
            if (pair > uint.MaxValue)
            {
                tags[(uint)(pair >> 32)] = enabled ? 1u : 0u;
            }
        }
    }

    // The CSS value grammar already validated each four-byte tag.
    private static uint Tag(string name) =>
        ((uint)name[0] << 24) | ((uint)name[1] << 16) | ((uint)name[2] << 8) | name[3];

    private static long VariantTags(ReadOnlySpan<char> keyword)
    {
#if STARLING_BLOOD_ENGINE
        var native = Starling.Codecs.BloodNative.CssFontFeatures(keyword);
        if (native != 0)
        {
            return native;
        }
#endif
        return keyword switch
        {
            "common-ligatures" => Tag("liga") | ((long)Tag("clig") << 32),
            "discretionary-ligatures" => Tag("dlig"),
            "historical-ligatures" => Tag("hlig"),
            "contextual" => Tag("calt"),
            "small-caps" => Tag("smcp"),
            "all-small-caps" => Tag("smcp") | ((long)Tag("c2sc") << 32),
            "petite-caps" => Tag("pcap"),
            "all-petite-caps" => Tag("pcap") | ((long)Tag("c2pc") << 32),
            "unicase" => Tag("unic"),
            "titling-caps" => Tag("titl"),
            "historical-forms" => Tag("hist"),
            "lining-nums" => Tag("lnum"),
            "oldstyle-nums" => Tag("onum"),
            "proportional-nums" => Tag("pnum"),
            "tabular-nums" => Tag("tnum"),
            "diagonal-fractions" => Tag("frac"),
            "stacked-fractions" => Tag("afrc"),
            "ordinal" => Tag("ordn"),
            "slashed-zero" => Tag("zero"),
            "jis78" => Tag("jp78"),
            "jis83" => Tag("jp83"),
            "jis90" => Tag("jp90"),
            "jis04" => Tag("jp04"),
            "simplified" => Tag("smpl"),
            "traditional" => Tag("trad"),
            "full-width" => Tag("fwid"),
            "proportional-width" => Tag("pwid"),
            "ruby" => Tag("ruby"),
            "sub" => Tag("subs"),
            "super" => Tag("sups"),
            _ => -1,
        };
    }
}
