// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using Starling.Codecs;
using Starling.Common.Image;
using Starling.Paint.Vello;
using ImageFormat = Starling.Codecs.ImageFormat;

namespace Starling.Paint;

public static class RasterImageDecoder
{
    /// <summary>Decodes the first raster frame to straight RGBA pixels. The caller owns the result.</summary>
    public static DecodedImage Decode(ReadOnlyMemory<byte> bytes)
    {
        var format = ImageFormatSniffer.Detect(bytes.Span);
        if (format == ImageFormat.Ico)
        {
            bytes = IconDirectory.SelectLargestEntry(bytes);
            format = ImageFormatSniffer.Detect(bytes.Span);
            if (format != ImageFormat.Png)
            {
                return NativeImageDecoder.ClampToDecodeCap(Codecs.BmpDecoder.DecodeIconEntry(bytes));
            }
        }

        if (format == ImageFormat.Bmp && Codecs.BmpDecoder.TryDecodeBitmap(bytes) is { } bitmap)
        {
            return NativeImageDecoder.ClampToDecodeCap(bitmap);
        }

        if (format == ImageFormat.Avif || (format == ImageFormat.Png && PngNeedsNativeScaling(bytes.Span)))
        {
            return DecodeNative(bytes.Span);
        }

        var codec = format switch
        {
            ImageFormat.Bmp => CodecFormat.Bmp,
            ImageFormat.Gif => CodecFormat.Gif,
            ImageFormat.Png => CodecFormat.Png,
            ImageFormat.Jpeg => CodecFormat.Jpeg,
            ImageFormat.Webp => CodecFormat.Webp,
            ImageFormat.Svg => throw new ImageDecodeException("Use the managed SVG rasterizer for an SVG document."),
            _ => throw new ImageDecodeException("Unrecognised image format."),
        };

        if (codec == CodecFormat.Gif)
        {
            ValidateGif(bytes.Span);
        }

        var (width, height) = Info(bytes.Span, codec);
        if (codec is CodecFormat.Bmp or CodecFormat.Gif)
        {
            NativeImageDecoder.ValidateDecodedDimensions(width, height);
        }
        else
        {
            NativeImageDecoder.ValidateSourceDimensions(width, height);

            // Native decoders can scale an oversized image before allocating its RGBA buffer.
            if (NeedsNativeScaling(format, (int)width, (int)height))
            {
                return DecodeNative(bytes.Span);
            }
        }

        var decoded = DecodedImage.CreatePooled((int)width, (int)height, pixels =>
        {
            var status = VelloNative.ImageDecode(bytes.Span, (nuint)bytes.Length, codec, pixels, (nuint)pixels.Length);
            if (status != CodecStatus.Ok)
            {
                throw new ImageDecodeException($"Invalid {format} image: {status}.");
            }
        });
        return NativeImageDecoder.ClampToDecodeCap(decoded);
    }

    private static (uint Width, uint Height) Info(ReadOnlySpan<byte> bytes, CodecFormat codec)
    {
        var status = VelloNative.ImageInfo(bytes, (nuint)bytes.Length, codec, out var width, out var height);
        if (status != CodecStatus.Ok)
        {
            throw new ImageDecodeException($"Invalid {codec} image: {status}.");
        }

        return (width, height);
    }

    private static DecodedImage DecodeNative(ReadOnlySpan<byte> bytes) =>
        NativeImageDecoder.ClampToDecodeCap(NativeImageDecoder.SelectBackend().Decode(bytes));

    private static bool PngNeedsNativeScaling(ReadOnlySpan<byte> bytes)
    {
        // IHDR has a fixed location. Route large PNGs to the platform decoder,
        // which verifies the dimensions, without a native probe.
        if (bytes.Length < 33 || BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13
            || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }

        int width = BinaryPrimitives.ReadInt32BigEndian(bytes[16..]);
        int height = BinaryPrimitives.ReadInt32BigEndian(bytes[20..]);
        return width > 0 && height > 0 && NeedsNativeScaling(ImageFormat.Png, width, height);
    }

    private static bool NeedsNativeScaling(ImageFormat format, int width, int height)
    {
        if ((long)width * height > NativeImageDecoder.MaxDecodedImageBytes / 4)
        {
            return true;
        }

        // WIC may lack a WebP extension. Decode WebP within the cap here.
        bool supportsScaling = OperatingSystem.IsMacOS()
            || (OperatingSystem.IsWindows() && format != ImageFormat.Webp);
        return supportsScaling && NativeImageDecoder.ClampDecodeTarget(width, height) != (width, height);
    }

    private static void ValidateGif(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 13)
        {
            throw new ImageDecodeException("Truncated GIF screen descriptor.");
        }

        ValidateGifSize(bytes[6..]);
        int offset = 13;
        byte flags = bytes[10];
        if ((flags & 0x80) != 0)
        {
            offset += 3 * (2 << (flags & 7));
        }

        while (offset <= bytes.Length - 3 && bytes[offset] == 0x21)
        {
            offset += 2;
            while (offset < bytes.Length)
            {
                int length = bytes[offset++];
                if (length == 0)
                {
                    break;
                }

                if (length > bytes.Length - offset)
                {
                    throw new ImageDecodeException("Truncated GIF extension.");
                }

                offset += length;
            }
        }

        if (offset > bytes.Length - 10 || bytes[offset] != 0x2c)
        {
            throw new ImageDecodeException("Missing GIF image descriptor.");
        }

        // The codec reports the logical screen size; the first frame must meet the same contract.
        ValidateGifSize(bytes[(offset + 5)..]);
    }

    private static void ValidateGifSize(ReadOnlySpan<byte> size) =>
        NativeImageDecoder.ValidateDecodedDimensions(BinaryPrimitives.ReadUInt16LittleEndian(size), BinaryPrimitives.ReadUInt16LittleEndian(size[2..]));
}
