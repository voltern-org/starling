// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>The grammar goals that <see cref="TemporalParse.TryParseIsoDateTime"/>
/// tries, in the order of the flags.</summary>
[Flags]
internal enum IsoStringFormats
{
    None = 0,

    /// <summary>TemporalDateTimeString[+Zoned]: a time zone annotation is required.</summary>
    ZonedDateTime = 1,

    /// <summary>TemporalDateTimeString[~Zoned].</summary>
    DateTime = 2,

    /// <summary>TemporalInstantString: time and UTC offset or Z are required.</summary>
    Instant = 4,

    /// <summary>TemporalTimeString.</summary>
    Time = 8,

    /// <summary>TemporalMonthDayString.</summary>
    MonthDay = 16,

    /// <summary>TemporalYearMonthString.</summary>
    YearMonth = 32,

    /// <summary>Every goal, as ParseTemporalTimeZoneString and ParseTemporalCalendarString use.</summary>
    Any = ZonedDateTime | DateTime | Instant | Time | MonthDay | YearMonth,
}

/// <summary>Spec ISO Date-Time Parse Record. The date fields form a valid ISO
/// date (with year 1972 when <see cref="Year"/> is null), but may lie outside
/// the Temporal limits.</summary>
internal sealed record ParsedIsoDateTime
{
    /// <summary>Null for a month-day string without a year.</summary>
    public required int? Year { get; init; }

    public required int Month { get; init; }

    public required int Day { get; init; }

    /// <summary>Null for start of day: the string has no time. A leap second is 59.</summary>
    public required IsoTime? Time { get; init; }

    /// <summary>Null when the string has neither <c>Z</c> nor a numeric offset.</summary>
    public required ParsedUtcOffset? UtcOffset { get; init; }

    public required string? TimeZoneAnnotation { get; init; }

    /// <summary>The first calendar annotation, not canonicalized.</summary>
    public required string? Calendar { get; init; }
}

/// <summary>The UTC offset of an ISO date-time string: the <c>Z</c> designator or a numeric offset.</summary>
internal abstract record ParsedUtcOffset
{
    private ParsedUtcOffset()
    {
    }

    public static ParsedUtcOffset Z { get; } = new UtcDesignator();

    public sealed record UtcDesignator : ParsedUtcOffset;

    /// <summary>A numeric offset as written, possibly with sub-minute parts.</summary>
    public sealed record Numeric : ParsedUtcOffset
    {
        public Numeric(string text)
        {
            if (!TemporalParse.TryParseDateTimeUtcOffset(text, out _))
            {
                throw new ArgumentException("Not a UTC offset string.", nameof(text));
            }

            Text = text;
        }

        public string Text { get; }
    }
}

/// <summary>Spec Time Zone Identifier Parse Record: a name or an offset.</summary>
internal abstract record ParsedTimeZoneIdentifier
{
    private ParsedTimeZoneIdentifier()
    {
    }

    /// <summary>A syntactically valid IANA name, not necessarily an available time zone.</summary>
    public sealed record Named : ParsedTimeZoneIdentifier
    {
        public Named(string name)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            Name = name;
        }

        public string Name { get; }
    }

    public sealed record Offset : ParsedTimeZoneIdentifier
    {
        public Offset(int offsetMinutes)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(offsetMinutes, -MinutesPerDay);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(offsetMinutes, MinutesPerDay);
            OffsetMinutes = offsetMinutes;
        }

        public int OffsetMinutes { get; }
    }

    private const int MinutesPerDay = 1440;
}

