// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace Starling.Paint;

/// <summary>
/// Converts a WOFF 2.0 file to the sfnt (TrueType or OpenType) font it
/// encodes, per <see href="https://www.w3.org/TR/WOFF2/">WOFF File Format 2.0</see>.
/// </summary>
internal static class Woff2Decoder
{
    private const uint Signature = 0x774F4632; // 'wOF2'
    private const uint CollectionFlavor = 0x74746366; // 'ttcf'
    private const int HeaderSize = 48;

    // A decoded font larger than this is rejected before allocation. Real web
    // fonts are a few megabytes; the declared sizes come from untrusted input.
    internal const int MaxDecodedSize = 128 * 1024 * 1024;

    private const uint GlyfTag = 0x676C7966;
    private const uint LocaTag = 0x6C6F6361;
    private const uint HmtxTag = 0x686D7478;
    private const uint HeadTag = 0x68656164;
    private const uint HheaTag = 0x68686561;

    // Table tags for flag values 0 to 62 (WOFF2 §4.1, Known Table Tags).
    private static ReadOnlySpan<byte> KnownTags =>
        "cmapheadhheahmtxmaxpnameOS/2postcvt fpgmglyflocaprepCFF VORGEBDTEBLCgasphdmxkernLTSHPCLTVDMXvheavmtxBASEGDEFGPOSGSUBEBSCJSTFMATHCBDTCBLCCOLRCPALSVG sbixacntavarbdatblocbslncvarfdscfeatfmtxfvargvarhstyjustlcarmortmorxopbdproptrakZapfSilfGlatGlocFeatSill"u8;

    public static bool IsWoff2(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(data) == Signature;

    // WOFF 1.0 §§3–5. FontData.IsFont checked the directory and input ranges.
    public static byte[] DecodeWoff1(ReadOnlySpan<byte> data)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(data[12..]);
        var size = BinaryPrimitives.ReadUInt32BigEndian(data[16..]);
        var offset = 12 + (16 * count);
        if (size > MaxDecodedSize || size < offset)
        {
            throw new InvalidDataException("Invalid WOFF size.");
        }

        var tables = new Dictionary<uint, ReadOnlyMemory<byte>>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = data[(44 + (20 * i))..];
            var tag = BinaryPrimitives.ReadUInt32BigEndian(entry);
            var start = BinaryPrimitives.ReadInt32BigEndian(entry[4..]);
            var compressed = BinaryPrimitives.ReadInt32BigEndian(entry[8..]);
            var length = BinaryPrimitives.ReadUInt32BigEndian(entry[12..]);
            if (length > size - offset)
            {
                throw new InvalidDataException("WOFF table exceeds the font size.");
            }

            var input = data.Slice(start, compressed).ToArray();
            if (compressed == length)
            {
                tables.Add(tag, input);
            }
            else
            {
                using var stream = new MemoryStream(input, writable: false);
                using var zlib = new ZLibStream(stream, CompressionMode.Decompress);
                var table = new byte[length];
                zlib.ReadExactly(table);
                if (zlib.ReadByte() != -1)
                {
                    throw new InvalidDataException("WOFF table exceeds its declared size.");
                }

                tables.Add(tag, table);
            }

            offset += ((int)length + 3) & ~3;
        }

        if (offset != size)
        {
            throw new InvalidDataException("WOFF size does not match the table directory.");
        }

