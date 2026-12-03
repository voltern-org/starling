// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Starling.Js.Runtime;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>A time zone that passed validation: an available IANA zone or a
/// UTC offset with minute precision. Only <see cref="FromParsed"/> creates
/// one, so every operation on it has the rules it needs.</summary>
internal abstract class TimeZoneId
{
    private TimeZoneId(string identifier) => Identifier = identifier;

    public static TimeZoneId Utc { get; } = FromParsed(new ParsedTimeZoneIdentifier.Named("UTC"))!;

    /// <summary>The case-normalized identifier, such as <c>Asia/Calcutta</c>
    /// or <c>+05:30</c>. Links keep their own name.</summary>
    public string Identifier { get; }

    /// <summary>Null for an offset time zone.</summary>
    internal abstract TimeZoneRules? Rules { get; }

    /// <summary>Equal for two time zones that TimeZoneEquals treats as equal:
    /// the offset identifier, or the primary identifier of a named zone.</summary>
    internal abstract string EqualityKey { get; }

    /// <summary>The time zone of a parsed identifier, or <see langword="null"/>
    /// for a name that is not an available named time zone on this host.</summary>
    public static TimeZoneId? FromParsed(ParsedTimeZoneIdentifier parsed)
    {
        switch (parsed)
        {
            case ParsedTimeZoneIdentifier.Offset offset:
                return new OffsetZone(offset.OffsetMinutes);
            case ParsedTimeZoneIdentifier.Named named:
                if (!IntlTimeZoneData.TryGetIdentifier(named.Name, out var identifier)
                    || TimeZoneRules.For(identifier) is not { } rules)
                {
                    return null;
                }

                return new NamedZone(identifier, IntlTimeZoneData.GetPrimaryIdentifier(identifier), rules);
            default:
                throw new UnreachableException();
        }
    }

    /// <summary>The UTC offset at an instant, in nanoseconds.</summary>
    internal abstract long OffsetNanosecondsAt(BigInteger epochNs);

    public override string ToString() => Identifier;

    private sealed class OffsetZone(int offsetMinutes) : TimeZoneId(TemporalFormat.FormatOffsetTimeZoneIdentifier(offsetMinutes))
    {
        internal override TimeZoneRules? Rules => null;

        internal override string EqualityKey => Identifier;

        internal override long OffsetNanosecondsAt(BigInteger epochNs) => offsetMinutes * TemporalMath.NsPerMinute;
    }

    private sealed class NamedZone(string identifier, string primaryIdentifier, TimeZoneRules rules) : TimeZoneId(identifier)
    {
        internal override TimeZoneRules Rules => rules;

        internal override string EqualityKey => primaryIdentifier;

        internal override long OffsetNanosecondsAt(BigInteger epochNs)
            => rules.OffsetAtSecond(TemporalTimeZone.FloorSeconds(epochNs)) * TemporalMath.NsPerSecond;
    }
}

/// <summary>Temporal time zone operations on <see cref="TimeZoneInfo"/>.
/// Instants are epoch nanoseconds. <see cref="TimeZoneInfo"/> gives
/// whole-minute offsets; <see cref="TzifOffsets"/> restores the seconds from
/// the host TZif file. Without that file (Windows), every IANA offset with
/// seconds differs by up to a minute: local mean time, and zones such as
/// <c>Africa/Monrovia</c> (-0:44:30 until 1972, given as -0:44).</summary>
internal static class TemporalTimeZone
{
    private static readonly BigInteger BigNsPerSecond = TemporalMath.NsPerSecond;

    private static readonly BigInteger BigNsPerDay = TemporalMath.NsPerDay;

    private static readonly BigInteger BigNsPerMinute = TemporalMath.NsPerMinute;

    // ===================================================================
    //                            Identifiers
    // ===================================================================

