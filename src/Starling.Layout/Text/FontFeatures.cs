// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Text;

internal readonly record struct FontFeature(uint Tag, bool Enabled);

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
        SortedDictionary<uint, bool>? tags = null;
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
                (tags ??= [])[Tag("liga")] = false;
                tags[Tag("clig")] = false;
                tags[Tag("dlig")] = false;
                tags[Tag("hlig")] = false;
                tags[Tag("calt")] = false;
            }
            else
            {
                AddVariant(ref tags, value);
            }
        }

        // CSS Fonts 4 §7.2. Explicit settings override high-level features.
        if (style.Get(PropertyId.FontKerning) is CssKeyword { Name: "none" or "normal" } kerning)
        {
            (tags ??= [])[Tag("kern")] = kerning.Name == "normal";
        }

        ApplyExplicitSettings(ref tags, style.Get(PropertyId.FontFeatureSettings));
        return Freeze(tags, out disableKerning);
    }

    internal static ImmutableArray<FontFeature> ApplyDefaults(CssValue defaults,
        ImmutableArray<FontFeature> properties, out bool disableKerning)
    {
        SortedDictionary<uint, bool>? tags = null;
        ApplyExplicitSettings(ref tags, defaults);
        foreach (var property in properties)
        {
            (tags ??= [])[property.Tag] = property.Enabled;
        }

        return Freeze(tags, out disableKerning);
    }

    private static ImmutableArray<FontFeature> Freeze(SortedDictionary<uint, bool>? tags, out bool disableKerning)
    {
        disableKerning = false;
        if (tags is null)
        {
            return [];
        }

        var features = ImmutableArray.CreateBuilder<FontFeature>(tags.Count);
        foreach (var (tag, enabled) in tags)
        {
            if (tag == Tag("kern"))
            {
                disableKerning = !enabled;
            }
            features.Add(new FontFeature(tag, enabled));
        }
        return features.MoveToImmutable();
    }

    private static void ApplyExplicitSettings(ref SortedDictionary<uint, bool>? tags, CssValue value)
    {
        if (value is CssString { Value.Length: 4 } single)
        {
            (tags ??= [])[Tag(single.Value)] = true;
        }
        else if (value is CssValueList list)
        {
            var items = list.Values;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is CssString { Value.Length: 4 } tag)
                {
                    var enabled = i + 1 == items.Count || items[i + 1] is not
                        (CssKeyword { Name: "off" } or CssNumber { Value: 0 });
                    (tags ??= [])[Tag(tag.Value)] = enabled;
                }
            }
        }
    }

    private static void AddVariant(ref SortedDictionary<uint, bool>? tags, CssValue value)
    {
        if (value is not CssKeyword { Name: not ("normal" or "none") and var keyword })
        {
            return;
        }

        var enabled = !keyword.StartsWith("no-", StringComparison.Ordinal);
        var pair = VariantTags(enabled ? keyword : keyword.AsSpan(3));
        if (pair > 0)
        {
            (tags ??= [])[unchecked((uint)pair)] = enabled;
            if (pair > uint.MaxValue)
            {
                tags[(uint)(pair >> 32)] = enabled;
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
