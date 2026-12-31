// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Starling.Codecs;
using Starling.Common.Image;
using Starling.Paint.Canvas;
using ImageFormat = Starling.Codecs.ImageFormat;

namespace Starling.Paint;

public static class RasterImageDecoder
{
    // Even one-pixel frames have decoder, metadata and pooled buffer costs.
    private const int MaxFrames = 1024;

    private static readonly DecoderOptions FirstFrame = new()
    {
        MaxFrames = 1,
        SkipMetadata = true,
        ColorProfileHandling = ColorProfileHandling.Convert,
    };

    /// <summary>Returns the first frame if the full animation exceeds the decoded RGBA byte limit.</summary>
    public static ImageSource DecodeForDisplay(ReadOnlyMemory<byte> bytes, long byteLimit)
    {
        var data = bytes.Span;
        var format = ImageFormatSniffer.Detect(data);
        var animation = format switch
        {
            ImageFormat.Gif => InspectGif(data),
            ImageFormat.Png => InspectPng(data),
            ImageFormat.Webp => InspectWebp(data),
            _ => default,
        };

        if (animation.Count > 1 && animation.Fits(byteLimit))
        {
            try
            {
                if (DecodeAnimation(data, format, animation) is { } result)
                {
                    return result;
                }
            }
            catch (Exception ex) when (ex is ImageFormatException or IOException or NotSupportedException or ArgumentException or OverflowException)
            {
                // Damage to a later frame need not prevent displaying the first.
            }
        }

        return DecodeStill(bytes, format);
    }

    private readonly record struct Animation(int Width, int Height, int Count, uint PlayCount, int First)
    {
        public bool Fits(long byteLimit)
        {
            if (Width <= 0 || Height <= 0 || Count + First > MaxFrames
                || NativeImageDecoder.ClampDecodeTarget(Width, Height) != (Width, Height))
            {
                return false;
            }

            // APNG can include a poster which the decoder loads but we do not retain.
            var frameBytes = 4L * Width * Height;
            return frameBytes * (Count + First) <= NativeImageDecoder.MaxDecodedImageBytes
                && frameBytes * Count <= Math.Min(byteLimit, 4 * NativeImageDecoder.MaxDecodePixels);
        }
    }

    private static AnimatedImage? DecodeAnimation(ReadOnlySpan<byte> data, ImageFormat format, Animation animation)
    {
        var options = new DecoderOptions
        {
            MaxFrames = (uint)(animation.Count + animation.First),
            ColorProfileHandling = ColorProfileHandling.Convert,
        };
        using var image = Image.Load<Rgba32>(options, data);
        if (image.Width != animation.Width || image.Height != animation.Height
            || image.Frames.Count != animation.Count + animation.First)
        {
            return null;
        }

        int orientation = RasterImageOrientation.Read(data, format);
        var frames = new DecodedImage[animation.Count];
        var durations = new double[animation.Count];
        try
        {
            // ImageSharp has already applied frame offsets, blend and disposal.
            // Release each canvas as soon as its pooled copy takes ownership.
            for (var i = frames.Length - 1; i >= 0; i--)
            {
                var index = i + animation.First;
                var frame = image.Frames[index];
                var delay = format switch
                {
                    ImageFormat.Gif => frame.Metadata.GetGifMetadata().FrameDelay * 10d,
                    ImageFormat.Webp => frame.Metadata.GetWebpMetadata().FrameDelay,
                    _ => frame.Metadata.GetPngMetadata().FrameDelay.ToDouble() * 1000,
                };
                durations[i] = delay > 0 && double.IsFinite(delay) ? delay : 100;
                frames[i] = RasterImageOrientation.Apply(
                    DecodedImage.CreatePooled(frame.Width, frame.Height, frame.CopyPixelDataTo), orientation);
                if (index > 0)
                {
                    image.Frames.RemoveFrame(index);
                }
            }

            return new AnimatedImage(frames, durations, animation.PlayCount);
        }
        catch
        {
            foreach (var frame in frames)
            {
                frame?.Dispose();
            }

            throw;
        }
    }

