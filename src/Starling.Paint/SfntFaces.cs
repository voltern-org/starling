// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Text;
using Starling.Common.Text;
using Starling.Css.FontLoading;

namespace Starling.Paint;

/// <summary>
/// Reads the style data of the faces in an OpenType file or collection
/// (<c>.ttc</c>), and copies one face of a collection out as a standalone
/// font. Discovery skips outlines until the matcher picks a face.
/// </summary>
internal static class SfntFaces
{
    private const uint CollectionTag = 0x74746366; // 'ttcf'
    private const uint Os2Tag = 0x4F532F32;        // 'OS/2'
    private const uint HeadTag = 0x68656164;       // 'head'
    private const uint BaseTag = 0x42415345;       // 'BASE'
    private const uint FvarTag = 0x66766172;       // 'fvar'
    private const uint WghtTag = 0x77676874;       // 'wght'
    private const uint WdthTag = 0x77647468;       // 'wdth'
    private const uint SlntTag = 0x736C6E74;       // 'slnt'
    private const int MaxStyleTableLength = 64 * 1024;

    internal readonly record struct Axis(uint Tag, float Min, float Max);
    internal sealed record Face(FontFaceTraits Traits, SfntMetrics Metrics, Axis[] Axes);
    internal sealed record Entry(Face Face, int? CollectionIndex, string[] Families, string[] LocalNames, Lazy<byte[]>? Cmap);

    public static Face? ReadSingle(byte[] bytes)
    {
        using var font = new MemoryStream(bytes, writable: false);
        return TableRecords(font, 0) is { } records ? ReadFace(font, records) : null;
    }

    public static IEnumerable<Entry> Discover(Stream font)
    {
        var directories = FaceDirectories(font);
        for (var i = 0; i < directories.Length; i++)
        {
            if (TableRecords(font, directories[i]) is not { } records || ReadFace(font, records) is not { } face)
            {
                continue;
            }

            var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var localNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Lazy<byte[]>? cmap = null;
            foreach (var record in records)
            {
                if (record.Tag == 0x6E616D65 && record.Length <= 1024 * 1024) // name
                {
                    ReadNames(ReadAt(font, record.Offset, record.Length), families, localNames);
                }
                else if (record.Tag == 0x636D6170 && record.Length <= 1024 * 1024) // cmap
                {
                    // A collection can have a large character map for each regional face.
                    // Only system fallback needs the map, after discovery closes the file.
                    if (font is FileStream file)
                    {
                        var path = file.Name;
                        cmap = new(() => ReadCmap(path, record));
                    }
                    else
                    {
                        cmap = new(ReadAt(font, record.Offset, record.Length) ?? []);
                    }
                }
            }

            yield return new Entry(face, directories[i] == 0 ? null : i, [.. families], [.. localNames], cmap);
        }
    }

