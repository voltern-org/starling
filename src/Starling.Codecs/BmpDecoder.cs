// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Numerics;
using Starling.Common.Image;

namespace Starling.Codecs;

/// <summary>
/// Decodes icon and cursor bitmaps and BMP variants that require alpha handling: core,
/// info, V4 and V5 headers; 1, 2, 4 and 8-bit palettes; 16, 24 and 32-bit
/// pixels with default or bit-field masks; RLE4 and RLE8; and rows stored
/// bottom-up or top-down.
/// </summary>
/// <remarks>
/// Pixels that RLE data skips stay transparent. A 32-bit image whose alpha
/// bytes are all zero is opaque, since most writers leave that byte unused.
/// Both match Chrome and Firefox.
/// </remarks>
internal static class BmpDecoder
{
    private const int BiRgb = 0;
    private const int BiRle8 = 1;
    private const int BiRle4 = 2;
    private const int BiBitfields = 3;
    private const int BiAlphaBitfields = 6;

    public static DecodedImage? TryDecodeBitmap(ReadOnlyMemory<byte> bitmap)
    {
        const int fileHeaderSize = 14;
        if (bitmap.Length < fileHeaderSize + 16)
        {
            return null;
        }

        var dib = bitmap[fileHeaderSize..];
        var header = dib.Span;
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size < 16 || size > 124 || header.Length < size)
        {
            return null;
        }