    /// <summary>Spec ToTemporalTimeZoneIdentifier: TypeError for a value that
    /// is neither a string nor a ZonedDateTime, RangeError for an unknown
    /// zone.</summary>
    public static TimeZoneId ToTemporalTimeZoneIdentifier(JsRealm realm, JsValue temporalTimeZoneLike)
    {
        if (temporalTimeZoneLike.IsObject && temporalTimeZoneLike.AsObject is ZonedDateTimeObject zoned)
        {
            return zoned.TimeZone;
        }

        if (!temporalTimeZoneLike.IsString)
        {
            throw TemporalBuiltins.TypeError(realm, "time zone must be a string or a Temporal.ZonedDateTime");
        }

        var text = temporalTimeZoneLike.AsString;
        var timeZone = TemporalParse.TryParseTemporalTimeZoneString(text, out var parsed) ? TimeZoneId.FromParsed(parsed) : null;
        return timeZone ?? throw TemporalBuiltins.RangeError(realm, $"Invalid time zone: {text}");
    }

    /// <summary>Spec TimeZoneEquals.</summary>
    public static bool TimeZoneEquals(TimeZoneId one, TimeZoneId two)
        => string.Equals(one.EqualityKey, two.EqualityKey, StringComparison.Ordinal);

    // ===================================================================
    //                       Offsets and instants
    // ===================================================================

    /// <summary>Spec GetOffsetNanosecondsFor.</summary>
    public static long GetOffsetNanosecondsFor(TimeZoneId timeZone, BigInteger epochNs) => timeZone.OffsetNanosecondsAt(epochNs);

    /// <summary>Spec GetISODateTimeFor.</summary>
    public static IsoDateTime GetIsoDateTimeFor(TimeZoneId timeZone, BigInteger epochNs)
        => TemporalMath.EpochNsToIsoDateTime(epochNs, GetOffsetNanosecondsFor(timeZone, epochNs));

    /// <summary>Spec GetPossibleEpochNanoseconds: zero instants in a gap, two
    /// in a repeated time, earliest first. RangeError when an instant is
    /// outside the limits.</summary>
    public static IReadOnlyList<BigInteger> GetPossibleEpochNanoseconds(JsRealm realm, TimeZoneId timeZone, IsoDateTime dateTime)
        => PossibleEpochNanoseconds(timeZone, TemporalMath.GetUtcEpochNanoseconds(dateTime))
            ?? throw TemporalBuiltins.RangeError(realm, "date-time outside the representable range");

    /// <summary>Spec GetEpochNanosecondsFor, with DisambiguatePossibleEpochNanoseconds.</summary>
    public static BigInteger GetEpochNanosecondsFor(JsRealm realm, TimeZoneId timeZone, IsoDateTime dateTime, Disambiguation disambiguation)
    {
        var possible = GetPossibleEpochNanoseconds(realm, timeZone, dateTime);
        return Disambiguate(possible, timeZone, TemporalMath.GetUtcEpochNanoseconds(dateTime), disambiguation)
            ?? throw TemporalBuiltins.RangeError(realm, possible.Count > 1
                ? "date-time is ambiguous in the time zone and disambiguation is \"reject\""
                : possible.Count == 0 && disambiguation == Disambiguation.Reject
                    ? "date-time does not exist in the time zone and disambiguation is \"reject\""
                    : "date-time outside the representable range");
    }

    /// <summary>Spec GetStartOfDay.</summary>
    public static BigInteger GetStartOfDay(JsRealm realm, TimeZoneId timeZone, IsoDate date)
    {
        var midnight = TemporalMath.GetUtcEpochNanoseconds(new IsoDateTime(date, IsoTime.Midnight));
        var possible = GetPossibleEpochNanoseconds(realm, timeZone, new IsoDateTime(date, IsoTime.Midnight));
        if (possible.Count > 0)
        {
            return possible[0];
        }

        // Midnight is in a gap, so the day starts at the transition that ends it.
        return GetNextTransition(timeZone, midnight - BigNsPerDay)
            ?? throw TemporalBuiltins.RangeError(realm, "start of day outside the representable range");
    }

