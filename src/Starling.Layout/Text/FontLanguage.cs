// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Text;

internal readonly record struct FontLanguage(string Name, string IsoCode)
{
    // OpenType 1.9.1 language systems that the shaper can request via BCP 47.
    // https://learn.microsoft.com/en-us/typography/opentype/spec/languagetags
    // Each row is a four-character tag, an ISO 639-3 code, then a BCP 47 tag.
    private const int Width = 14;
    private const string Rows =
        "AFK afraf     " + "AMH amham     " + "ARA araar     " + "ASM asmas     " +
        "AZE azeaz     " + "BEL belbe     " + "BEN benbn     " + "BGR bulbg     " +
        "BOS bosbs     " + "BRE brebr     " + "BRM myamy     " + "BSH bakba     " +
        "CAT catca     " + "CSY cescs     " + "DAN danda     " + "DEU deude     " +
        "DRI prsprs    " + "ELL ellel     " + "ENG engen     " + "ESP spaes     " +
        "ETI estet     " + "EUQ euseu     " + "FAR fasfa     " + "FIN finfi     " +
        "FRA frafr     " + "GAL glggl     " + "GUJ gujgu     " + "HAW hawhaw    " +
        "HIN hinhi     " + "HRV hrvhr     " + "HUN hunhu     " + "HYE hyehy     " +
        "IND indid     " + "IRI glega     " + "ISL islis     " + "ITA itait     " +
        "IWR hebhe     " + "JAN jpnja     " + "JII yidyi     " + "KAN kankn     " +
        "KAT katka     " + "KAZ kazkk     " + "KHM khmkm     " + "KOR korko     " +
        "KUR kurku     " + "LAO laolo     " + "LTH litlt     " + "LVI lavlv     " +
        "MAL malml     " + "MAR marmr     " + "MKD mkdmk     " + "MLY msams     " +
        "MNG monmn     " + "NEP nepne     " + "NLD nldnl     " + "NOR nobnb     " +
        "NYN nnonn     " + "PAN panpa     " + "PAS pusps     " + "PLK polpl     " +
        "PTG porpt     " + "ROM ronro     " + "RUS rusru     " + "SKY slksk     " +
        "SLV slvsl     " + "SND sndsd     " + "SNH sinsi     " + "SQI sqisq     " +
        "SRB srpsr     " + "SVE swesv     " + "SWK swasw     " + "SYR syrsyr    " +
        "TAM tamta     " + "TAT tattt     " + "TEL telte     " + "THA thath     " +
        "TIB bodbo     " + "TRK turtr     " + "UKR ukruk     " + "URD urdur     " +
        "UZB uzbuz     " + "VIT vievi     " + "WEL cymcy     " + "YBA yoryo     " +
        "ZHH zhozh-HK  " + "ZHS zhozh-Hans" + "ZHT zhozh-Hant" + "ZHTMzhozh-MO  ";

    internal static FontLanguage? Override(ComputedStyle style)
    {
        if (style.Get(PropertyId.FontLanguageOverride) is not CssString tag)
        {
            return null;
        }

        return FromTag(tag.Value);
    }

    internal static FontLanguage FromTag(string tag)
    {
        // An unmapped or custom tag requests the font's default language.
        var offset = Find(tag);
        return offset < 0
            ? new FontLanguage(string.Empty, string.Empty)
            : ContentTable.Entries[offset / Width];
    }

    // Shaping needs only language identifiers, even on hosts using
    // invariant globalization. Match BCP 47 subtags before ISO aliases.
    internal static FontLanguage? FromContent(string language)
    {
        if (language.Length == 0)
        {
            return null;
        }

        var requested = language.AsSpan();
        if (requested.Equals("zh", StringComparison.OrdinalIgnoreCase)
            || Prefix(requested, "zh-CN") || Prefix(requested, "zh-SG"))
        {
            requested = "zh-Hans";
        }
        else if (Prefix(requested, "zh-TW"))
        {
            requested = "zh-Hant";
        }

        var offset = ContentOffset(requested);
        return offset < 0 ? null : ContentTable.Entries[offset / Width];
    }

    private static class ContentTable
    {
        internal static readonly FontLanguage[] Entries = Create();

        private static FontLanguage[] Create()
        {
            var entries = new FontLanguage[Rows.Length / Width];
            for (var i = 0; i < entries.Length; i++)
            {
                var row = Rows.AsSpan(i * Width, Width);
                entries[i] = new FontLanguage(row[7..].TrimEnd(' ').ToString(), row.Slice(4, 3).ToString());
            }
            return entries;
        }
    }

    private static int ContentOffset(ReadOnlySpan<char> tag)
    {
#if STARLING_BLOOD_ENGINE
        var native = Starling.Codecs.BloodNative.CanvasLanguage(tag, Rows);
        if (native != 0)
        {
            return native - 1;
        }
#endif
        int best = -1, length = 0;
        for (var offset = 0; offset < Rows.Length; offset += Width)
        {
            var row = Rows.AsSpan(offset, Width);
            var name = row[7..].TrimEnd(' ');
            if (name.Length > length && Prefix(tag, name))
            {
                best = offset;
                length = name.Length;
                if (length == tag.Length)
                {
                    return best;
                }
            }
            if (best < 0 && Prefix(tag, row.Slice(4, 3)))
            {
                best = offset;
            }
        }
        return best;
    }

    private static bool Prefix(ReadOnlySpan<char> value, ReadOnlySpan<char> prefix) =>
        value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && (value.Length == prefix.Length || value[prefix.Length] == '-');

    private static int Find(ReadOnlySpan<char> tag)
    {
#if STARLING_BLOOD_ENGINE
        var native = Starling.Codecs.BloodNative.CssFontLanguage(tag, Rows);
        if (native != 0)
        {
            return native - 1;
        }
#endif
        tag = tag.TrimEnd(' ');
        var low = 0;
        var high = Rows.Length / Width;
        while (low < high)
        {
            var mid = (low + high) / 2;
            var offset = mid * Width;
            var order = tag.SequenceCompareTo(Rows.AsSpan(offset, 4).TrimEnd(' '));
            if (order == 0)
            {
                return offset;
            }

            if (order < 0)
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }
        return -1;
    }
}
