// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using AwesomeAssertions;
using Starling.Js.Intrinsics.Temporal;
using Starling.Spec;

namespace Starling.Js.Tests.Intrinsics;

/// <summary>The TZif reader that restores the seconds of UTC offsets, driven
/// through <see cref="TzifOffsets.For"/> with files written under a temporary
/// <c>TZDIR</c>, so the tests do not depend on host zoneinfo.</summary>
[TestClass]
[DoNotParallelize]
public class TzifOffsetsTests
{
    private const string Url = "https://www.rfc-editor.org/rfc/rfc8536#section-";

    // A v2 file: an empty v1 block, then a 64-bit block with two transitions,
    // designations, optional leap records and the indicator arrays.
    // Types: 0 = -0:44:30 (LMT), 1 = -0:44, 2 = +0:00.
    private static byte[] File2(char version, int leapCount)
    {
        var bytes = new List<byte>();
        bytes.AddRange(Header(version, [0, 0, 0, 0, 1, 1]));
        bytes.AddRange(new byte[7]);
        bytes.AddRange(Header(version, [3, 3, leapCount, 2, 3, 12]));
        bytes.AddRange(Int64(-1_000));
        bytes.AddRange(Int64(63_072_000));
        bytes.Add(1);
        bytes.Add(2);
        foreach (var offset in new[] { -2_670, -2_640, 0 })
        {
            bytes.AddRange(Int32(offset));
            bytes.Add(0);
            bytes.Add(0);
        }

        bytes.AddRange("LMT\0MMT\0GMT\0"u8.ToArray());
        // The first leap seconds as a "right/" file stores them: 1972-07-01 and 1973-01-01 in leap time
        // (the second occurrence counts the first leap), with corrections 1 and 2.
        long[] occurrences = [78_796_800, 94_694_401];
        for (var i = 0; i < leapCount; i++)
        {
            bytes.AddRange(Int64(occurrences[i]));
            bytes.AddRange(Int32(i + 1));
        }

        bytes.AddRange(new byte[6]);
        return [.. bytes];
    }

    // Counts in header order: isutcnt, isstdcnt, leapcnt, timecnt, typecnt, charcnt.
    private static byte[] Header(char version, int[] counts)
    {
        var header = new byte[44];
        "TZif"u8.CopyTo(header);
        header[4] = (byte)version;
        for (var i = 0; i < counts.Length; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(20 + (i * 4)), counts[i]);
        }

        return header;
    }

    private static byte[] Int64(long value)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, value);
        return b;
    }

    private static byte[] Int32(int value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, value);
        return b;
    }

    /// <summary>Writes each file under a new TZDIR and returns the
    /// <see cref="TzifOffsets.For"/> result of each. Zone ids are unique per
    /// call, so the process-wide cache never holds an earlier answer.</summary>
    private static TzifOffsets?[] Read(params byte[][] files)
    {
        var directory = Directory.CreateTempSubdirectory("starling-tzif-");
        var previous = Environment.GetEnvironmentVariable("TZDIR");
        try
        {
            var area = $"Test{Guid.NewGuid():N}";
            Directory.CreateDirectory(Path.Combine(directory.FullName, area));
            for (var i = 0; i < files.Length; i++)
            {
                File.WriteAllBytes(Path.Combine(directory.FullName, area, $"Zone{i}"), files[i]);
            }

            Environment.SetEnvironmentVariable("TZDIR", directory.FullName);
            var result = new TzifOffsets?[files.Length];
            for (var i = 0; i < files.Length; i++)
            {
                result[i] = TzifOffsets.For($"{area}/Zone{i}");
            }

            return result;
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZDIR", previous);
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    [Spec("rfc8536", Url + "3", "3 TZif File Format")]
    public void Offsets_follow_the_transitions_of_the_64_bit_block()
    {
        var read = Read(File2('2', 0), File2('3', 0));
        var tzif = read[0]!;
        tzif.OffsetAt(-5_000).Should().Be(-2_670);
        tzif.OffsetAt(-1_001).Should().Be(-2_670);
        tzif.OffsetAt(-1_000).Should().Be(-2_640);
        tzif.OffsetAt(63_071_999).Should().Be(-2_640);

        // From the last transition on, the footer rule applies, which this reader leaves to TimeZoneInfo.
        tzif.OffsetAt(63_072_000).Should().BeNull();
        read[1]!.OffsetAt(0).Should().Be(-2_640);
    }

    [TestMethod]
    [Spec("rfc8536", Url + "3.2", "3.2 TZif Data Block")]
    public void Files_with_leap_second_records_give_no_offsets()
    {
        // With leap records, stored transition times count leap seconds, so they are not POSIX times and a
        // lookup by POSIX second would be late by the correction.
        Read(File2('2', 1), File2('2', 2)).Should().AllSatisfy(t => t.Should().BeNull());
    }

    [TestMethod]
    [Spec("rfc8536", Url + "3.1", "3.1 TZif Header")]
    public void Malformed_truncated_or_missing_files_give_no_offsets()
    {
        var good = File2('2', 0);
        var wrongMagic = File2('2', 0);
        "TZjf"u8.CopyTo(wrongMagic);
        var bad = new List<byte[]> { File2('\0', 0), Array.Empty<byte>(), wrongMagic };

        // Every cut, including those inside the designations and indicators after the ttinfo records.
        for (var length = 0; length < good.Length; length++)
        {
            bad.Add(good.AsSpan(0, length).ToArray());
        }

        var badType = File2('2', 0);
        badType[44 + 7 + 44 + 16] = 7;
        bad.Add(badType);

        var negativeCount = File2('2', 0);
        BinaryPrimitives.WriteInt32BigEndian(negativeCount.AsSpan(44 + 7 + 32), -1);
        bad.Add(negativeCount);

        Read([.. bad]).Should().AllSatisfy(t => t.Should().BeNull());

        // Ids that leave TZDIR, and zones without a file, are not read.
        TzifOffsets.For("../etc/passwd").Should().BeNull();
        TzifOffsets.For("/etc/passwd").Should().BeNull();
        TzifOffsets.For($"Test{Guid.NewGuid():N}/Missing").Should().BeNull();
    }

    [TestMethod]
    [Spec("rfc8536", Url + "3.1", "3.1 TZif Header")]
    public void Type_count_may_be_256_but_not_257()
    {
        // Transition type indices are bytes, 0 to 255.
        var types256 = new List<byte>(Header('2', [0, 0, 0, 0, 1, 1]));
        types256.AddRange(new byte[7]);
        types256.AddRange(Header('2', [0, 0, 0, 0, 256, 1]));
        types256.AddRange(new byte[(256 * 6) + 1]);
        var ok = types256.ToArray();
        var tooMany = types256.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(tooMany.AsSpan(44 + 7 + 36), 257);

        var read = Read(ok, tooMany);
        read[0].Should().NotBeNull();
        read[1].Should().BeNull();
    }
}
