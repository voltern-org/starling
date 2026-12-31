// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Globalization;
using System.Numerics;
using System.Text;
using Starling.Common.Text;

namespace Starling.Dom;

/// <summary>The value mode of an input type (HTML §4.10.5.4).</summary>
public enum InputValueMode
{
    Unknown = 0,
    Value,
    Default,
    DefaultOn,
    Filename,
}

/// <summary>
/// The per-type rules of the input element: type keywords, value modes, value
/// sanitization, and the conversions between strings, numbers and dates (HTML §4.10.5.1
/// and the microsyntaxes of §2.3.4 and §2.3.5).
/// </summary>
public static partial class HtmlInputTypes
{
    private const double MsPerDay = 86_400_000;
    private const double MsPerMinute = 60_000;

    internal enum EnterAction { None, Field, DefaultButton, Activate = 4 }

    // The low five bits of starling_html_input_state index these keywords from one.
    private static readonly string[] StateKeywords =
    [
        "hidden", "text", "search", "tel", "url", "email", "password", "date", "month", "week", "time",
        "datetime-local", "number", "range", "color", "checkbox", "radio", "file", "submit", "image", "reset", "button",
    ];

    private static readonly FrozenSet<string> Keywords = StateKeywords.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The type state keyword. A missing or unknown type attribute is the Text state.</summary>
    public static string TypeOf(Element input) => TypeKeyword(input.GetAttributeNS(null, "type"));

    /// <summary>The type state keyword of a type attribute value.</summary>
    public static string TypeKeyword(string? raw) => State(raw).Keyword;

    internal static EnterAction OnEnter(Element input) => State(input.GetAttributeNS(null, "type")).Action;

    // HTML §4.10.5. Only these historical states show a picker on synthetic activation.
    internal static bool ShowsPickerOnClick(string type) => type is "file" or "color";

    private static (string Keyword, EnterAction Action) State(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length > "datetime-local".Length)
        {
            return ("text", EnterAction.Field);
        }

#if STARLING_BLOOD_ENGINE
        var state = Starling.Codecs.BloodNative.HtmlInputState(raw);
        var index = (state & 31) - 1;
        if ((uint)index < (uint)StateKeywords.Length)
        {
            return (StateKeywords[index], (EnterAction)(state >> 5));
        }
#endif

