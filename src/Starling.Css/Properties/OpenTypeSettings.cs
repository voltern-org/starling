// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Properties;

internal static class OpenTypeSettings
{
    // FontVariation uses single precision. Keep the limit within its six
    // guaranteed decimal digits so it round-trips through CSSOM.
    internal static readonly double AxisLimit =
        double.Parse(float.MaxValue.ToString("G6", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    internal static double Coordinate(double value)
    {
        if (Math.Abs(value) <= AxisLimit)
        {
            return value;
        }
#if STARLING_BLOOD_ENGINE
        Span<double> values = [value, AxisLimit];
        if (Starling.Codecs.BloodNative.TryCssFontAdjust(values, 4))
        {
            return values[0];
        }
#endif
        return double.IsNaN(value) ? 0 : Math.Clamp(value, -AxisLimit, AxisLimit);
    }

    // The value grammar validates the component structure. The tag type
    // adds length and character constraints to its <string> production.
    internal static bool ValidTags(string name, IReadOnlyList<CssComponentValue> components)
    {
        if (name is not ("font-feature-settings" or "font-variation-settings" or "font-language-override"))
        {
            return true;
        }

        foreach (var component in components)
        {
            if (component is CssTokenValue { Token: { Type: CssTokenType.String, Value: var value } }
                && Tag(value, name == "font-language-override") < 0)
            {
                return false;
            }
        }

        return true;
    }

    internal static int Tag(string value, bool language = false)
    {
        if (value.Length == 0)
        {
            return -1;
        }
#if STARLING_BLOOD_ENGINE
        var native = Starling.Codecs.BloodNative.CssOpenTypeTag(value, language ? 1 : 0);
        if (native != 0)
        {
            return native;
        }
#endif
        if (value.Length > 4 || (!language && value.Length != 4))
        {
            return -1;
        }

        var key = 0;
        for (var i = 0; i < 4; i++)
        {
            var c = i < value.Length ? value[i] : ' ';
            if (c is < ' ' or > '~')
            {
                return -1;
            }

            key = (key << 8) | c;
        }

        return key;
    }

    // CSS Fonts 4 §7.2: leading spaces matter. At least one character
    // must remain in a language-system string after removing padding.
    internal static CssString Language(CssString value)
    {
        var trimmed = value.Value.TrimEnd(' ');
        return trimmed.Length == value.Value.Length ? value : new CssString(trimmed.Length == 0 ? " " : trimmed);
    }

    // Feature settings permit on, off, and an omitted value. Keep the
    // authored sequence and duplicate tags in specified style.
    internal static CssValue SpecifiedFeatures(CssValue value)
    {
        if (value is not CssValueList list)
        {
            return value;
        }

        var result = new List<CssValue>(list.Values.Count);
        foreach (var item in list.Values)
        {
            if (item is not (CssKeyword { Name: "on" } or CssNumber { Value: 1 }))
            {
                result.Add(item is CssKeyword { Name: "off" } ? new CssNumber(0) : item);
            }
        }

        return result.Count == 1 ? result[0] : new CssValueList(result);
    }

    // Both computed settings are maps. Later declarations of a given tag
    // replace earlier entries and CSSOM lists tags in ascending byte order.
    internal static CssValue Compute(CssValue value, bool variation)
    {
        if (value is not CssValueList list)
        {
            return value;
        }

        var items = list.Values;
        if (items is [CssString single, CssNumber amount])
        {
            if (variation)
            {
                var coordinate = Coordinate(amount.Value);
                return coordinate == amount.Value ? value : new CssValueList([single, new CssNumber(coordinate)]);
            }

            if (amount.Value >= 0 && amount.Value != 1 && amount.Value == Math.Floor(amount.Value))
            {
                return value;
            }

            if (amount.Value == 1)
            {
                return single;
            }
        }

        if (variation && OrderedAxes(items))
        {
            return value;
        }

        var map = new SortedDictionary<int, (CssString Tag, CssValue? Setting)>();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not CssString tag)
            {
                continue;
            }

            var setting = i + 1 < items.Count ? items[i + 1] : null;
            if (variation && setting is CssNumber coordinate)
            {
                setting = new CssNumber(Coordinate(coordinate.Value));
            }
            else if (!variation)
            {
                setting = setting switch
                {
                    CssKeyword { Name: "off" } => new CssNumber(0),
                    CssNumber number => new CssNumber(Math.Max(0, Math.Floor(number.Value + 0.5))),
                    _ => null,
                };
                if (setting is CssNumber { Value: 1 })
                {
                    setting = null;
                }
            }

            map[Tag(tag.Value)] = (tag, setting);
        }

        var result = new List<CssValue>(items.Count);
        foreach (var (tag, setting) in map.Values)
        {
            if (result.Count > 0)
            {
                result.Add(new CssKeyword(""));
            }

            result.Add(tag);
            if (setting is not null)
            {
                result.Add(setting);
            }
        }

        return result.Count == 1 ? result[0] : new CssValueList(result);
    }

    // Computed keyframes visit this path on every animation sample.
    private static bool OrderedAxes(IReadOnlyList<CssValue> items)
    {
        string? previous = null;
        for (var i = 0; i + 1 < items.Count; i += 3)
        {
            if (items[i] is not CssString tag || items[i + 1] is not CssNumber coordinate
                || !(Math.Abs(coordinate.Value) <= AxisLimit)
                || (i > 0 && items[i - 1] is not CssKeyword { Name: "" })
                || string.CompareOrdinal(previous, tag.Value) >= 0)
            {
                return false;
            }

            previous = tag.Value;
        }

        return items.Count % 3 == 2;
    }
}
