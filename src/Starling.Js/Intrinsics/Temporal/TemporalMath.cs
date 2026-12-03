// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Pure Temporal arithmetic on the ISO calendar: date and time
/// validity and limits, epoch conversion, balancing, rounding and duration
/// helpers. No JsValue. Operations that can fail return false; the JS layer
/// throws the RangeError.</summary>
internal static class TemporalMath
{
    public const long NsPerMicrosecond = 1_000;
    public const long NsPerMillisecond = 1_000_000;
    public const long NsPerSecond = 1_000_000_000;
    public const long NsPerMinute = 60 * NsPerSecond;
    public const long NsPerHour = 60 * NsPerMinute;
    public const long NsPerDay = 24 * NsPerHour;

    /// <summary>nsMaxInstant = 10^8 days in nanoseconds (8.64 × 10^21).</summary>
    public static readonly BigInteger MaxEpochNs = new BigInteger(NsPerDay) * 100_000_000;
    public static readonly BigInteger MinEpochNs = -MaxEpochNs;

    /// <summary>Upper bound (exclusive) of a time duration: 2^53 seconds in nanoseconds.</summary>
    public static readonly BigInteger MaxTimeDuration = (BigInteger.One << 53) * NsPerSecond;

    private static readonly BigInteger s_nsPerDay = NsPerDay;
    private static readonly BigInteger s_twoPow32 = BigInteger.One << 32;

    // ----- calendar facts -----

    public static bool IsLeapYear(int year) => IsLeapYear((double)year);