    private static byte[] ReadCmap(string path, TableRecord record)
    {
        try
        {
            using var file = File.OpenRead(path);
            return ReadAt(file, record.Offset, record.Length) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void ReadNames(ReadOnlySpan<byte> table, HashSet<string> families, HashSet<string> localNames)
    {
        if (table.Length < 6)
        {
            return;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(table[2..]);
        var storage = BinaryPrimitives.ReadUInt16BigEndian(table[4..]);
        for (var i = 0; i < count && 18 + (12 * i) <= table.Length; i++)
        {
            var record = table[(6 + (12 * i))..];
            var platform = BinaryPrimitives.ReadUInt16BigEndian(record);
            var id = BinaryPrimitives.ReadUInt16BigEndian(record[6..]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(record[8..]);
            var start = storage + BinaryPrimitives.ReadUInt16BigEndian(record[10..]);
            if (id is not (1 or 16 or 4 or 6) || start + length > table.Length || length is 0 or > 4096)
            {
                continue;
            }

            var bytes = table.Slice(start, length);
            var name = platform switch
            {
                0 or 3 => Encoding.BigEndianUnicode.GetString(bytes),
                1 when Ascii.IsValid(bytes) => Encoding.ASCII.GetString(bytes),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(name))
            {
                (id is 1 or 16 ? families : localNames).Add(name);
            }
        }
    }

    /// <summary>
    /// A standalone font holding face <paramref name="index"/> of the
    /// collection <paramref name="font"/>, or null when the stream is not a
    /// collection with that face.
    /// </summary>
    public static byte[]? ExtractCollectionFace(Stream font, int index)
    {
        ArgumentNullException.ThrowIfNull(font);
        var header = ReadAt(font, 0, 12);
        if (header is null || BinaryPrimitives.ReadUInt32BigEndian(header) != CollectionTag)
        {
            return null;
        }

        var directories = FaceDirectories(font);
        if (index < 0 || index >= directories.Length)
        {
            return null;
        }

        var records = TableRecords(font, directories[index]);
        if (records is null)
        {
            return null;
        }

        var headerLength = 12 + (16 * records.Count);
        var total = headerLength;
        foreach (var record in records)
        {
            if (record.Length > Array.MaxLength - total - 3)
            {
                return null;
            }

            total += Pad4(record.Length);
        }

        // The directory keeps its table order and checksums. Only the offsets
        // change, because a collection counts them from the file start.
        // Installed faces live for the process and cross the native boundary on every run.
        var face = GC.AllocateArray<byte>(total, pinned: true);
        var directory = ReadAt(font, directories[index], headerLength);
        if (directory is null)
        {
            return null;
        }

        directory.CopyTo(face, 0);
        var position = headerLength;
        for (var t = 0; t < records.Count; t++)
        {
            var record = records[t];
            font.Position = record.Offset;
            font.ReadExactly(face, position, record.Length);
            BinaryPrimitives.WriteUInt32BigEndian(face.AsSpan(12 + (16 * t) + 8), (uint)position);
            position += Pad4(record.Length);
        }

        return face;
    }

    private readonly record struct TableRecord(uint Tag, long Offset, int Length);

    internal static byte[]? ReadTable(Stream font, uint tag)
    {
        if (!font.CanSeek)
        {
            return null;
        }

        var directory = font.Position;
        if (TableRecords(font, directory) is not { } records)
        {
            return null;
        }

        foreach (var record in records)
        {
            if (record.Tag == tag)
            {
                return ReadAt(font, record.Offset, record.Length);
            }
        }

        return null;
    }

    internal static byte[]? ReadTable(byte[] font, uint tag)
    {
        using var stream = new MemoryStream(font, writable: false);
        return ReadTable(stream, tag);
    }

    // Reuse the SFNT writer for a private shaping face. Read all table
    // offsets from the validated original and recalculate both checksums.
    internal static byte[]? WithTable(Stream font, uint tag, ReadOnlyMemory<byte> replacement)
    {
        if (!font.CanSeek)
        {
            return null;
        }

        var directory = font.Position;
        if (ReadAt(font, directory, 4) is not { } header)
        {
            return null;
        }

        var flavor = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (flavor is not (0x00010000 or 0x4F54544F or 0x74727565)
            || TableRecords(font, directory) is not { Count: > 0 and < 4096 } records)
        {
            return null;
        }

        var tables = new Dictionary<uint, ReadOnlyMemory<byte>>(records.Count);
        long size = 12 + 16 * records.Count;
        foreach (var record in records)
        {
            size += (record.Length + 3L) & ~3L;
            if (size > Woff2Decoder.MaxDecodedSize)
            {
                return null;
            }

            if (record.Tag == tag)
            {
                if (record.Length != replacement.Length || !tables.TryAdd(tag, replacement))
                {
                    return null;
                }
            }
            else if (ReadAt(font, record.Offset, record.Length) is not { } data || !tables.TryAdd(record.Tag, data))
            {
                return null;
            }
        }

        return tables.ContainsKey(tag) ? Woff2Decoder.WriteSfnt(flavor, tables) : null;
    }

    private static int Pad4(int length) => (length + 3) & ~3;

    private static long[] FaceDirectories(Stream font)
    {
        var header = ReadAt(font, 0, 12);
        if (header is null)
        {
            return [];
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(header) != CollectionTag)
        {
            return [0];
        }

        var count = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)), 4096u);
        var offsets = ReadAt(font, 12, count * 4);
        if (offsets is null)
        {
            return [];
        }

        var directories = new long[count];
        for (var i = 0; i < count; i++)
        {
            directories[i] = BinaryPrimitives.ReadUInt32BigEndian(offsets.AsSpan(i * 4));
        }

        return directories;
    }

    private static List<TableRecord>? TableRecords(Stream font, long directory)
    {
        var header = ReadAt(font, directory, 12);
        if (header is null)
        {
            return null;
        }

        var tableCount = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
        var table = ReadAt(font, directory + 12, 16 * tableCount);
        if (table is null)
        {
            return null;
        }

        var records = new List<TableRecord>(tableCount);
        for (var t = 0; t < tableCount; t++)
        {
            var record = table.AsSpan(16 * t);
            var offset = BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
            var length = BinaryPrimitives.ReadUInt32BigEndian(record[12..]);
            if (offset + (ulong)length > (ulong)font.Length || length > int.MaxValue)
            {
                return null;
            }

            records.Add(new TableRecord(BinaryPrimitives.ReadUInt32BigEndian(record), offset, (int)length));
        }

        return records;
    }

    private static Face? ReadFace(Stream font, List<TableRecord> records)
    {
        byte[]? os2 = null;
        byte[]? head = null;
        byte[]? fvar = null;
        byte[]? hhea = null;
        byte[]? post = null;
        byte[]? baseTable = null;
        var outlines = false;
        foreach (var record in records)
        {
            switch (record.Tag)
            {
                case 0x676C7966 or 0x43464620 or 0x43464632: // glyf, CFF, CFF2
                    outlines = true;
                    break;
                case Os2Tag:
                    os2 = ReadAt(font, record.Offset, Math.Min(record.Length, 90));
                    break;
                case HeadTag:
                    head = ReadAt(font, record.Offset, Math.Min(record.Length, 46));
                    break;
                case FvarTag when record.Length <= MaxStyleTableLength:
                    fvar = ReadAt(font, record.Offset, record.Length);
                    break;
                case 0x68686561: // hhea
                    hhea = ReadAt(font, record.Offset, Math.Min(record.Length, 10));
                    break;
                case 0x706F7374: // post
                    post = ReadAt(font, record.Offset, Math.Min(record.Length, 12));
                    break;
                case BaseTag when record.Length <= MaxStyleTableLength:
                    baseTable = ReadAt(font, record.Offset, record.Length);
                    break;
            }
        }

        // A bitmap-only face may map the code point but has no paths to draw.
        if (!outlines || head is not { Length: >= 46 } || hhea is not { Length: >= 10 }
            || BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(18)) is < 16 or > 16384)
        {
            return null;
        }

        var weight = FontRange.Single(400f);
        var width = FontRange.Single(100f);
        var italic = false;
        if (os2 is { Length: >= 64 })
        {
            var weightClass = BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(4));
            if (weightClass is >= 1 and <= 1000)
            {
                weight = FontRange.Single(weightClass);
            }

            width = FontRange.Single(WidthClassPercent(BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(6))));

