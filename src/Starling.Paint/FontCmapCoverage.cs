// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SixLabors.Fonts;
using SixLabors.Fonts.Tables.AdvancedTypographic;

namespace Starling.Paint;

/// <summary>Rules out faces by their OpenType cmap ranges before fallback loads their outlines.</summary>
internal static class FontCmapCoverage
{
    private static readonly Tag s_cmap = Tag.Parse("cmap");
    private static readonly ConditionalWeakTable<FontMetrics, Cmap> s_tables = new();

    private sealed record Cmap(ReadOnlyMemory<byte> Data);

    public static bool MayContain(FontMetrics metrics, int codePoint)
    {
        var cmap = s_tables.GetValue(metrics, static face =>
            new Cmap(face.TryGetTableData(s_cmap, out var data) ? data : default)).Data.Span;
        if (cmap.Length < 4)
        {
            return true;
        }

        int count = BinaryPrimitives.ReadUInt16BigEndian(cmap[2..]);
        if (count > (cmap.Length - 4) / 8)
        {
            return true;
        }

        var hasUnicodeMap = false;
        for (var i = 0; i < count; i++)
        {
            var record = cmap[(4 + (i * 8))..];
            var platform = BinaryPrimitives.ReadUInt16BigEndian(record);
            var encoding = BinaryPrimitives.ReadUInt16BigEndian(record[2..]);
            if (platform == 3 && encoding == 0)
            {
                // Symbol fonts can remap a character before looking it up.
                return true;
            }

            if (platform != 0 && !(platform == 3 && encoding is 1 or 10))
            {
                continue;
            }

            var offset = BinaryPrimitives.ReadUInt32BigEndian(record[4..]);
            if (offset > cmap.Length - 2)
            {
                return true;
            }

            var table = cmap[(int)offset..];
            var format = BinaryPrimitives.ReadUInt16BigEndian(table);
            if (format == 14)
            {
                // Variation sequences supplement the ordinary character map.
                continue;
            }

            if (MayContain(table, format, codePoint))
            {
                return true;
            }

            hasUnicodeMap = true;
        }

        return !hasUnicodeMap;
    }

    private static bool MayContain(ReadOnlySpan<byte> table, ushort format, int codePoint)
    {
        if (table.Length < 16)
        {
            return true;
        }

        var count = format switch
        {
            4 => BinaryPrimitives.ReadUInt16BigEndian(table[6..]) / 2,
            12 or 13 => BinaryPrimitives.ReadInt32BigEndian(table[12..]),
            _ => 0,
        };
        if (count <= 0 || count > (table.Length - 16) / (format == 4 ? 8 : 12))
        {
            return true;
        }

        // OpenType orders segments by end code. Find the first possible
        // segment in place, without expanding thousands of ranges per face.
        var low = 0;
        var high = count;
        while (low < high)
        {
            var mid = (low + high) >>> 1;
            var end = format == 4
                ? BinaryPrimitives.ReadUInt16BigEndian(table[(14 + (mid * 2))..])
                : BinaryPrimitives.ReadUInt32BigEndian(table[(20 + (mid * 12))..]);
            if (end < codePoint)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        if (low == count)
        {
            return false;
        }

        // Format 4 has parallel endCode and startCode arrays. Formats 12 and
        // 13 store both bounds together in each 12-byte group.
        var start = format == 4
            ? BinaryPrimitives.ReadUInt16BigEndian(table[(16 + (count * 2) + (low * 2))..])
            : BinaryPrimitives.ReadUInt32BigEndian(table[(16 + (low * 12))..]);
        return start <= codePoint;
    }
}
