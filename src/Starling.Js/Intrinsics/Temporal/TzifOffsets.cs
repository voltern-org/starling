// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace Starling.Js.Intrinsics.Temporal;

/// <summary>Exact UTC offsets, in seconds, from the TZif file of a zone
/// (RFC 8536) in the host zoneinfo directory that <see cref="TimeZoneInfo"/>
/// reads on Linux and macOS. <see cref="TimeZoneInfo"/> rounds offsets to whole
/// minutes, which loses the seconds of local mean time and of zones such as
/// <c>Africa/Monrovia</c> before 1972. Instants at or after the last transition
/// in the file, and hosts without the file, give <see langword="null"/>.</summary>
internal sealed class TzifOffsets
{
    private const int HeaderLength = 44;

    private static readonly ConcurrentDictionary<string, TzifOffsets?> Cache = new(StringComparer.Ordinal);

    private readonly long[] _transitions;
    private readonly int[] _offsetAfter;
    private readonly int _initialOffset;

    private TzifOffsets(long[] transitions, int[] offsetAfter, int initialOffset)
    {
        _transitions = transitions;
        _offsetAfter = offsetAfter;
        _initialOffset = initialOffset;
    }

    /// <summary>The offsets of a host zone, by its <see cref="TimeZoneInfo.Id"/>.</summary>
    public static TzifOffsets? For(string zoneId)
        => Cache.GetOrAdd(zoneId, static id => Load(
            Environment.GetEnvironmentVariable("TZDIR") is { Length: > 0 } tzdir ? tzdir : "/usr/share/zoneinfo", id));

    /// <summary>The offset at <paramref name="second"/>, or <see langword="null"/>
    /// when the file has no transition after it.</summary>
    public long? OffsetAt(long second)
    {
        if (_transitions.Length == 0 || second >= _transitions[^1])
        {
            return null;
        }

        var index = Array.BinarySearch(_transitions, second);
        index = index >= 0 ? index : ~index - 1;
        return index < 0 ? _initialOffset : _offsetAfter[index];
    }

    private static TzifOffsets? Load(string directory, string zoneId)
    {
        // Host zone ids are relative paths such as "Africa/Monrovia"; anything else is not read.
        if (zoneId.Length == 0 || zoneId.Contains("..", StringComparison.Ordinal) || zoneId.StartsWith('/')
            || zoneId.Contains('\\'))
        {
            return null;
        }

        try
        {
            return Parse(File.ReadAllBytes(Path.Combine(directory, zoneId)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Reads the 64-bit data block of a version 2 or later TZif file.
    /// Returns <see langword="null"/> for any other input, and for files with
    /// leap-second records, whose transition times are not POSIX times.</summary>
    private static TzifOffsets? Parse(ReadOnlySpan<byte> bytes)
    {
        if (!TryCounts(bytes, out var v1) || bytes[4] < (byte)'2')
        {
            return null;
        }

        var v1Length = HeaderLength + (v1.TimeCount * 5) + (v1.TypeCount * 6) + v1.CharCount + (v1.LeapCount * 8)
            + v1.StdCount + v1.UtCount;
        if (bytes.Length < v1Length || !TryCounts(bytes[v1Length..], out var v2) || v2.TypeCount == 0 || v2.LeapCount != 0)
        {
            return null;
        }

        // The v2 data block: transition times (8), type indices (1), ttinfo (6), designations, leap records
        // (8 + 4), standard/wall and UT/local indicators. A file shorter than the declared block is rejected.
        var body = bytes[(v1Length + HeaderLength)..];
        var v2Length = (v2.TimeCount * 9) + (v2.TypeCount * 6) + v2.CharCount + (v2.LeapCount * 12) + v2.StdCount
            + v2.UtCount;
        if (body.Length < v2Length)
        {
            return null;
        }

        var types = body[(v2.TimeCount * 9)..];
        var typeOffsets = new int[v2.TypeCount];
        for (var i = 0; i < typeOffsets.Length; i++)
        {
            typeOffsets[i] = BinaryPrimitives.ReadInt32BigEndian(types[(i * 6)..]);
        }

        var transitions = new long[v2.TimeCount];
        var offsetAfter = new int[v2.TimeCount];
        for (var i = 0; i < transitions.Length; i++)
        {
            transitions[i] = BinaryPrimitives.ReadInt64BigEndian(body[(i * 8)..]);
            var type = body[(v2.TimeCount * 8) + i];
            if (type >= v2.TypeCount || (i > 0 && transitions[i] <= transitions[i - 1]))
            {
                return null;
            }

            offsetAfter[i] = typeOffsets[type];
        }

        return new TzifOffsets(transitions, offsetAfter, typeOffsets[0]);
    }

    private static bool TryCounts(ReadOnlySpan<byte> bytes, out TzifCounts counts)
    {
        counts = default;
        if (bytes.Length < HeaderLength || !bytes[..4].SequenceEqual("TZif"u8))
        {
            return false;
        }

        var c = bytes[20..HeaderLength];
        counts = new TzifCounts
        {
            UtCount = BinaryPrimitives.ReadInt32BigEndian(c),
            StdCount = BinaryPrimitives.ReadInt32BigEndian(c[4..]),
            LeapCount = BinaryPrimitives.ReadInt32BigEndian(c[8..]),
            TimeCount = BinaryPrimitives.ReadInt32BigEndian(c[12..]),
            TypeCount = BinaryPrimitives.ReadInt32BigEndian(c[16..]),
            CharCount = BinaryPrimitives.ReadInt32BigEndian(c[20..]),
        };

        // Real files have a few thousand entries at most; the bound keeps the length arithmetic in range.
        const int Max = 1 << 20;
        return counts.UtCount is >= 0 and < Max && counts.StdCount is >= 0 and < Max && counts.LeapCount is >= 0 and < Max
            && counts.TimeCount is >= 0 and < Max && counts.TypeCount is >= 0 and <= 256 && counts.CharCount is >= 0 and < Max;
    }

    private readonly record struct TzifCounts
    {
        public required int UtCount { get; init; }

        public required int StdCount { get; init; }

        public required int LeapCount { get; init; }

        public required int TimeCount { get; init; }

        public required int TypeCount { get; init; }

        public required int CharCount { get; init; }
    }
}