            // fsSelection bit 0 is ITALIC, bit 9 OBLIQUE.
            italic = (BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(62)) & 0x0201) != 0;
        }

        // head.macStyle bit 1 is italic; some faces set only that.
        if ((BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(44)) & 0x2) != 0)
        {
            italic = true;
        }

        var slope = italic ? FontFaceSlope.Italic : FontFaceSlope.Upright;
        var axes = ReadAxes(fvar, ref weight, ref width, ref slope);
        return new Face(new FontFaceTraits(weight, width, slope), new SfntMetrics(head, hhea, os2, post, baseTable), axes);
    }

    // A variable face supports the whole range of its wght and wdth axes. A
    // slnt axis makes an upright face an oblique range; slnt is negative for
    // a forward slant and oblique positive.
    private static Axis[] ReadAxes(ReadOnlySpan<byte> fvar, ref FontRange weight, ref FontRange width, ref FontFaceSlope slope)
    {
        if (fvar.Length < 16)
        {
            return [];
        }

        var axesOffset = BinaryPrimitives.ReadUInt16BigEndian(fvar[4..]);
        var axisCount = BinaryPrimitives.ReadUInt16BigEndian(fvar[8..]);
        var axisSize = BinaryPrimitives.ReadUInt16BigEndian(fvar[10..]);
        if (axisSize < 20 || axisCount > (fvar.Length - axesOffset) / axisSize)
        {
            return [];
        }

        var axes = new List<Axis>(axisCount);
        for (var a = 0; a < axisCount; a++)
        {
            var start = axesOffset + (a * axisSize);
            var axis = fvar[start..];
            var min = Fixed(axis[4..]);
            var max = Fixed(axis[12..]);
            if (min > max)
            {
                continue;
            }

            var tag = BinaryPrimitives.ReadUInt32BigEndian(axis);
            axes.Add(new Axis(tag, min, max));
            switch (tag)
            {
                case WghtTag:
                    weight = new FontRange(Math.Clamp(min, 1f, 1000f), Math.Clamp(max, 1f, 1000f));
                    break;
                case WdthTag:
                    width = new FontRange(min, max);
                    break;
                case SlntTag when slope.Kind == FontStyleKind.Normal:
                    slope = FontFaceSlope.Oblique(new FontRange(-max, -min));
                    break;
            }
        }

        return [.. axes];
    }

    private static float Fixed(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadInt32BigEndian(value) / 65536f;

    // OpenType OS/2 usWidthClass 1 to 9 against the font-stretch keywords.
    private static float WidthClassPercent(ushort widthClass) => widthClass switch
    {
        1 => 50f,
        2 => 62.5f,
        3 => 75f,
        4 => 87.5f,
        6 => 112.5f,
        7 => 125f,
        8 => 150f,
        9 => 200f,
        _ => 100f,
    };

    private static byte[]? ReadAt(Stream font, long offset, int length)
    {
        if (offset < 0 || length < 0 || offset + length > font.Length)
        {
            return null;
        }

        var buffer = new byte[length];
        font.Position = offset;
        font.ReadExactly(buffer);
        return buffer;
    }
}
