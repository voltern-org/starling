// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using Starling.Codecs;
using Starling.Common.Image;

namespace Starling.Paint;

internal static class RasterImageOrientation
{
    internal static int Read(ReadOnlySpan<byte> data, ImageFormat format)
    {
#if STARLING_BLOOD_ENGINE
        var encoding = format switch
        {
            ImageFormat.Jpeg => 1,
            ImageFormat.Png => 2,
            ImageFormat.Webp => 3,
            _ => 0,
        };
        if (encoding != 0 && BloodNative.ImageOrientation(data, encoding) is { } orientation)
        {
            return orientation;
        }
#endif
        return format switch
        {
            ImageFormat.Jpeg => ReadJpeg(data),
            ImageFormat.Png => ReadPng(data),
            ImageFormat.Webp => ReadWebp(data),
            _ => 1,
        };
    }

    // Consume the original handle, including on a failed allocation.
    internal static DecodedImage Apply(DecodedImage source, int orientation)
    {
        if (orientation == 1)
        {
            return source;
        }

        using (source)
        {
            bool swap = orientation >= 5;
            int width = swap ? source.Height : source.Width;
            int height = swap ? source.Width : source.Height;
            if (source.SourceFormat == default)
            {
                return DecodedImage.CreatePooled(width, height,
                    swap ? source.IntrinsicHeight : source.IntrinsicWidth,
                    swap ? source.IntrinsicWidth : source.IntrinsicHeight,
                    output => Orient(source.Pixels.Span, output, source.Width, source.Height, 4, orientation));
            }

            var pixels = new byte[source.Pixels.Length];
            var wide = new byte[source.SourcePixels.Length];
            Orient(source.Pixels.Span, pixels, source.Width, source.Height, 4, orientation);
            Orient(source.SourcePixels.Span, wide, source.Width, source.Height, source.SourceFormat.BytesPerPixel, orientation);
            return DecodedImage.FromSnapshot(width, height, pixels, ImageVersion.Create(), wide, source.SourceFormat);
        }
    }

    private static void Orient(ReadOnlySpan<byte> input, Span<byte> output, int width, int height,
        int stride, int orientation)
    {
#if STARLING_BLOOD_ENGINE
        if (BloodNative.TryOrientImage(input, output, width, height, stride, orientation))
        {
            return;
        }
#endif
        bool mirrorX = orientation is 2 or 3 or 7 or 8;
        bool mirrorY = orientation is 3 or 4 or 6 or 7;
        int source = 0;
        for (int y = 0; y < height; y++)
        {
            int v = mirrorY ? height - 1 - y : y;
            for (int x = 0; x < width; x++)
            {
                int u = mirrorX ? width - 1 - x : x;
                int target = orientation >= 5 ? u * height + v : v * width + u;
                input.Slice(source, stride).CopyTo(output[(target * stride)..]);
                source += stride;
            }
        }
    }

    private static int ReadJpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2 || data[0] != 0xFF || data[1] != 0xD8)
        {
            return 1;
        }

        data = data[2..];
        while (!data.IsEmpty && data[0] == 0xFF)
        {
            data = data.TrimStart((byte)0xFF);
            if (data.IsEmpty)
            {
                break;
            }
            byte marker = data[0];
            data = data[1..];
            if (marker is 0 or 0xD9 or 0xDA)
            {
                break;
            }
            if (marker is 1 or >= 0xD0 and <= 0xD8)
            {
                continue;
            }
            if (data.Length < 2)
            {
                break;
            }
            int length = BinaryPrimitives.ReadUInt16BigEndian(data);
            if (length < 2 || length > data.Length)
            {
                break;
            }
            if (marker == 0xE1 && data[2..length].StartsWith("Exif\0\0"u8))
            {
                return ReadTiff(data[8..length]);
            }
            data = data[length..];
        }
        return 1;
    }

    private static int ReadPng(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || data[0] != 137 || !data[1..].StartsWith("PNG\r\n\x1A\n"u8))
        {
            return 1;
        }

        data = data[8..];
        while (data.Length >= 12)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data);
            if (length > data.Length - 12 || data[4..8].SequenceEqual("IEND"u8))
            {
                break;
            }
            if (data[4..8].SequenceEqual("eXIf"u8))
            {
                return ReadTiff(data.Slice(8, (int)length));
            }
            data = data[((int)length + 12)..];
        }
        return 1;
    }

    private static int ReadWebp(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 || !data.StartsWith("RIFF"u8) || !data[8..].StartsWith("WEBP"u8))
        {
            return 1;
        }

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (size < 4 || size > data.Length - 8)
        {
            return 1;
        }
        data = data.Slice(12, (int)size - 4);
        while (data.Length >= 8)
        {
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            if (length > data.Length - 8)
            {
                break;
            }
            if (data.StartsWith("EXIF"u8))
            {
                var payload = data.Slice(8, (int)length);
                return ReadTiff(payload.StartsWith("Exif\0\0"u8) ? payload[6..] : payload);
            }
            if (length == data.Length - 8)
            {
                break;
            }
            data = data[((int)(length + length % 2) + 8)..];
        }
        return 1;
    }

    private static int ReadTiff(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10 || !(data.StartsWith("II"u8) || data.StartsWith("MM"u8)))
        {
            return 1;
        }
        bool little = data[0] == 'I';
        if (ReadShort(data[2..], little) != 42)
        {
            return 1;
        }
        uint offset = ReadLong(data[4..], little);
        if (offset < 8 || offset > data.Length - 2)
        {
            return 1;
        }

        // IFD0 describes the primary image. Ignore any thumbnail directories.
        data = data[(int)offset..];
        int count = ReadShort(data, little);
        data = data[2..];
        if (count > data.Length / 12)
        {
            return 1;
        }
        for (int i = 0; i < count; i++, data = data[12..])
        {
            if (ReadShort(data, little) == 0x0112 && ReadShort(data[2..], little) == 3 &&
                ReadLong(data[4..], little) == 1 && ReadShort(data[8..], little) is var value and >= 1 and <= 8)
            {
                return value;
            }
        }
        return 1;
    }

    private static ushort ReadShort(ReadOnlySpan<byte> data, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);

    private static uint ReadLong(ReadOnlySpan<byte> data, bool little) =>
        little ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt32BigEndian(data);
}