    /// <summary>Spec InterpretISODateTimeOffset. <paramref name="time"/> null
    /// means start-of-day. <paramref name="matchExactly"/> false matches the
    /// offset rounded to minutes.</summary>
    public static BigInteger InterpretIsoDateTimeOffset(JsRealm realm, IsoDate date, IsoTime? time,
        OffsetBehaviour offsetBehaviour, long offsetNs, TimeZoneId timeZone, Disambiguation disambiguation,
        OffsetOption offsetOption, bool matchExactly)
    {
        if (time is not IsoTime wallTime)
        {
            return GetStartOfDay(realm, timeZone, date);
        }

        var dateTime = new IsoDateTime(date, wallTime);
        if (offsetBehaviour == OffsetBehaviour.Wall || (offsetBehaviour == OffsetBehaviour.Option && offsetOption == OffsetOption.Ignore))
        {
            return GetEpochNanosecondsFor(realm, timeZone, dateTime, disambiguation);
        }

        var utcEpochNs = TemporalMath.GetUtcEpochNanoseconds(dateTime);
        if (offsetBehaviour == OffsetBehaviour.Exact || offsetOption == OffsetOption.Use)
        {
            var epochNs = utcEpochNs - offsetNs;
            if (!IsWithinIsoDaysRange(epochNs) || !TemporalMath.IsValidEpochNanoseconds(epochNs))
            {
                throw TemporalBuiltins.RangeError(realm, "date-time outside the representable range");
            }

            return epochNs;
        }

        if (!IsWithinIsoDaysRange(utcEpochNs))
        {
            throw TemporalBuiltins.RangeError(realm, "date-time outside the representable range");
        }

        var possible = GetPossibleEpochNanoseconds(realm, timeZone, dateTime);
        foreach (var candidate in possible)
        {
            var candidateOffset = utcEpochNs - candidate;
            if (candidateOffset == offsetNs)
            {
                return candidate;
            }

            if (!matchExactly && RoundHalfExpandToMinute(candidateOffset) == offsetNs)
            {
                return candidate;
            }
        }

        if (offsetOption == OffsetOption.Reject)
        {
            throw TemporalBuiltins.RangeError(realm, $"offset is not valid for the date-time in {timeZone}");
        }

        return Disambiguate(possible, timeZone, utcEpochNs, disambiguation)
            ?? throw TemporalBuiltins.RangeError(realm, "date-time is not valid in the time zone and disambiguation is \"reject\"");
    }

    private static BigInteger RoundHalfExpandToMinute(BigInteger ns)
    {
        var quotient = BigInteger.DivRem(BigInteger.Abs(ns), BigNsPerMinute, out var remainder);
        if (remainder * 2 >= BigNsPerMinute)
        {
            quotient++;
        }

        return ns.Sign * quotient * BigNsPerMinute;
    }

    private static bool IsWithinIsoDaysRange(BigInteger localNs) => BigInteger.Abs(FloorDiv(localNs, BigNsPerDay)) <= 100_000_000;

    // The instants of a wall-clock time given as epoch nanoseconds in UTC;
    // null when the date or an instant is out of range.
    private static List<BigInteger>? PossibleEpochNanoseconds(TimeZoneId timeZone, BigInteger localNs)
    {
        List<BigInteger> result = new(2);
        if (timeZone.Rules is { } rules)
        {
            AddNamedCandidates(rules, localNs, result);
        }
        else
        {
            var epoch = localNs - timeZone.OffsetNanosecondsAt(localNs);
            if (!IsWithinIsoDaysRange(epoch))
            {
                return null;
            }

            result.Add(epoch);
        }

        foreach (var epoch in result)
        {
            if (!TemporalMath.IsValidEpochNanoseconds(epoch))
            {
                return null;
            }
        }

        return result;
    }

    private static void AddNamedCandidates(TimeZoneRules rules, BigInteger localNs, List<BigInteger> result)
    {
        // An offset is less than a day, so every offset that can apply to the
        // wall-clock time is the offset somewhere within a day of it. A larger
        // offset gives an earlier instant, so try offsets largest first.
        var localSecond = FloorSeconds(localNs);
        Span<long> offsets =
        [
            rules.OffsetAtSecond(localSecond - TimeZoneRules.SecondsPerDay),
            rules.OffsetAtSecond(localSecond),
            rules.OffsetAtSecond(localSecond + TimeZoneRules.SecondsPerDay),
        ];
        offsets.Sort();
        for (var i = offsets.Length - 1; i >= 0; i--)
        {
            if (i < offsets.Length - 1 && offsets[i] == offsets[i + 1])
            {
                continue;
            }

            var epoch = localNs - (offsets[i] * BigNsPerSecond);
            if (rules.OffsetAtSecond(FloorSeconds(epoch)) == offsets[i])
            {
                result.Add(epoch);
            }
        }
    }

