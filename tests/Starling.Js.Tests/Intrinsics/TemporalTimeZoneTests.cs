// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using AwesomeAssertions;
using Starling.Js.Intrinsics;
using Starling.Js.Intrinsics.Temporal;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>The Temporal time zone layer on <see cref="TimeZoneInfo"/>.
/// Expected instants come from the IANA rules, not from this code. The zones
/// have had stable rules for decades, so the tests hold on hosts with older
/// tzdata.</summary>
[TestClass]
public class TemporalTimeZoneTests
{
    private const string Url = "https://tc39.es/proposal-temporal/#sec-temporal-";

    private static readonly JsRealm Realm = new JsRuntime().Realm;

    private static BigInteger Seconds(long seconds) => seconds * (BigInteger)1_000_000_000;

    private static BigInteger Utc(int year, int month, int day, int hour, int minute) =>
        Seconds(new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero).ToUnixTimeSeconds());

    private static IsoDateTime Wall(int year, int month, int day, int hour, int minute) =>
        new(new IsoDate(year, month, day), IsoTime.Midnight with { Hour = hour, Minute = minute });

    private static TimeZoneId Zone(string text) =>
        TemporalTimeZone.ToTemporalTimeZoneIdentifier(Realm, JsValue.String(text));

    private static void ShouldThrowRangeError(Action action) =>
        FluentActions.Invoking(action).Should().Throw<JsThrow>().Which.Value.AsObject.Prototype.Should().BeSameAs(Realm.RangeErrorPrototype);

    private static void ShouldThrowTypeError(Action action) =>
        FluentActions.Invoking(action).Should().Throw<JsThrow>().Which.Value.AsObject.Prototype.Should().BeSameAs(Realm.TypeErrorPrototype);

    [TestMethod]
    [Spec("temporal", Url + "totemporaltimezoneidentifier", "11.1.8 ToTemporalTimeZoneIdentifier")]
    [DataRow("eTc/gMt+1", "Etc/GMT+1")]
    [DataRow("america/new_york", "America/New_York")]
    [DataRow("US/Eastern", "US/Eastern")]
    [DataRow("asia/calcutta", "Asia/Calcutta")]
    [DataRow("utc", "UTC")]
    [DataRow("Etc/GMT-14", "Etc/GMT-14")]
    [DataRow("+01", "+01:00")]
    [DataRow("-0530", "-05:30")]
    [DataRow("-00:00", "+00:00")]
    [DataRow("2021-08-19T17:30Z", "UTC")]
    [DataRow("2016-12-31T23:59:60+00:00[UTC]", "UTC")]
    [DataRow("2021-08-19T17:30[America/Vancouver]", "America/Vancouver")]
    [DataRow("2021-08-19T17:30-07:00", "-07:00")]
    public void Canonicalizes_known_identifiers(string input, string expected)
    {
        Zone(input).Identifier.Should().Be(expected);
    }

    [TestMethod]
    [Spec("temporal", Url + "totemporaltimezoneidentifier", "11.1.8 ToTemporalTimeZoneIdentifier")]
    [DataRow("Etc/GMT-24")]
    [DataRow("Etc/GMT-01")]
    [DataRow("Etc/GMT+00")]
    [DataRow("PST")]
    [DataRow("Asıa/Tokyo")] // dotless i matches only under non-ASCII case folding
    [DataRow("Asia/ſhanghai")]
    [DataRow("Europe/\u212Aiev")]
    [DataRow("+01:00:01")]
    [DataRow("−01:00")]
    [DataRow("+24:00")]
    [DataRow("+0160")]
    [DataRow("+1:00")]
    [DataRow("")]
    [DataRow("2021-08-19T17:30")]
    [DataRow("2021-08-19T17:30+01:00:30")]
    public void Rejects_unknown_identifiers_with_a_range_error(string input)
    {
        ShouldThrowRangeError(() => Zone(input));
    }

    [TestMethod]
    [Spec("temporal", Url + "totemporaltimezoneidentifier", "11.1.8 ToTemporalTimeZoneIdentifier")]
    public void Rejects_a_non_string_time_zone_with_a_type_error()
    {
        ShouldThrowTypeError(() => TemporalTimeZone.ToTemporalTimeZoneIdentifier(Realm, JsValue.Number(0)));
    }

    [TestMethod]
    [Spec("temporal", Url + "timezoneequals", "11.1.15 TimeZoneEquals")]
    [DataRow("Asia/Calcutta", "Asia/Kolkata", true)]
    [DataRow("US/Eastern", "America/New_York", true)]
    [DataRow("Etc/GMT0", "UTC", true)]
    [DataRow("Etc/Zulu", "Etc/Greenwich", true)]
    [DataRow("+00:00", "-00", true)]
    [DataRow("Asia/Calcutta", "Asia/Colombo", false)]
    [DataRow("UTC", "+00:00", false)]
    public void Links_equal_their_zone_and_utc_aliases_equal_utc(string one, string two, bool expected)
    {
        TemporalTimeZone.TimeZoneEquals(Zone(one), Zone(two)).Should().Be(expected);
    }

    [TestMethod]
    [Spec("temporal", Url + "getoffsetnanosecondsfor", "11.1.9 GetOffsetNanosecondsFor")]
    public void Offsets_follow_daylight_saving_time()
    {
        TemporalTimeZone.GetOffsetNanosecondsFor(Zone("America/New_York"), Seconds(1_560_000_000)).Should().Be(-4 * TemporalMath.NsPerHour);
        TemporalTimeZone.GetOffsetNanosecondsFor(Zone("US/Eastern"), Seconds(1_576_000_000)).Should().Be(-5 * TemporalMath.NsPerHour);
        TemporalTimeZone.GetOffsetNanosecondsFor(Zone("+05:30"), Seconds(0)).Should().Be(330 * TemporalMath.NsPerMinute);
    }

    [TestMethod]
    [Spec("temporal", Url + "getoffsetnanosecondsfor", "11.1.9 GetOffsetNanosecondsFor")]
    public void Offsets_keep_their_seconds_on_hosts_with_tzif_files()
    {
        // Precision needs a usable TZif file for each zone and instant below. Without one (Windows, no
        // zoneinfo, or a leap-second "right/" TZDIR that the reader rejects) TimeZoneInfo's whole minutes apply.
        (string Zone, long Second)[] probes =
        [
            ("Africa/Monrovia", 0), ("America/New_York", -3_000_000_000), ("America/Caracas", -2_524_505_537),
            ("Asia/Ashgabat", -2_208_988_800),
        ];
        foreach (var (zone, second) in probes)
        {
            if (TzifOffsets.For(zone)?.OffsetAt(second) is null)
            {
                Assert.Inconclusive($"The host has no usable TZif data for {zone}.");
            }
        }

        // Monrovia used -0:44:30 until 1972-01-07; New York's local mean time is -4:56:02.
        TemporalTimeZone.GetOffsetNanosecondsFor(Zone("Africa/Monrovia"), Seconds(0)).Should().Be(-((44 * 60) + 30) * TemporalMath.NsPerSecond);
        TemporalTimeZone.GetOffsetNanosecondsFor(Zone("America/New_York"), Seconds(-3_000_000_000)).Should().Be(-((4 * 3600) + (56 * 60) + 2) * TemporalMath.NsPerSecond);

        // Caracas moved from local mean time -4:27:44 to Caracas mean time -4:27:40 on 1890-01-01, a change
        // of 4 seconds inside one whole minute, so TimeZoneInfo does not report it. The search finds exactly that
        // instant. The zone is in the main tzdata of every host; Amsterdam's 1937 change is only in builds with
        // backzone, and macOS ships Amsterdam as a copy of Brussels.
        var caracas = Zone("America/Caracas");
        var change = Seconds(-2_524_505_536);
        TemporalTimeZone.GetOffsetNanosecondsFor(caracas, change - Seconds(1)).Should().Be(-16_064 * TemporalMath.NsPerSecond);
        TemporalTimeZone.GetOffsetNanosecondsFor(caracas, change).Should().Be(-16_060 * TemporalMath.NsPerSecond);
        TemporalTimeZone.GetNextTransition(caracas, change - Seconds(86_400 * 30)).Should().Be(change);
        TemporalTimeZone.GetPreviousTransition(caracas, change + Seconds(86_400 * 30)).Should().Be(change);

        // A Link without its own file reads its zone's file: Asia/Ashkhabad has the LMT of Asia/Ashgabat (+3:53:32).
        TemporalTimeZone.GetOffsetNanosecondsFor(Zone("Asia/Ashkhabad"), Seconds(-2_208_988_800))
            .Should().Be(TemporalTimeZone.GetOffsetNanosecondsFor(Zone("Asia/Ashgabat"), Seconds(-2_208_988_800)))
            .And.Be(((3 * 3600) + (53 * 60) + 32) * TemporalMath.NsPerSecond);
    }

    [TestMethod]
    [Spec("temporal", Url + "getoffsetnanosecondsfor", "11.1.9 GetOffsetNanosecondsFor")]
    public void Offsets_after_year_9999_follow_the_rules()
    {
        // 10000-07-01T12:00Z is in daylight saving time, 10000-01-15T12:00Z is not.
        TemporalTimeZone.GetOffsetNanosecondsFor(Zone("America/New_York"), Seconds(253_418_068_800)).Should().Be(-4 * TemporalMath.NsPerHour);
        TemporalTimeZone.GetOffsetNanosecondsFor(Zone("America/New_York"), Seconds(253_403_553_600)).Should().Be(-5 * TemporalMath.NsPerHour);
        TemporalTimeZone.GetOffsetNanosecondsFor(Zone("Asia/Kolkata"), TemporalMath.MaxEpochNs).Should().Be(330 * TemporalMath.NsPerMinute);
    }

    [TestMethod]
    [Spec("temporal", Url + "getisodatetimefor", "11.1.10 GetISODateTimeFor")]
    public void Iso_date_time_for_an_instant_uses_the_zone_offset()
    {
        TemporalTimeZone.GetIsoDateTimeFor(Zone("America/New_York"), Utc(2019, 11, 3, 5, 30) + 7).Should()
            .Be(new IsoDateTime(new IsoDate(2019, 11, 3), IsoTime.Midnight with { Hour = 1, Minute = 30, Nanosecond = 7 }));
        TemporalTimeZone.GetIsoDateTimeFor(Zone("-05:30"), Seconds(0) - 1).Should()
            .Be(new IsoDateTime(new IsoDate(1969, 12, 31),
                IsoTime.Midnight with { Hour = 18, Minute = 29, Second = 59, Millisecond = 999, Microsecond = 999, Nanosecond = 999 }));
        TemporalTimeZone.GetIsoDateTimeFor(TimeZoneId.Utc, TemporalMath.MinEpochNs).Date.Should().Be(new IsoDate(-271821, 4, 20));
    }

    [TestMethod]
    [Spec("temporal", Url + "getpossibleepochnanoseconds", "11.1.13 GetPossibleEpochNanoseconds")]
    public void Possible_instants_in_gap_fold_and_normal_time()
    {
        var newYork = Zone("America/New_York");
        TemporalTimeZone.GetPossibleEpochNanoseconds(Realm, newYork, Wall(2019, 3, 10, 2, 30)).Should().BeEmpty();
        TemporalTimeZone.GetPossibleEpochNanoseconds(Realm, newYork, Wall(2019, 11, 3, 1, 30))
            .Should().Equal(Utc(2019, 11, 3, 5, 30), Utc(2019, 11, 3, 6, 30));
        TemporalTimeZone.GetPossibleEpochNanoseconds(Realm, newYork, Wall(2019, 7, 1, 12, 0))
            .Should().Equal(Utc(2019, 7, 1, 16, 0));
        ShouldThrowRangeError(() => TemporalTimeZone.GetPossibleEpochNanoseconds(Realm, TimeZoneId.Utc, Wall(275760, 9, 14, 0, 0)));

        // The wall date is a day before the instant limit, but local mean time
        // puts the instant inside it: -4:56:02 from a host TZif file, or
        // TimeZoneInfo's whole-minute -4:57 without one (Windows).
        var lmt = TzifOffsets.For("America/New_York") is null ? (3 * 3600) + (57 * 60) : (3 * 3600) + (56 * 60) + 2;
        TemporalTimeZone.GetPossibleEpochNanoseconds(Realm, newYork, Wall(-271821, 4, 19, 23, 0))
            .Should().Equal(TemporalMath.MinEpochNs + Seconds(lmt));
        ShouldThrowRangeError(() => TemporalTimeZone.GetPossibleEpochNanoseconds(Realm, TimeZoneId.Utc, Wall(-271821, 4, 19, 23, 0)));
    }

    [TestMethod]
    [Spec("temporal", Url + "disambiguatepossibleepochnanoseconds", "11.1.12 DisambiguatePossibleEpochNanoseconds")]
    [DataRow((int)Disambiguation.Compatible, 7)]
    [DataRow((int)Disambiguation.Later, 7)]
    [DataRow((int)Disambiguation.Earlier, 6)]
    public void Disambiguation_of_a_gap(int disambiguation, int utcHour)
    {
        TemporalTimeZone.GetEpochNanosecondsFor(Realm, Zone("America/New_York"), Wall(2019, 3, 10, 2, 30), (Disambiguation)disambiguation)
            .Should().Be(Utc(2019, 3, 10, utcHour, 30));
    }

    [TestMethod]
    [Spec("temporal", Url + "disambiguatepossibleepochnanoseconds", "11.1.12 DisambiguatePossibleEpochNanoseconds")]
    [DataRow((int)Disambiguation.Compatible, 5)]
    [DataRow((int)Disambiguation.Earlier, 5)]
    [DataRow((int)Disambiguation.Later, 6)]
    public void Disambiguation_of_a_repeated_time(int disambiguation, int utcHour)
    {
        TemporalTimeZone.GetEpochNanosecondsFor(Realm, Zone("America/New_York"), Wall(2019, 11, 3, 1, 30), (Disambiguation)disambiguation)
            .Should().Be(Utc(2019, 11, 3, utcHour, 30));
    }

    [TestMethod]
    [Spec("temporal", Url + "disambiguatepossibleepochnanoseconds", "11.1.12 DisambiguatePossibleEpochNanoseconds")]
    public void Reject_throws_a_range_error_for_a_gap_and_a_repeated_time()
    {
        var newYork = Zone("America/New_York");
        ShouldThrowRangeError(() => TemporalTimeZone.GetEpochNanosecondsFor(Realm, newYork, Wall(2019, 3, 10, 2, 30), Disambiguation.Reject));
        ShouldThrowRangeError(() => TemporalTimeZone.GetEpochNanosecondsFor(Realm, newYork, Wall(2019, 11, 3, 1, 30), Disambiguation.Reject));
    }

    [TestMethod]
    [Spec("temporal", Url + "getstartofday", "11.1.14 GetStartOfDay")]
    public void Start_of_day_inside_a_midnight_gap_is_the_transition()
    {
        // America/Sao_Paulo moved clocks from 00:00 to 01:00 on 2018-11-04.
        TemporalTimeZone.GetStartOfDay(Realm, Zone("America/Sao_Paulo"), new IsoDate(2018, 11, 4)).Should().Be(Utc(2018, 11, 4, 3, 0));
        TemporalTimeZone.GetStartOfDay(Realm, Zone("America/New_York"), new IsoDate(2019, 3, 10)).Should().Be(Utc(2019, 3, 10, 5, 0));
    }

    [TestMethod]
    [Spec("temporal", Url + "interpretisodatetimeoffset", "6.5.1 InterpretISODateTimeOffset")]
    public void Interpret_offset_picks_the_matching_instant_of_a_repeated_time()
    {
        var newYork = Zone("America/New_York");
        var date = new IsoDate(2019, 11, 3);
        var time = IsoTime.Midnight with { Hour = 1, Minute = 30 };
        TemporalTimeZone.InterpretIsoDateTimeOffset(Realm, date, time, OffsetBehaviour.Option, -5 * TemporalMath.NsPerHour,
            newYork, Disambiguation.Compatible, OffsetOption.Prefer, matchExactly: true).Should().Be(Utc(2019, 11, 3, 6, 30));

        // A wrong offset falls back to disambiguation with "prefer" and throws with "reject".
        TemporalTimeZone.InterpretIsoDateTimeOffset(Realm, date, time, OffsetBehaviour.Option, -3 * TemporalMath.NsPerHour,
            newYork, Disambiguation.Later, OffsetOption.Prefer, matchExactly: true).Should().Be(Utc(2019, 11, 3, 6, 30));
        ShouldThrowRangeError(() => TemporalTimeZone.InterpretIsoDateTimeOffset(Realm, date, time, OffsetBehaviour.Option,
            -3 * TemporalMath.NsPerHour, newYork, Disambiguation.Compatible, OffsetOption.Reject, matchExactly: true));

        // An exact offset is trusted even when the zone disagrees.
        TemporalTimeZone.InterpretIsoDateTimeOffset(Realm, date, time, OffsetBehaviour.Exact, -3 * TemporalMath.NsPerHour,
            newYork, Disambiguation.Compatible, OffsetOption.Reject, matchExactly: true).Should().Be(Utc(2019, 11, 3, 4, 30));
    }

    [TestMethod]
    [Spec("temporal", Url + "interpretisodatetimeoffset", "6.5.1 InterpretISODateTimeOffset")]
    public void Interpret_offset_rejects_an_exact_offset_with_other_seconds()
    {
        var givenOffset = (-5 * TemporalMath.NsPerHour) + (20 * 1_000_000_000L);
        ShouldThrowRangeError(() => TemporalTimeZone.InterpretIsoDateTimeOffset(Realm, new IsoDate(2019, 1, 1), IsoTime.Midnight with { Hour = 12 },
            OffsetBehaviour.Option, givenOffset, Zone("America/New_York"), Disambiguation.Compatible, OffsetOption.Reject, matchExactly: true));
    }

    [TestMethod]
    [Spec("temporal", Url + "getnamedtimezonenexttransition", "11.1.3 GetNamedTimeZoneNextTransition")]
    [DataRow("America/New_York", 1_555_448_460L, 1_572_760_800L)]
    [DataRow("America/New_York", -5_364_662_400L, -2_717_650_800L)]
    [DataRow("Europe/Vienna", -781_052_400L - 1800, -781_052_400L)]
    [DataRow("Europe/Vienna", -780_188_400L - 1800, -780_188_400L)]
    [DataRow("America/Boa_Vista", 970_977_600L - 1800, 970_977_600L)]
    [DataRow("America/New_York", 253_418_068_800L, 253_429_020_000L)] // 10000-11-05T06:00Z
    public void Next_transition_matches_tzdb(string zone, long fromSeconds, long expectedSeconds)
    {
        TemporalTimeZone.GetNextTransition(Zone(zone), Seconds(fromSeconds)).Should().Be(Seconds(expectedSeconds));
    }

    [TestMethod]
    [Spec("temporal", Url + "getnamedtimezoneprevioustransition", "11.1.4 GetNamedTimeZonePreviousTransition")]
    [DataRow("Europe/London", 1_591_909_260L, 1_585_443_600L)]
    [DataRow("Europe/Vienna", -781_052_400L + 1800, -781_052_400L)]
    [DataRow("Europe/Vienna", -780_188_400L + 1800, -780_188_400L)]
    [DataRow("Europe/London", 0L, -59_004_000L)] // the 1968 rule change kept the offset, so it is no transition
    [DataRow("Asia/Kolkata", 1_718_452_800L, -764_145_000L)]
    [DataRow("America/New_York", 253_418_068_800L, 253_408_460_400L)] // 10000-03-12T07:00Z
    public void Previous_transition_matches_tzdb(string zone, long fromSeconds, long expectedSeconds)
    {
        TemporalTimeZone.GetPreviousTransition(Zone(zone), Seconds(fromSeconds)).Should().Be(Seconds(expectedSeconds));
    }

    [TestMethod]
    [Spec("temporal", Url + "getnamedtimezonenexttransition", "11.1.3 GetNamedTimeZoneNextTransition")]
    public void Transitions_are_strictly_after_or_before_the_instant()
    {
        var newYork = Zone("America/New_York");
        var transition = Seconds(1_572_760_800);
        TemporalTimeZone.GetNextTransition(newYork, transition).Should().Be(Seconds(1_583_650_800));
        TemporalTimeZone.GetPreviousTransition(newYork, transition).Should().Be(Seconds(1_552_201_200));
        TemporalTimeZone.GetPreviousTransition(newYork, transition + 1).Should().Be(transition);
    }

    [TestMethod]
    [Spec("temporal", Url + "getnamedtimezonenexttransition", "11.1.3 GetNamedTimeZoneNextTransition")]
    public void Zones_without_further_changes_have_no_transition()
    {
        TemporalTimeZone.GetNextTransition(Zone("Asia/Kolkata"), Seconds(1_718_452_800)).Should().BeNull();
        TemporalTimeZone.GetPreviousTransition(Zone("Asia/Riyadh"), Seconds(-3_786_825_600)).Should().BeNull();
        TemporalTimeZone.GetNextTransition(TimeZoneId.Utc, Seconds(0)).Should().BeNull();
        TemporalTimeZone.GetNextTransition(Zone("+05:00"), Seconds(0)).Should().BeNull();
        TemporalTimeZone.GetNextTransition(Zone("America/New_York"), TemporalMath.MaxEpochNs).Should().BeNull();
        TemporalTimeZone.GetPreviousTransition(Zone("America/New_York"), TemporalMath.MinEpochNs).Should().BeNull();
    }

    [TestMethod]
    [Spec("temporal", Url + "getnamedtimezoneprevioustransition", "11.1.4 GetNamedTimeZonePreviousTransition")]
    public void Transitions_from_the_instant_limits_are_found()
    {
        TemporalTimeZone.GetPreviousTransition(Zone("Asia/Kolkata"), TemporalMath.MaxEpochNs).Should().Be(Seconds(-764_145_000));

        // 275760-03-09T07:00Z, the last change before the limit 275760-09-13.
        TemporalTimeZone.GetPreviousTransition(Zone("America/New_York"), TemporalMath.MaxEpochNs).Should().Be(Seconds(8_639_983_782_000));
        TemporalTimeZone.GetNextTransition(Zone("America/New_York"), TemporalMath.MinEpochNs).Should().Be(Seconds(-2_717_650_800));
    }

    [TestMethod]
    [Spec("temporal", "https://tc39.es/proposal-temporal/#sec-getavailablenamedtimezoneidentifier", "11.1.1 GetAvailableNamedTimeZoneIdentifier")]
    public void Every_primary_identifier_has_rules_and_a_consistent_first_transition()
    {
        foreach (var identifier in IntlTimeZoneData.PrimaryIdentifiers)
        {
            var zone = Zone(identifier);
            zone.Identifier.Should().Be(identifier);
            TemporalTimeZone.GetPreviousTransition(zone, TemporalMath.MaxEpochNs);
            if (TemporalTimeZone.GetNextTransition(zone, TemporalMath.MinEpochNs) is { } first)
            {
                TemporalTimeZone.GetOffsetNanosecondsFor(zone, first - 1).Should()
                    .NotBe(TemporalTimeZone.GetOffsetNanosecondsFor(zone, first), identifier);
            }
        }
    }

    [TestMethod]
    [Spec("temporal", Url + "getnamedtimezonenexttransition", "11.1.3 GetNamedTimeZoneNextTransition")]
    [DataRow("America/New_York", 1_546_300_800L, 1_552_201_200L)]
    [DataRow("America/New_York", 1_559_347_200L, 1_572_760_800L)]
    [DataRow("Australia/Sydney", 1_546_300_800L, 1_554_566_400L)]
    [DataRow("Australia/Sydney", 1_556_668_800L, 1_570_291_200L)]
    [DataRow("America/Santiago", 1_546_300_800L, 1_554_606_000L)]
    public void Next_transition_matches_the_iana_rules(string zone, long fromSeconds, long expectedSeconds)
    {
        TemporalTimeZone.GetNextTransition(Zone(zone), Seconds(fromSeconds)).Should().Be(Seconds(expectedSeconds));
        TemporalTimeZone.GetPreviousTransition(Zone(zone), Seconds(expectedSeconds) + 1).Should().Be(Seconds(expectedSeconds));
    }
}
