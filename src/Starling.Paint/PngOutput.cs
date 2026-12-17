// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Common.Image;

namespace Starling.Paint;

public static class PngOutput
{
    /// <summary>Writes the rendered RGBA pixels as a PNG file.</summary>
    public static void SaveAsPng(this RenderedBitmap bitmap, string path)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        using var image = Image.WrapMemory<Rgba32>(bitmap.Rgba.AsMemory(), bitmap.Width, bitmap.Height);
        image.SaveAsPng(path);
    }

    /// <summary>Encodes the rendered RGBA pixels as PNG bytes.</summary>
    public static byte[] ToPng(this RenderedBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        return new BitmapView(bitmap.Width, bitmap.Height, bitmap.Rgba).ToPng();
    }

    /// <summary>Reads the leased pixels synchronously without retaining them.</summary>
    public static byte[] ToPng(this BitmapView view)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(view.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(view.Height);
        var stride = checked(view.Width * 4);
        var pixels = view.Rgba.Span[..checked(stride * view.Height)];
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = BeginChunk(png, "IHDR"u8);
        WriteInt(png, view.Width);
        WriteInt(png, view.Height);
        png.Write([8, 6, 0, 0, 0]); // PNG: 8-bit RGBA, non-interlaced.
        EndChunk(png, header);

        var density = BeginChunk(png, "pHYs"u8);
        WriteInt(png, 3780); // 96 dpi in pixels per metre.
        WriteInt(png, 3780);
        png.WriteByte(1);
        EndChunk(png, density);

        var data = BeginChunk(png, "IDAT"u8);
        using (var zlib = new ZLibStream(png, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var offset = 0; offset < pixels.Length; offset += stride)
            {
                zlib.WriteByte(0); // Filter None takes the packed row unchanged.
                zlib.Write(pixels.Slice(offset, stride));
            }
        }

        EndChunk(png, data);
        EndChunk(png, BeginChunk(png, "IEND"u8));
        return png.ToArray();
    }

    private static int BeginChunk(MemoryStream png, ReadOnlySpan<byte> type)
    {
        var start = (int)png.Position;
        WriteInt(png, 0);
        png.Write(type);
        return start;
    }

    private static void EndChunk(MemoryStream png, int start)
    {
        // PNG §5.3: the length excludes the type, but the CRC includes it.
        var length = (int)png.Position - start - 8;
        var chunk = png.GetBuffer().AsSpan(start, length + 8);
        BinaryPrimitives.WriteInt32BigEndian(chunk, length);
        WriteInt(png, unchecked((int)Crc32.HashToUInt32(chunk[4..])));
    }

    private static void WriteInt(MemoryStream png, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        png.Write(bytes);
    }
}