    // Spec DisambiguatePossibleEpochNanoseconds; null where it throws.
    private static BigInteger? Disambiguate(IReadOnlyList<BigInteger> possible, TimeZoneId timeZone, BigInteger localNs, Disambiguation disambiguation)
    {
        if (possible.Count == 1)
        {
            return possible[0];
        }

        if (possible.Count > 1)
        {
            return disambiguation switch
            {
                Disambiguation.Compatible or Disambiguation.Earlier => possible[0],
                Disambiguation.Later => possible[^1],
                Disambiguation.Reject => null,
                _ => throw new UnreachableException(),
            };
        }

        if (disambiguation == Disambiguation.Reject)
        {
            return null;
        }

        if (GapOffsetChange(timeZone, localNs) is not long gap)
        {
            return null;
        }

        if (disambiguation == Disambiguation.Earlier)
        {
            var earlier = PossibleEpochNanoseconds(timeZone, localNs - gap);
            return earlier is null || earlier.Count == 0 ? null : earlier[0];
        }

        var later = PossibleEpochNanoseconds(timeZone, localNs + gap);
        return later is null || later.Count == 0 ? null : later[^1];
    }

    // The offset change of the transition that skips the wall-clock time
    // localNs: the offsets of the nearest valid wall-clock times before and
    // after it. An offset is less than a day, so that transition is within a
    // day of localNs. Null when it is beyond the instant limits.
    private static long? GapOffsetChange(TimeZoneId timeZone, BigInteger localNs)
    {
        var from = localNs - BigNsPerDay - BigInteger.One;
        while (GetNextTransition(timeZone, from) is { } transition && transition <= localNs + BigNsPerDay)
        {
            var offsetBefore = GetOffsetNanosecondsFor(timeZone, transition - BigInteger.One);
            var offsetAfter = GetOffsetNanosecondsFor(timeZone, transition);
            if (transition - BigInteger.One + offsetBefore < localNs && transition + offsetAfter > localNs)
            {
                return offsetAfter - offsetBefore;
            }

            from = transition;
        }

        return null;
    }

    // ===================================================================
    //                            Transitions
    // ===================================================================

    /// <summary>Spec GetNamedTimeZoneNextTransition: the first instant after
    /// <paramref name="epochNs"/> at which the UTC offset changes, or
    /// <see langword="null"/>. Offset time zones have none.</summary>
    public static BigInteger? GetNextTransition(TimeZoneId timeZone, BigInteger epochNs)
    {
        if (timeZone.Rules is not { } rules)
        {
            return null;
        }

        var second = rules.NextTransitionSecond(FloorSeconds(epochNs));
        if (second is not long s)
        {
            return null;
        }

        var result = s * BigNsPerSecond;
        return result <= TemporalMath.MaxEpochNs ? result : null;
    }

    /// <summary>Spec GetNamedTimeZonePreviousTransition: the last instant
    /// before <paramref name="epochNs"/> at which the UTC offset changes, or
    /// <see langword="null"/>. Offset time zones have none.</summary>
    public static BigInteger? GetPreviousTransition(TimeZoneId timeZone, BigInteger epochNs)
    {
        if (timeZone.Rules is not { } rules)
        {
            return null;
        }

        // The transition is strictly before the instant, and transitions fall
        // on whole seconds.
        var second = rules.PreviousTransitionSecond(FloorSeconds(epochNs - BigInteger.One));
        return second is long s ? s * BigNsPerSecond : null;
    }

    internal static long FloorSeconds(BigInteger epochNs)
    {
        var seconds = FloorDiv(epochNs, BigNsPerSecond);
        if (seconds < long.MinValue / 2)
        {
            return long.MinValue / 2;
        }

        return seconds > long.MaxValue / 2 ? long.MaxValue / 2 : (long)seconds;
    }