        var keyword = Ascii.IsValid(raw) && Keywords.TryGetValue(raw, out var known) ? known : "text";
        var action = keyword switch
        {
            "text" or "search" or "tel" or "url" or "email" or "password" or "number" => EnterAction.Field,
            "date" or "month" or "week" or "time" or "datetime-local" or "range" or "checkbox" or "radio" => EnterAction.DefaultButton,
            "submit" or "image" or "reset" or "button" => EnterAction.Activate,
            _ => EnterAction.None,
        };
        return (keyword, action);
    }

    public static InputValueMode ValueMode(string type) => type switch
    {
        "hidden" or "submit" or "image" or "reset" or "button" => InputValueMode.Default,
        "checkbox" or "radio" => InputValueMode.DefaultOn,
        "file" => InputValueMode.Filename,
        _ => InputValueMode.Value,
    };

    /// <summary>The types whose selection API members apply.</summary>
    public static bool SupportsSelection(string type) => type is "text" or "search" or "url" or "tel" or "password";

    public static bool SupportsValueAsNumber(string type) =>
        type is "date" or "month" or "week" or "time" or "datetime-local" or "number" or "range";

    public static bool SupportsValueAsDate(string type) => type is "date" or "month" or "week" or "time";

    public static bool SupportsRequired(string type) => type is not ("hidden" or "range" or "color" or "submit" or "image" or "reset" or "button");

    public static bool SupportsReadOnly(string type) =>
        type is "text" or "search" or "url" or "tel" or "email" or "password" or "date" or "month" or "week" or "time" or "datetime-local" or "number";

    public static bool SupportsLength(string type) => type is "text" or "search" or "url" or "tel" or "email" or "password";

    public static bool SupportsPattern(string type) => SupportsLength(type);

    public static bool SupportsList(string type) =>
        type is not ("hidden" or "password" or "checkbox" or "radio" or "file" or "submit" or "image" or "reset" or "button");

    /// <summary>The value sanitization algorithm of <paramref name="type"/>.</summary>
    public static string Sanitize(Element input, string type, string value)
    {
        switch (type)
        {
            case "text" or "search" or "tel" or "password":
                return StripNewlines(value);
            case "url":
                return StripNewlines(value).Trim(AsciiWhitespace);
            case "email":
                if (!input.HasAttribute("multiple"))
                {
                    return StripNewlines(value).Trim(AsciiWhitespace);
                }

                var parts = value.Split(',');
                for (var i = 0; i < parts.Length; i++)
                {
                    parts[i] = parts[i].Trim(AsciiWhitespace);
                }

                return string.Join(',', parts);
            case "number":
                return IsValidFloat(value) ? value : "";
            case "range":
                return SanitizeRange(input, value);
            case "color":
                if (input.OwnerDocument?.OutsideTemplates().SerializeInputColor is { } serialize)
                {
                    return serialize(value, input.HasAttribute("alpha"),
                        Ascii.EqualsIgnoreCase(input.GetAttribute("colorspace").AsSpan(), "display-p3"));
                }

                return IsSimpleColor(value) ? value.ToLowerInvariant() : "#000000";
            case "date":
                return ParseDate(value) is not null ? value : "";
            case "month":
                return ParseMonth(value) is not null ? value : "";
            case "week":
                return ParseWeek(value) is not null ? value : "";
            case "time":
                return ParseTime(value) is not null ? value : "";
            case "datetime-local":
                return ParseLocalDateTime(value) is { } ms ? SerializeLocalDateTime(ms) : "";
            default:
                return value;
        }
    }

    internal static readonly char[] AsciiWhitespace = [' ', '\t', '\n', '\f', '\r'];

    internal static string StripNewlines(string value) =>
        HtmlDocumentMembers.NormalizeLineEndings(value, HtmlLineEnding.Strip);

    private static bool IsSimpleColor(string value) =>
        value.Length == 7 && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    private enum NumberForm { Rejected = -1, Incomplete = 1, Valid = 2, EmptyFraction = 3 }

    /// <summary>HTML §2.3.4.3: a valid floating-point number.</summary>
    public static bool IsValidFloat(string value) => TryValidFloat(value, out _);

    internal static bool TryValidFloat(ReadOnlySpan<char> value, out double number)
    {
        number = 0;
#if STARLING_BLOOD_ENGINE
        var valid = Starling.Codecs.BloodNative.HtmlResourceType(value, mode: 5) is { } parsed
            ? parsed == 1 : ManagedNumberForm(value) == NumberForm.Valid;
#else
        var valid = ManagedNumberForm(value) == NumberForm.Valid;
#endif
        return valid && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
            && double.IsFinite(number);
    }

    // HTML §4.10.5.1.13. Preserve the editing buffer while it differs from the value.
    // An empty fraction after digits can be converted even before its first digit arrives.
    internal static bool TryNumberEdit(string text, out string value)
    {
#if STARLING_BLOOD_ENGINE
        var parsed = Starling.Codecs.BloodNative.HtmlNumberEdit(text);
        var form = parsed == 0 ? ManagedNumberForm(text) : (NumberForm)parsed;
#else
        var form = ManagedNumberForm(text);
#endif
        value = "";
        if (form is NumberForm.Rejected or NumberForm.Incomplete)
        {
            return form == NumberForm.Incomplete;
        }
        if (form == NumberForm.EmptyFraction)
        {
            text = text.Remove(text.IndexOf('.'), 1);
        }
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number))
        {
            value = text;
        }
        return true;
    }

    private static NumberForm ManagedNumberForm(ReadOnlySpan<char> text)
    {
        var i = text is ['-', ..] ? 1 : 0;
        var start = i;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
        {
            i++;
        }
        var digits = i > start;
        var emptyFraction = false;
        if (i < text.Length && text[i] == '.')
        {
            start = ++i;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                i++;
            }
            emptyFraction = start == i;
            digits |= !emptyFraction;
        }
        if (!digits)
        {
            return i == text.Length ? NumberForm.Incomplete : NumberForm.Rejected;
        }
        if (i < text.Length && text[i] is 'e' or 'E')
        {
            i++;
            if (i < text.Length && text[i] is '+' or '-')
            {
                i++;
            }
            if (i == text.Length)
            {
                return NumberForm.Incomplete;
            }
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                i++;
            }
        }
        return i != text.Length ? NumberForm.Rejected
            : emptyFraction ? NumberForm.EmptyFraction : NumberForm.Valid;
    }

    /// <summary>HTML §2.3.4.3: the rules for parsing floating-point number values. Leading
    /// whitespace and trailing garbage are allowed.</summary>
    public static double? ParseFloat(string? input)
    {
        if (input is null)
        {
            return null;
        }

        var s = input.AsSpan().TrimStart(AsciiWhitespace);
        var start = 0;
        if (s.Length > 0 && (s[0] == '-' || s[0] == '+'))
        {
            start = 1;
        }

        var i = start;
        var digits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            i++;
            digits++;
        }

        if (i < s.Length && s[i] == '.' && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1]))
        {
            i++;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
                digits++;
            }
        }

        if (digits == 0)
        {
            return null;
        }

        if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
        {
            var j = i + 1;
            if (j < s.Length && (s[j] == '-' || s[j] == '+'))
            {
                j++;
            }

            if (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                while (j < s.Length && char.IsAsciiDigit(s[j]))
                {
                    j++;
                }

                i = j;
            }
        }

        var text = s[..i];
        if (text[0] == '+')
        {
            text = text[1..];
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) && double.IsFinite(result) ? result : null;
    }

    /// <summary>HTML §2.3.4.3: the best representation of a number as a floating-point number,
    /// which is the ECMAScript Number::toString form.</summary>
    public static string FormatFloat(double value) => EcmaNumber.ToString(value);

    // ---- dates and times (HTML §2.3.5) -------------------------------------------------

    private static bool TryDigits(ReadOnlySpan<char> s, ref int pos, int min, int max, out int value)
    {
        var start = pos;
        while (pos < s.Length && pos - start < max && char.IsAsciiDigit(s[pos]))
        {
            pos++;
        }

        value = 0;
        if (pos - start < min)
        {
            return false;
        }

        return int.TryParse(s[start..pos], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool Expect(ReadOnlySpan<char> s, ref int pos, char c)
    {
        if (pos < s.Length && s[pos] == c)
        {
            pos++;
            return true;
        }

        return false;
    }

    private static bool IsLeap(int year) => (year % 4 == 0 && year % 100 != 0) || year % 400 == 0;

    private static int DaysInMonth(int year, int month) => month switch
    {
        2 => IsLeap(year) ? 29 : 28,
        4 or 6 or 9 or 11 => 30,
        _ => 31,
    };

    private static bool TryYearMonth(ReadOnlySpan<char> s, ref int pos, out int year, out int month)
    {
        month = 0;
        if (!TryDigits(s, ref pos, 4, 9, out year) || year <= 0 || !Expect(s, ref pos, '-') || !TryDigits(s, ref pos, 2, 2, out month))
        {
            return false;
        }

        return month is >= 1 and <= 12;
    }

    private static bool TryDate(ReadOnlySpan<char> s, ref int pos, out int year, out int month, out int day)
    {
        day = 0;
        if (!TryYearMonth(s, ref pos, out year, out month) || !Expect(s, ref pos, '-') || !TryDigits(s, ref pos, 2, 2, out day))
        {
            return false;
        }

        return day >= 1 && day <= DaysInMonth(year, month);
    }

    private static bool TryTime(ReadOnlySpan<char> s, ref int pos, out double ms)
    {
        ms = 0;
        if (!TryDigits(s, ref pos, 2, 2, out var hour) || hour > 23 || !Expect(s, ref pos, ':')
            || !TryDigits(s, ref pos, 2, 2, out var minute) || minute > 59)
        {
            return false;
        }

        double seconds = 0;
        if (Expect(s, ref pos, ':'))
        {
            if (!TryDigits(s, ref pos, 2, 2, out var whole) || whole > 59)
            {
                return false;
            }

            seconds = whole;
            if (Expect(s, ref pos, '.'))
            {
                var start = pos;
                if (!TryDigits(s, ref pos, 1, 3, out var fraction))
                {
                    return false;
                }

                seconds += fraction / Math.Pow(10, pos - start);
            }
        }

        ms = ((hour * 60.0) + minute) * MsPerMinute + Math.Round(seconds * 1000);
        return true;
    }

    // Days from 1970-01-01 in the proleptic Gregorian calendar, for any year.
    private static double DaysFromCivil(long year, int month, int day)
    {
        year -= month <= 2 ? 1 : 0;
        var era = (year >= 0 ? year : year - 399) / 400;
        var yoe = year - (era * 400);
        var doy = ((153 * (month + (month > 2 ? -3 : 9))) + 2) / 5 + day - 1;
        var doe = (yoe * 365) + (yoe / 4) - (yoe / 100) + doy;
        return (era * 146097) + doe - 719468;
    }

    private static (long Year, int Month, int Day) CivilFromDays(long z)
    {
        z += 719468;
        var era = (z >= 0 ? z : z - 146096) / 146097;
        var doe = z - (era * 146097);
        var yoe = (doe - (doe / 1460) + (doe / 36524) - (doe / 146096)) / 365;
        var y = yoe + (era * 400);
        var doy = doe - ((365 * yoe) + (yoe / 4) - (yoe / 100));
        var mp = ((5 * doy) + 2) / 153;
        var d = (int)(doy - (((153 * mp) + 2) / 5) + 1);
        var m = (int)(mp < 10 ? mp + 3 : mp - 9);
        return (y + (m <= 2 ? 1 : 0), m, d);
    }

    private static bool Complete(ReadOnlySpan<char> s, int pos) => pos == s.Length;

    /// <summary>A valid date string as milliseconds since the epoch at UTC midnight.</summary>
    public static double? ParseDate(string value)
    {
        var s = value.AsSpan();
        var pos = 0;
        return TryDate(s, ref pos, out var y, out var m, out var d) && Complete(s, pos) ? DaysFromCivil(y, m, d) * MsPerDay : null;
    }

    /// <summary>A valid month string as months since January 1970.</summary>
    public static double? ParseMonth(string value)
    {
        var s = value.AsSpan();
        var pos = 0;
        return TryYearMonth(s, ref pos, out var y, out var m) && Complete(s, pos) ? ((y - 1970) * 12.0) + (m - 1) : null;
    }

    /// <summary>A valid week string as milliseconds since the epoch at the start of its Monday.</summary>
    public static double? ParseWeek(string value)
    {
        var s = value.AsSpan();
        var pos = 0;
        if (!TryDigits(s, ref pos, 4, 9, out var year) || year <= 0 || !Expect(s, ref pos, '-') || !Expect(s, ref pos, 'W')
            || !TryDigits(s, ref pos, 2, 2, out var week) || !Complete(s, pos))
        {
            return null;
        }

        if (week < 1 || week > WeeksInYear(year))
        {
            return null;
        }

        return (Week1Monday(year) + ((week - 1) * 7.0)) * MsPerDay;
    }

    // ISO 8601: week 1 holds the year's first Thursday.
    private static double Week1Monday(long year)
    {
        var jan4 = DaysFromCivil(year, 1, 4);
        var weekday = Mod(jan4 + 3, 7); // 0 = Monday; 1970-01-01 was a Thursday.
        return jan4 - weekday;
    }

    private static int WeeksInYear(long year) => (int)((Week1Monday(year + 1) - Week1Monday(year)) / 7);

    private static double Mod(double a, double b)
    {
        // Subtracting whole days loses the time of day for large millisecond values.
        var remainder = a % b;
        return remainder < 0 ? remainder + b : remainder;
    }

    /// <summary>A valid time string as milliseconds since midnight.</summary>
    public static double? ParseTime(string value)
    {
        var s = value.AsSpan();
        var pos = 0;
        return TryTime(s, ref pos, out var ms) && Complete(s, pos) ? ms : null;
    }

    /// <summary>A valid local date and time string as milliseconds since the epoch, read as UTC.</summary>
    public static double? ParseLocalDateTime(string value)
    {
        var s = value.AsSpan();
        var pos = 0;
        if (!TryDate(s, ref pos, out var y, out var m, out var d) || pos >= s.Length || (s[pos] != 'T' && s[pos] != ' '))
        {
            return null;
        }

        pos++;
        return TryTime(s, ref pos, out var ms) && Complete(s, pos) ? (DaysFromCivil(y, m, d) * MsPerDay) + ms : null;
    }

    private static string Year(long year) => year.ToString("0000", CultureInfo.InvariantCulture);

    private static string SerializeDate(double ms)
    {
        var (y, m, d) = CivilFromDays((long)Math.Floor(ms / MsPerDay));
        return $"{Year(y)}-{m:00}-{d:00}";
    }

    // The shortest valid time string: seconds and milliseconds only when not zero.
    private static string SerializeTime(double ms)
    {
        var total = (long)Mod(Math.Round(ms), MsPerDay);
        var hour = total / 3_600_000;
        var minute = total / 60_000 % 60;
        var second = total / 1000 % 60;
        var milli = total % 1000;
        var text = FormattableString.Invariant($"{hour:00}:{minute:00}");
        if (second != 0 || milli != 0)
        {
            text += FormattableString.Invariant($":{second:00}");
            if (milli != 0)
            {
                text += FormattableString.Invariant($".{milli:000}").TrimEnd('0');
            }
        }

        return text;
    }

    private static string SerializeLocalDateTime(double ms) =>
        SerializeDate(ms) + "T" + SerializeTime(Mod(ms, MsPerDay));

    private static string? SerializeWeek(double ms)
    {
        var days = Math.Floor(ms / MsPerDay);
        var (y, _, _) = CivilFromDays((long)days);
        for (var year = y + 1; year >= y - 1; year--)
        {
            var monday = Week1Monday(year);
            if (days >= monday)
            {
                var week = (int)((days - monday) / 7) + 1;
                return year > 0 ? $"{Year(year)}-W{week:00}" : null;
            }
        }

        return null;
    }

    /// <summary>The number that the value string represents, or null when it does not parse.</summary>
    public static double? StringToNumber(string type, string value) => type switch
    {
        "number" or "range" => IsValidFloat(value) ? double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture) : null,
        "date" => ParseDate(value),
        "month" => ParseMonth(value),
        "week" => ParseWeek(value),
        "time" => ParseTime(value),
        "datetime-local" => ParseLocalDateTime(value),
        _ => null,
    };

    /// <summary>The value string that represents <paramref name="number"/>, or null when the
    /// number is outside what the type can express.</summary>
    public static string? NumberToString(string type, double number)
    {
        if (!double.IsFinite(number))
        {
            return null;
        }

        switch (type)
        {
            case "number" or "range":
                return FormatFloat(number);
            case "date":
                return CivilFromDays((long)Math.Floor(number / MsPerDay)).Year > 0 ? SerializeDate(number) : null;
            case "month":
                {
                    var months = (long)Math.Floor(number);
                    var year = 1970 + (long)Math.Floor(months / 12.0);
                    var month = (int)Mod(months, 12) + 1;
                    return year > 0 ? $"{Year(year)}-{month:00}" : null;
                }
            case "week":
                return SerializeWeek(number);
            case "time":
                return SerializeTime(number);
            case "datetime-local":
                return CivilFromDays((long)Math.Floor(number / MsPerDay)).Year > 0 ? SerializeLocalDateTime(number) : null;
            default:
                return null;
        }
    }

    /// <summary>The value as a time value for valueAsDate: milliseconds since the epoch.</summary>
    public static double? StringToDate(string type, string value) => type switch
    {
        "date" => ParseDate(value),
        "week" => ParseWeek(value),
        "time" => ParseTime(value),
        "month" => ParseMonth(value) is { } months ? MonthToMs(months) : null,
        _ => null,
    };

    /// <summary>The value string for a valueAsDate time value.</summary>
    public static string? DateToString(string type, double ms) => type switch
    {
        "month" => NumberToString(type, MonthsFromMs(ms)),
        "time" => SerializeTime(Mod(ms, MsPerDay)),
        _ => NumberToString(type, ms),
    };

    private static double MonthToMs(double months)
    {
        var year = 1970 + (long)Math.Floor(months / 12);
        var month = (int)Mod(months, 12) + 1;
        return DaysFromCivil(year, month, 1) * MsPerDay;
    }

    private static double MonthsFromMs(double ms)
    {
        var (y, m, _) = CivilFromDays((long)Math.Floor(ms / MsPerDay));
        return ((y - 1970) * 12.0) + (m - 1);
    }

    // ---- range, min, max and step (HTML §4.10.5.3.7 and §4.10.5.3.8) -----------------

    public static double? Minimum(Element input, string type) =>
        ParseLimit(input, type, "min") ?? (type == "range" ? 0 : null);

    public static double? Maximum(Element input, string type) =>
        ParseLimit(input, type, "max") ?? (type == "range" ? 100 : null);

    private static double? ParseLimit(Element input, string type, string attribute) =>
        input.GetAttribute(attribute) is { } raw ? StringToNumber(type, raw) : null;

    private static (double Step, double Scale)? DefaultStep(string type) => type switch
    {
        "date" => (1, MsPerDay),
        "month" => (1, 1),
        "week" => (1, 7 * MsPerDay),
        "time" or "datetime-local" => (60, 1000),
        "number" or "range" => (1, 1),
        _ => null,
    };

    /// <summary>The default step in the type's units, which user stepping uses when step is "any".</summary>
    internal static double DefaultStepValue(string type) => DefaultStep(type) is var (step, scale) ? step * scale : 1;

    /// <summary>The allowed value step, or null when the type has no step or step is "any".</summary>
    public static double? AllowedStep(Element input, string type)
    {
        if (DefaultStep(type) is not var (step, scale))
        {
            return null;
        }

        var raw = input.GetAttribute("step");
        if (raw is not null)
        {
            if (raw.Equals("any", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (ParseFloat(raw) is { } parsed && parsed > 0)
            {
                if (type is "date" or "month" or "week")
                {
                    parsed = Math.Round(parsed);
                    parsed = parsed == 0 ? 1 : parsed;
                }

                var scaled = parsed * scale;
                return double.IsFinite(scaled) ? scaled : step * scale;
            }
        }

        return step * scale;
    }

    public static double StepBase(Element input, string type)
    {
        if (input.GetAttribute("min") is { } min && StringToNumber(type, min) is { } fromMin)
        {
            return fromMin;
        }

        if (input.GetAttribute("value") is { } value && StringToNumber(type, value) is { } fromValue)
        {
            return fromValue;
        }

        return type == "week" ? -259_200_000 : 0;
    }

    // HTML §4.10.5.3.8 requires integral multiples. Dividing doubles can lose the
    // entire remainder when the step is small compared with the value.
    internal readonly struct StepPosition
    {
        private readonly BigInteger _floor;
        private readonly BigInteger _step;
        private readonly BigInteger _remainder;
        private readonly int _exponent;

        public StepPosition(double value, double stepBase, double step)
        {
            var number = Parts(value);
            var basis = Parts(stepBase);
            var interval = Parts(step);
            _exponent = Math.Min(number.Exponent, Math.Min(basis.Exponent, interval.Exponent));
            var scaled = number.Digits * BigInteger.Pow(10, number.Exponent - _exponent);
            var origin = basis.Digits * BigInteger.Pow(10, basis.Exponent - _exponent);
            _step = interval.Digits * BigInteger.Pow(10, interval.Exponent - _exponent);
            _remainder = (scaled - origin) % _step;
            if (_remainder.Sign < 0)
            {
                _remainder += _step;
            }

            _floor = scaled - _remainder;
        }

        public bool Aligned => _remainder.IsZero;
        public double Floor => Offset(0);
        public double Ceiling => Offset(Aligned ? 0 : 1);
        public double Nearest => Offset(_remainder * 2 < _step ? 0 : 1);

        public double Offset(long count)
        {
            var units = _floor + _step * count;
            return _exponent == 0 && units >= long.MinValue && units <= long.MaxValue
                ? (long)units
                : double.Parse(FormattableString.Invariant($"{units}e{_exponent}"), CultureInfo.InvariantCulture);
        }

        // Scale the shortest round-trip decimal, not the binary approximation.
        private static (long Digits, int Exponent) Parts(double number)
        {
            if (double.IsInteger(number) && Math.Abs(number) < 1e16)
            {
                return ((long)number, 0);
            }

            var text = number.ToString("R", CultureInfo.InvariantCulture).AsSpan();
            var e = text.IndexOf('E');
            var exponent = 0;
            if (e >= 0)
            {
                exponent = int.Parse(text[(e + 1)..], CultureInfo.InvariantCulture);
                text = text[..e];
            }

            var point = text.IndexOf('.');
            if (point >= 0)
            {
                exponent -= text.Length - point - 1;
            }

            long digits = 0;
            foreach (var c in text)
            {
                if (char.IsAsciiDigit(c))
                {
                    digits = digits * 10 + (c - '0');
                }
            }

            return (number < 0 ? -digits : digits, exponent);
        }
    }

    internal static double Midpoint(double min, double max)
    {
        var sum = min + max;
        return double.IsFinite(sum) ? sum / 2 : min / 2 + max / 2;
    }

    private static string SanitizeRange(Element input, string value)
    {
        var min = Minimum(input, "range") ?? 0;
        var max = Maximum(input, "range") ?? 100;
        if (max < min)
        {
            max = min;
        }

        var valid = IsValidFloat(value);
        var original = valid ? double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture) : Midpoint(min, max);
        var number = Math.Clamp(original, min, max);
        if (AllowedStep(input, "range") is { } step)
        {
            var stepBase = StepBase(input, "range");
            var position = new StepPosition(number, stepBase, step);
            if (!position.Aligned)
            {
                var nearest = position.Nearest;
                var candidate = nearest > max ? position.Floor : nearest < min ? position.Ceiling : nearest;
                if (candidate >= min && candidate <= max)
                {
                    number = candidate;
                }
            }
        }

        return valid && number == original ? value : FormatFloat(number);
    }
}
