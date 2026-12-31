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
            : new FontLanguage(Rows.AsSpan(offset + 7, Width - 7).TrimEnd(' ').ToString(), Rows.Substring(offset + 4, 3));
    }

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
