// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Paint.Vello;

namespace Starling.Paint;

internal static class RasterImageEncoder
{
    /// <summary>Encodes straight-alpha pixels. <paramref name="quality"/> in 0..1
    /// applies to JPEG and WebP; null or a value outside 0..1 picks the default,
    /// 0.92 for JPEG and 0.80 for WebP. JPEG composites onto opaque black.</summary>
    public static byte[] Encode(DecodedImage image, CanvasImageFormat format, double? quality)
    {
        ArgumentNullException.ThrowIfNull(image);
        var level = quality is { } q && q >= 0 && q <= 1 ? (byte?)Math.Round(q * 100) : null;
        return format switch
        {
            CanvasImageFormat.Jpeg => Encode(image.Pixels.Span, image.Width, image.Height, CodecFormat.Jpeg, level ?? 92),
            CanvasImageFormat.Webp => Encode(image.Pixels.Span, image.Width, image.Height, CodecFormat.Webp, level ?? 80),
            _ => Encode(image.Pixels.Span, image.Width, image.Height, CodecFormat.Png, 0),
        };
    }

    internal static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, CodecFormat format, byte quality)
    {
        var status = VelloNative.ImageEncode(rgba, (nuint)rgba.Length, (uint)width, (uint)height, format, quality, out var encoded, out var length);
        if (status != CodecStatus.Ok)
        {
            throw new InvalidOperationException($"Encoding a {width}x{height} {format} image failed: {status}.");
        }

        try
        {
            var bytes = new byte[checked((int)length)];
            Marshal.Copy(encoded, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            VelloNative.ImageFree(encoded, length);
        }
    }
}
