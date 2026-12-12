// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.IO.Compression;

namespace Starling.Paint.Tests;

/// <summary>
/// Encodes a TrueType font as WOFF2 with the version 0 <c>glyf</c> and
/// <c>loca</c> transforms and, when the font allows it, the version 1
/// <c>hmtx</c> transform (https://www.w3.org/TR/WOFF2/ §5). Each point uses
/// the smallest triplet encoding from the §5.2 table.
/// </summary>
internal static class Woff2TestEncoder
{
    private const string KnownTags =
        "cmapheadhheahmtxmaxpnameOS/2postcvt fpgmglyflocaprepCFF VORGEBDTEBLCgasphdmxkernLTSHPCLTVDMXvheavmtxBASEGDEFGPOSGSUBEBSCJSTFMATHCBDTCBLCCOLRCPALSVG sbixacntavarbdatblocbslncvarfdscfeatfmtxfvargvarhstyjustlcarmortmorxopbdproptrakZapfSilfGlatGlocFeatSill";

    // replaceGlyphs: glyf records to encode in place of the font's own, by
    // glyph index.
    public static byte[] Encode(byte[] ttf, bool transformHmtx, IReadOnlyDictionary<int, byte[]>? replaceGlyphs = null)
    {
        var tables = ReadTables(ttf);
        var glyphs = SplitGlyphs(tables["glyf"], tables["loca"], tables["head"], tables["maxp"]);
        foreach (var (index, record) in replaceGlyphs ?? new Dictionary<int, byte[]>())
        {
            glyphs[index] = record;
        }

        var indexFormat = BinaryPrimitives.ReadInt16BigEndian(tables["head"].AsSpan(50));
        var transformedGlyf = TransformGlyf(glyphs, (ushort)indexFormat);
        var xMins = glyphs.Select(g => g.Length == 0 ? (short)0 : BinaryPrimitives.ReadInt16BigEndian(g.AsSpan(2))).ToArray();
        var hmtx = transformHmtx ? TransformHmtx(tables["hmtx"], tables["hhea"], xMins) : null;

        // WOFF2 §4.1 requires loca immediately after glyf.
        var order = tables.Keys.Where(t => t != "loca").Order(StringComparer.Ordinal).ToList();
        order.Insert(order.IndexOf("glyf") + 1, "loca");
        var directory = new MemoryStream();
        var payload = new MemoryStream();
        foreach (var tag in order)
        {
            var original = tables[tag];
            byte[]? transformed = tag switch
            {
                "glyf" => transformedGlyf,
                "loca" => [],
                "hmtx" => hmtx,
                _ => null,
            };
            var known = KnownTags.IndexOf(tag, StringComparison.Ordinal);
            var index = known >= 0 && known % 4 == 0 ? known / 4 : 63;
            var version = tag is "glyf" or "loca" ? 0 : transformed is null ? 0 : 1;
            directory.WriteByte((byte)(index | (version << 6)));
            if (index == 63)
            {
                directory.Write(System.Text.Encoding.ASCII.GetBytes(tag));
            }

            var origLength = tag == "loca" ? (glyphs.Count + 1) * (indexFormat == 0 ? 2 : 4) : original.Length;
            WriteBase128(directory, (uint)origLength);
            if (transformed is not null)
            {
                WriteBase128(directory, (uint)transformed.Length);
            }

            payload.Write(transformed ?? original);
        }

        var compressed = new MemoryStream();
        using (var brotli = new BrotliStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            brotli.Write(payload.ToArray());
        }

        var headerSize = 48;
        var length = headerSize + (int)directory.Length + (int)compressed.Length;
        var paddedLength = (length + 3) & ~3;
        var woff2 = new byte[paddedLength];
        var span = woff2.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span, 0x774F4632);
        BinaryPrimitives.WriteUInt32BigEndian(span[4..], BinaryPrimitives.ReadUInt32BigEndian(ttf));
        BinaryPrimitives.WriteUInt32BigEndian(span[8..], (uint)paddedLength);
        BinaryPrimitives.WriteUInt16BigEndian(span[12..], (ushort)order.Count);
        BinaryPrimitives.WriteUInt32BigEndian(span[16..], (uint)ttf.Length);
        BinaryPrimitives.WriteUInt32BigEndian(span[20..], (uint)compressed.Length);
        BinaryPrimitives.WriteUInt16BigEndian(span[24..], 1);
        directory.ToArray().CopyTo(span[headerSize..]);
        compressed.ToArray().CopyTo(span[(headerSize + (int)directory.Length)..]);
        return woff2;
    }

    /// <summary>The <c>glyf</c> record of glyph <paramref name="index"/>.</summary>
    public static byte[] Glyph(byte[] ttf, int index)
    {
        var tables = ReadTables(ttf);
        return SplitGlyphs(tables["glyf"], tables["loca"], tables["head"], tables["maxp"])[index];
    }

    public static int GlyphCount(byte[] ttf) => BinaryPrimitives.ReadUInt16BigEndian(ReadTables(ttf)["maxp"].AsSpan(4));

    public static Dictionary<string, byte[]> ReadTables(byte[] ttf)
    {
        var tables = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var count = BinaryPrimitives.ReadUInt16BigEndian(ttf.AsSpan(4));
        for (var i = 0; i < count; i++)
        {
            var record = ttf.AsSpan(12 + (16 * i));
            var tag = System.Text.Encoding.ASCII.GetString(record[..4]);
            var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..]);
            tables[tag] = ttf.AsSpan(offset, length).ToArray();
        }

        return tables;
    }

    private static List<byte[]> SplitGlyphs(byte[] glyf, byte[] loca, byte[] head, byte[] maxp)
    {
        var numGlyphs = BinaryPrimitives.ReadUInt16BigEndian(maxp.AsSpan(4));
        var longOffsets = BinaryPrimitives.ReadInt16BigEndian(head.AsSpan(50)) != 0;
        uint Offset(int i) => longOffsets
            ? BinaryPrimitives.ReadUInt32BigEndian(loca.AsSpan(i * 4))
            : BinaryPrimitives.ReadUInt16BigEndian(loca.AsSpan(i * 2)) * 2u;

        var glyphs = new List<byte[]>(numGlyphs);
        for (var i = 0; i < numGlyphs; i++)
        {
            glyphs.Add(glyf.AsSpan((int)Offset(i), (int)(Offset(i + 1) - Offset(i))).ToArray());
        }

        return glyphs;
    }

    private static byte[] TransformGlyf(List<byte[]> glyphs, ushort indexFormat)
    {
        var nContours = new MemoryStream();
        var nPoints = new MemoryStream();
        var flagStream = new MemoryStream();
        var glyphStream = new MemoryStream();
        var compositeStream = new MemoryStream();
        var bboxBitmap = new byte[((glyphs.Count + 31) >> 5) << 2];
        var bboxStream = new MemoryStream();
        var instructionStream = new MemoryStream();
        var overlapBitmap = new byte[(glyphs.Count + 7) >> 3];
        var anyOverlap = false;

        for (var g = 0; g < glyphs.Count; g++)
        {
            var record = glyphs[g];
            var contours = record.Length == 0 ? (short)0 : BinaryPrimitives.ReadInt16BigEndian(record);
            WriteI16(nContours, contours);
            if (contours == 0)
            {
                continue;
            }

            var bbox = record.AsSpan(2, 8);
            if (contours < 0)
            {
                bboxBitmap[g >> 3] |= (byte)(0x80 >> (g & 7));
                bboxStream.Write(bbox);
                var pos = 10;
                ushort flags;
                var hasInstructions = false;
                do
                {
                    flags = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(pos));
                    hasInstructions |= (flags & 0x0100) != 0;
                    var size = 4 + ((flags & 0x0001) != 0 ? 4 : 2)
                        + ((flags & 0x0008) != 0 ? 2 : (flags & 0x0040) != 0 ? 4 : (flags & 0x0080) != 0 ? 8 : 0);
                    compositeStream.Write(record.AsSpan(pos, size));
                    pos += size;
                }
                while ((flags & 0x0020) != 0);

                if (hasInstructions)
                {
                    var length = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(pos));
                    Write255UInt16(glyphStream, length);
                    instructionStream.Write(record.AsSpan(pos + 2, length));
                }

                continue;
            }

            var (xs, ys, onCurve, instructions, firstFlag) = ParseSimpleGlyph(record, contours);
            var previous = -1;
            for (var c = 0; c < contours; c++)
            {
                int end = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(10 + (2 * c)));
                Write255UInt16(nPoints, end - previous);
                previous = end;
            }

            for (var i = 0; i < xs.Length; i++)
            {
                var dx = xs[i] - (i == 0 ? 0 : xs[i - 1]);
                var dy = ys[i] - (i == 0 ? 0 : ys[i - 1]);
                var (flag, data) = EncodeTriplet(dx, dy);
                flagStream.WriteByte((byte)(flag | (onCurve[i] ? 0 : 0x80)));
                glyphStream.Write(data);
            }

            Write255UInt16(glyphStream, instructions.Length);
            instructionStream.Write(instructions);

            short[] computed = [(short)xs.Min(), (short)ys.Min(), (short)xs.Max(), (short)ys.Max()];
            for (var i = 0; i < 4; i++)
            {
                if (computed[i] != BinaryPrimitives.ReadInt16BigEndian(bbox[(2 * i)..]))
                {
                    bboxBitmap[g >> 3] |= (byte)(0x80 >> (g & 7));
                    bboxStream.Write(bbox);
                    break;
                }
            }

            if ((firstFlag & 0x40) != 0)
            {
                overlapBitmap[g >> 3] |= (byte)(0x80 >> (g & 7));
                anyOverlap = true;
            }
        }

        var output = new MemoryStream();
        WriteU16(output, 0);
        WriteU16(output, (ushort)(anyOverlap ? 1 : 0));
        WriteU16(output, (ushort)glyphs.Count);
        WriteU16(output, indexFormat);
        MemoryStream[] streams = [nContours, nPoints, flagStream, glyphStream, compositeStream];
        foreach (var s in streams)
        {
            WriteU32(output, (uint)s.Length);
        }

        WriteU32(output, (uint)(bboxBitmap.Length + bboxStream.Length));
        WriteU32(output, (uint)instructionStream.Length);
        foreach (var s in streams)
        {
            output.Write(s.ToArray());
        }

        output.Write(bboxBitmap);
        output.Write(bboxStream.ToArray());
        output.Write(instructionStream.ToArray());
        if (anyOverlap)
        {
            output.Write(overlapBitmap);
        }

        return output.ToArray();
    }

    private static (int[] Xs, int[] Ys, bool[] OnCurve, byte[] Instructions, byte FirstFlag) ParseSimpleGlyph(byte[] record, short contours)
    {
        var pointCount = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(10 + (2 * (contours - 1)))) + 1;
        var pos = 10 + (2 * contours);
        var instructionLength = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(pos));
        var instructions = record.AsSpan(pos + 2, instructionLength).ToArray();
        pos += 2 + instructionLength;

        var flags = new byte[pointCount];
        for (var i = 0; i < pointCount;)
        {
            var flag = record[pos++];
            flags[i++] = flag;
            if ((flag & 0x08) != 0)
            {
                for (int repeat = record[pos++]; repeat > 0; repeat--)
                {
                    flags[i++] = flag;
                }
            }
        }

        var xs = new int[pointCount];
        var ys = new int[pointCount];
        pos = ReadCoordinates(record, pos, flags, xs, shortBit: 0x02, sameBit: 0x10);
        ReadCoordinates(record, pos, flags, ys, shortBit: 0x04, sameBit: 0x20);
        return (xs, ys, flags.Select(f => (f & 1) != 0).ToArray(), instructions, flags[0]);
    }

    private static int ReadCoordinates(byte[] record, int pos, byte[] flags, int[] values, int shortBit, int sameBit)
    {
        var value = 0;
        for (var i = 0; i < flags.Length; i++)
        {
            if ((flags[i] & shortBit) != 0)
            {
                var delta = record[pos++];
                value += (flags[i] & sameBit) != 0 ? delta : -delta;
            }
            else if ((flags[i] & sameBit) == 0)
            {
                value += BinaryPrimitives.ReadInt16BigEndian(record.AsSpan(pos));
                pos += 2;
            }

            values[i] = value;
        }

        return pos;
    }

    // WOFF2 §5.2 triplet table. Rows 0-9 hold dy alone, 10-19 dx alone, 20-83
    // both in 4 bits, 84-119 both in 8 bits, 120-123 in 12 and 124-127 in 16.
    private static (int Flag, byte[] Data) EncodeTriplet(int dx, int dy)
    {
        var ax = Math.Abs(dx);
        var ay = Math.Abs(dy);
        var xSign = dx >= 0 ? 1 : 0;
        var ySign = dy >= 0 ? 2 : 0;
        if (dx == 0 && ay < 1280)
        {
            return (((ay >> 8) * 2) + (dy >= 0 ? 1 : 0), [(byte)ay]);
        }

        if (dy == 0 && ax < 1280)
        {
            return (10 + ((ax >> 8) * 2) + xSign, [(byte)ax]);
        }

        if (ax is >= 1 and <= 64 && ay is >= 1 and <= 64)
        {
            var bx = ax - 1;
            var by = ay - 1;
            return (20 + ((bx >> 4) * 16) + ((by >> 4) * 4) + xSign + ySign, [(byte)(((bx & 15) << 4) | (by & 15))]);
        }

        if (ax is >= 1 and <= 768 && ay is >= 1 and <= 768)
        {
            var bx = ax - 1;
            var by = ay - 1;
            return (84 + ((bx >> 8) * 12) + ((by >> 8) * 4) + xSign + ySign, [(byte)bx, (byte)by]);
        }

        if (ax < 4096 && ay < 4096)
        {
            return (120 + xSign + ySign, [(byte)(ax >> 4), (byte)(((ax & 15) << 4) | (ay >> 8)), (byte)ay]);
        }

        return (124 + xSign + ySign, [(byte)(ax >> 8), (byte)ax, (byte)(ay >> 8), (byte)ay]);
    }

    private static byte[]? TransformHmtx(byte[] hmtx, byte[] hhea, short[] xMins)
    {
        var numberOfHMetrics = BinaryPrimitives.ReadUInt16BigEndian(hhea.AsSpan(34));
        short Lsb(int i) => i < numberOfHMetrics
            ? BinaryPrimitives.ReadInt16BigEndian(hmtx.AsSpan((i * 4) + 2))
            : BinaryPrimitives.ReadInt16BigEndian(hmtx.AsSpan((numberOfHMetrics * 4) + ((i - numberOfHMetrics) * 2)));

        var proportional = Enumerable.Range(0, numberOfHMetrics).All(i => Lsb(i) == xMins[i]);
        var monospaced = Enumerable.Range(numberOfHMetrics, xMins.Length - numberOfHMetrics).All(i => Lsb(i) == xMins[i]);
        if (!proportional && !monospaced)
        {
            return null;
        }

        var output = new MemoryStream();
        output.WriteByte((byte)((proportional ? 1 : 0) | (monospaced ? 2 : 0)));
        for (var i = 0; i < numberOfHMetrics; i++)
        {
            output.Write(hmtx.AsSpan(i * 4, 2));
        }

        for (var i = 0; !proportional && i < numberOfHMetrics; i++)
        {
            WriteI16(output, Lsb(i));
        }

        for (var i = numberOfHMetrics; !monospaced && i < xMins.Length; i++)
        {
            WriteI16(output, Lsb(i));
        }

        return output.ToArray();
    }

    private static void Write255UInt16(Stream stream, int value)
    {
        switch (value)
        {
            case < 253:
                stream.WriteByte((byte)value);
                break;
            case < 506:
                stream.WriteByte(255);
                stream.WriteByte((byte)(value - 253));
                break;
            case < 762:
                stream.WriteByte(254);
                stream.WriteByte((byte)(value - 506));
                break;
            default:
                stream.WriteByte(253);
                WriteU16(stream, (ushort)value);
                break;
        }
    }

    private static void WriteBase128(Stream stream, uint value)
    {
        var size = 1;
        while (size < 5 && value >> (7 * size) != 0)
        {
            size++;
        }

        for (var i = size - 1; i >= 0; i--)
        {
            stream.WriteByte((byte)(((value >> (7 * i)) & 0x7F) | (i > 0 ? 0x80u : 0u)));
        }
    }

    private static void WriteU16(Stream stream, ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteI16(Stream stream, short value) => WriteU16(stream, (ushort)value);

    private static void WriteU32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }
}