    private static bool IsLeapYear(double year)
        => year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);

    public static int IsoDaysInMonth(int year, int month) => DaysInMonth(year, month);

    private static int DaysInMonth(double year, int month) => month switch
    {
        1 or 3 or 5 or 7 or 8 or 10 or 12 => 31,
        4 or 6 or 9 or 11 => 30,
        2 => IsLeapYear(year) ? 29 : 28,
        _ => throw new ArgumentOutOfRangeException(nameof(month)),
    };

    public static bool IsValidIsoDate(double year, double month, double day)
    {
        if (!IsIntegral(year) || !IsIntegral(month) || !IsIntegral(day) || month < 1 || month > 12)
        {
            return false;
        }

        return day >= 1 && day <= DaysInMonth(year, (int)month);
    }

    public static bool IsValidTime(double hour, double minute, double second, double millisecond, double microsecond, double nanosecond)
        => InRange(hour, 23) && InRange(minute, 59) && InRange(second, 59)
            && InRange(millisecond, 999) && InRange(microsecond, 999) && InRange(nanosecond, 999);

    private static bool InRange(double v, double max) => IsIntegral(v) && v >= 0 && v <= max;

    private static bool IsIntegral(double v) => double.IsFinite(v) && Math.Truncate(v) == v;

    /// <summary>Spec ISODateToEpochDays. Month is 1-based and may be out of range.</summary>
    public static long IsoDateToEpochDays(long year, long month, long day)
    {
        var resolvedYear = year + FloorDiv(month - 1, 12);
        var resolvedMonth = FloorMod(month - 1, 12) + 1;
        return DaysFromCivil(resolvedYear, resolvedMonth, 1) + day - 1;
    }

    // Howard Hinnant's days_from_civil and civil_from_days (proleptic Gregorian).
    private static long DaysFromCivil(long y, long m, long d)
    {
        y -= m <= 2 ? 1 : 0;
        var era = (y >= 0 ? y : y - 399) / 400;
        var yoe = y - (era * 400);
        var doy = (((153 * (m > 2 ? m - 3 : m + 9)) + 2) / 5) + d - 1;
        var doe = (yoe * 365) + (yoe / 4) - (yoe / 100) + doy;
        return (era * 146097) + doe - 719468;
    }

    /// <summary>The ISO date of an epoch day. The year must fit in an int,
    /// which holds for every day within the Temporal limits.</summary>
    public static IsoDate EpochDaysToIsoDate(long epochDays)
    {
        var z = epochDays + 719468;
        var era = (z >= 0 ? z : z - 146096) / 146097;
        var doe = z - (era * 146097);
        var yoe = (doe - (doe / 1460) + (doe / 36524) - (doe / 146096)) / 365;
        var y = yoe + (era * 400);
        var doy = doe - ((365 * yoe) + (yoe / 4) - (yoe / 100));
        var mp = ((5 * doy) + 2) / 153;
        var d = doy - (((153 * mp) + 2) / 5) + 1;
        var m = mp < 10 ? mp + 3 : mp - 9;
        y += m <= 2 ? 1 : 0;
        return new IsoDate((int)y, (int)m, (int)d);
    }

    private static long EpochDays(IsoDate date) => IsoDateToEpochDays(date.Year, date.Month, date.Day);

    /// <summary>1 is Monday, 7 is Sunday.</summary>
    public static int IsoDayOfWeek(IsoDate date) => (int)FloorMod(EpochDays(date) + 3, 7) + 1;

    public static int IsoDayOfYear(IsoDate date) => (int)(EpochDays(date) - IsoDateToEpochDays(date.Year, 1, 1)) + 1;

    /// <summary>ISO 8601 week number and week-year.</summary>
    public static (int Week, int Year) IsoWeekOfYear(IsoDate date)
    {
        var week = (IsoDayOfYear(date) - IsoDayOfWeek(date) + 10) / 7;
        if (week < 1)
        {
            return (WeeksInIsoYear(date.Year - 1), date.Year - 1);
        }

        if (week > WeeksInIsoYear(date.Year))
        {
            return (1, date.Year + 1);
        }

        return (week, date.Year);
    }

    private static int WeeksInIsoYear(int year)
    {
        var jan1 = IsoDayOfWeek(new IsoDate(year, 1, 1));
        return jan1 == 4 || (jan1 == 3 && IsLeapYear(year)) ? 53 : 52;
    }

    // ----- limits -----

    public static bool IsValidEpochNanoseconds(BigInteger epochNs) => epochNs >= MinEpochNs && epochNs <= MaxEpochNs;

    public static bool IsoDateWithinLimits(IsoDate date) => IsoDateTimeWithinLimits(new IsoDateTime(date, IsoTime.Midnight with { Hour = 12 }));

    public static bool IsoDateTimeWithinLimits(IsoDateTime dateTime)
    {
        if (Math.Abs(EpochDays(dateTime.Date)) > 100_000_001)
        {
            return false;
        }

        var ns = GetUtcEpochNanoseconds(dateTime);
        return ns > MinEpochNs - s_nsPerDay && ns < MaxEpochNs + s_nsPerDay;
    }

    public static bool IsoYearMonthWithinLimits(int year, int month)
    {
        if (year is < -271821 or > 275760)
        {
            return false;
        }

        return !(year == -271821 && month < 4) && !(year == 275760 && month > 9);
    }

    // ----- regulation and balancing -----

    /// <summary>Spec RegulateISODate. Returns false for Reject on an invalid
    /// date, and for a year outside the int range (always outside the limits).</summary>
    public static bool TryRegulateIsoDate(double year, double month, double day, Overflow overflow, out IsoDate result)
    {
        result = default;
        if (!IsIntegral(year) || year < int.MinValue || year > int.MaxValue)
        {
            return false;
        }

        if (overflow == Overflow.Reject)
        {
            if (!IsValidIsoDate(year, month, day))
            {
                return false;
            }

            result = new IsoDate((int)year, (int)month, (int)day);
            return true;
        }

        var m = (int)Math.Clamp(month, 1, 12);
        var d = (int)Math.Clamp(day, 1, DaysInMonth(year, m));
        result = new IsoDate((int)year, m, d);
        return true;
    }

    /// <summary>Spec RegulateTime. Returns false for Reject on an invalid time.</summary>
    public static bool TryRegulateTime(double hour, double minute, double second, double millisecond, double microsecond,
        double nanosecond, Overflow overflow, out IsoTime result)
    {
        if (overflow == Overflow.Reject)
        {
            if (!IsValidTime(hour, minute, second, millisecond, microsecond, nanosecond))
            {
                result = default;
                return false;
            }
        }
        else
        {
            hour = Math.Clamp(hour, 0, 23);
            minute = Math.Clamp(minute, 0, 59);
            second = Math.Clamp(second, 0, 59);
            millisecond = Math.Clamp(millisecond, 0, 999);
            microsecond = Math.Clamp(microsecond, 0, 999);
            nanosecond = Math.Clamp(nanosecond, 0, 999);
        }

        result = new IsoTime
        {
            Hour = (int)hour,
            Minute = (int)minute,
            Second = (int)second,
            Millisecond = (int)millisecond,
            Microsecond = (int)microsecond,
            Nanosecond = (int)nanosecond,
        };
        return true;
    }

    /// <summary>Spec BalanceISODate: month and day may be out of range.</summary>
    public static IsoDate BalanceIsoDate(double year, double month, double day)
        => EpochDaysToIsoDate(IsoDateToEpochDays((long)year, (long)month, 1) + (long)day - 1);

    /// <summary>Spec BalanceISOYearMonth.</summary>
    public static (int Year, int Month) BalanceIsoYearMonth(double year, double month)
    {
        var m = (long)month - 1;
        return ((int)((long)year + FloorDiv(m, 12)), (int)FloorMod(m, 12) + 1);
    }

    /// <summary>Spec BalanceTime: carries overflow into whole days.</summary>
    public static (long Days, IsoTime Time) BalanceTime(BigInteger hour, BigInteger minute, BigInteger second,
        BigInteger millisecond, BigInteger microsecond, BigInteger nanosecond)
    {
        var total = (hour * NsPerHour) + (minute * NsPerMinute) + (second * NsPerSecond)
            + (millisecond * NsPerMillisecond) + (microsecond * NsPerMicrosecond) + nanosecond;
        var days = FloorDiv(total, s_nsPerDay);
        return ((long)days, NanosecondsToTime((long)(total - (days * s_nsPerDay))));
    }

    public static IsoDate AddDaysToIsoDate(IsoDate date, long days) => EpochDaysToIsoDate(EpochDays(date) + days);

    // ----- epoch conversion -----

    /// <summary>Spec GetUTCEpochNanoseconds. Not range-checked.</summary>
    public static BigInteger GetUtcEpochNanoseconds(IsoDateTime dateTime)
        => (new BigInteger(EpochDays(dateTime.Date)) * NsPerDay) + TimeToNanoseconds(dateTime.Time);

    /// <summary>Spec GetISODateTimeFor with a known offset: the wall-clock time
    /// at <paramref name="epochNs"/> + <paramref name="offsetNs"/>.</summary>
    public static IsoDateTime EpochNsToIsoDateTime(BigInteger epochNs, long offsetNs)
    {
        var total = epochNs + offsetNs;
        var days = FloorDiv(total, s_nsPerDay);
        return new IsoDateTime(EpochDaysToIsoDate((long)days), NanosecondsToTime((long)(total - (days * s_nsPerDay))));
    }

    // ----- comparison -----

    public static int CompareIsoDate(IsoDate a, IsoDate b)
    {
        var c = a.Year.CompareTo(b.Year);
        if (c == 0)
        {
            c = a.Month.CompareTo(b.Month);
        }

        if (c == 0)
        {
            c = a.Day.CompareTo(b.Day);
        }

        return Math.Sign(c);
    }

    public static int CompareIsoTime(IsoTime a, IsoTime b) => Math.Sign(TimeToNanoseconds(a).CompareTo(TimeToNanoseconds(b)));

    public static int CompareIsoDateTime(IsoDateTime a, IsoDateTime b)
    {
        var c = CompareIsoDate(a.Date, b.Date);
        return c != 0 ? c : CompareIsoTime(a.Time, b.Time);
    }

    // ----- time arithmetic -----

    /// <summary>Nanoseconds since midnight.</summary>
    public static long TimeToNanoseconds(IsoTime time)
        => (time.Hour * NsPerHour) + (time.Minute * NsPerMinute) + (time.Second * NsPerSecond)
            + (time.Millisecond * NsPerMillisecond) + (time.Microsecond * NsPerMicrosecond) + time.Nanosecond;

    private static IsoTime NanosecondsToTime(long ns)
    {
        var hour = (int)(ns / NsPerHour);
        ns %= NsPerHour;
        var minute = (int)(ns / NsPerMinute);
        ns %= NsPerMinute;
        var second = (int)(ns / NsPerSecond);
        ns %= NsPerSecond;
        var ms = (int)(ns / NsPerMillisecond);
        ns %= NsPerMillisecond;
        var us = (int)(ns / NsPerMicrosecond);
        return new IsoTime
        {
            Hour = hour,
            Minute = minute,
            Second = second,
            Millisecond = ms,
            Microsecond = us,
            Nanosecond = (int)(ns % NsPerMicrosecond),
        };
    }

    /// <summary>Spec AddTimeDurationToTime.</summary>
    public static (long Days, IsoTime Time) AddTimeDurationToTime(IsoTime time, BigInteger timeDurationNs)
        => BalanceTime(0, 0, 0, 0, 0, TimeToNanoseconds(time) + timeDurationNs);

    /// <summary>Spec DifferenceTime: <paramref name="two"/> − <paramref name="one"/> in nanoseconds.</summary>
    public static long DifferenceTime(IsoTime one, IsoTime two) => TimeToNanoseconds(two) - TimeToNanoseconds(one);

    /// <summary>Spec RoundTime. Returns the carried days.</summary>
    public static (long Days, IsoTime Time) RoundTime(IsoTime time, long increment, TemporalUnit unit, RoundingMode mode)
    {
        var t = time;
        long quantity = unit switch
        {
            TemporalUnit.Day or TemporalUnit.Hour => TimeToNanoseconds(t),
            TemporalUnit.Minute => TimeToNanoseconds(t with { Hour = 0 }),
            TemporalUnit.Second => TimeToNanoseconds(t with { Hour = 0, Minute = 0 }),
            TemporalUnit.Millisecond => (t.Millisecond * NsPerMillisecond) + (t.Microsecond * NsPerMicrosecond) + t.Nanosecond,
            TemporalUnit.Microsecond => (t.Microsecond * NsPerMicrosecond) + t.Nanosecond,
            TemporalUnit.Nanosecond => t.Nanosecond,
            _ => throw new ArgumentOutOfRangeException(nameof(unit)),
        };
        var unitLength = UnitNanoseconds(unit);
        var result = RoundNumberToIncrement(quantity, new BigInteger(increment) * unitLength, mode) / unitLength;
        return unit switch
        {
            TemporalUnit.Day => ((long)result, IsoTime.Midnight),
            TemporalUnit.Hour => BalanceTime(result, 0, 0, 0, 0, 0),
            TemporalUnit.Minute => BalanceTime(t.Hour, result, 0, 0, 0, 0),
            TemporalUnit.Second => BalanceTime(t.Hour, t.Minute, result, 0, 0, 0),
            TemporalUnit.Millisecond => BalanceTime(t.Hour, t.Minute, t.Second, result, 0, 0),
            TemporalUnit.Microsecond => BalanceTime(t.Hour, t.Minute, t.Second, t.Millisecond, result, 0),
            _ => BalanceTime(t.Hour, t.Minute, t.Second, t.Millisecond, t.Microsecond, result),
        };
    }

    // ----- ISO date arithmetic -----

    /// <summary>Spec CalendarDateAdd for iso8601. Returns false when
    /// <paramref name="overflow"/> is Reject and the date is invalid, or the
    /// result is outside the limits.</summary>
    public static bool TryAddIsoDate(IsoDate date, DateDuration duration, Overflow overflow, out IsoDate result)
    {
        result = default;
        var year = date.Year + duration.Years + Math.Floor((date.Month - 1 + duration.Months) / 12);
        var month = FloorMod((long)(date.Month - 1 + duration.Months), 12) + 1;
        if (Math.Abs(year) > 1_000_000 || !TryRegulateIsoDate(year, month, date.Day, overflow, out var intermediate))
        {
            return false;
        }

        var days = duration.Days + (7 * duration.Weeks);
        if (Math.Abs(days) > 1e9)
        {
            return false;
        }

        var epochDays = EpochDays(intermediate) + (long)days;
        if (Math.Abs(epochDays) > 100_000_001)
        {
            return false;
        }

        result = EpochDaysToIsoDate(epochDays);
        return IsoDateWithinLimits(result);
    }

    /// <summary>Spec CalendarDateUntil for iso8601.</summary>
    public static DateDuration DifferenceIsoDate(IsoDate one, IsoDate two, TemporalUnit largestUnit)
    {
        var sign = -CompareIsoDate(one, two);
        if (sign == 0)
        {
            return default;
        }

        var years = 0;
        var months = 0;
        if (largestUnit is TemporalUnit.Year or TemporalUnit.Month)
        {
            var candidateYears = two.Year - one.Year;
            if (candidateYears != 0)
            {
                candidateYears -= sign;
            }

            while (!IsoDateSurpasses(sign, one.Year + candidateYears, one.Month, one.Day, two))
            {
                years = candidateYears;
                candidateYears += sign;
            }

            var candidateMonths = sign;
            var intermediate = BalanceIsoYearMonth(one.Year + years, one.Month + candidateMonths);
            while (!IsoDateSurpasses(sign, intermediate.Year, intermediate.Month, one.Day, two))
            {
                months = candidateMonths;
                candidateMonths += sign;
                intermediate = BalanceIsoYearMonth(intermediate.Year, intermediate.Month + sign);
            }

            if (largestUnit == TemporalUnit.Month)
            {
                months += years * 12;
                years = 0;
            }
        }

        var ym = BalanceIsoYearMonth(one.Year + years, one.Month + months);
        var constrained = new IsoDate(ym.Year, ym.Month, Math.Min(one.Day, IsoDaysInMonth(ym.Year, ym.Month)));
        var days = EpochDays(two) - EpochDays(constrained);
        long weeks = 0;
        if (largestUnit == TemporalUnit.Week)
        {
            weeks = days / 7;
            days %= 7;
        }

        return new DateDuration(years, months, weeks, days);
    }

    private static bool IsoDateSurpasses(int sign, int y1, int m1, int d1, IsoDate two)
    {
        if (y1 != two.Year)
        {
            return sign * (y1 - two.Year) > 0;
        }

        if (m1 != two.Month)
        {
            return sign * (m1 - two.Month) > 0;
        }

        return d1 != two.Day && sign * (d1 - two.Day) > 0;
    }

    // ----- rounding -----

    /// <summary>Spec RoundNumberToIncrement on exact integers.</summary>
    public static BigInteger RoundNumberToIncrement(BigInteger x, BigInteger increment, RoundingMode mode)
        => RoundRationalToIncrement(x, BigInteger.One, increment, mode);

    /// <summary>Rounds the exact quotient <paramref name="numerator"/> /
    /// <paramref name="denominator"/> to a multiple of <paramref name="increment"/>.</summary>
    public static BigInteger RoundRationalToIncrement(BigInteger numerator, BigInteger denominator, BigInteger increment, RoundingMode mode)
    {
        if (denominator.Sign < 0)
        {
            numerator = -numerator;
            denominator = -denominator;
        }

        var isNegative = numerator.Sign < 0;
        var divisor = denominator * increment;
        var r1 = BigInteger.DivRem(BigInteger.Abs(numerator), divisor, out var remainder);
        if (!remainder.IsZero)
        {
            var roundUp = GetUnsignedRoundingMode(mode, isNegative) switch
            {
                UnsignedRounding.Zero => false,
                UnsignedRounding.Infinity => true,
                var half => (remainder * 2).CompareTo(divisor) switch
                {
                    < 0 => false,
                    > 0 => true,
                    _ => half switch
                    {
                        UnsignedRounding.HalfZero => false,
                        UnsignedRounding.HalfInfinity => true,
                        _ => !r1.IsEven,
                    },
                },
            };
            if (roundUp)
            {
                r1 += 1;
            }
        }

        return (isNegative ? -r1 : r1) * increment;
    }

    private enum UnsignedRounding
    {
        Zero,
        Infinity,
        HalfZero,
        HalfInfinity,
        HalfEven,
    }

    private static UnsignedRounding GetUnsignedRoundingMode(RoundingMode mode, bool isNegative) => mode switch
    {
        RoundingMode.Ceil => isNegative ? UnsignedRounding.Zero : UnsignedRounding.Infinity,
        RoundingMode.Floor => isNegative ? UnsignedRounding.Infinity : UnsignedRounding.Zero,
        RoundingMode.Expand => UnsignedRounding.Infinity,
        RoundingMode.Trunc => UnsignedRounding.Zero,
        RoundingMode.HalfCeil => isNegative ? UnsignedRounding.HalfZero : UnsignedRounding.HalfInfinity,
        RoundingMode.HalfFloor => isNegative ? UnsignedRounding.HalfInfinity : UnsignedRounding.HalfZero,
        RoundingMode.HalfExpand => UnsignedRounding.HalfInfinity,
        RoundingMode.HalfTrunc => UnsignedRounding.HalfZero,
        _ => UnsignedRounding.HalfEven,
    };

    /// <summary>Spec RoundTimeDurationToIncrement.</summary>
    public static bool TryRoundTimeDuration(BigInteger timeNs, long increment, TemporalUnit unit, RoundingMode mode, out BigInteger result)
    {
        result = RoundNumberToIncrement(timeNs, new BigInteger(increment) * UnitNanoseconds(unit), mode);
        return BigInteger.Abs(result) < MaxTimeDuration;
    }

    /// <summary>Spec TotalTimeDuration: the time duration as a Number of <paramref name="unit"/>.</summary>
    public static double TotalTimeDuration(BigInteger timeNs, TemporalUnit unit) => DivideToDouble(timeNs, UnitNanoseconds(unit));

    /// <summary>The exact quotient rounded to the nearest double, ties to even.</summary>
    public static double DivideToDouble(BigInteger numerator, BigInteger denominator)
    {
        if (numerator.IsZero)
        {
            return 0;
        }

        var negative = numerator.Sign != denominator.Sign;
        var n = BigInteger.Abs(numerator);
        var d = BigInteger.Abs(denominator);
        // Scale so the integer quotient has 55 or 56 bits, then round to 53 by hand.
        var shift = 55 + (int)(d.GetBitLength() - n.GetBitLength());
        if (shift >= 0)
        {
            n <<= shift;
        }
        else
        {
            d <<= -shift;
        }

        var q = BigInteger.DivRem(n, d, out var rem);
        var extra = (int)q.GetBitLength() - 53;
        var mask = (BigInteger.One << extra) - 1;
        var low = q & mask;
        q >>= extra;
        var half = BigInteger.One << (extra - 1);
        if (low > half || (low == half && (!rem.IsZero || !q.IsEven)))
        {
            q += 1;
        }

        var value = Math.ScaleB((double)(long)q, extra - shift);
        return negative ? -value : value;
    }

    /// <summary>The integer as the nearest double, ties to even (spec 𝔽).</summary>
    public static double ToDouble(BigInteger value) => DivideToDouble(value, BigInteger.One);

    /// <summary>Spec MaximumTemporalDurationRoundingIncrement. Null means unset (date units).</summary>
    public static long? MaximumRoundingIncrement(TemporalUnit unit) => unit switch
    {
        TemporalUnit.Hour => 24,
        TemporalUnit.Minute or TemporalUnit.Second => 60,
        TemporalUnit.Millisecond or TemporalUnit.Microsecond or TemporalUnit.Nanosecond => 1000,
        _ => null,
    };

    /// <summary>Spec ValidateTemporalRoundingIncrement.</summary>
    public static bool IsValidRoundingIncrement(long increment, long dividend, bool inclusive)
        => increment <= (inclusive ? dividend : dividend - 1) && dividend % increment == 0;

    // ----- units -----

    /// <summary>Nanoseconds in one time unit or one 24-hour day.</summary>
    public static long UnitNanoseconds(TemporalUnit unit) => unit switch
    {
        TemporalUnit.Day => NsPerDay,
        TemporalUnit.Hour => NsPerHour,
        TemporalUnit.Minute => NsPerMinute,
        TemporalUnit.Second => NsPerSecond,
        TemporalUnit.Millisecond => NsPerMillisecond,
        TemporalUnit.Microsecond => NsPerMicrosecond,
        TemporalUnit.Nanosecond => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(unit)),
    };

    public static bool IsDateUnit(TemporalUnit unit) => unit is >= TemporalUnit.Year and <= TemporalUnit.Day;

    public static bool IsCalendarUnit(TemporalUnit unit) => unit is >= TemporalUnit.Year and <= TemporalUnit.Week;

    public static TemporalUnit LargerOfTwoTemporalUnits(TemporalUnit a, TemporalUnit b) => a <= b ? a : b;

    // ----- durations -----

    public static int DurationSign(in DurationRecord d)
    {
        foreach (var v in Fields(d))
        {
            if (v != 0)
            {
                return v > 0 ? 1 : -1;
            }
        }

        return 0;
    }

    public static int DateDurationSign(in DateDuration d)
    {
        foreach (var v in (ReadOnlySpan<double>)[d.Years, d.Months, d.Weeks, d.Days])
        {
            if (v != 0)
            {
                return v > 0 ? 1 : -1;
            }
        }

        return 0;
    }

    private static double[] Fields(in DurationRecord d) =>
        [d.Years, d.Months, d.Weeks, d.Days, d.Hours, d.Minutes, d.Seconds, d.Milliseconds, d.Microseconds, d.Nanoseconds];

    /// <summary>Spec IsValidDuration: integral, finite, one sign, and within limits.</summary>
    public static bool IsValidDuration(in DurationRecord d)
    {
        var sign = DurationSign(d);
        foreach (var v in Fields(d))
        {
            if (!IsIntegral(v) || (v < 0 && sign > 0) || (v > 0 && sign < 0))
            {
                return false;
            }
        }

        if (Math.Abs(d.Years) >= 4294967296d || Math.Abs(d.Months) >= 4294967296d || Math.Abs(d.Weeks) >= 4294967296d)
        {
            return false;
        }

        var total = (new BigInteger(d.Days) * NsPerDay) + TimeDurationFromComponents(d.Hours, d.Minutes, d.Seconds,
            d.Milliseconds, d.Microseconds, d.Nanoseconds);
        return BigInteger.Abs(total) < MaxTimeDuration;
    }

    public static TemporalUnit DefaultTemporalLargestUnit(in DurationRecord d)
    {
        var fields = Fields(d);
        for (var i = 0; i < fields.Length; i++)
        {
            if (fields[i] != 0)
            {
                return TemporalUnit.Year + i;
            }
        }

        return TemporalUnit.Nanosecond;
    }

    /// <summary>Spec TimeDurationFromComponents.</summary>
    public static BigInteger TimeDurationFromComponents(double hours, double minutes, double seconds,
        double milliseconds, double microseconds, double nanoseconds)
        => (new BigInteger(hours) * NsPerHour) + (new BigInteger(minutes) * NsPerMinute) + (new BigInteger(seconds) * NsPerSecond)
            + (new BigInteger(milliseconds) * NsPerMillisecond) + (new BigInteger(microseconds) * NsPerMicrosecond)
            + new BigInteger(nanoseconds);

    /// <summary>Spec ToInternalDurationRecord.</summary>
    public static InternalDuration ToInternalDuration(in DurationRecord d)
        => new(new DateDuration(d.Years, d.Months, d.Weeks, d.Days),
            TimeDurationFromComponents(d.Hours, d.Minutes, d.Seconds, d.Milliseconds, d.Microseconds, d.Nanoseconds));

    /// <summary>Spec ToInternalDurationRecordWith24HourDays.</summary>
    public static InternalDuration ToInternalDurationWith24HourDays(in DurationRecord d)
        => new(new DateDuration(d.Years, d.Months, d.Weeks, 0),
            (new BigInteger(d.Days) * NsPerDay)
            + TimeDurationFromComponents(d.Hours, d.Minutes, d.Seconds, d.Milliseconds, d.Microseconds, d.Nanoseconds));

    /// <summary>Spec TemporalDurationFromInternal. Returns false when the result is not a valid duration.</summary>
    public static bool TryDurationFromInternal(in InternalDuration d, TemporalUnit largestUnit, out DurationRecord result)
    {
        var sign = d.TimeNs.Sign;
        var ns = BigInteger.Abs(d.TimeNs);
        BigInteger days = 0, hours = 0, minutes = 0, seconds = 0, ms = 0, us = 0;
        if (largestUnit <= TemporalUnit.Microsecond)
        {
            us = BigInteger.DivRem(ns, 1000, out ns);
        }

        if (largestUnit <= TemporalUnit.Millisecond)
        {
            ms = BigInteger.DivRem(us, 1000, out us);
        }

        if (largestUnit <= TemporalUnit.Second)
        {
            seconds = BigInteger.DivRem(ms, 1000, out ms);
        }

        if (largestUnit <= TemporalUnit.Minute)
        {
            minutes = BigInteger.DivRem(seconds, 60, out seconds);
        }

        if (largestUnit <= TemporalUnit.Hour)
        {
            hours = BigInteger.DivRem(minutes, 60, out minutes);
        }

        if (largestUnit <= TemporalUnit.Day)
        {
            days = BigInteger.DivRem(hours, 24, out hours);
        }

        // Signs are applied on exact integers so a zero field stays +0.
        result = new DurationRecord
        {
            Years = d.Date.Years + 0.0,
            Months = d.Date.Months + 0.0,
            Weeks = d.Date.Weeks + 0.0,
            Days = ToDouble(new BigInteger(d.Date.Days) + (days * sign)),
            Hours = ToDouble(hours * sign),
            Minutes = ToDouble(minutes * sign),
            Seconds = ToDouble(seconds * sign),
            Milliseconds = ToDouble(ms * sign),
            Microseconds = ToDouble(us * sign),
            Nanoseconds = ToDouble(ns * sign),
        };
        return IsValidDuration(result);
    }

    // ----- integer helpers -----

    private static long FloorDiv(long a, long b) => (a / b) - ((a % b != 0) && ((a < 0) != (b < 0)) ? 1 : 0);

    private static long FloorMod(long a, long b) => a - (FloorDiv(a, b) * b);

    private static BigInteger FloorDiv(BigInteger a, BigInteger b)
    {
        var q = BigInteger.DivRem(a, b, out var r);
        return !r.IsZero && (r.Sign < 0) != (b.Sign < 0) ? q - 1 : q;
    }
}