        return WriteSfnt(BinaryPrimitives.ReadUInt32BigEndian(data[4..]), tables);
    }

    /// <summary>
    /// Returns the sfnt bytes of <paramref name="woff2"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The data is not a valid WOFF2
    /// file, or it holds a font collection, which this decoder does not
    /// support.</exception>
    public static byte[] Decode(ReadOnlySpan<byte> woff2)
    {
        if (woff2.Length < HeaderSize || !IsWoff2(woff2))
        {
            throw new InvalidDataException("Not a WOFF2 file.");
        }

        var flavor = BinaryPrimitives.ReadUInt32BigEndian(woff2[4..]);
        if (flavor == CollectionFlavor)
        {
            throw new InvalidDataException("WOFF2 font collections are not supported.");
        }

        var numTables = BinaryPrimitives.ReadUInt16BigEndian(woff2[12..]);
        var compressedSize = BinaryPrimitives.ReadUInt32BigEndian(woff2[20..]);
        if (numTables == 0)
        {
            throw new InvalidDataException("WOFF2 file has no tables.");
        }

        var reader = new Reader(woff2, HeaderSize);
        Span<TableEntry> entries = numTables <= 32 ? stackalloc TableEntry[numTables] : new TableEntry[numTables];
        long decompressedSize = 0;
        for (var i = 0; i < numTables; i++)
        {
            var flags = reader.U8();
            var tagIndex = flags & 0x3F;
            var tag = tagIndex == 0x3F
                ? reader.U32()
                : BinaryPrimitives.ReadUInt32BigEndian(KnownTags[(tagIndex * 4)..]);
            var version = flags >> 6;
            var origLength = reader.UIntBase128();

            // §4.1: version 0 transforms glyf and loca and 3 is their null
            // transform. For every other table 0 is the null transform, and
            // only hmtx defines another (1).
            bool transformed;
            if (tag is GlyfTag or LocaTag)
            {
                transformed = version switch
                {
                    0 => true,
                    3 => false,
                    _ => throw new InvalidDataException("Unknown glyf or loca transform."),
                };
            }
            else
            {
                transformed = version switch
                {
                    0 => false,
                    1 when tag == HmtxTag => true,
                    _ => throw new InvalidDataException("Unknown table transform."),
                };
            }

            var length = transformed ? reader.UIntBase128() : origLength;
            if (tag == LocaTag && transformed && length != 0)
            {
                throw new InvalidDataException("Transformed loca must have no data.");
            }

            entries[i] = new TableEntry(tag, transformed, origLength, (int)decompressedSize, (int)length);
            decompressedSize += length;
            if (decompressedSize > MaxDecodedSize || origLength > MaxDecodedSize)
            {
                throw new InvalidDataException("WOFF2 tables are too large.");
            }
        }

        var compressedStart = reader.Position;
        if (compressedSize > (uint)(woff2.Length - compressedStart))
        {
            throw new InvalidDataException("WOFF2 compressed data is truncated.");
        }

        // Keep each untransformed table as a slice until the final sfnt is
        // assembled. Avoid retaining unusually large web fonts in the pool.
        var size = (int)decompressedSize;
        byte[]? rented = null;
        var data = size <= 4 * 1024 * 1024
            ? (rented = ArrayPool<byte>.Shared.Rent(size))
            : GC.AllocateUninitializedArray<byte>(size);
        try
        {
            if (!BrotliDecoder.TryDecompress(woff2.Slice(compressedStart, (int)compressedSize), data.AsSpan(0, size), out var written)
                || written != size)
            {
                throw new InvalidDataException("WOFF2 compressed data does not match its table directory.");
            }
            return DecodeTables(flavor, entries, data.AsMemory(0, size));
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static byte[] DecodeTables(uint flavor, ReadOnlySpan<TableEntry> entries, ReadOnlyMemory<byte> data)
    {
        var tables = new Dictionary<uint, ReadOnlyMemory<byte>>(entries.Length);
        TableEntry? locaEntry = null;
        TableEntry? glyfEntry = null;
        GlyfResult? glyf = null;
        TableEntry? hmtx = null;
        foreach (var entry in entries)
        {
            if (entry.Tag == LocaTag)
            {
                locaEntry ??= entry;
            }
            else if (entry.Tag == GlyfTag)
            {
                glyfEntry ??= entry;
            }

            var source = data.Slice(entry.Offset, entry.Length);
            if (!entry.Transformed)
            {
                if (!tables.TryAdd(entry.Tag, source))
                {
                    throw new InvalidDataException("Duplicate table in WOFF2 directory.");
                }
            }
            else if (entry.Tag == GlyfTag)
            {
                glyf = ReconstructGlyf(source.Span);
                tables[GlyfTag] = glyf.Glyf;
            }
            else if (entry.Tag == HmtxTag)
            {
                hmtx = entry;
            }
        }

        if (glyfEntry.GetValueOrDefault().Transformed != locaEntry.GetValueOrDefault().Transformed)
        {
            throw new InvalidDataException("glyf and loca must both be transformed or both not.");
        }

        if (glyf is not null)
        {
            if (glyf.Loca.Length != locaEntry.GetValueOrDefault().OrigLength)
            {
                throw new InvalidDataException("Reconstructed loca does not match its declared length.");
            }

            tables[LocaTag] = glyf.Loca;
        }

        if (hmtx is { } hmtxEntry)
        {
            if (glyf is null || !tables.TryGetValue(HheaTag, out var hhea) || hhea.Length < 36)
            {
                throw new InvalidDataException("Transformed hmtx needs a transformed glyf and an hhea table.");
            }

            var numberOfHMetrics = BinaryPrimitives.ReadUInt16BigEndian(hhea.Span[34..]);
            var hmtxBytes = ReconstructHmtx(data.Span.Slice(hmtxEntry.Offset, hmtxEntry.Length), numberOfHMetrics, glyf.XMins);
            if (hmtxBytes.Length != hmtxEntry.OrigLength)
            {
                throw new InvalidDataException("Reconstructed hmtx does not match its declared length.");
            }

            tables[HmtxTag] = hmtxBytes;
        }

        return WriteSfnt(flavor, tables);
    }

    private sealed record GlyfResult(ReadOnlyMemory<byte> Glyf, byte[] Loca, short[] XMins);

    // WOFF2 §5.1: rebuilds glyf and loca from the transformed glyf streams.
    private static GlyfResult ReconstructGlyf(ReadOnlySpan<byte> table)
    {
        var header = new Reader(table, 0);
        _ = header.U16(); // reserved
        var optionFlags = header.U16();
        var numGlyphs = header.U16();
        var indexFormat = header.U16();
        Span<int> sizes = stackalloc int[7];
        var offset = 36;
        for (var i = 0; i < sizes.Length; i++)
        {
            var size = header.U32();
            if (size > (uint)(table.Length - offset))
            {
                throw new InvalidDataException("Transformed glyf stream exceeds the table.");
            }

            sizes[i] = (int)size;
            offset += (int)size;
        }

        var start = 36;
        var nContours = new Reader(table.Slice(start, sizes[0]), 0);
        start += sizes[0];
        var nPoints = new Reader(table.Slice(start, sizes[1]), 0);
        start += sizes[1];
        var flagStream = new Reader(table.Slice(start, sizes[2]), 0);
        start += sizes[2];
        var glyphStream = new Reader(table.Slice(start, sizes[3]), 0);
        start += sizes[3];
        var compositeStream = new Reader(table.Slice(start, sizes[4]), 0);
        start += sizes[4];
        var bboxBitmapLength = ((numGlyphs + 31) >> 5) << 2;
        if (bboxBitmapLength > sizes[5])
        {
            throw new InvalidDataException("Transformed glyf bbox bitmap is truncated.");
        }

        var bboxBitmap = table.Slice(start, bboxBitmapLength);
        var bboxStream = new Reader(table.Slice(start + bboxBitmapLength, sizes[5] - bboxBitmapLength), 0);
        start += sizes[5];
        var instructionStream = new Reader(table.Slice(start, sizes[6]), 0);
        start += sizes[6];
        var overlapBitmap = ReadOnlySpan<byte>.Empty;
        if ((optionFlags & 1) != 0)
        {
            var length = (numGlyphs + 7) >> 3;
            if (length > table.Length - start)
            {
                throw new InvalidDataException("Transformed glyf overlap bitmap is truncated.");
            }

            overlapBitmap = table.Slice(start, length);
        }

        var output = new ArrayBufferWriter<byte>(table.Length * 2);
        var loca = new byte[(numGlyphs + 1) * (indexFormat == 0 ? 2 : 4)];
        var xMins = new short[numGlyphs];
        var xs = new int[64];
        var ys = new int[64];
        var endPoints = new ushort[16];
        var glyphStart = 0;
        for (var glyph = 0; glyph < numGlyphs; glyph++)
        {
            var contours = nContours.I16();
            var hasBbox = (bboxBitmap[glyph >> 3] & (0x80 >> (glyph & 7))) != 0;
            if (contours == 0)
            {
                if (hasBbox)
                {
                    throw new InvalidDataException("Empty glyph has an explicit bounding box.");
                }
            }
            else if (contours > 0)
            {
                if (endPoints.Length < contours)
                {
                    endPoints = new ushort[contours];
                }

                var pointCount = 0;
                for (var c = 0; c < contours; c++)
                {
                    pointCount += nPoints.U255();
                    if (pointCount is 0 or > ushort.MaxValue + 1)
                    {
                        throw new InvalidDataException("Simple glyph has an invalid point count.");
                    }

                    endPoints[c] = (ushort)(pointCount - 1);
                }

                if (xs.Length < pointCount)
                {
                    xs = new int[Math.Max(pointCount, xs.Length * 2)];
                    ys = new int[xs.Length];
                }

                var flags = flagStream.Bytes(pointCount);
                DecodeTriplets(flags, ref glyphStream, xs.AsSpan(0, pointCount), ys.AsSpan(0, pointCount));
                var instructions = instructionStream.Bytes(glyphStream.U255());

                short xMin, yMin, xMax, yMax;
                if (hasBbox)
                {
                    (xMin, yMin, xMax, yMax) = (bboxStream.I16(), bboxStream.I16(), bboxStream.I16(), bboxStream.I16());
                }
                else
                {
                    (xMin, yMin, xMax, yMax) = Bounds(xs.AsSpan(0, pointCount), ys.AsSpan(0, pointCount));
                }

                xMins[glyph] = xMin;
                var overlap = !overlapBitmap.IsEmpty && (overlapBitmap[glyph >> 3] & (0x80 >> (glyph & 7))) != 0;
                WriteSimpleGlyph(
                    output,
                    contours,
                    (xMin, yMin, xMax, yMax),
                    endPoints.AsSpan(0, contours),
                    instructions,
                    flags,
                    xs.AsSpan(0, pointCount),
                    ys.AsSpan(0, pointCount),
                    overlap);
            }
            else if (contours == -1)
            {
                if (!hasBbox)
                {
                    throw new InvalidDataException("Composite glyph has no bounding box.");
                }

                var bbox = bboxStream.Bytes(8);
                var componentsStart = compositeStream.Position;
                var haveInstructions = SkipComponents(ref compositeStream);
                var components = compositeStream.Span[componentsStart..compositeStream.Position];

                xMins[glyph] = BinaryPrimitives.ReadInt16BigEndian(bbox);
                var record = output.GetSpan(10 + components.Length);
                BinaryPrimitives.WriteInt16BigEndian(record, -1);
                bbox.CopyTo(record[2..]);
                components.CopyTo(record[10..]);
                output.Advance(10 + components.Length);
                if (haveInstructions)
                {
                    var instructions = instructionStream.Bytes(glyphStream.U255());
                    var tail = output.GetSpan(2 + instructions.Length);
                    BinaryPrimitives.WriteUInt16BigEndian(tail, (ushort)instructions.Length);
                    instructions.CopyTo(tail[2..]);
                    output.Advance(2 + instructions.Length);
                }
            }
            else
            {
                throw new InvalidDataException("Glyph has a negative contour count other than -1.");
            }

            // Pad each glyph to 4 bytes so short loca offsets stay exact.
            var padding = (4 - ((output.WrittenCount - glyphStart) & 3)) & 3;
            output.GetSpan(padding)[..padding].Clear();
            output.Advance(padding);
            glyphStart = output.WrittenCount;
            if (indexFormat == 0)
            {
                if (glyphStart > ushort.MaxValue * 2)
                {
                    throw new InvalidDataException("glyf is too large for short loca offsets.");
                }
                BinaryPrimitives.WriteUInt16BigEndian(loca.AsSpan((glyph + 1) * 2), (ushort)(glyphStart >> 1));
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan((glyph + 1) * 4), (uint)glyphStart);
            }
        }

        return new GlyfResult(output.WrittenMemory, loca, xMins);
    }

    // WOFF2 §5.2: each flag selects one of 128 triplet encodings of a point's
    // (dx, dy). The low bit of the flag holds the sign of one delta and the
    // next bit the sign of the other. The arithmetic has the compact form of
    // TripletDecode in Google's woff2 reference decoder (MIT); see
    // THIRD_PARTY_NOTICES.md.
    private static void DecodeTriplets(ReadOnlySpan<byte> flags, ref Reader glyphStream, Span<int> xs, Span<int> ys)
    {
        int x = 0, y = 0;
        for (var i = 0; i < flags.Length; i++)
        {
            int flag = flags[i] & 0x7F;
            int dx, dy;
            if (flag < 10)
            {
                dx = 0;
                dy = WithSign(flag, ((flag & 14) << 7) + glyphStream.U8());
            }
            else if (flag < 20)
            {
                dx = WithSign(flag, (((flag - 10) & 14) << 7) + glyphStream.U8());
                dy = 0;
            }
            else if (flag < 84)
            {
                var b0 = flag - 20;
                var b1 = glyphStream.U8();
                dx = WithSign(flag, 1 + (b0 & 0x30) + (b1 >> 4));
                dy = WithSign(flag >> 1, 1 + ((b0 & 0x0C) << 2) + (b1 & 0x0F));
            }
            else if (flag < 120)
            {
                var b0 = flag - 84;
                dx = WithSign(flag, 1 + ((b0 / 12) << 8) + glyphStream.U8());
                dy = WithSign(flag >> 1, 1 + (((b0 % 12) >> 2) << 8) + glyphStream.U8());
            }
            else if (flag < 124)
            {
                var b0 = glyphStream.U8();
                var b1 = glyphStream.U8();
                var b2 = glyphStream.U8();
                dx = WithSign(flag, (b0 << 4) + (b1 >> 4));
                dy = WithSign(flag >> 1, ((b1 & 0x0F) << 8) + b2);
            }
            else
            {
                dx = WithSign(flag, glyphStream.U16());
                dy = WithSign(flag >> 1, glyphStream.U16());
            }

            xs[i] = x += dx;
            ys[i] = y += dy;
        }

        static int WithSign(int flag, int value) => (flag & 1) != 0 ? value : -value;
    }

    private static (short, short, short, short) Bounds(ReadOnlySpan<int> xs, ReadOnlySpan<int> ys)
    {
        int xMin = xs[0], xMax = xs[0], yMin = ys[0], yMax = ys[0];
        for (var i = 1; i < xs.Length; i++)
        {
            xMin = Math.Min(xMin, xs[i]);
            xMax = Math.Max(xMax, xs[i]);
            yMin = Math.Min(yMin, ys[i]);
            yMax = Math.Max(yMax, ys[i]);
        }

        return ((short)xMin, (short)yMin, (short)xMax, (short)yMax);
    }

    // Writes a TrueType simple glyph record (OpenType glyf, Simple Glyph
    // Description), using byte-sized deltas and flag repeats where they fit.
    private static void WriteSimpleGlyph(
        ArrayBufferWriter<byte> output,
        short contours,
        (short XMin, short YMin, short XMax, short YMax) bbox,
        ReadOnlySpan<ushort> endPoints,
        ReadOnlySpan<byte> instructions,
        ReadOnlySpan<byte> tripletFlags,
        ReadOnlySpan<int> xs,
        ReadOnlySpan<int> ys,
        bool overlap)
    {
        const byte OnCurve = 0x01, XShort = 0x02, YShort = 0x04, Repeat = 0x08, XSameOrPositive = 0x10, YSameOrPositive = 0x20, OverlapSimple = 0x40;

        var count = xs.Length;
        var maxSize = 10 + (2 * endPoints.Length) + 2 + instructions.Length + (5 * count);
        var span = output.GetSpan(maxSize);
        BinaryPrimitives.WriteInt16BigEndian(span, contours);
        BinaryPrimitives.WriteInt16BigEndian(span[2..], bbox.XMin);
        BinaryPrimitives.WriteInt16BigEndian(span[4..], bbox.YMin);
        BinaryPrimitives.WriteInt16BigEndian(span[6..], bbox.XMax);
        BinaryPrimitives.WriteInt16BigEndian(span[8..], bbox.YMax);
        var pos = 10;
        foreach (var end in endPoints)
        {
            BinaryPrimitives.WriteUInt16BigEndian(span[pos..], end);
            pos += 2;
        }

        BinaryPrimitives.WriteUInt16BigEndian(span[pos..], (ushort)instructions.Length);
        pos += 2;
        instructions.CopyTo(span[pos..]);
        pos += instructions.Length;

        // A point needs at most one flag byte and two bytes per delta.
        // Use the reserved tail for both coordinate streams, then pack
        // them behind the flags. Span.CopyTo permits overlapping ranges.
        var flagPos = pos;
        var xOut = span.Slice(pos + count, 2 * count);
        var yOut = span.Slice(pos + (3 * count), 2 * count);
        var xPos = 0;
        var yPos = 0;
        var flagBytes = 0;
        var lastFlag = -1;
        var repeats = 0;
        for (var i = 0; i < count; i++)
        {
            var dx = xs[i] - (i == 0 ? 0 : xs[i - 1]);
            var dy = ys[i] - (i == 0 ? 0 : ys[i - 1]);
            var flag = (tripletFlags[i] & 0x80) == 0 ? OnCurve : 0;
            if (i == 0 && overlap)
            {
                flag |= OverlapSimple;
            }

            if (dx == 0)
            {
                flag |= XSameOrPositive;
            }
            else if (dx is >= -255 and <= 255)
            {
                flag |= XShort | (dx > 0 ? XSameOrPositive : 0);
                xOut[xPos++] = (byte)Math.Abs(dx);
            }
            else
            {
                BinaryPrimitives.WriteInt16BigEndian(xOut[xPos..], (short)dx);
                xPos += 2;
            }

            if (dy == 0)
            {
                flag |= YSameOrPositive;
            }
            else if (dy is >= -255 and <= 255)
            {
                flag |= YShort | (dy > 0 ? YSameOrPositive : 0);
                yOut[yPos++] = (byte)Math.Abs(dy);
            }
            else
            {
                BinaryPrimitives.WriteInt16BigEndian(yOut[yPos..], (short)dy);
                yPos += 2;
            }

            if (flag == lastFlag && repeats == 0)
            {
                span[flagPos + flagBytes - 1] |= Repeat;
                span[flagPos + flagBytes++] = 1;
                repeats = 1;
            }
            else if (flag == lastFlag && repeats < 255)
            {
                span[flagPos + flagBytes - 1]++;
                repeats++;
            }
            else
            {
                span[flagPos + flagBytes++] = (byte)flag;
                lastFlag = flag;
                repeats = 0;
            }
        }

        pos += flagBytes;
        xOut[..xPos].CopyTo(span[pos..]);
        pos += xPos;
        yOut[..yPos].CopyTo(span[pos..]);
        pos += yPos;
        output.Advance(pos);
    }

    // Advances past one composite glyph's component records and reports
    // whether any of them has WE_HAVE_INSTRUCTIONS.
    private static bool SkipComponents(ref Reader stream)
    {
        const ushort ArgsAreWords = 0x0001, HaveScale = 0x0008, MoreComponents = 0x0020, HaveXYScale = 0x0040, HaveTwoByTwo = 0x0080, HaveInstructions = 0x0100;

        var haveInstructions = false;
        ushort flags;
        do
        {
            flags = stream.U16();
            haveInstructions |= (flags & HaveInstructions) != 0;
            var size = 2 + ((flags & ArgsAreWords) != 0 ? 4 : 2);
            if ((flags & HaveScale) != 0)
            {
                size += 2;
            }
            else if ((flags & HaveXYScale) != 0)
            {
                size += 4;
            }
            else if ((flags & HaveTwoByTwo) != 0)
            {
                size += 8;
            }

            _ = stream.Bytes(size);
        }
        while ((flags & MoreComponents) != 0);

        return haveInstructions;
    }

    // WOFF2 §5.4: rebuilds hmtx, taking each omitted left side bearing from
    // its glyph's xMin.
    private static byte[] ReconstructHmtx(ReadOnlySpan<byte> table, int numberOfHMetrics, short[] xMins)
    {
        var numGlyphs = xMins.Length;
        var reader = new Reader(table, 0);
        var flags = reader.U8();
        if ((flags & 0xFC) != 0 || (flags & 0x03) == 0 || numberOfHMetrics is 0 || numberOfHMetrics > numGlyphs)
        {
            throw new InvalidDataException("Invalid transformed hmtx.");
        }

        var output = new byte[(numberOfHMetrics * 4) + ((numGlyphs - numberOfHMetrics) * 2)];
        for (var i = 0; i < numberOfHMetrics; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(i * 4), reader.U16());
        }

        for (var i = 0; i < numberOfHMetrics; i++)
        {
            var lsb = (flags & 1) != 0 ? xMins[i] : reader.I16();
            BinaryPrimitives.WriteInt16BigEndian(output.AsSpan((i * 4) + 2), lsb);
        }

        for (var i = numberOfHMetrics; i < numGlyphs; i++)
        {
            var lsb = (flags & 2) != 0 ? xMins[i] : reader.I16();
            BinaryPrimitives.WriteInt16BigEndian(output.AsSpan((numberOfHMetrics * 4) + ((i - numberOfHMetrics) * 2)), lsb);
        }

        return output;
    }

    // Writes the sfnt table directory and tables, with the checksums WOFF2 §5
    // requires a decoder to recalculate.
    internal static byte[] WriteSfnt(uint flavor, Dictionary<uint, ReadOnlyMemory<byte>> tables)
    {
        var numTables = tables.Count;
        Span<uint> tags = numTables <= 64 ? stackalloc uint[numTables] : new uint[numTables];
        long size = 12 + (16 * numTables);
        var next = 0;
        foreach (var (tag, table) in tables)
        {
            tags[next++] = tag;
            size += (table.Length + 3) & ~3;
        }
        tags.Sort();

        if (size > MaxDecodedSize)
        {
            throw new InvalidDataException("Decoded font is too large.");
        }

        var font = new byte[size];
        var entrySelector = BitOperations.Log2((uint)numTables);
        var searchRange = (1 << entrySelector) * 16;
        BinaryPrimitives.WriteUInt32BigEndian(font, flavor);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), (ushort)numTables);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(6), (ushort)searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(8), (ushort)entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(10), (ushort)((numTables * 16) - searchRange));

        var directoryLength = 12 + (16 * numTables);
        var offset = directoryLength;
        uint tableSum = 0;
        var headOffset = -1;
        for (var i = 0; i < numTables; i++)
        {
            var table = tables[tags[i]];
            table.Span.CopyTo(font.AsSpan(offset));
            if (tags[i] == HeadTag && table.Length >= 12)
            {
                headOffset = offset;
                font.AsSpan(offset + 8, 4).Clear();
            }

            var record = font.AsSpan(12 + (16 * i));
            BinaryPrimitives.WriteUInt32BigEndian(record, tags[i]);
            var checksum = Checksum(font.AsSpan(offset, (table.Length + 3) & ~3));
            tableSum += checksum;
            BinaryPrimitives.WriteUInt32BigEndian(record[4..], checksum);
            BinaryPrimitives.WriteUInt32BigEndian(record[8..], (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(record[12..], (uint)table.Length);
            offset += (table.Length + 3) & ~3;
        }

        if (headOffset >= 0)
        {
            // The padded tables are word-aligned, so their checksums add
            // directly to the header and directory checksum.
            var checksum = tableSum + Checksum(font.AsSpan(0, directoryLength));
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(headOffset + 8), 0xB1B0AFBA - checksum);
        }

        return font;
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (var i = 0; i + 4 <= data.Length; i += 4)
        {
            sum += BinaryPrimitives.ReadUInt32BigEndian(data[i..]);
        }

        return sum;
    }

    private readonly record struct TableEntry(uint Tag, bool Transformed, uint OrigLength, int Offset, int Length);

    private ref struct Reader(ReadOnlySpan<byte> span, int position)
    {
        public readonly ReadOnlySpan<byte> Span = span;

        public int Position { get; private set; } = position;

        public ReadOnlySpan<byte> Bytes(int count)
        {
            if ((uint)count > (uint)(Span.Length - Position))
            {
                throw new InvalidDataException("WOFF2 data is truncated.");
            }

            var bytes = Span.Slice(Position, count);
            Position += count;
            return bytes;
        }

        public byte U8() => Bytes(1)[0];

        public ushort U16() => BinaryPrimitives.ReadUInt16BigEndian(Bytes(2));

        public short I16() => BinaryPrimitives.ReadInt16BigEndian(Bytes(2));

        public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Bytes(4));

        // WOFF2 §3.1 255UInt16.
        public int U255()
        {
            var code = U8();
            return code switch
            {
                253 => U16(),
                254 => U8() + (253 * 2),
                255 => U8() + 253,
                _ => code,
            };
        }

        // WOFF2 §3.1 UIntBase128: at most five bytes, no leading zero byte,
        // no overflow past 32 bits.
        public uint UIntBase128()
        {
            uint value = 0;
            for (var i = 0; i < 5; i++)
            {
                var b = U8();
                if ((i == 0 && b == 0x80) || (value & 0xFE000000) != 0)
                {
                    throw new InvalidDataException("Invalid UIntBase128.");
                }

                value = (value << 7) | (uint)(b & 0x7F);
                if ((b & 0x80) == 0)
                {
                    return value;
                }
            }

            throw new InvalidDataException("UIntBase128 is longer than five bytes.");
        }
    }
}
