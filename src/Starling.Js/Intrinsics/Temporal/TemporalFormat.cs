// SPDX-License-Identifier: Apache-2.0
using System.Globalization;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Shared ISO 8601 output: years, dates, times, offsets and
/// annotations, used by every <c>toString</c>.</summary>
internal static class TemporalFormat
{
    private static readonly CultureInfo s_inv = CultureInfo.InvariantCulture;

    /// <summary>Spec PadISOYear: four digits, or a sign and six digits.</summary>
    public static string PadIsoYear(int year)
        => year is >= 0 and <= 9999
            ? year.ToString("D4", s_inv)
            : (year < 0 ? "-" : "+") + Math.Abs((long)year).ToString("D6", s_inv);

    /// <summary>Spec FormatTimeString. <paramref name="precision"/> is null for
    /// auto, -1 for minute, else 0 to 9 fractional digits.</summary>
    public static string FormatTimeString(IsoTime time, int? precision)
    {
        var hm = time.Hour.ToString("D2", s_inv) + ":" + time.Minute.ToString("D2", s_inv);
        if (precision == -1)
        {
            return hm;
        }

        var subSecond = (time.Millisecond * 1_000_000) + (time.Microsecond * 1_000) + time.Nanosecond;
        return hm + ":" + FormatFractionalSeconds(time.Second, subSecond, precision);
    }

    /// <summary>Spec FormatFractionalSeconds.</summary>
    private static string FormatFractionalSeconds(int second, int subSecondNs, int? precision)
    {
        var ss = second.ToString("D2", s_inv);
        string fraction;
        if (precision is null)
        {
            if (subSecondNs == 0)
            {
                return ss;
            }

            fraction = subSecondNs.ToString("D9", s_inv).TrimEnd('0');
        }
        else
        {
            if (precision == 0)
            {
                return ss;
            }

            fraction = subSecondNs.ToString("D9", s_inv)[..precision.Value];
        }

        return ss + "." + fraction;
    }

    /// <summary>Spec TemporalDateToString date part (no annotation): <c>YYYY-MM-DD</c>.</summary>
    public static string FormatIsoDate(IsoDate date)
        => PadIsoYear(date.Year) + "-" + date.Month.ToString("D2", s_inv) + "-" + date.Day.ToString("D2", s_inv);

    /// <summary>Spec ISODateTimeToString date and time part (no annotation).</summary>
    public static string FormatIsoDateTime(IsoDateTime dateTime, int? precision)
        => FormatIsoDate(dateTime.Date) + "T" + FormatTimeString(dateTime.Time, precision);

    /// <summary>Spec FormatCalendarAnnotation. Empty for "never", and for
    /// "auto" with iso8601.</summary>
    public static string FormatCalendarAnnotation(string calendar, ShowCalendarName show) => show switch
    {
        ShowCalendarName.Never => "",
        ShowCalendarName.Auto when calendar == TemporalCalendar.Iso8601 => "",
        ShowCalendarName.Critical => "[!u-ca=" + calendar + "]",
        _ => "[u-ca=" + calendar + "]",
    };

    /// <summary>Spec FormatUTCOffsetNanoseconds: <c>±HH:MM</c>, with seconds
    /// and fraction only when non-zero.</summary>
    public static string FormatUtcOffsetNanoseconds(long offsetNs)
    {
        var sign = offsetNs >= 0 ? "+" : "-";
        var abs = Math.Abs(offsetNs);
        var time = new IsoTime
        {
            Hour = (int)(abs / TemporalMath.NsPerHour),
            Minute = (int)(abs / TemporalMath.NsPerMinute % 60),
            Second = (int)(abs / TemporalMath.NsPerSecond % 60),
            Millisecond = (int)(abs / TemporalMath.NsPerMillisecond % 1000),
            Microsecond = (int)(abs / TemporalMath.NsPerMicrosecond % 1000),
            Nanosecond = (int)(abs % 1000),
        };
        var wholeMinutes = abs % TemporalMath.NsPerMinute == 0;
        return sign + FormatTimeString(time, wholeMinutes ? -1 : null);
    }

    /// <summary>Spec FormatDateTimeUTCOffsetRounded: rounded to minutes, <c>±HH:MM</c>.</summary>
    public static string FormatUtcOffsetRounded(long offsetNs)
    {
        var rounded = TemporalMath.RoundNumberToIncrement(offsetNs, TemporalMath.NsPerMinute, RoundingMode.HalfExpand);
        return FormatOffsetTimeZoneIdentifier((int)(rounded / TemporalMath.NsPerMinute));
    }

    /// <summary>Spec FormatOffsetTimeZoneIdentifier: <c>±HH:MM</c>.</summary>
    public static string FormatOffsetTimeZoneIdentifier(int offsetMinutes)
    {
        var sign = offsetMinutes >= 0 ? "+" : "-";
        var abs = Math.Abs(offsetMinutes);
        return sign + (abs / 60).ToString("D2", s_inv) + ":" + (abs % 60).ToString("D2", s_inv);
    }
}
