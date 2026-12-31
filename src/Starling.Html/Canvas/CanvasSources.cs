// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Dom;

namespace Starling.Html.Canvas;

/// <summary>An image argument of <c>drawImage</c>, <c>createPattern</c> or
/// <c>createImageBitmap</c> (HTML §4.12.5.1 <c>CanvasImageSource</c>).</summary>
public abstract record CanvasSource
{
    private CanvasSource()
    {
    }

    /// <summary>An <c>&lt;img&gt;</c>, <c>&lt;canvas&gt;</c> or <c>&lt;video&gt;</c> element.</summary>
    /// <param name="Element">The element.</param>
    public sealed record ElementSource(Element Element) : CanvasSource;

    /// <summary>An <c>ImageBitmap</c>.</summary>
    /// <param name="Bitmap">The bitmap.</param>
    public sealed record BitmapSource(ImageBitmap Bitmap) : CanvasSource;

    /// <summary>An <c>OffscreenCanvas</c>.</summary>
    /// <param name="Canvas">The canvas.</param>
    public sealed record OffscreenSource(OffscreenCanvas Canvas) : CanvasSource;
}

/// <summary>Resolves image arguments to pixels.</summary>
public static class CanvasSources
{
    /// <summary>The most pixels on a side of a bitmap that draws.</summary>
    public const int MaxSide = 32767;

    /// <summary>
    /// HTML §4.12.5.1.15 "check the usability of the image argument". Throws
    /// <c>InvalidStateError</c> for a broken image, a canvas without pixels or
    /// a closed bitmap or an offscreen canvas without pixels. Gives null for an image that is not yet decoded, has
    /// no area or is too large to draw, and for a video without current data or a video track.
    /// </summary>
    public static CanvasImage? Resolve(CanvasSource source, CanvasHost host)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(host);
        return source switch
        {
            CanvasSource.BitmapSource { Bitmap.Image: { } image } => image,
            CanvasSource.BitmapSource => throw DomException.Create("InvalidStateError", "The ImageBitmap is closed."),
            CanvasSource.OffscreenSource { Canvas: var canvas } => canvas.AsSource(),
            CanvasSource.ElementSource { Element: var element } when CanvasElements.IsCanvas(element) => ResolveCanvas(element),
            CanvasSource.ElementSource { Element: { LocalName: "video", Namespace: Element.HtmlNamespace } video } => HtmlVideoFrames.CanvasImageOf(video),
            CanvasSource.ElementSource { Element: var element } => ResolveImage(element, host),
            _ => throw new ArgumentOutOfRangeException(nameof(source)),
        };
    }

    /// <summary>Whether a bitmap of this size can hold pixels.</summary>
    public static bool IsDrawableSize(long width, long height) =>
        width > 0 && height > 0 && width <= MaxSide && height <= MaxSide && width * height <= ImageData.MaxPixels;

    /// <summary>
    /// HTML §4.12.5.1.16: flips a source rectangle with negative sides, clips
    /// it to the image's natural size and clips the destination in proportion.
    /// Gives the source in buffer pixels, or null when nothing remains.
    /// </summary>
    public static (CanvasRect From, CanvasRect To)? Clip(DecodedImage image, CanvasRect from, CanvasRect to)
    {
        ArgumentNullException.ThrowIfNull(image);
        from = Normalize(from);
        to = Normalize(to);
        if (from.Width == 0 || from.Height == 0 || to.Width == 0 || to.Height == 0)
        {
            return null;
        }

        var scaleX = to.Width / from.Width;
        var scaleY = to.Height / from.Height;
        var left = Math.Max(from.X, 0);
        var top = Math.Max(from.Y, 0);
        var right = Math.Min(from.X + from.Width, image.IntrinsicWidth);
        var bottom = Math.Min(from.Y + from.Height, image.IntrinsicHeight);
        if (right <= left || bottom <= top)
        {
            return null;
        }

        var clippedTo = new CanvasRect(to.X + (left - from.X) * scaleX, to.Y + (top - from.Y) * scaleY,
            (right - left) * scaleX, (bottom - top) * scaleY);

        // A decoder may keep fewer pixels than the natural size.
        var bufferX = (double)image.Width / image.IntrinsicWidth;
        var bufferY = (double)image.Height / image.IntrinsicHeight;
        return (new CanvasRect(left * bufferX, top * bufferY, (right - left) * bufferX, (bottom - top) * bufferY), clippedTo);
    }

    private static CanvasRect Normalize(CanvasRect rect)
    {
        var (x, y, w, h) = (rect.X, rect.Y, rect.Width, rect.Height);
        if (w < 0)
        {
            x += w;
            w = -w;
        }

        if (h < 0)
        {
            y += h;
            h = -h;
        }

        return new CanvasRect(x, y, w, h);
    }

    private static CanvasImage? ResolveImage(Element image, CanvasHost host)
    {
        if (!HasImageSource(image))
        {
            throw DomException.Create("InvalidStateError", "The image is in the broken state.");
        }

        return host.ResolveImage(image) switch
        {
            CanvasImageState.Available { Image: var available } when available.Image is not DecodedImage { IntrinsicWidth: <= 0 } and not DecodedImage { IntrinsicHeight: <= 0 } => available,
            CanvasImageState.Broken => throw DomException.Create("InvalidStateError", "The image is in the broken state."),
            _ => null,
        };
    }

    private static CanvasImage? ResolveCanvas(Element canvas)
    {
        var context = CanvasElements.ContextOf(canvas);
        var (width, height) = CanvasRenderingContext2D.BitmapSizeOf(canvas);
        if (width == 0 || height == 0)
        {
            throw DomException.Create("InvalidStateError", "The source canvas has no pixels.");
        }

        if (!IsDrawableSize(width, height))
        {
            return null;
        }

        var bitmap = CanvasRenderingContext2D.ReadableImage(context) ?? DecodedImage.FromBuffer(width, height, new byte[width * height * 4]);
        return new CanvasImage(bitmap, context?.OriginClean ?? true);
    }

    // HTML §4.8.4.3.4 "update the image data": an <img> without a src or
    // srcset selects no source, which puts it in the broken state.
    private static bool HasImageSource(Element image) =>
        image is Dom.Svg.SvgImageElement svg ? !string.IsNullOrWhiteSpace(svg.Href.AnimVal)
            : !string.IsNullOrEmpty(image.GetAttribute("src")) || !string.IsNullOrWhiteSpace(image.GetAttribute("srcset"));
}