    private static BigInteger FloorDiv(BigInteger value, BigInteger divisor)
    {
        var quotient = BigInteger.DivRem(value, divisor, out var remainder);
        return remainder.Sign < 0 ? quotient - 1 : quotient;
    }
}

/// <summary>The offset rules of one named zone, cached per identifier.
/// <see cref="TimeZoneInfo"/> has no transition API, so the search steps a day
/// at a time through the spans where adjustment rules can change the offset
/// and bisects the step where it changes.</summary>
internal sealed class TimeZoneRules
{
    public const long SecondsPerDay = 86_400;

    // TimeZoneInfo covers years 1 to 9999. The probe stays two days inside
    // that range so conversions inside TimeZoneInfo cannot overflow.
    private const long MinProbeSecond = -62_135_596_800 + (2 * SecondsPerDay);
    private const long MaxProbeSecond = 253_402_300_799 - (2 * SecondsPerDay);

    // After the last listed rule a zone repeats every 400 Gregorian years,
    // which also repeat the weekdays. Seconds after MaxProbeSecond fold into
    // the last cycle before it.
    private const long CycleSeconds = 146_097 * SecondsPerDay;
    private const long CycleStart = MaxProbeSecond - CycleSeconds;

    private static readonly ConcurrentDictionary<string, TimeZoneRules?> Cache = new(StringComparer.Ordinal);

    private readonly TimeZoneInfo _info;
    private readonly TzifOffsets? _exact;

    // Sorted, disjoint [Start, End] spans, in seconds.
    private readonly (long Start, long End)[] _active;

    private readonly Lazy<(long? First, long? Last)> _cycleTransitions;

    private TimeZoneRules(TimeZoneInfo info)
    {
        _info = info;
        _exact = TzifOffsets.For(info.Id);
        _active = BuildActiveSpans(info);
        _cycleTransitions = new(() =>
        {
            var first = SearchNext(CycleStart);
            var last = SearchPrevious(MaxProbeSecond);
            return first is null ? (null, null) : (first, last);
        });
    }

    /// <summary>The rules of a case-normalized identifier, or
    /// <see langword="null"/> when the host has none.</summary>
    public static TimeZoneRules? For(string identifier)
        => Cache.GetOrAdd(identifier, static id => IntlTimeZoneData.FindSystemZone(id) is { } info ? new TimeZoneRules(info) : null);

    /// <summary>The UTC offset in seconds at an epoch second.</summary>
    public long OffsetAtSecond(long second)
    {
        var probe = Math.Max(Fold(second), MinProbeSecond);
        var offset = _info.GetUtcOffset(DateTimeOffset.FromUnixTimeSeconds(probe)).Ticks / TimeSpan.TicksPerSecond;

        // TimeZoneInfo drops the seconds of an offset; the TZif file it reads keeps them.
        return _exact?.OffsetAt(probe) is long exact && Math.Abs(exact - offset) < 60 ? exact : offset;
    }

    private static long Fold(long second)
        => second <= MaxProbeSecond ? second : second - ((second - CycleStart) / CycleSeconds * CycleSeconds);

    /// <summary>The smallest second after <paramref name="from"/> whose offset
    /// differs from the second before it.</summary>
    public long? NextTransitionSecond(long from)
    {
        if (from < MaxProbeSecond)
        {
            if (SearchNext(Math.Max(from, MinProbeSecond)) is long found)
            {
                return found;
            }

            from = MaxProbeSecond;
        }

        if (_cycleTransitions.Value.First is not long first)
        {
            return null;
        }

        var cycles = (from - CycleStart) / CycleSeconds;
        var inCycle = SearchNext(from - (cycles * CycleSeconds)) ?? (first + CycleSeconds);
        return inCycle + (cycles * CycleSeconds);
    }