    // Count actual frame descriptors before allocating any canvases. A decoder
    // capped at the budget alone could play a truncated animation as a loop.
    private static Animation InspectGif(ReadOnlySpan<byte> data)
    {
        if (data.Length < 13)
        {
            return default;
        }

        var width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
        uint plays = 1;
        var count = 0;
        var offset = 13 + GifTableSize(data[10]);
        while (offset < data.Length)
        {
            var block = data[offset..];
            if (block[0] == 0x3b)
            {
                return new Animation(width, height, count, plays, 0);
            }

            if (block[0] == 0x21 && block.Length >= 2)
            {
                // GIF stores repetitions after the initial play, unlike APNG and WebP.
                if (block.Length >= 18 && block[1] == 0xff && block[2] == 11
                    && (block[3..14].SequenceEqual("NETSCAPE2.0"u8) || block[3..14].SequenceEqual("ANIMEXTS1.0"u8))
                    && block[14] == 3 && block[15] == 1)
                {
                    var repeats = BinaryPrimitives.ReadUInt16LittleEndian(block[16..]);
                    plays = repeats == 0 ? 0 : repeats + 1u;
                }

                offset += 2;
            }
            else if (block[0] == 0x2c && block.Length >= 11)
            {
                var w = BinaryPrimitives.ReadUInt16LittleEndian(block[5..]);
                var h = BinaryPrimitives.ReadUInt16LittleEndian(block[7..]);
                var descriptorSize = 11 + GifTableSize(block[9]);
                if (++count > MaxFrames || w == 0 || h == 0 || descriptorSize > block.Length
                    || BinaryPrimitives.ReadUInt16LittleEndian(block[1..]) + w > width
                    || BinaryPrimitives.ReadUInt16LittleEndian(block[3..]) + h > height)
                {
                    return default;
                }

                offset += descriptorSize;
            }
            else
            {
                return default;
            }

            if (!SkipGifBlocks(data, ref offset))
            {
                return default;
            }
        }

        return default;
    }

    private static Animation InspectPng(ReadOnlySpan<byte> data)
    {
        if (data.Length < 33 || BinaryPrimitives.ReadUInt32BigEndian(data[8..]) != 13 || !data[12..16].SequenceEqual("IHDR"u8))
        {
            return default;
        }

        var width = BinaryPrimitives.ReadInt32BigEndian(data[16..]);
        var height = BinaryPrimitives.ReadInt32BigEndian(data[20..]);
        var declared = 0;
        uint plays = 0;
        var count = 0;
        var first = 0;
        data = data[33..];
        while (data.Length >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data);
            if (length > data.Length - 12)
            {
                return default;
            }

            var type = data[4..8];
            if (type.SequenceEqual("acTL"u8) && length == 8)
            {
                declared = BinaryPrimitives.ReadInt32BigEndian(data[8..]);
                if (declared is < 2 or > MaxFrames)
                {
                    return default;
                }

                plays = BinaryPrimitives.ReadUInt32BigEndian(data[12..]);
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (declared == 0)
                {
                    return default;
                }

                if (count == 0)
                {
                    first = 1;
                }
            }
            else if (type.SequenceEqual("fcTL"u8))
            {
                if (length != 26 || ++count > declared
                    || !FitsCanvas(BinaryPrimitives.ReadUInt32BigEndian(data[12..]), BinaryPrimitives.ReadUInt32BigEndian(data[20..]), width)
                    || !FitsCanvas(BinaryPrimitives.ReadUInt32BigEndian(data[16..]), BinaryPrimitives.ReadUInt32BigEndian(data[24..]), height))
                {
                    return default;
                }
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                return count == declared ? new Animation(width, height, count, plays, first) : default;
            }

            data = data[((int)length + 12)..];
        }

        return default;

