// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Dom;

namespace Starling.Html.Canvas;

/// <summary>HTML §4.12.5.2. A canvas that presents a transferred bitmap.</summary>
public sealed class ImageBitmapRenderingContext : ICanvasElementContext
{
    private readonly CanvasHost _host;
    private readonly bool _alpha;
    private PixelLease<DecodedImage>? _bitmap;
    private PixelLease<DecodedImage>? _opaque;

    private ImageBitmapRenderingContext(CanvasHost host, Element? element, OffscreenCanvas? offscreen, bool alpha)
    {
        _host = host;
        _alpha = alpha;
        Element = element;
        Offscreen = offscreen;
    }

    public Element? Element { get; }

    public OffscreenCanvas? Offscreen { get; }

    public bool OriginClean { get; private set; } = true;

    // A valid bitmap keeps its own dimensions. A blank bitmap follows the canvas.
    public (int Width, int Height)? OutputSize =>
        _bitmap?.Pixels is { } image ? (image.IntrinsicWidth, image.IntrinsicHeight) : null;

    private (int Width, int Height) Size => OutputSize ??
        (Element is { } element ? CanvasRenderingContext2D.SizeOf(element) : Offscreen!.Size);

    public static ImageBitmapRenderingContext? GetOrCreate(Element canvas, CanvasHost host, bool alpha)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(host);
        if (CanvasElements.ContextOf(canvas) is { } existing)
        {
            return existing as ImageBitmapRenderingContext;
        }

        var renderer = new ImageBitmapRenderingContext(host, canvas, null, alpha);
        var context = CanvasElements.Bind(canvas, renderer);
        if (!alpha && ReferenceEquals(context, renderer))
        {
            CanvasElements.NoteContentChanged(canvas);
        }

        return context as ImageBitmapRenderingContext;
    }

    internal static ImageBitmapRenderingContext Create(OffscreenCanvas canvas, CanvasHost host, bool alpha) =>
        new(host, null, canvas, alpha);

    /// <summary>Adopts the immutable pixels, detaching the bitmap. Null selects a clean blank canvas.</summary>
    public void TransferFromImageBitmap(ImageBitmap? bitmap)
    {
        var oldSize = Size;
        PixelLease<DecodedImage>? incoming = null;
        var clean = true;
        if (bitmap is not null)
        {
            if (bitmap.Image is not { Image: DecodedImage image } source)
            {
                throw DomException.Create("InvalidStateError", "The ImageBitmap is detached.");
            }

            // A bitmap can arrive from a frame. Hold it in the receiving
            // scope before releasing its old lease so teardown cannot lose it.
            incoming = _host.Pixels.TryLease(image, image.ByteSize)
                ?? throw DomException.Create("InvalidStateError", "The canvas has no room for the ImageBitmap.");
            clean = source.OriginClean;
            bitmap.Close();
        }

        _bitmap?.Release();
        _bitmap = incoming;
        OriginClean = clean;
        _opaque?.Release();
        _opaque = null;
        if (Element is { } element)
        {
            if (oldSize != Size)
            {
                CanvasElements.NoteOutputSizeChanged(element);
            }

            CanvasElements.NoteContentChanged(element);
        }
        else
        {
            Offscreen!.Changed();
        }
    }

    /// <summary>Returns the canvas contents. An opaque context composites
    /// the output bitmap over black on the first read of each frame.</summary>
    public DecodedImage? Snapshot()
    {
        var image = _bitmap?.Pixels;
        if (_alpha)
        {
            return image;
        }

        if (_opaque is not null)
        {
            return _opaque.Pixels;
        }

        var (width, height) = Size;
        if (!CanvasSources.IsDrawableSize(width, height))
        {
            return null;
        }

        var format = image is not null && _host.Rasterizer.SupportsFormat(image.SourceFormat) ? image.SourceFormat : default;
        _opaque = _host.Pixels.TryLease((long)width * height * format.SnapshotBytesPerPixel, () =>
        {
            var surface = _host.Rasterizer.CreateSurface(width, height, opaque: true, format);
            if (image is not null)
            {
                surface.DrawImage(image, new CanvasRect(0, 0, image.Width, image.Height), new CanvasRect(0, 0, width, height),
                    new CanvasDrawState(CanvasMatrix.Identity, 1, CanvasCompositeOperation.SourceOver));
            }

            return surface.Snapshot();
        });
        return _opaque?.Pixels;
    }

    internal ImageBitmap TakeBitmap()
    {
        var (width, height) = Size;
        if (!CanvasSources.IsDrawableSize(width, height))
        {
            throw DomException.Create("InvalidStateError", "The OffscreenCanvas bitmap holds no pixels.");
        }

        var image = Snapshot();
        var lease = image is not null
            ? _host.Pixels.TryLease(image, image.ByteSize)
            : _alpha && _bitmap is null
                ? _host.Pixels.TryLease((long)width * height * 4,
                    () => DecodedImage.FromBuffer(width, height, new byte[width * height * 4]))
                : null;
        if (lease is null)
        {
            throw DomException.Create("InvalidStateError", "The OffscreenCanvas has no room for the ImageBitmap.");
        }

        var result = ImageBitmap.Wrap(lease, OriginClean);
        TransferFromImageBitmap(null);
        return result;
    }

    public void ResetToSizeAttributes()
    {
        if (_bitmap is null)
        {
            _opaque?.Release();
            _opaque = null;
        }
    }
}
