// SPDX-License-Identifier: Apache-2.0

namespace Starling.Css.CounterStyle;

public sealed partial class CounterStyleResolver
{
    private readonly record struct EastAsianNumbering(
        string Digits,
        string Units,
        string Negative,
        string Suffix,
        bool KeepInteriorZeroes = false,
        bool OmitLeadingOneInTeens = false,
        bool OmitOneInEveryUnit = false,
        string GroupMarkers = "");

    // CSS Counter Styles 3 §7.1.1, with §7.1.2 grouping for Korean styles.
    private static EastAsianNumbering? EastAsianNumberingFor(string name) => name switch
    {
        "japanese" or "japanese-informal" => new("〇一二三四五六七八九", "十百千", "マイナス", "、", OmitOneInEveryUnit: true),
        "japanese-formal" => new("零壱弐参四伍六七八九", "拾百阡", "マイナス", "、"),
        "korean-hangul" or "korean-hangul-formal" => new("영일이삼사오육칠팔구", "십백천", "마이너스 ", ", ", GroupMarkers: "만억"),
        "korean-hanja" or "korean-hanja-informal" => new("零一二三四五六七八九", "十百千", "마이너스 ", ", ", OmitOneInEveryUnit: true, GroupMarkers: "萬億"),
        "korean-hanja-formal" => new("零壹貳參四五六七八九", "拾百仟", "마이너스 ", ", ", GroupMarkers: "萬億"),
        "simp-chinese" or "simp-chinese-informal"
            => new("零一二三四五六七八九", "十百千", "负", "、", KeepInteriorZeroes: true, OmitLeadingOneInTeens: true),
        "simp-chinese-formal" => new("零壹贰叁肆伍陆柒捌玖", "拾佰仟", "负", "、", KeepInteriorZeroes: true),
        "trad-chinese" or "trad-chinese-informal" or "cjk-ideographic"
            => new("零一二三四五六七八九", "十百千", "負", "、", KeepInteriorZeroes: true, OmitLeadingOneInTeens: true),
        "trad-chinese-formal" => new("零壹貳參肆伍陸柒捌玖", "拾佰仟", "負", "、", KeepInteriorZeroes: true),
        _ => null,
    };

    private static bool InEastAsianRange(EastAsianNumbering style, int value)
        => style.GroupMarkers.Length != 0 || value is >= -9999 and <= 9999;

    private static string RenderEastAsian(EastAsianNumbering style, long magnitude)
    {
        if (magnitude == 0)
        {
            return style.Digits[0].ToString();
        }

        // A signed 32-bit counter can have at most three groups. A group
        // takes up to seven characters, plus a marker and a separator.
        Span<char> result = stackalloc char[3 * 9];
        if (style.GroupMarkers.Length == 0)
        {
            var end = WriteEastAsianGroup(style, (int)magnitude, result);
            return new string(result[..end]);
        }

        const int groupBase = 10_000;
        var length = 0;
        for (int divisor = groupBase * groupBase, group = 2; divisor >= 1; divisor /= groupBase, group--)
        {
            var value = (int)(magnitude / divisor % groupBase);
            if (value == 0)
            {
                continue;
            }

            if (length > 0)
            {
                result[length++] = ' ';
            }

            // The informal Hanja style omits 一 before 萬 when that group is one.
            if (group != 1 || value != 1 || !style.OmitOneInEveryUnit)
            {
                length += WriteEastAsianGroup(style, value, result[length..]);
            }

            if (group != 0)
            {
                result[length++] = style.GroupMarkers[group - 1];
            }
        }

        return new string(result[..length]);
    }

    private static int WriteEastAsianGroup(EastAsianNumbering style, int magnitude, Span<char> result)
    {
        var length = 0;
        var hasInteriorZero = false;
        for (int place = 1000, unit = 2; place >= 1; place /= 10, unit--)
        {
            var digit = magnitude / place % 10;
            if (digit == 0)
            {
                hasInteriorZero |= length != 0;
                continue;
            }

            if (style.KeepInteriorZeroes && hasInteriorZero)
            {
                result[length++] = style.Digits[0];
            }

            var omitOne = digit == 1 && unit >= 0
                && (style.OmitOneInEveryUnit || (style.OmitLeadingOneInTeens && magnitude is >= 10 and <= 19));
            if (!omitOne)
            {
                result[length++] = style.Digits[digit];
            }

            if (unit >= 0)
            {
                result[length++] = style.Units[unit];
            }

            hasInteriorZero = false;
        }

        return length;
    }
}