/// <summary>The RFC 9557 / ISO 8601 string grammar of Temporal over plain strings.
/// Every method returns false where the specification throws a RangeError.</summary>
internal static class TemporalParse
{
    /// <summary>ParseISODateTime. Tries each goal in <paramref name="formats"/> in the
    /// order of the <see cref="IsoStringFormats"/> flags.</summary>
    public static bool TryParseIsoDateTime(string text, IsoStringFormats formats, [NotNullWhen(true)] out ParsedIsoDateTime? result)
    {
        ArgumentNullException.ThrowIfNull(text);
        result = null;
        Span<IsoStringFormats> order = [IsoStringFormats.ZonedDateTime, IsoStringFormats.DateTime, IsoStringFormats.Instant,
            IsoStringFormats.Time, IsoStringFormats.MonthDay, IsoStringFormats.YearMonth];
        foreach (var goal in order)
        {
            if ((formats & goal) == 0)
            {
                continue;
            }

            var node = default(Node);
            if (!ParseGoal(text, goal, ref node))
            {
                continue;
            }

            // The first goal that parses decides the result; annotation errors do not fall through.
            string? calendar = null;
            var calendarCritical = false;
            foreach (var (keyStart, keyLength, valueStart, valueLength, critical) in node.Annotations)
            {
                var key = text.AsSpan(keyStart, keyLength);
                if (key.SequenceEqual("u-ca"))
                {
                    if (calendar is null)
                    {
                        calendar = text.Substring(valueStart, valueLength);
                        calendarCritical = critical;
                    }
                    else if (critical || calendarCritical)
                    {
                        return false;
                    }
                }
                else if (critical)
                {
                    return false;
                }
            }

            var yearAbsent = false;
            if (goal == IsoStringFormats.YearMonth && !node.HasDay
                && calendar is not null && !calendar.Equals("iso8601", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (goal == IsoStringFormats.MonthDay && !node.HasYear)
            {
                if (calendar is not null && !calendar.Equals("iso8601", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                yearAbsent = true;
            }

            IsoTime? time = null;
            if (node.HasTime)
            {
                var f = node.FractionLength > 0 ? FractionToNanoseconds(text.AsSpan(node.FractionStart, node.FractionLength)) : 0;
                time = new IsoTime
                {
                    Hour = node.Hour,
                    Minute = node.Minute,
                    Second = node.Second == 60 ? 59 : node.Second,
                    Millisecond = (int)(f / TemporalMath.NsPerMillisecond),
                    Microsecond = (int)(f % TemporalMath.NsPerMillisecond / TemporalMath.NsPerMicrosecond),
                    Nanosecond = (int)(f % TemporalMath.NsPerMicrosecond),
                };
            }

            result = new ParsedIsoDateTime
            {
                Year = yearAbsent ? null : node.Year,
                Month = node.HasMonth ? node.Month : 1,
                Day = node.HasDay ? node.Day : 1,
                Time = time,
                UtcOffset = node.Z ? ParsedUtcOffset.Z
                    : node.OffsetLength > 0 ? new ParsedUtcOffset.Numeric(text.Substring(node.OffsetStart, node.OffsetLength))
                    : null,
                TimeZoneAnnotation = node.TimeZoneLength > 0 ? text.Substring(node.TimeZoneStart, node.TimeZoneLength) : null,
                Calendar = calendar,
            };
            return true;
        }

        return false;
    }

    /// <summary>ParseDateTimeUTCOffset: parses UTCOffset[+SubMinutePrecision] into
    /// nanoseconds. The result is in the open interval of ±86400 × 10⁹.</summary>
    public static bool TryParseDateTimeUtcOffset(string text, out long offsetNanoseconds)
    {
        ArgumentNullException.ThrowIfNull(text);
        var p = new Cursor(text);
        if (!p.UtcOffset(subMinute: true, out offsetNanoseconds) || !p.AtEnd)
        {
            offsetNanoseconds = 0;
            return false;
        }

        return true;
    }

    /// <summary>True when a parsed UTC offset string has a seconds part, that is, more
    /// than one MinuteSecond node. ToTemporalZonedDateTime then matches the offset exactly.</summary>
    public static bool OffsetHasSeconds(string offsetString)
    {
        ArgumentNullException.ThrowIfNull(offsetString);

        // "+HH:MM" has 6 characters and "+HHMMSS" has 7.
        return offsetString.Length > 6;
    }

    /// <summary>ParseTimeZoneIdentifier: a TimeZoneIdentifier is either an offset with
    /// minute precision or a syntactically valid IANA name.</summary>
    public static bool TryParseTimeZoneIdentifier(string text, [NotNullWhen(true)] out ParsedTimeZoneIdentifier? result)
    {
        ArgumentNullException.ThrowIfNull(text);
        result = null;
        var p = new Cursor(text);
        if (p.TimeZoneIdentifier(out var isName, out var offsetNs) && p.AtEnd)
        {
            result = isName
                ? new ParsedTimeZoneIdentifier.Named(text)
                : new ParsedTimeZoneIdentifier.Offset((int)(offsetNs / TemporalMath.NsPerMinute));
            return true;
        }

        return false;
    }

    /// <summary>ParseTemporalTimeZoneString.</summary>
    public static bool TryParseTemporalTimeZoneString(string text, [NotNullWhen(true)] out ParsedTimeZoneIdentifier? result)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (TryParseTimeZoneIdentifier(text, out result))
        {
            return true;
        }

        if (!TryParseIsoDateTime(text, IsoStringFormats.Any, out var parsed))
        {
            return false;
        }

        if (parsed.TimeZoneAnnotation is { } annotation)
        {
            return TryParseTimeZoneIdentifier(annotation, out result);
        }

        switch (parsed.UtcOffset)
        {
            case ParsedUtcOffset.UtcDesignator:
                result = new ParsedTimeZoneIdentifier.Named("UTC");
                return true;
            case ParsedUtcOffset.Numeric numeric:
                // A sub-minute offset is valid in the string but not as a time zone.
                return TryParseTimeZoneIdentifier(numeric.Text, out result);
            default:
                return false;
        }
    }

    /// <summary>ParseTemporalCalendarString: the calendar annotation of an ISO string,
    /// "iso8601" for an ISO string without one, or the string itself when it is an
    /// AnnotationValue. The result is not canonicalized.</summary>
    public static bool TryParseTemporalCalendarString(string text, out string calendar)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (TryParseIsoDateTime(text, IsoStringFormats.Any, out var parsed))
        {
            calendar = parsed.Calendar ?? "iso8601";
            return true;
        }

        calendar = text;
        var p = new Cursor(text);
        return p.AnnotationValue() && p.AtEnd;
    }

    /// <summary>ParseTemporalDurationString, up to the CreateTemporalDuration call,
    /// which validates the values.</summary>
    public static bool TryParseDuration(string text, out DurationRecord result)
    {
        ArgumentNullException.ThrowIfNull(text);
        result = default;
        var p = new Cursor(text);
        var negative = false;
        if (p.Peek is '+' or '-')
        {
            negative = p.Peek == '-';
            p.Pos++;
        }

        if (!p.TryChar('P', 'p'))
        {
            return false;
        }

        double years = 0, months = 0, weeks = 0, days = 0, hours = 0, minutes = 0, seconds = 0;
        long subNs = 0;
        long subUnitNs = 0;
        var any = false;

        // Date parts: Y, M, W, D, each optional, in this order, without fractions.
        ReadOnlySpan<char> dateDesignators = "YMWD";
        var next = 0;
        while (next < dateDesignators.Length && !(p.Peek is 'T' or 't') && p.DigitsThen(out var digits, out var designator))
        {
            var index = dateDesignators[next..].IndexOf(char.ToUpperInvariant(designator));
            if (index < 0 || p.FractionAfterDigits)
            {
                return false;
            }

            next += index + 1;
            if (!TryTruncate(digits, out var value))
            {
                return false;
            }

            switch (dateDesignators[next - 1])
            {
                case 'Y':
                    years = value;
                    break;
                case 'M':
                    months = value;
                    break;
                case 'W':
                    weeks = value;
                    break;
                default:
                    days = value;
                    break;
            }

            any = true;
        }

        if (p.TryChar('T', 't'))
        {
            ReadOnlySpan<char> timeDesignators = "HMS";
            var nextTime = 0;
            var anyTime = false;
            var fractionSeen = false;
            while (!p.AtEnd)
            {
                if (fractionSeen || !p.DigitsThen(out var digits, out var designator))
                {
                    return false;
                }

                var index = timeDesignators[nextTime..].IndexOf(char.ToUpperInvariant(designator));
                if (index < 0)
                {
                    return false;
                }

                nextTime += index + 1;
                if (!TryTruncate(digits, out var value))
                {
                    return false;
                }

                var unit = timeDesignators[nextTime - 1];
                switch (unit)
                {
                    case 'H':
                        hours = value;
                        break;
                    case 'M':
                        minutes = value;
                        break;
                    default:
                        seconds = value;
                        break;
                }

                if (p.LastFraction is { Length: > 0 } fraction)
                {
                    fractionSeen = true;
                    var frac = FractionToNanoseconds(fraction);
                    subUnitNs = unit switch
                    {
                        'H' => 3600,
                        'M' => 60,
                        _ => 1,
                    };
                    subNs = frac * subUnitNs;
                }

                anyTime = true;
            }

            if (!anyTime)
            {
                return false;
            }

            any = true;
        }

        if (!any || !p.AtEnd)
        {
            return false;
        }

        double ms = 0, us = 0, ns = 0;
        if (subUnitNs != 0)
        {
            // A fraction on hours fills minutes and below; on minutes, seconds and below.
            if (subUnitNs == 3600)
            {
                minutes = subNs / TemporalMath.NsPerMinute;
                subNs %= TemporalMath.NsPerMinute;
            }

            if (subUnitNs >= 60)
            {
                seconds = subNs / TemporalMath.NsPerSecond;
                subNs %= TemporalMath.NsPerSecond;
            }

            ms = subNs / TemporalMath.NsPerMillisecond;
            us = subNs % TemporalMath.NsPerMillisecond / TemporalMath.NsPerMicrosecond;
            ns = subNs % TemporalMath.NsPerMicrosecond;
        }

        double Signed(double v) => negative && v != 0 ? -v : v;
        result = new DurationRecord
        {
            Years = Signed(years),
            Months = Signed(months),
            Weeks = Signed(weeks),
            Days = Signed(days),
            Hours = Signed(hours),
            Minutes = Signed(minutes),
            Seconds = Signed(seconds),
            Milliseconds = Signed(ms),
            Microseconds = Signed(us),
            Nanoseconds = Signed(ns),
        };
        return true;
    }

    /// <summary>ToIntegerWithTruncation of a nonempty digit string: StringToNumber,
    /// then a RangeError for an infinite result.</summary>
    private static bool TryTruncate(ReadOnlySpan<char> digits, out double value)
    {
        value = double.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        return double.IsFinite(value);
    }

    /// <summary>The 1 to 9 digits after a decimal separator, scaled to nanoseconds of the unit.</summary>
    private static long FractionToNanoseconds(ReadOnlySpan<char> digits)
    {
        long value = 0;
        for (var i = 0; i < 9; i++)
        {
            value = value * 10 + (i < digits.Length ? digits[i] - '0' : 0);
        }

        return value;
    }

    private static bool ParseGoal(string text, IsoStringFormats goal, ref Node node)
    {
        var p = new Cursor(text);
        var ok = goal switch
        {
            IsoStringFormats.ZonedDateTime => p.AnnotatedDateTime(ref node, zoned: true, timeRequired: false),
            IsoStringFormats.DateTime => p.AnnotatedDateTime(ref node, zoned: false, timeRequired: false),
            IsoStringFormats.Instant => p.InstantString(ref node),
            IsoStringFormats.Time => p.TimeString(ref node),
            IsoStringFormats.MonthDay => p.MonthDayString(ref node),
            IsoStringFormats.YearMonth => p.YearMonthString(ref node),
            _ => false,
        };
        return ok && p.AtEnd;
    }

    private static bool IsAsciiAlpha(char c) => char.IsAsciiLetter(c);

    private static bool IsDigit(char c) => char.IsAsciiDigit(c);

    private static bool IsValidMonthDay(int month, int day) =>
        !(day == 31 && month is 2 or 4 or 6 or 9 or 11) && !(month == 2 && day == 30);

    /// <summary>The parse nodes that ParseISODateTime reads. Offsets index the input string.</summary>
    private struct Node
    {
        public bool HasYear;
        public int Year;
        public bool HasMonth;
        public int Month;
        public bool HasDay;
        public int Day;
        public bool HasTime;
        public int Hour;
        public int Minute;
        public int Second;
        public int FractionStart;
        public int FractionLength;
        public bool Z;
        public int OffsetStart;
        public int OffsetLength;
        public int TimeZoneStart;
        public int TimeZoneLength;
        public List<(int KeyStart, int KeyLength, int ValueStart, int ValueLength, bool Critical)> Annotations;
    }

    /// <summary>A recursive-descent reader. Each production restores <see cref="Pos"/> when it fails.</summary>
    private ref struct Cursor(string text)
    {
        private readonly string _s = text;
        public int Pos;

        /// <summary>The fraction digits read by the last <see cref="DigitsThen"/>, without the separator.</summary>
        public ReadOnlySpan<char> LastFraction;

        public readonly bool AtEnd => Pos == _s.Length;

        public readonly char Peek => Pos < _s.Length ? _s[Pos] : '\0';

        public readonly bool FractionAfterDigits => !LastFraction.IsEmpty;

        private readonly char At(int i) => Pos + i < _s.Length ? _s[Pos + i] : '\0';

        public bool TryChar(char a, char b)
        {
            if (Pos < _s.Length && (_s[Pos] == a || _s[Pos] == b))
            {
                Pos++;
                return true;
            }

            return false;
        }

        private bool TryChar(char a) => TryChar(a, a);

        /// <summary>DecimalDigits[~Sep], an optional TemporalDecimalFraction, then one
        /// ASCII letter, which is returned. Used by the duration grammar.</summary>
        public bool DigitsThen(out ReadOnlySpan<char> digits, out char designator)
        {
            var start = Pos;
            while (IsDigit(Peek))
            {
                Pos++;
            }

            digits = _s.AsSpan(start, Pos - start);
            LastFraction = default;
            if (digits.IsEmpty)
            {
                designator = '\0';
                return false;
            }

            if (Peek is '.' or ',')
            {
                var fs = Pos + 1;
                var fe = fs;
                while (fe < _s.Length && IsDigit(_s[fe]))
                {
                    fe++;
                }

                if (fe == fs || fe - fs > 9)
                {
                    Pos = start;
                    designator = '\0';
                    return false;
                }

                LastFraction = _s.AsSpan(fs, fe - fs);
                Pos = fe;
            }

            if (!IsAsciiAlpha(Peek))
            {
                Pos = start;
                designator = '\0';
                return false;
            }

            designator = _s[Pos++];
            return true;
        }

        private bool TwoDigits(out int value)
        {
            if (IsDigit(At(0)) && IsDigit(At(1)))
            {
                value = (At(0) - '0') * 10 + (At(1) - '0');
                Pos += 2;
                return true;
            }

            value = 0;
            return false;
        }

        private bool Hour(out int value)
        {
            var start = Pos;
            if (TwoDigits(out value) && value <= 23)
            {
                return true;
            }

            Pos = start;
            return false;
        }

        private bool MinuteSecond(out int value)
        {
            var start = Pos;
            if (TwoDigits(out value) && value <= 59)
            {
                return true;
            }

            Pos = start;
            return false;
        }

        /// <summary>TemporalDecimalFraction: a period or comma and 1 to 9 digits.</summary>
        private bool Fraction(out int start, out int length)
        {
            start = 0;
            length = 0;
            if (Peek is not ('.' or ','))
            {
                return false;
            }

            var s = Pos + 1;
            var e = s;
            while (e < _s.Length && IsDigit(_s[e]))
            {
                e++;
            }

            if (e == s || e - s > 9)
            {
                return false;
            }

            start = s;
            length = e - s;
            Pos = e;
            return true;
        }

        /// <summary>DateYear: four digits, or a sign and six digits other than -000000.</summary>
        private bool DateYear(out int year)
        {
            var start = Pos;
            year = 0;
            var c = Peek;
            if (c is '+' or '-')
            {
                Pos++;
                for (var i = 0; i < 6; i++)
                {
                    if (!IsDigit(Peek))
                    {
                        Pos = start;
                        return false;
                    }

                    year = year * 10 + (_s[Pos++] - '0');
                }

                if (c == '-')
                {
                    if (year == 0)
                    {
                        Pos = start;
                        return false;
                    }

                    year = -year;
                }

                return true;
            }

            for (var i = 0; i < 4; i++)
            {
                if (!IsDigit(Peek))
                {
                    Pos = start;
                    return false;
                }

                year = year * 10 + (_s[Pos++] - '0');
            }

            return true;
        }

        private bool DateMonth(out int month)
        {
            var start = Pos;
            if (TwoDigits(out month) && month is >= 1 and <= 12)
            {
                return true;
            }

            Pos = start;
            return false;
        }

        private bool DateDay(out int day)
        {
            var start = Pos;
            if (TwoDigits(out day) && day is >= 1 and <= 31)
            {
                return true;
            }

            Pos = start;
            return false;
        }

        /// <summary>Date: DateSpec[+Extended] or DateSpec[~Extended], with IsValidDate.</summary>
        private bool Date(ref Node node)
        {
            var start = Pos;
            if (DateYear(out var year))
            {
                var extended = TryChar('-');
                if (DateMonth(out var month) && (!extended || TryChar('-')) && DateDay(out var day)
                    && IsValidMonthDay(month, day) && !(month == 2 && day == 29 && !TemporalMath.IsLeapYear(year)))
                {
                    node.HasYear = node.HasMonth = node.HasDay = true;
                    node.Year = year;
                    node.Month = month;
                    node.Day = day;
                    return true;
                }
            }

            Pos = start;
            return false;
        }

        /// <summary>Time: TimeSpec[+Extended] or TimeSpec[~Extended].</summary>
        private bool Time(ref Node node)
        {
            var start = Pos;
            if (!Hour(out var hour))
            {
                return false;
            }

            int minute = 0, second = 0, fs = 0, fl = 0;
            var afterHour = Pos;
            var extended = TryChar(':');
            if (MinuteSecond(out minute))
            {
                var afterMinute = Pos;
                var sep = extended ? TryChar(':') : true;
                if (sep && TwoDigits(out second) && second <= 60)
                {
                    Fraction(out fs, out fl);
                }
                else
                {
                    second = 0;
                    Pos = afterMinute;
                }
            }
            else
            {
                minute = 0;
                Pos = afterHour;
            }

            node.HasTime = true;
            node.Hour = hour;
            node.Minute = minute;
            node.Second = second;
            node.FractionStart = fs;
            node.FractionLength = fl;
            return Pos > start;
        }

        /// <summary>UTCOffset[SubMinutePrecision]. A minus sign on zero is allowed.</summary>
        public bool UtcOffset(bool subMinute, out long nanoseconds)
        {
            var start = Pos;
            nanoseconds = 0;
            var sign = Peek;
            if (sign is not ('+' or '-'))
            {
                return false;
            }

            Pos++;
            if (!Hour(out var hour))
            {
                Pos = start;
                return false;
            }

            long total = hour * TemporalMath.NsPerHour;
            var afterHour = Pos;
            var extended = TryChar(':');
            if (MinuteSecond(out var minute))
            {
                total += minute * TemporalMath.NsPerMinute;
                if (subMinute)
                {
                    var afterMinute = Pos;
                    var sep = extended ? TryChar(':') : true;
                    if (sep && MinuteSecond(out var second))
                    {
                        total += second * TemporalMath.NsPerSecond;
                        if (Fraction(out var fs, out var fl))
                        {
                            total += FractionToNanoseconds(_s.AsSpan(fs, fl));
                        }
                    }
                    else
                    {
                        Pos = afterMinute;
                    }
                }
            }
            else
            {
                Pos = afterHour;
            }

            nanoseconds = sign == '-' ? -total : total;
            return true;
        }

        /// <summary>DateTimeUTCOffset[Z].</summary>
        private bool DateTimeUtcOffset(ref Node node, bool allowZ)
        {
            if (allowZ && TryChar('Z', 'z'))
            {
                node.Z = true;
                return true;
            }

            var start = Pos;
            if (UtcOffset(subMinute: true, out _))
            {
                node.OffsetStart = start;
                node.OffsetLength = Pos - start;
                return true;
            }

            return false;
        }

        /// <summary>TimeZoneIdentifier: UTCOffset[~SubMinutePrecision] or TimeZoneIANAName.</summary>
        public bool TimeZoneIdentifier(out bool isName, out long offsetNanoseconds)
        {
            isName = false;
            if (UtcOffset(subMinute: false, out offsetNanoseconds))
            {
                return true;
            }

            var start = Pos;
            while (true)
            {
                // TimeZoneIANANameComponent: TZLeadingChar then TZChar*.
                var c = Peek;
                if (!(IsAsciiAlpha(c) || c is '.' or '_'))
                {
                    Pos = start;
                    return false;
                }

                Pos++;
                while (IsAsciiAlpha(Peek) || IsDigit(Peek) || Peek is '.' or '_' or '-' or '+')
                {
                    Pos++;
                }

                if (Peek != '/')
                {
                    break;
                }

                Pos++;
            }

            isName = true;
            return true;
        }

        /// <summary>AnnotationValue: alphanumeric components joined by hyphens.</summary>
        public bool AnnotationValue()
        {
            var start = Pos;
            while (true)
            {
                var componentStart = Pos;
                while (IsAsciiAlpha(Peek) || IsDigit(Peek))
                {
                    Pos++;
                }

                if (Pos == componentStart)
                {
                    Pos = start;
                    return false;
                }

                if (Peek != '-')
                {
                    return true;
                }

                Pos++;
            }
        }

        /// <summary>TimeZoneAnnotation? Annotations?, with a required time zone when <paramref name="zoned"/>.</summary>
        private bool AnnotationsTail(ref Node node, bool zoned)
        {
            node.Annotations ??= [];

            // TimeZoneAnnotation: '[' '!'? TimeZoneIdentifier ']'. A bracket with '=' is an Annotation.
            if (Peek == '[')
            {
                var start = Pos;
                Pos++;
                TryChar('!');
                var idStart = Pos;
                if (TimeZoneIdentifier(out _, out _) && Peek == ']')
                {
                    node.TimeZoneStart = idStart;
                    node.TimeZoneLength = Pos - idStart;
                    Pos++;
                }
                else
                {
                    Pos = start;
                }
            }

            if (zoned && node.TimeZoneLength == 0)
            {
                return false;
            }

            while (Peek == '[')
            {
                Pos++;
                var critical = TryChar('!');

                // AnnotationKey: AKeyLeadingChar AKeyChar*.
                var keyStart = Pos;
                if (!(Peek is >= 'a' and <= 'z' or '_'))
                {
                    return false;
                }

                Pos++;
                while (Peek is >= 'a' and <= 'z' or '_' or '-' || IsDigit(Peek))
                {
                    Pos++;
                }

                var keyLength = Pos - keyStart;
                if (!TryChar('='))
                {
                    return false;
                }

                var valueStart = Pos;
                if (!AnnotationValue() || !TryChar(']'))
                {
                    return false;
                }

                node.Annotations.Add((keyStart, keyLength, valueStart, Pos - 1 - valueStart, critical));
            }

            return true;
        }

        /// <summary>AnnotatedDateTime[Zoned, TimeRequired].</summary>
        public bool AnnotatedDateTime(ref Node node, bool zoned, bool timeRequired)
        {
            if (!Date(ref node))
            {
                return false;
            }

            if (Peek is ' ' or 'T' or 't')
            {
                Pos++;
                if (!Time(ref node))
                {
                    return false;
                }

                DateTimeUtcOffset(ref node, allowZ: zoned);
            }
            else if (timeRequired)
            {
                return false;
            }

            return AnnotationsTail(ref node, zoned);
        }

        /// <summary>TemporalInstantString.</summary>
        public bool InstantString(ref Node node)
        {
            if (!Date(ref node) || !(Peek is ' ' or 'T' or 't'))
            {
                return false;
            }

            Pos++;
            return Time(ref node) && DateTimeUtcOffset(ref node, allowZ: true) && AnnotationsTail(ref node, zoned: false);
        }

        /// <summary>TemporalTimeString: AnnotatedTime or AnnotatedDateTime[~Zoned, +TimeRequired].</summary>
        public bool TimeString(ref Node node)
        {
            var start = Pos;
            var withDate = node;
            if (AnnotatedDateTime(ref withDate, zoned: false, timeRequired: true) && AtEnd)
            {
                node = withDate;
                return true;
            }

            Pos = start;
            var designator = TryChar('T', 't');
            var timeStart = Pos;
            if (!Time(ref node))
            {
                return false;
            }

            DateTimeUtcOffset(ref node, allowZ: false);
            if (!designator)
            {
                // Early error: Time DateTimeUTCOffset[~Z] must not also be a month-day or year-month.
                var plain = _s[timeStart..Pos];
                var probe = default(Node);
                var md = new Cursor(plain);
                var ym = new Cursor(plain);
                if ((md.DateSpecMonthDay(ref probe) && md.AtEnd) || (ym.DateSpecYearMonth(ref probe) && ym.AtEnd))
                {
                    return false;
                }
            }

            return AnnotationsTail(ref node, zoned: false);
        }

        /// <summary>DateSpecMonthDay: '--'? DateMonth '-'? DateDay, with IsValidMonthDay.</summary>
        private bool DateSpecMonthDay(ref Node node)
        {
            var start = Pos;
            if (Peek == '-' && At(1) == '-')
            {
                Pos += 2;
            }

            if (DateMonth(out var month))
            {
                TryChar('-');
                if (DateDay(out var day) && IsValidMonthDay(month, day))
                {
                    node.HasMonth = node.HasDay = true;
                    node.Month = month;
                    node.Day = day;
                    return true;
                }
            }

            Pos = start;
            return false;
        }

        /// <summary>DateSpecYearMonth: DateYear '-'? DateMonth.</summary>
        private bool DateSpecYearMonth(ref Node node)
        {
            var start = Pos;
            if (DateYear(out var year))
            {
                TryChar('-');
                if (DateMonth(out var month))
                {
                    node.HasYear = node.HasMonth = true;
                    node.Year = year;
                    node.Month = month;
                    return true;
                }
            }

            Pos = start;
            return false;
        }

        /// <summary>TemporalMonthDayString: AnnotatedMonthDay or AnnotatedDateTime[~Zoned, ~TimeRequired].</summary>
        public bool MonthDayString(ref Node node)
        {
            var start = Pos;
            var md = node;
            if (DateSpecMonthDay(ref md) && AnnotationsTail(ref md, zoned: false) && AtEnd)
            {
                node = md;
                return true;
            }

            Pos = start;
            return AnnotatedDateTime(ref node, zoned: false, timeRequired: false);
        }

        /// <summary>TemporalYearMonthString: AnnotatedYearMonth or AnnotatedDateTime[~Zoned, ~TimeRequired].</summary>
        public bool YearMonthString(ref Node node)
        {
            var start = Pos;
            var ym = node;
            if (DateSpecYearMonth(ref ym) && AnnotationsTail(ref ym, zoned: false) && AtEnd)
            {
                node = ym;
                return true;
            }

            Pos = start;
            return AnnotatedDateTime(ref node, zoned: false, timeRequired: false);
        }
    }
}
