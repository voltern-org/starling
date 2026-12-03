// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Js.Intrinsics.Temporal;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>Expected values come from the grammar and ParseISODateTime in the
/// Temporal specification, and from the string lists in test262's temporalHelpers.js.</summary>
[TestClass]
[Spec("temporal", "https://tc39.es/proposal-temporal/#sec-temporal-iso8601grammar", "RFC 9557 / ISO 8601 grammar")]
public class TemporalParseTests
{
    [TestMethod]
    [DataRow("1976-11-18T15:23:30.123456789", 1976, 11, 18, 15, 23, 30, 123, 456, 789)]
    [DataRow("19761118T152330.1", 1976, 11, 18, 15, 23, 30, 100, 0, 0)]
    [DataRow("1976-11-18t15:23:30,12", 1976, 11, 18, 15, 23, 30, 120, 0, 0)]
    [DataRow("1976-11-18 15", 1976, 11, 18, 15, 0, 0, 0, 0, 0)]
    [DataRow("+275760-09-13T00:00", 275760, 9, 13, 0, 0, 0, 0, 0, 0)]
    [DataRow("-271821-04-19T23:59:60", -271821, 4, 19, 23, 59, 59, 0, 0, 0)]
    [DataRow("2000-02-29T12:00-05:00[America/New_York][u-ca=iso8601]", 2000, 2, 29, 12, 0, 0, 0, 0, 0)]
    public void Date_time_strings_give_iso_fields(string text, int y, int mo, int d, int h, int mi, int s, int ms, int us, int ns)
    {
        TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.DateTime, out var r).Should().BeTrue();
        (r!.Year, r.Month, r.Day).Should().Be((y, mo, d));
        r.Time.Should().Be(new IsoTime { Hour = h, Minute = mi, Second = s, Millisecond = ms, Microsecond = us, Nanosecond = ns });
    }

    [TestMethod]
    [DataRow("-000000-01-01")]
    [DataRow("\u2212009999-11-18")]
    [DataRow("1976-11-18T15:23:30.12\u221202:00")]
    [DataRow("2001-02-29")]
    [DataRow("1976-04-31")]
    [DataRow("1976-1118")]
    [DataRow("1970-01-01T0123:45")]
    [DataRow("76-11-18")]
    [DataRow("1976-11-18T15:23:30.1234567890")]
    [DataRow("1976-11-18T24:00")]
    [DataRow("1976-11-18T15:23:30Z")]
    [DataRow("1976-11-18T")]
    [DataRow("1976-11-18[u-ca=iso8601][UTC]")]
    [DataRow("1976-11-18[U-CA=iso8601]")]
    [DataRow("1976-11-18[!foo=bar]")]
    [DataRow("1976-11-18[u-ca=iso8601][!u-ca=gregory]")]
    [DataRow("1976-11-18[!u-ca=iso8601][u-ca=gregory]")]
    [DataRow("1976-11-18[+01:00:00]")]
    [DataRow("1976-11-18junk")]
    public void Invalid_date_time_strings_are_rejected(string text) =>
        TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.DateTime, out _).Should().BeFalse();

    [TestMethod]
    public void Annotations_give_time_zone_offset_and_first_calendar()
    {
        TemporalParse.TryParseIsoDateTime("1976-11-18T15:23+05:30:00.5[!Europe/Paris][foo=bar][u-ca=hebrew][u-ca=gregory]",
            IsoStringFormats.DateTime, out var r).Should().BeTrue();
        r!.UtcOffset.Should().Be(new ParsedUtcOffset.Numeric("+05:30:00.5"));
        r.TimeZoneAnnotation.Should().Be("Europe/Paris");
        r.Calendar.Should().Be("hebrew");
    }

    [TestMethod]
    public void Offset_minutes_and_fraction_stay_out_of_the_time()
    {
        TemporalParse.TryParseIsoDateTime("15:23+05:30:00.5", IsoStringFormats.Time, out var r).Should().BeTrue();
        r!.Time.Should().Be(new IsoTime { Hour = 15, Minute = 23, Second = 0, Millisecond = 0, Microsecond = 0, Nanosecond = 0 });
        r.UtcOffset.Should().Be(new ParsedUtcOffset.Numeric("+05:30:00.5"));
        TemporalParse.TryParseIsoDateTime("1970-01-01T00:02:00.000000000+00:02[+01:30]", IsoStringFormats.Instant, out r).Should().BeTrue();
        r!.Time.Should().Be(new IsoTime { Hour = 0, Minute = 2, Second = 0, Millisecond = 0, Microsecond = 0, Nanosecond = 0 });
        r.UtcOffset.Should().Be(new ParsedUtcOffset.Numeric("+00:02"));
        r.TimeZoneAnnotation.Should().Be("+01:30");
    }

    [TestMethod]
    public void Zoned_strings_need_an_annotation_and_accept_z()
    {
        TemporalParse.TryParseIsoDateTime("2020-01-01T00:00Z", IsoStringFormats.ZonedDateTime, out _).Should().BeFalse();
        TemporalParse.TryParseIsoDateTime("2020-01-01T00:00z[UTC]", IsoStringFormats.ZonedDateTime, out var r).Should().BeTrue();
        r!.UtcOffset.Should().Be(ParsedUtcOffset.Z);
        r.TimeZoneAnnotation.Should().Be("UTC");
        TemporalParse.TryParseIsoDateTime("2020-01-01[-08:00]", IsoStringFormats.ZonedDateTime, out r).Should().BeTrue();
        r!.Time.Should().BeNull();
        r.TimeZoneAnnotation.Should().Be("-08:00");
        r.UtcOffset.Should().BeNull();
    }

    [TestMethod]
    [DataRow("1970-01-01T00:00Z", true)]
    [DataRow("1970-01-01 00:00:00.5+01:00[Asia/Tokyo]", true)]
    [DataRow("1970-01-01T00:00", false)]
    [DataRow("1970-01-01Z", false)]
    [DataRow("1970-01-01", false)]
    public void Instant_strings_need_time_and_offset(string text, bool valid) =>
        TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.Instant, out _).Should().Be(valid);

    [TestMethod]
    [DataRow("2021-12")]
    [DataRow("2021-12[-12:00]")]
    [DataRow("1214")]
    [DataRow("0229")]
    [DataRow("1130")]
    [DataRow("12-14")]
    [DataRow("202112[UTC]")]
    [DataRow("1214[u-ca=iso8601]")]
    [DataRow("T15:00Z")]
    [DataRow("1976-11-18")]
    public void Ambiguous_or_invalid_time_strings_are_rejected(string text) =>
        TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.Time, out _).Should().BeFalse();

    [TestMethod]
    [DataRow("2021-13", 20, 21)]
    [DataRow("0230", 2, 30)]
    [DataRow("1232", 12, 32)]
    [DataRow("T1214", 12, 14)]
    [DataRow("t12:14:00.5-08:00", 12, 14)]
    [DataRow("1976-11-18T12:14", 12, 14)]
    [DataRow("12", 12, 0)]
    public void Unambiguous_time_strings_parse(string text, int hour, int minute)
    {
        TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.Time, out var r).Should().BeTrue();
        (r!.Time!.Value.Hour, r.Time.Value.Minute).Should().Be((hour, minute));
    }

    [TestMethod]
    [DataRow("10-01")]
    [DataRow("1001")]
    [DataRow("--10-01")]
    [DataRow("--1001")]
    [DataRow("1965-10-01")]
    [DataRow("19761001T152330.1+0000")]
    [DataRow("+999999-10-01[u-ca=iso8601]")]
    public void Month_day_strings_give_october_first(string text)
    {
        TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.MonthDay, out var r).Should().BeTrue();
        (r!.Month, r.Day).Should().Be((10, 1));
    }

    [TestMethod]
    public void Month_day_without_year_reports_year_absent_and_needs_iso_calendar()
    {
        TemporalParse.TryParseIsoDateTime("02-29", IsoStringFormats.MonthDay, out var r).Should().BeTrue();
        r!.Year.Should().BeNull();
        TemporalParse.TryParseIsoDateTime("1972-02-29", IsoStringFormats.MonthDay, out r).Should().BeTrue();
        r!.Year.Should().Be(1972);
        TemporalParse.TryParseIsoDateTime("11-18[u-ca=gregory]", IsoStringFormats.MonthDay, out _).Should().BeFalse();
        TemporalParse.TryParseIsoDateTime("11-18[u-ca=ISO8601]", IsoStringFormats.MonthDay, out _).Should().BeTrue();
        TemporalParse.TryParseIsoDateTime("2001-11-18[u-ca=gregory]", IsoStringFormats.MonthDay, out _).Should().BeTrue();
    }

    [TestMethod]
    [DataRow("1976-11", 1976, true)]
    [DataRow("197611", 1976, true)]
    [DataRow("+00197611", 1976, true)]
    [DataRow("-009999-11", -9999, true)]
    [DataRow("1976-11-18T15:23:30.1-02:00", 1976, true)]
    [DataRow("2020-13", 0, false)]
    [DataRow("1976-11[u-ca=gregory]", 0, false)]
    [DataRow("1976-11[FOO=bar]", 0, false)]
    public void Year_month_strings(string text, int year, bool valid)
    {
        TemporalParse.TryParseIsoDateTime(text, IsoStringFormats.YearMonth, out var r).Should().Be(valid);
        if (valid)
        {
            (r!.Year, r.Month).Should().Be((year, 11));
        }
    }

    [TestMethod]
    [DataRow("+00:00", 0L)]
    [DataRow("-00", 0L)]
    [DataRow("-00:30", -1_800_000_000_000L)]
    [DataRow("+0530", 19_800_000_000_000L)]
    [DataRow("-23:59:59.999999999", -86_399_999_999_999L)]
    [DataRow("+01:00:00,5", 3_600_500_000_000L)]
    public void Utc_offsets_parse_to_nanoseconds(string text, long expected)
    {
        TemporalParse.TryParseDateTimeUtcOffset(text, out var ns).Should().BeTrue();
        ns.Should().Be(expected);
    }

    [TestMethod]
    [DataRow("+24:00")]
    [DataRow("+1:00")]
    [DataRow("+01:0000")]
    [DataRow("+01:00:00.")]
    [DataRow("\u221201:00")]
    [DataRow("Z")]
    public void Invalid_utc_offsets_are_rejected(string text) =>
        TemporalParse.TryParseDateTimeUtcOffset(text, out _).Should().BeFalse();

    [TestMethod]
    [DataRow("UTC", "UTC")]
    [DataRow("America/Argentina/Buenos_Aires", "America/Argentina/Buenos_Aires")]
    [DataRow("Etc/GMT+5", "Etc/GMT+5")]
    [DataRow("2020-01-01T00:00Z", "UTC")]
    [DataRow("2020-01-01T00:00+01:00[Europe/Berlin]", "Europe/Berlin")]
    public void Named_time_zone_strings(string text, string name)
    {
        TemporalParse.TryParseTemporalTimeZoneString(text, out var r).Should().BeTrue();
        r.Should().Be(new ParsedTimeZoneIdentifier.Named(name));
    }

    [TestMethod]
    [DataRow("-08:00", -480)]
    [DataRow("+0545", 345)]
    [DataRow("-00:30", -30)]
    [DataRow("-00", 0)]
    [DataRow("2020-01-01T00:00+01:00", 60)]
    [DataRow("2020-01-01T00:00Z[-02:30]", -150)]
    public void Offset_time_zone_strings(string text, int offsetMinutes)
    {
        TemporalParse.TryParseTemporalTimeZoneString(text, out var r).Should().BeTrue();
        r.Should().Be(new ParsedTimeZoneIdentifier.Offset(offsetMinutes));
    }

    [TestMethod]
    public void Parse_records_reject_values_outside_their_ranges()
    {
        FluentActions.Invoking(() => new ParsedTimeZoneIdentifier.Offset(1440)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new ParsedTimeZoneIdentifier.Offset(-1440)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new ParsedTimeZoneIdentifier.Named("")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new ParsedUtcOffset.Numeric("Z")).Should().Throw<ArgumentException>();
        new ParsedTimeZoneIdentifier.Offset(-1439).OffsetMinutes.Should().Be(-1439);
    }

    [TestMethod]
    [DataRow("+01:00:01")]
    [DataRow("2020-01-01T00:00+01:00:01")]
    [DataRow("2020-01-01")]
    [DataRow("America/")]
    [DataRow("1America")]
    [DataRow("")]
    public void Invalid_time_zone_strings_are_rejected(string text) =>
        TemporalParse.TryParseTemporalTimeZoneString(text, out _).Should().BeFalse();

    [TestMethod]
    [DataRow("gregory", "gregory")]
    [DataRow("2020-01-01", "iso8601")]
    [DataRow("2020-01-01[u-ca=japanese]", "japanese")]
    [DataRow("islamic-umalqura", "islamic-umalqura")]
    public void Calendar_strings(string text, string expected)
    {
        TemporalParse.TryParseTemporalCalendarString(text, out var calendar).Should().BeTrue();
        calendar.Should().Be(expected);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("-gregory")]
    [DataRow("iso 8601")]
    public void Invalid_calendar_strings_are_rejected(string text) =>
        TemporalParse.TryParseTemporalCalendarString(text, out _).Should().BeFalse();

    [TestMethod]
    [DataRow("P1Y2M3W4DT5H6M7.008009010S", 1, 2, 3, 4, 5, 6, 7, 8, 9, 10)]
    [DataRow("-p1y1m1w1dt1h1m1.1s", -1, -1, -1, -1, -1, -1, -1, -100, 0, 0)]
    [DataRow("PT1,5H", 0, 0, 0, 0, 1, 30, 0, 0, 0, 0)]
    [DataRow("PT0.000000001H", 0, 0, 0, 0, 0, 0, 0, 0, 3, 600)]
    [DataRow("PT46H66M71.50040904S", 0, 0, 0, 0, 46, 66, 71, 500, 409, 40)]
    [DataRow("PT1.03125M", 0, 0, 0, 0, 0, 1, 1, 875, 0, 0)]
    [DataRow("P1W", 0, 0, 1, 0, 0, 0, 0, 0, 0, 0)]
    [DataRow("+PT0S", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)]
    public void Duration_strings(string text, double y, double mo, double w, double d, double h, double mi, double s, double ms, double us, double ns)
    {
        TemporalParse.TryParseDuration(text, out var r).Should().BeTrue();
        r.Should().Be(new DurationRecord
        {
            Years = y,
            Months = mo,
            Weeks = w,
            Days = d,
            Hours = h,
            Minutes = mi,
            Seconds = s,
            Milliseconds = ms,
            Microseconds = us,
            Nanoseconds = ns,
        });
    }

    [TestMethod]
    [DataRow("P")]
    [DataRow("PT")]
    [DataRow("P1Y1Y")]
    [DataRow("P1D1Y")]
    [DataRow("P1.5Y")]
    [DataRow("PT1.5H1M")]
    [DataRow("PT1.5M1S")]
    [DataRow("PT1S1M")]
    [DataRow("P1H")]
    [DataRow("P1DT")]
    [DataRow("P1D 1H")]
    [DataRow("PT1.0000000001S")]
    [DataRow("\u2212P1D")]
    [DataRow("P1_000D")]
    [DataRow("1D")]
    public void Invalid_duration_strings_are_rejected(string text) =>
        TemporalParse.TryParseDuration(text, out _).Should().BeFalse();

    [TestMethod]
    public void Duration_digits_past_the_double_range_are_rejected()
    {
        TemporalParse.TryParseDuration("P" + new string('9', 400) + "D", out _).Should().BeFalse();
        TemporalParse.TryParseDuration("P" + new string('9', 30) + "D", out var r).Should().BeTrue();
        r.Days.Should().Be(1e30);
    }
}
