// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Dom;

namespace Starling.Html.Canvas;

/// <summary>HTML §8.11.2 <c>ImageOrientation</c>.</summary>
public enum ImageOrientation
{
    FromImage,
    FlipY,
}

/// <summary>HTML §8.11.2 <c>ResizeQuality</c>.</summary>
public enum ResizeQuality
{
    Pixelated,
    Low,
    Medium,
    High,
}

/// <summary>The <c>ImageBitmapOptions</c> members that change the pixels.</summary>
/// <param name="Orientation">Whether to flip the rows.</param>
/// <param name="Quality">How to resample a resized bitmap.</param>
public sealed record ImageBitmapOptions(ImageOrientation Orientation, ResizeQuality Quality)
{
    /// <summary>The output width, or null to follow the source rectangle. Positive.</summary>
    public int? ResizeWidth { get; init; }

    /// <summary>The output height, or null to follow the source rectangle. Positive.</summary>
    public int? ResizeHeight { get; init; }
}

/// <summary>HTML §8.11.2 <c>ImageBitmap</c>: pixels that draw without waiting.</summary>
public sealed class ImageBitmap
{
    private readonly PixelLease<DecodedImage> _pixels;
    private readonly bool _originClean;

    private ImageBitmap(PixelLease<DecodedImage> pixels, bool originClean)
    {
        _pixels = pixels;
        _originClean = originClean;
    }

    /// <summary>The width in pixels, 0 once closed.</summary>
    public int Width => _pixels.Pixels?.IntrinsicWidth ?? 0;

    /// <summary>The height in pixels, 0 once closed.</summary>
    public int Height => _pixels.Pixels?.IntrinsicHeight ?? 0;

    /// <summary>A bitmap that owns the leased pixels as they are.</summary>
    internal static ImageBitmap Wrap(PixelLease<DecodedImage> pixels, bool originClean) => new(pixels, originClean);

    /// <summary>The pixels, or null once closed or once the realm that made
    /// the bitmap is gone.</summary>
    internal CanvasImage? Image => _pixels.Pixels is { } image ? new CanvasImage(image, _originClean) : null;

    /// <summary>HTML §8.11.2 <c>close()</c>: releases the pixels and their
    /// charge. Drawing the bitmap then throws <c>InvalidStateError</c>.</summary>
    public void Close() => _pixels.Release();

    internal static long BytesOf(DecodedImage image) => image.ByteSize;

    /// <summary>HTML §8.11.2. Copies an origin-clean bitmap for structured
    /// serialization or transfer. The sender detaches only after transfer succeeds.</summary>
    public DecodedImage Serialize()
    {
        if (!_originClean || _pixels.Pixels is not { } image)
        {
            throw DomException.Create("DataCloneError", "A detached or tainted ImageBitmap cannot be cloned.");
        }

        return image.ManagedSnapshot();
    }

    /// <summary>Restores a serialized bitmap in the receiving pixel scope.</summary>
    public static ImageBitmap Deserialize(DecodedImage image, PixelScope scope)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(scope);
        var lease = scope.TryLease(image, image.ByteSize)
            ?? throw DomException.Create("DataCloneError", "The receiving realm has no room for the ImageBitmap.");
        return new ImageBitmap(lease, originClean: true);
    }

    /// <summary>
    /// HTML §8.11.2 <c>createImageBitmap</c> steps after the source is usable:
    /// crops <paramref name="source"/> to <paramref name="crop"/> (the whole
    /// image when null), resizes and flips it. Pixels of the crop outside the
    /// image are transparent black. The bitmap is charged to the host's
    /// pixels. Throws <c>InvalidStateError</c> when the output is too large to
    /// hold or the budget has no room for it.
    /// </summary>
    public static ImageBitmap Create(CanvasImage source, CanvasRect? crop, ImageBitmapOptions options, CanvasHost host)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(host);
        DecodedImage image;
        if (source.Image is VectorImage { Natural: { Width: null, Height: null } } vector)
        {
            // HTML §8.11.2. An unsized vector first renders into the requested
            // viewport. The crop rectangle is relative to those pixels.
            if (options.ResizeWidth is not { } w || options.ResizeHeight is not { } h || !CanvasSources.IsDrawableSize(w, h))
            {
                throw DomException.Create("InvalidStateError", "An unsized vector image requires two valid resize dimensions.");
            }

            image = vector.Rasterize(w, h, 1);
        }
        else
        {
            image = source.Image.PixelsAtConcreteSize(300, 150);
        }

        var from = crop ?? new CanvasRect(0, 0, image.IntrinsicWidth, image.IntrinsicHeight);
        var fromWidth = Math.Abs(from.Width);
        var fromHeight = Math.Abs(from.Height);
        var width = options.ResizeWidth ?? (options.ResizeHeight is { } rh ? Math.Ceiling(fromWidth * rh / fromHeight) : fromWidth);
        var height = options.ResizeHeight ?? (options.ResizeWidth is { } rw ? Math.Ceiling(fromHeight * rw / fromWidth) : fromHeight);
        if (!CanvasSources.IsDrawableSize((long)width, (long)height))
        {
            throw DomException.Create("InvalidStateError", "The ImageBitmap is too large to allocate.");
        }

        // The source pixels never change, so an uncropped bitmap shares them.
        // Pixels another holder pays for are not charged again.
        var format = host.Rasterizer.SupportsFormat(image.SourceFormat) ? image.SourceFormat : default;
        var lease = crop is null && options.ResizeWidth is null && options.ResizeHeight is null && options.Orientation == ImageOrientation.FromImage
            ? host.Pixels.TryLease(image, BytesOf(image))
            : host.Pixels.TryLease((long)width * (long)height * format.SnapshotBytesPerPixel,
                () => Draw(image, from, (int)width, (int)height, options, host.Rasterizer, format));
        return lease is null
            ? throw DomException.Create("InvalidStateError", "The page has no room for the ImageBitmap.")
            : new ImageBitmap(lease, source.OriginClean);
    }

    private static DecodedImage Draw(DecodedImage image, CanvasRect from, int width, int height, ImageBitmapOptions options, ICanvasRasterizer rasterizer, RgbPixelFormat format)
    {
        var surface = rasterizer.CreateSurface(width, height, opaque: false, format);
        if (CanvasSources.Clip(image, from, new CanvasRect(0, 0, width, height)) is var (clippedFrom, clippedTo))
        {
            var transform = options.Orientation == ImageOrientation.FlipY
                ? new CanvasMatrix(1, 0, 0, -1, 0, height)
                : CanvasMatrix.Identity;
            surface.DrawImage(image, clippedFrom, clippedTo, new CanvasDrawState(transform, 1, CanvasCompositeOperation.SourceOver)
            {
                ImageFilter = options.Quality == ResizeQuality.Pixelated ? CanvasImageFilter.Nearest : CanvasImageFilter.Smooth,
            });
        }

        return surface.Snapshot();
    }

    /// <summary>A bitmap of an <c>ImageData</c>'s pixels as they are now.
    /// Throws <c>InvalidStateError</c> when its buffer is detached.</summary>
    public static CanvasImage FromImageData(ImageData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var pixels = data.Pixels;
        if (pixels.IsEmpty)
        {
            throw DomException.Create("InvalidStateError", "The ImageData's buffer is detached.");
        }

        return new CanvasImage(CanvasColors.Snapshot(data.Width, data.Height, pixels.ToArray(), ImageVersion.Create(), data.Format), OriginClean: true);
    }
}
