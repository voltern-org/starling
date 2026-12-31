// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;

namespace Starling.Html.Canvas;

/// <summary>The color spaces of HTML §4.12.5.1.2.</summary>
public enum PredefinedColorSpace
{
    Srgb,
    SrgbLinear,
    DisplayP3,
    DisplayP3Linear,
}

/// <summary>HTML §4.12.5.1.17: the pixel formats of <see cref="ImageData"/>.</summary>
public enum ImageDataPixelFormat
{
    RgbaUnorm8,
    RgbaFloat16,
}

/// <summary>The memory behind an <see cref="ImageData"/>. A script array
/// can lose its memory when script detaches its buffer, so the span can
/// shrink to empty.</summary>
public abstract class ImageDataPixels
{
    public abstract Span<byte> Span { get; }
}

/// <summary>Image data pixels leased from the page's pixel budget.</summary>
public sealed class LeasedImageDataPixels : ImageDataPixels
{
    internal LeasedImageDataPixels(PixelLease<byte[]> lease)
    {
        Lease = lease;
    }

    /// <summary>The lease that holds the bytes. Script memory that takes the
    /// bytes over takes the lease with them.</summary>
    public PixelLease<byte[]> Lease { get; }

    /// <summary>Empty once the lease is released.</summary>
    public override Span<byte> Span => Lease.Pixels;
}

/// <summary>
/// HTML §4.12.5.1.17: straight-alpha RGBA pixels with a size. The pixel
/// memory is the script’s <c>Uint8ClampedArray</c> or <c>Float16Array</c>, so writes from either
/// side are seen by the other.
/// </summary>
public sealed class ImageData
{
    /// <summary>The most pixels one image data or canvas bitmap holds: 4096 by
    /// 4096. Half-float pixels need eight bytes each.</summary>
    public const int MaxPixels = 1 << 24;

    private readonly ImageDataPixels _data;

    private ImageData(int width, int height, ImageDataPixels data, PredefinedColorSpace colorSpace, ImageDataPixelFormat pixelFormat)
    {
        Width = width;
        Height = height;
        _data = data;
        ColorSpace = colorSpace;
        PixelFormat = pixelFormat;
    }

    public int Width { get; }

    public int Height { get; }

    public PredefinedColorSpace ColorSpace { get; }

    public ImageDataPixelFormat PixelFormat { get; }

    /// <summary>The format of the typed array's RGBA components.</summary>
    public RgbPixelFormat Format => CanvasColors.Format(ColorSpace, PixelFormat == ImageDataPixelFormat.RgbaFloat16);

    /// <summary>The pixels, row by row. Empty once script detaches the
    /// array's buffer.</summary>
    public Span<byte> Pixels => _data.Span;

    /// <summary>Where the pixels live.</summary>
    public ImageDataPixels Data => _data;

    /// <summary>
    /// HTML §4.12.5.1.17 "initialize an ImageData" with new transparent black
    /// pixels, charged to <paramref name="pixels"/>. Throws
    /// <c>IndexSizeError</c> when a side is zero. Throws
    /// <see cref="ArgumentOutOfRangeException"/>, which script sees as the
    /// <c>RangeError</c> of a storage that could not be allocated, past
    /// <see cref="MaxPixels"/> or when the budget has no room.
    /// </summary>
    public static ImageData Create(long width, long height, PredefinedColorSpace colorSpace, PixelScope pixels,
        ImageDataPixelFormat pixelFormat = ImageDataPixelFormat.RgbaUnorm8)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        CheckSize(width, height);
        var bytes = width * height * (pixelFormat == ImageDataPixelFormat.RgbaFloat16 ? 8 : 4);
        var lease = pixels.TryLease(bytes, () => new byte[bytes], PixelTeardown.PassToParent)
            ?? throw new ArgumentOutOfRangeException(nameof(width), "The page has no room for the image data.");
        return new ImageData((int)width, (int)height, new LeasedImageDataPixels(lease), colorSpace, pixelFormat);
    }

    /// <summary>
    /// HTML §4.12.5.1.17 "initialize an ImageData" over script pixels. A null
    /// <paramref name="height"/> takes the rows the data holds. Throws
    /// <c>InvalidStateError</c> for empty data, and <c>IndexSizeError</c> when
    /// the data is not whole rows of <paramref name="width"/> pixels or
    /// <paramref name="height"/> disagrees with it.
    /// </summary>
    public static ImageData Wrap(ImageDataPixels data, long width, long? height, PredefinedColorSpace colorSpace,
        ImageDataPixelFormat pixelFormat = ImageDataPixelFormat.RgbaUnorm8)
    {
        ArgumentNullException.ThrowIfNull(data);
        var length = data.Span.Length;
        int bytesPerPixel = pixelFormat == ImageDataPixelFormat.RgbaFloat16 ? 8 : 4;
        if (length == 0 || length % bytesPerPixel != 0)
        {
            throw length == 0
                ? DomException.Create("InvalidStateError", "The data is empty.")
                : DomException.Create("InvalidStateError", "The data must contain whole RGBA pixels.");
        }

        var pixels = length / bytesPerPixel;
        if (width == 0 || pixels % width != 0)
        {
            throw DomException.Create("IndexSizeError", "The data is not whole rows of the width.");
        }

        var rows = pixels / width;
        if (height is { } h && h != rows)
        {
            throw DomException.Create("IndexSizeError", "The height does not match the data.");
        }

        CheckSize(width, rows);
        return new ImageData((int)width, (int)rows, data, colorSpace, pixelFormat);
    }

    private static void CheckSize(long width, long height)
    {
        if (width == 0 || height == 0)
        {
            throw DomException.Create("IndexSizeError", "The width and height must not be zero.");
        }

        if (width < 0 || height < 0 || width > MaxPixels / height)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "The image data is larger than this engine allows.");
        }
    }
}