        int bitCount = BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
        int compression = size >= 20 ? BinaryPrimitives.ReadInt32LittleEndian(header[16..]) : BiRgb;
        bool os2 = IsOs2Header(size);
        // These variants need Starling's alpha-mask, unused high-byte or skipped-pixel rules.
        bool bitfields = compression is BiBitfields or BiAlphaBitfields && bitCount is 16 or 32;
        bool unusedHighByte = size >= 52 && bitCount == 32 && compression == BiRgb;
        if (!os2 && !bitfields && !unusedHighByte && compression is not (BiRle4 or BiRle8))
        {
            return null;
        }

        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bitmap.Span[10..]);
        if (offset < fileHeaderSize || offset > bitmap.Length)
        {
            throw new ImageDecodeException("BMP: invalid pixel offset.");
        }

        return DecodeDib(dib, (int)offset - fileHeaderSize);
    }

    private static bool IsOs2Header(int size) => size is not (12 or 40 or 52 or 56 or 108 or 124);

    /// <summary>An icon DIB stores both image rows and mask rows in its header height.</summary>
    public static DecodedImage DecodeIconEntry(ReadOnlyMemory<byte> dib) =>
        DecodeDib(dib, pixelOffset: null);

    // Standalone BMPs specify the pixel offset. In icons the pixels follow the palette.
    private static DecodedImage DecodeDib(ReadOnlyMemory<byte> dib, int? pixelOffset)
    {
        var header = DibHeader.Parse(dib.Span, doubleHeight: pixelOffset is null);
        var (width, height, _) = NativeImageDecoder.ValidateDecodedDimensions(header.Width, header.Height);
        if (pixelOffset < header.PaletteStart)
        {
            throw new ImageDecodeException("BMP: pixel data overlaps the header.");
        }

        int pixelStart = pixelOffset ?? Math.Min(header.PaletteEnd, dib.Length);
        var palette = ReadPalette(dib.Span[..pixelStart], header);
        var rows = dib[pixelStart..];
        return DecodedImage.CreatePooled(width, height, dst =>
        {
            dst.Clear();
            var data = rows.Span;
            if (header.Compression is BiRle4 or BiRle8)
            {
                DecodeRle(data, header, palette, width, height, dst);
                return;
            }

            bool usesAlpha = DecodeRows(data, header, palette, width, height, dst);
            if (pixelOffset is null && !usesAlpha)
            {
                int maskOffset = Math.Min(data.Length, header.RowStride * height);
                ApplyAndMask(data[maskOffset..], header, width, height, dst);
            }
        });
    }

    private static uint[] ReadPalette(ReadOnlySpan<byte> file, DibHeader header)
    {
        if (header.BitCount > 8)
        {
            return [];
        }

        var entrySize = header.Core ? 3 : 4;
        var available = Math.Max(0, (file.Length - header.PaletteStart) / entrySize);
        var count = Math.Min(header.PaletteBytes / entrySize, available);
        var palette = new uint[1 << header.BitCount];
        for (var i = 0; i < palette.Length; i++)
        {
            palette[i] = 0xFF000000;
        }

        for (var i = 0; i < count; i++)
        {
            var at = header.PaletteStart + (i * entrySize);
            palette[i] = Rgba(file[at + 2], file[at + 1], file[at], 255);
        }

        return palette;
    }

    /// <summary>Decodes uncompressed and bit-field rows. Returns true when
    /// the image carries real alpha, which an icon then uses instead of its
    /// AND mask.</summary>
    private static bool DecodeRows(ReadOnlySpan<byte> data, DibHeader header, uint[] palette, int width, int height, Span<byte> dst)
    {
        var stride = header.RowStride;
        var masks = header.Masks;
        var alphaFromData = header.BitCount == 32 && (masks.Alpha.Mask != 0 || header.Compression == BiRgb);
        var anyAlpha = false;
        for (var row = 0; row < height; row++)
        {
            var start = (long)row * stride;
            if (start + stride > data.Length)
            {
                break;
            }

            var line = data.Slice((int)start, stride);
            var y = header.TopDown ? row : height - 1 - row;
            var o = y * width * 4;
            switch (header.BitCount)
            {
                case 1:
                case 2:
                case 4:
                case 8:
                    var bits = header.BitCount;
                    var perByte = 8 / bits;
                    var indexMask = (1 << bits) - 1;
                    for (var x = 0; x < width; x++, o += 4)
                    {
                        var shift = 8 - (bits * ((x % perByte) + 1));
                        Put(dst, o, palette[(line[x / perByte] >> shift) & indexMask]);
                    }

                    break;
                case 16:
                    for (var x = 0; x < width; x++, o += 4)
                    {
                        Put(dst, o, masks.Apply(BinaryPrimitives.ReadUInt16LittleEndian(line[(x * 2)..])));
                    }

                    break;
                case 24:
                    for (var x = 0; x < width; x++, o += 4)
                    {
                        var i = x * 3;
                        dst[o] = line[i + 2];
                        dst[o + 1] = line[i + 1];
                        dst[o + 2] = line[i];
                        dst[o + 3] = 255;
                    }

                    break;
                default:
                    for (var x = 0; x < width; x++, o += 4)
                    {
                        var value = BinaryPrimitives.ReadUInt32LittleEndian(line[(x * 4)..]);
                        var rgba = header.Compression == BiRgb
                            ? Rgba((byte)(value >> 16), (byte)(value >> 8), (byte)value, (byte)(value >> 24))
                            : masks.Apply(value);
                        anyAlpha |= rgba >> 24 != 0;
                        Put(dst, o, rgba);
                    }

                    break;
            }
        }

        if (alphaFromData && !anyAlpha)
        {
            for (var i = 3; i < dst.Length; i += 4)
            {
                dst[i] = 255;
            }
        }

        return alphaFromData && anyAlpha;
    }

    private static void ApplyAndMask(ReadOnlySpan<byte> mask, DibHeader header, int width, int height, Span<byte> dst)
    {
        var stride = ((width + 31) / 32) * 4;
        for (var row = 0; row < height; row++)
        {
            var start = row * stride;
            if (start + stride > mask.Length)
            {
                return;
            }

            var y = header.TopDown ? row : height - 1 - row;
            for (var x = 0; x < width; x++)
            {
                if ((mask[start + (x >> 3)] & (0x80 >> (x & 7))) != 0)
                {
                    dst[(((y * width) + x) * 4) + 3] = 0;
                }
            }
        }
    }

    private static void DecodeRle(ReadOnlySpan<byte> data, DibHeader header, uint[] palette, int width, int height, Span<byte> dst)
    {
        var four = header.Compression == BiRle4;
        int x = 0, row = 0, at = 0;
        while (at + 1 < data.Length && row < height)
        {
            int count = data[at], value = data[at + 1];
            at += 2;
            if (count > 0)
            {
                for (var i = 0; i < count; i++, x++)
                {
                    var index = four ? (i % 2 == 0 ? value >> 4 : value & 0xF) : value;
                    PutRle(dst, palette, index, x, row, width, height, header.TopDown);
                }

                // Runs that never end their line must not let x overflow.
                x = Math.Min(x, width);
                continue;
            }

            switch (value)
            {
                case 0:
                    x = 0;
                    row++;
                    break;
                case 1:
                    return;
                case 2:
                    if (at + 1 >= data.Length)
                    {
                        return;
                    }

                    x = Math.Min(x + data[at], width);
                    row += data[at + 1];
                    at += 2;
                    break;
                default:
                    var bytes = four ? (value + 1) / 2 : value;
                    if (at + bytes > data.Length)
                    {
                        return;
                    }

                    for (var i = 0; i < value; i++, x++)
                    {
                        var index = four ? (i % 2 == 0 ? data[at + (i / 2)] >> 4 : data[at + (i / 2)] & 0xF) : data[at + i];
                        PutRle(dst, palette, index, x, row, width, height, header.TopDown);
                    }

                    x = Math.Min(x, width);
                    at += bytes + (bytes & 1);
                    break;
            }
        }
    }

    private static void PutRle(Span<byte> dst, uint[] palette, int index, int x, int row, int width, int height, bool topDown)
    {
        if (x >= width || row >= height)
        {
            return;
        }

        var y = topDown ? row : height - 1 - row;
        Put(dst, ((y * width) + x) * 4, index < palette.Length ? palette[index] : 0xFF000000);
    }

    private static uint Rgba(byte r, byte g, byte b, byte a) => r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);

    private static void Put(Span<byte> dst, int o, uint rgba)
    {
        dst[o] = (byte)rgba;
        dst[o + 1] = (byte)(rgba >> 8);
        dst[o + 2] = (byte)(rgba >> 16);
        dst[o + 3] = (byte)(rgba >> 24);
    }

    /// <summary>One colour channel of a bit-field pixel, scaled to 8 bits.</summary>
    private readonly record struct Channel(uint Mask)
    {
        private readonly int _shift = Mask == 0 ? 0 : BitOperations.TrailingZeroCount(Mask);
        private readonly uint _max = Mask == 0 ? 0 : Mask >> BitOperations.TrailingZeroCount(Mask);

        public byte Read(uint value, byte absent)
        {
            if (_max == 0)
            {
                return absent;
            }

            var v = (value & Mask) >> _shift;
            return _max == 255 ? (byte)v : (byte)((((ulong)v * 255) + (_max / 2)) / _max);
        }
    }

    private readonly record struct ChannelMasks(Channel Red, Channel Green, Channel Blue, Channel Alpha)
    {
        public static ChannelMasks Default16 { get; } = new(new(0x7C00), new(0x03E0), new(0x001F), new(0));

        public static ChannelMasks Default32 { get; } = new(new(0x00FF0000), new(0x0000FF00), new(0x000000FF), new(0));

        public uint Apply(uint value) =>
            Rgba(Red.Read(value, 0), Green.Read(value, 0), Blue.Read(value, 0), Alpha.Read(value, 255));
    }

    private sealed record DibHeader(int Width, int Height, int BitCount, int Compression, bool TopDown, bool Core)
    {
        public required ChannelMasks Masks { get; init; }

        public required int PaletteStart { get; init; }

        public required int PaletteBytes { get; init; }

        public int PaletteEnd => PaletteStart + PaletteBytes;

        public int RowStride => (int)((((long)Width * BitCount) + 31) / 32 * 4);

        public static DibHeader Parse(ReadOnlySpan<byte> file, bool doubleHeight)
        {
            if (file.Length < 4)
            {
                throw new ImageDecodeException("BMP: truncated header.");
            }

            var size = BinaryPrimitives.ReadInt32LittleEndian(file);
            if (size != 12 && (size < 16 || size > 124))
            {
                throw new ImageDecodeException($"BMP: unsupported header size {size}.");
            }

            if (file.Length < size)
            {
                throw new ImageDecodeException("BMP: truncated header.");
            }

            var h = file[..size];
            var core = size == 12;
            long width = core ? BinaryPrimitives.ReadUInt16LittleEndian(h[4..]) : BinaryPrimitives.ReadInt32LittleEndian(h[4..]);
            long height = core ? BinaryPrimitives.ReadInt16LittleEndian(h[6..]) : BinaryPrimitives.ReadInt32LittleEndian(h[8..]);
            int bitCount = BinaryPrimitives.ReadUInt16LittleEndian(core ? h[10..] : h[14..]);
            var compression = size >= 20 ? BinaryPrimitives.ReadInt32LittleEndian(h[16..]) : BiRgb;
            var colorsUsed = size >= 36 ? BinaryPrimitives.ReadUInt32LittleEndian(h[32..]) : 0;
            var topDown = height < 0;
            height = Math.Abs(height) / (doubleHeight ? 2 : 1);

            if (width > int.MaxValue || height > int.MaxValue)
            {
                throw new ImageDecodeException($"BMP: dimensions {width}x{height} exceed the supported range.");
            }

            var osTwo = IsOs2Header(size);
            var valid = (compression, bitCount) switch
            {
                (BiRgb, 1 or 2 or 4 or 8 or 16 or 24 or 32) => true,
                (BiRle8, 8) or (BiRle4, 4) => true,
                (BiBitfields or BiAlphaBitfields, 16 or 32) => !osTwo,
                _ => false,
            };
            if (!valid)
            {
                throw new ImageDecodeException($"BMP: unsupported compression {compression} at {bitCount} bits per pixel.");
            }

            var masks = bitCount == 16 ? ChannelMasks.Default16 : ChannelMasks.Default32;
            var maskBytes = 0;
            if (compression is BiBitfields or BiAlphaBitfields)
            {
                var count = compression == BiAlphaBitfields ? 4 : 3;
                ReadOnlySpan<byte> m;
                if (size >= 52)
                {
                    m = h[40..];
                    count = size >= 56 ? 4 : count;
                }
                else
                {
                    maskBytes = count * 4;
                    m = file[size..];
                }

                if (m.Length < count * 4)
                {
                    throw new ImageDecodeException("BMP: truncated bit-field masks.");
                }

                masks = new ChannelMasks(
                    new(BinaryPrimitives.ReadUInt32LittleEndian(m)),
                    new(BinaryPrimitives.ReadUInt32LittleEndian(m[4..])),
                    new(BinaryPrimitives.ReadUInt32LittleEndian(m[8..])),
                    new(count == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(m[12..]) : 0));
            }

            var paletteCount = bitCount > 8 ? 0 : colorsUsed == 0 || colorsUsed > (1u << bitCount) ? 1 << bitCount : (int)colorsUsed;
            return new DibHeader((int)width, (int)height, bitCount, compression, topDown, core)
            {
                Masks = masks,
                PaletteStart = size + maskBytes,
                PaletteBytes = paletteCount * (core ? 3 : 4),
            };
        }
    }
}
