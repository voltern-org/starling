// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Starling.Codecs;
using Starling.Common.Image;
using ImageFormat = Starling.Codecs.ImageFormat;

namespace Starling.Paint;

public static class RasterImageDecoder
{
    private static readonly DecoderOptions FirstFrame = new()
    {
        MaxFrames = 1,
        SkipMetadata = true,
        ColorProfileHandling = ColorProfileHandling.Convert,
    };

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

        try
        {
            using var image = format switch
            {
                ImageFormat.Bmp => DecodeBitmap(bytes.Span),
                ImageFormat.Gif => DecodeGif(bytes.Span),
                ImageFormat.Png or ImageFormat.Jpeg or ImageFormat.Webp => DecodeWithinLimit(format, bytes.Span),
                ImageFormat.Svg => throw new ImageDecodeException("Use the managed SVG rasterizer for an SVG document."),
                _ => throw new ImageDecodeException("Unrecognised image format."),
            };

            // Native decoders can scale an oversized image before allocating its RGBA buffer.
            if (image is null)
            {
                return DecodeNative(bytes.Span);
            }

            var width = image.Width;
            var height = image.Height;
            var (targetWidth, targetHeight) = NativeImageDecoder.ClampDecodeTarget(width, height);
            if (targetWidth != width || targetHeight != height)
            {
                image.Mutate(context => context.Resize(targetWidth, targetHeight, KnownResamplers.Box));
            }

            return DecodedImage.CreatePooled(image.Width, image.Height, width, height, image.CopyPixelDataTo);
        }
        catch (Exception ex) when (ex is ImageFormatException or IOException or NotSupportedException or ArgumentException or OverflowException)
        {
            throw new ImageDecodeException($"Invalid {format} image.", ex);
        }
    }

    private static DecodedImage DecodeNative(ReadOnlySpan<byte> bytes) =>
        NativeImageDecoder.ClampToDecodeCap(NativeImageDecoder.SelectBackend().Decode(bytes));

    private static bool PngNeedsNativeScaling(ReadOnlySpan<byte> bytes)
    {
        // IHDR has a fixed location. Route large PNGs without starting
        // ImageSharp to identify dimensions the platform decoder will verify.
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

        // WIC may lack a WebP extension. Use ImageSharp for WebP within the cap.
        bool supportsScaling = OperatingSystem.IsMacOS()
            || (OperatingSystem.IsWindows() && format != ImageFormat.Webp);
        return supportsScaling && NativeImageDecoder.ClampDecodeTarget(width, height) != (width, height);
    }

    private static Image<Rgba32>? DecodeWithinLimit(ImageFormat format, ReadOnlySpan<byte> bytes)
    {
        var info = Image.Identify(FirstFrame, bytes);
        NativeImageDecoder.ValidateSourceDimensions(info.Width, info.Height);
        return NeedsNativeScaling(format, info.Width, info.Height) ? null : Image.Load<Rgba32>(FirstFrame, bytes);
    }

    private static Image<Rgba32> DecodeBitmap(ReadOnlySpan<byte> bytes)
    {
        var info = Image.Identify(FirstFrame, bytes);
        NativeImageDecoder.ValidateDecodedDimensions(info.Width, info.Height);
        return Image.Load<Rgba32>(FirstFrame, bytes);
    }

    private static Image<Rgba32> DecodeGif(ReadOnlySpan<byte> bytes)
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

        // A still image starts on a transparent screen. Disposal only describes
        // what to do after this frame when rendering an animation.
        int disposalOffset = -1;
        while (offset <= bytes.Length - 3 && bytes[offset] == 0x21)
        {
            if (bytes[offset + 1] == 0xf9 && bytes[offset + 2] == 4 && offset <= bytes.Length - 4)
            {
                disposalOffset = offset + 3;
            }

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

        ValidateGifSize(bytes[(offset + 5)..]);

        if (disposalOffset >= 0 && ((bytes[disposalOffset] >> 2) & 7) is 2 or 3)
        {
            var still = bytes.ToArray();
            still[disposalOffset] &= 0xe3;
            return Image.Load<Rgba32>(FirstFrame, still);
        }

        return Image.Load<Rgba32>(FirstFrame, bytes);
    }

    private static void ValidateGifSize(ReadOnlySpan<byte> size) =>
        NativeImageDecoder.ValidateDecodedDimensions(BinaryPrimitives.ReadUInt16LittleEndian(size), BinaryPrimitives.ReadUInt16LittleEndian(size[2..]));
}