    /// <summary>The largest second at or before <paramref name="from"/> whose
    /// offset differs from the second before it.</summary>
    public long? PreviousTransitionSecond(long from)
    {
        if (from <= MinProbeSecond)
        {
            return null;
        }

        if (from <= MaxProbeSecond)
        {
            return SearchPrevious(from);
        }

        if (_cycleTransitions.Value.Last is not long last)
        {
            return SearchPrevious(MaxProbeSecond);
        }

        var cycles = (from - CycleStart) / CycleSeconds;
        if (SearchPrevious(from - (cycles * CycleSeconds)) is long found && found > CycleStart)
        {
            return found + (cycles * CycleSeconds);
        }

        return last + ((cycles - 1) * CycleSeconds);
    }

    private static (long Start, long End)[] BuildActiveSpans(TimeZoneInfo info)
    {
        // Rule dates are local and a rule may change the offset at its first
        // or last moment, so each span is padded by two days.
        const long pad = 2 * SecondsPerDay;
        var spans = new List<(long Start, long End)>();
        foreach (var rule in info.GetAdjustmentRules())
        {
            var start = ToSeconds(rule.DateStart);
            var end = ToSeconds(rule.DateEnd) + SecondsPerDay;
            if (rule.DaylightDelta != TimeSpan.Zero)
            {
                spans.Add((start - pad, end + pad));
            }
            else
            {
                spans.Add((start - pad, start + pad));
                spans.Add((end - pad, end + pad));
            }
        }

        spans.Sort();
        var merged = new List<(long Start, long End)>();
        foreach (var span in spans)
        {
            if (merged.Count > 0 && span.Start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, span.End));
            }
            else
            {
                merged.Add(span);
            }
        }

        return [.. merged];
    }

    private static long ToSeconds(DateTime date) => (date.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond;

    // The next transition after from, up to MaxProbeSecond.
    private long? SearchNext(long from)
    {
        var current = from;
        var offset = OffsetAtSecond(current);
        while (current < MaxProbeSecond)
        {
            long next;
            var span = FindSpanAtOrAfter(current);
            if (span < 0)
            {
                next = MaxProbeSecond;
            }
            else if (_active[span].Start > current)
            {
                next = _active[span].Start;
            }
            else
            {
                next = Math.Min(current + SecondsPerDay, _active[span].End + 1);
            }

            next = Math.Min(next, MaxProbeSecond);
            if (OffsetAtSecond(next) != offset)
            {
                // Bisect (current, next]: current has the old offset.
                var lo = current;
                var hi = next;
                while (hi - lo > 1)
                {
                    var mid = lo + ((hi - lo) / 2);
                    if (OffsetAtSecond(mid) == offset)
                    {
                        lo = mid;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                return hi;
            }

            current = next;
        }

        return null;
    }

    // The last transition at or before from, down to MinProbeSecond.
    private long? SearchPrevious(long from)
    {
        var current = from;
        var offset = OffsetAtSecond(current);
        while (current > MinProbeSecond)
        {
            long previous;
            var span = FindSpanAtOrBefore(current);
            if (span < 0)
            {
                previous = MinProbeSecond;
            }
            else if (_active[span].End < current)
            {
                previous = _active[span].End;
            }
            else
            {
                previous = Math.Max(current - SecondsPerDay, _active[span].Start - 1);
            }

            previous = Math.Max(previous, MinProbeSecond);
            if (OffsetAtSecond(previous) != offset)
            {
                // Bisect (previous, current]: current has the later offset.
                var lo = previous;
                var hi = current;
                while (hi - lo > 1)
                {
                    var mid = lo + ((hi - lo) / 2);
                    if (OffsetAtSecond(mid) == offset)
                    {
                        hi = mid;
                    }
                    else
                    {
                        lo = mid;
                    }
                }

                return hi;
            }

            current = previous;
        }

        return null;
    }

    private int FindSpanAtOrAfter(long second)
    {
        for (var i = 0; i < _active.Length; i++)
        {
            if (_active[i].End >= second)
            {
                return i;
            }
        }

        return -1;
    }

    private int FindSpanAtOrBefore(long second)
    {
        for (var i = _active.Length - 1; i >= 0; i--)
        {
            if (_active[i].Start <= second)
            {
                return i;
            }
        }

        return -1;
    }
}