        static bool FitsCanvas(uint extent, uint offset, int canvas) => extent > 0 && (long)extent + offset <= canvas;
    }

    private static Animation InspectWebp(ReadOnlySpan<byte> data)
    {
        if (data.Length < 30 || !data[12..16].SequenceEqual("VP8X"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(data[16..]) != 10 || (data[20] & 2) == 0)
        {
            return default;
        }

        var width = Read24(data[24..]) + 1;
        var height = Read24(data[27..]) + 1;
        uint plays = 0;
        var count = 0;
        data = data[30..];
        while (data.Length >= 8)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            var padded = (long)length + (length & 1);
            if (padded > data.Length - 8)
            {
                return default;
            }

            if (data[..4].SequenceEqual("ANIM"u8) && length == 6)
            {
                plays = BinaryPrimitives.ReadUInt16LittleEndian(data[12..]);
            }
            else if (data[..4].SequenceEqual("ANMF"u8))
            {
                if (length < 16 || ++count > MaxFrames
                    || 2 * Read24(data[8..]) + Read24(data[14..]) + 1 > width
                    || 2 * Read24(data[11..]) + Read24(data[17..]) + 1 > height)
                {
                    return default;
                }
            }

            data = data[((int)padded + 8)..];
        }

        return new Animation(width, height, count, plays, 0);

        static int Read24(ReadOnlySpan<byte> value) => value[0] | (value[1] << 8) | (value[2] << 16);
    }

    /// <summary>Decodes the first raster frame to straight RGBA pixels. The caller owns the result.</summary>
    public static DecodedImage Decode(ReadOnlyMemory<byte> bytes)
        => DecodeStill(bytes, ImageFormatSniffer.Detect(bytes.Span));

    private static DecodedImage DecodeStill(ReadOnlyMemory<byte> bytes, ImageFormat format)
    {
        if (format == ImageFormat.Ico)
        {
            bytes = IconDirectory.SelectLargestEntry(bytes);
            format = ImageFormatSniffer.Detect(bytes.Span);
            if (format != ImageFormat.Png)
            {
                return NativeImageDecoder.ClampToDecodeCap(Codecs.BmpDecoder.DecodeIconEntry(bytes));
            }
        }

        int orientation = RasterImageOrientation.Read(bytes.Span, format);
        return RasterImageOrientation.Apply(DecodeUnoriented(bytes, format), orientation);
    }

    private static DecodedImage DecodeUnoriented(ReadOnlyMemory<byte> bytes, ImageFormat format)
    {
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
            // Look for profile metadata before ImageSharp converts to its
            // presentation space. Unsupported profiles follow the default path.
            if (HasColorProfile(format, bytes.Span))
            {
                var info = Image.Identify(FirstFrame, bytes.Span);
                NativeImageDecoder.ValidateSourceDimensions(info.Width, info.Height);
                if (NativeImageDecoder.ClampDecodeTarget(info.Width, info.Height) == (info.Width, info.Height))
                {
                    try
                    {
                        bool sixteenBit = format == ImageFormat.Png && bytes.Span[24] == 16;
                        if (CanvasProfileDecoder.Decode(bytes.Span, sixteenBit) is { } profiled)
                        {
                            return profiled;
                        }
                    }
                    catch (Exception ex) when (ex is ImageFormatException or IOException or NotSupportedException or ArgumentException or OverflowException)
                    {
                        // A corrupt profile can still leave a decodable image.
                    }
                }
            }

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

    private static bool HasColorProfile(ImageFormat format, ReadOnlySpan<byte> bytes)
    {
        if (format == ImageFormat.Png)
        {
            int data = bytes.IndexOf("IDAT"u8);
            return data >= 25 && bytes[..data].IndexOf("iCCP"u8) >= 0;
        }

        return format == ImageFormat.Jpeg && bytes.IndexOf("ICC_PROFILE\0"u8) >= 0
            || format == ImageFormat.Webp && bytes.Length > 20 && bytes[12..].StartsWith("VP8X"u8) && (bytes[20] & 32) != 0;
    }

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
        int offset = 13 + GifTableSize(bytes[10]);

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
            if (!SkipGifBlocks(bytes, ref offset))
            {
                throw new ImageDecodeException("Truncated GIF extension.");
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

    private static int GifTableSize(byte flags) => (flags & 0x80) == 0 ? 0 : 3 * (2 << (flags & 7));

    private static bool SkipGifBlocks(ReadOnlySpan<byte> data, ref int offset)
    {
        while (offset < data.Length)
        {
            var length = data[offset++];
            if (length == 0)
            {
                return true;
            }

            if (length > data.Length - offset)
            {
                return false;
            }

            offset += length;
        }

        return false;
    }

    private static void ValidateGifSize(ReadOnlySpan<byte> size) =>
        NativeImageDecoder.ValidateDecodedDimensions(BinaryPrimitives.ReadUInt16LittleEndian(size), BinaryPrimitives.ReadUInt16LittleEndian(size[2..]));
}
