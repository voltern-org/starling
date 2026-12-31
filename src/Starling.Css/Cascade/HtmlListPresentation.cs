// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Dom;

namespace Starling.Css.Cascade;

/// <summary>HTML rendering §15.3.7. Convert list attributes to declarations before the author cascade.</summary>
internal static class HtmlListPresentation
{
    // These tags and the integer bias match html_lists.blood.
    internal enum Kind
    {
        Start = 1,
        Value,
        Ordered,
        Unordered,
        Item,
    }

    internal static string? Reset(string start, bool reversed)
    {
        var value = Number(Kind.Start, start, reversed);
        if (value is null)
        {
            return reversed ? "counter-reset: reversed(list-item)" : null;
        }

        var name = reversed ? "reversed(list-item)" : "list-item";
        return FormattableString.Invariant($"counter-reset: {name} {value}");
    }

    internal static string? Set(string text)
        => Number(Kind.Value, text, reversed: false) is { } value
            ? FormattableString.Invariant($"counter-set: list-item {value}") : null;

    private static int? Number(Kind kind, string text, bool reversed)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.HtmlListHint((int)kind, text, reversed) is { } code)
        {
            return code is > 0 and <= 4294967296L ? (int)(code - 2147483649L) : null;
        }
#endif
        if (ReflectedAttributes.ParseInteger(text) is not { } parsed)
        {
            return null;
        }
        if (kind == Kind.Start)
        {
            parsed += reversed ? 1 : -1;
        }
        return (int)Math.Clamp(parsed, int.MinValue, int.MaxValue);
    }

    internal static string? Type(Kind kind, string value)
    {
#if STARLING_BLOOD_ENGINE
        var style = Starling.Codecs.BloodNative.HtmlListHint((int)kind, value, reversed: false) ?? TypeCode(kind, value);
#else
        var style = TypeCode(kind, value);
#endif
        return style switch
        {
            1 => "list-style-type: decimal",
            2 => "list-style-type: lower-alpha",
            3 => "list-style-type: upper-alpha",
            4 => "list-style-type: lower-roman",
            5 => "list-style-type: upper-roman",
            6 => "list-style-type: none",
            7 => "list-style-type: disc",
            8 => "list-style-type: circle",
            9 => "list-style-type: square",
            _ => null,
        };
    }

    private static int TypeCode(Kind kind, string value)
    {
        if (kind is Kind.Ordered or Kind.Item && value.Length == 1)
        {
            return value[0] switch
            {
                '1' => 1,
                'a' => 2,
                'A' => 3,
                'i' => 4,
                'I' => 5,
                _ => 0,
            };
        }
        if (kind is Kind.Unordered or Kind.Item)
        {
            if (Ascii.EqualsIgnoreCase(value, "none"))
            {
                return 6;
            }
            if (Ascii.EqualsIgnoreCase(value, "disc"))
            {
                return 7;
            }
            if (Ascii.EqualsIgnoreCase(value, "circle"))
            {
                return 8;
            }
            if (Ascii.EqualsIgnoreCase(value, "square"))
            {
                return 9;
            }
        }
        return 0;
    }
}
