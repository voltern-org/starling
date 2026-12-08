// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SixLabors.Fonts;
using SixLabors.Fonts.Tables.AdvancedTypographic;
using Starling.Css.FontFace;

namespace Starling.Paint;

/// <summary>Rules out faces by their OpenType cmap ranges before fallback loads their outlines.</summary>
internal static class FontCmapCoverage
{
    private static readonly Tag s_cmap = Tag.Parse("cmap");
    private static readonly ConditionalWeakTable<FontMetrics, UnicodeRangeSet> s_ranges = new();

    public static bool MayContain(FontMetrics metrics, int codePoint) => s_ranges.GetValue(metrics, Read).Contains(codePoint);

    private static UnicodeRangeSet Read(FontMetrics metrics)
    {
        if (!metrics.TryGetTableData(s_cmap, out var data) || data.Length < 4)
        {
            return UnicodeRangeSet.Full;
        }

        var cmap = data.Span;
        int count = BinaryPrimitives.ReadUInt16BigEndian(cmap[2..]);
        if (count > (cmap.Length - 4) / 8)
        {
            return UnicodeRangeSet.Full;
        }

        var ranges = new List<(int, int)>();
        for (var i = 0; i < count; i++)
        {
            var record = cmap[(4 + (i * 8))..];
            var platform = BinaryPrimitives.ReadUInt16BigEndian(record);
            var encoding = BinaryPrimitives.ReadUInt16BigEndian(record[2..]);
            if (platform == 3 && encoding == 0)
            {
                // Symbol fonts can remap a character before looking it up.
                return UnicodeRangeSet.Full;
            }
            if (platform != 0 && !(platform == 3 && encoding is 1 or 10))
            {
                continue;
            }

            var offset = BinaryPrimitives.ReadUInt32BigEndian(record[4..]);
            if (offset > cmap.Length - 2 || !AddRanges(cmap[(int)offset..], ranges))
            {
                return UnicodeRangeSet.Full;
            }
        }

        // Leave legacy encodings and unknown formats to the font library.
        return ranges.Count == 0 ? UnicodeRangeSet.Full : new UnicodeRangeSet(ranges);
    }

    private static bool AddRanges(ReadOnlySpan<byte> table, List<(int, int)> ranges)
    {
        switch (BinaryPrimitives.ReadUInt16BigEndian(table))
        {
            case 4 when table.Length >= 16:
                // Format 4 stores parallel endCode and startCode arrays with a reserved word between them.
                var segments = BinaryPrimitives.ReadUInt16BigEndian(table[6..]) / 2;
                if (segments > (table.Length - 16) / 8)
                {
                    return false;
                }
                var ends = table[14..];
                var starts = table[(16 + (segments * 2))..];
                for (var i = 0; i < segments * 2; i += 2)
                {
                    ranges.Add((BinaryPrimitives.ReadUInt16BigEndian(starts[i..]), BinaryPrimitives.ReadUInt16BigEndian(ends[i..])));
                }
                return true;

            case 12 or 13 when table.Length >= 16:
                // Each 12-byte group starts with its first and last code point.
                var groups = BinaryPrimitives.ReadUInt32BigEndian(table[12..]);
                if (groups > (table.Length - 16) / 12)
                {
                    return false;
                }
                for (var i = 0; i < (int)groups; i++)
                {
                    var group = table[(16 + (i * 12))..];
                    ranges.Add(((int)BinaryPrimitives.ReadUInt32BigEndian(group), (int)BinaryPrimitives.ReadUInt32BigEndian(group[4..])));
                }
                return true;

            case 14:
                // Variation sequences supplement the ordinary character map.
                return true;

            default:
                return false;
        }
    }
}
