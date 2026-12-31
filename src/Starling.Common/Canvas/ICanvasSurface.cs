// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Common.Canvas;

/// <summary>An encoded image format that canvas serialization can produce.</summary>
public enum CanvasImageFormat
{
    Png,
    Jpeg,
    Webp,
}

/// <summary>
/// The rasterizer behind every canvas of one page. It creates bitmaps and
/// answers the font and geometry questions that need a font stack or a stroker.
/// </summary>
public interface ICanvasRasterizer
{
    /// <summary>A bitmap of transparent black pixels, or of opaque black ones
    /// when <paramref name="opaque"/> is set. An opaque bitmap keeps every
    /// pixel opaque, as for a context created with <c>alpha: false</c>. Both
    /// sizes are positive; the caller bounds the area.</summary>
    ICanvasSurface CreateSurface(int width, int height, bool opaque);

    /// <summary>Whether the rasterizer supports this backing format.</summary>
    bool SupportsFormat(RgbPixelFormat format) => format == default;

    /// <summary>Creates a surface in a supported format. ReadPixels and
    /// WritePixels operate on the native bytes of this format.</summary>
    ICanvasSurface CreateSurface(int width, int height, bool opaque, RgbPixelFormat format) => format == default
        ? CreateSurface(width, height, opaque)
        : throw new NotSupportedException("This rasterizer supports only 8-bit sRGB.");

    /// <summary>Resolves relative lengths at assignment time. Returns null for an invalid filter list.</summary>
    CanvasFilter? ParseFilter(string text, CanvasColor currentColor, double fontSizePx, double rootFontSizePx);

    CanvasTextMeasure MeasureText(string text, CanvasFont font, CanvasTextOptions options);

    /// <summary>Whether the device point (x, y) is inside the stroke of the
    /// device-space <paramref name="path"/> drawn with <paramref name="style"/>
    /// under <paramref name="transform"/>.</summary>
    bool StrokeContains(CanvasPath path, CanvasStrokeStyle style, CanvasMatrix transform, double x, double y);

    /// <summary>Encodes straight-alpha pixels. <paramref name="quality"/> in 0..1
    /// applies to lossy formats; null picks the encoder default.</summary>
    byte[] Encode(DecodedImage image, CanvasImageFormat format, double? quality);
}

/// <summary>
/// A canvas bitmap. Paths arrive in device pixels. Pixels read and written
/// through this interface are straight-alpha RGBA in the backing format.
/// </summary>
public interface ICanvasSurface
{
    int Width { get; }

    int Height { get; }

    /// <summary>Changes on every write, so a reader can tell when a snapshot is stale.</summary>
    int Version { get; }

    void Fill(CanvasPath path, CanvasFillRule rule, CanvasPaint paint, CanvasDrawState state);

    void Stroke(CanvasPath path, CanvasStrokeStyle style, CanvasPaint paint, CanvasDrawState state);

    void FillText(CanvasTextRun run, CanvasPaint paint, CanvasDrawState state);

    void StrokeText(CanvasTextRun run, CanvasStrokeStyle style, CanvasPaint paint, CanvasDrawState state);

    /// <summary>Draws the <paramref name="source"/> rectangle of the image onto
    /// the user-space <paramref name="destination"/> rectangle. Both rectangles
    /// have positive sizes and the source lies inside the image.</summary>
    void DrawImage(DecodedImage image, CanvasRect source, CanvasRect destination, CanvasDrawState state);

    /// <summary>Sets the pixels inside the device-space path to transparent
    /// black, limited by <paramref name="clip"/>.</summary>
    void Clear(CanvasPath path, CanvasClip? clip);

    /// <summary>Sets every pixel to transparent black.</summary>
    void ClearAll();

    /// <summary>The intersection of <paramref name="current"/> and the area of the path.</summary>
    CanvasClip IntersectClip(CanvasClip? current, CanvasPath path, CanvasFillRule rule);

    /// <summary>Copies a rectangle of pixels into <paramref name="destination"/>,
    /// row by row with no padding. Pixels outside the bitmap read as transparent black.</summary>
    void ReadPixels(int x, int y, int width, int height, Span<byte> destination);

    /// <summary>Replaces a rectangle of pixels, which lies inside the bitmap,
    /// with rows of <paramref name="source"/> that start
    /// <paramref name="sourceStride"/> bytes apart.</summary>
    void WritePixels(int x, int y, int width, int height, ReadOnlySpan<byte> source, int sourceStride);

    /// <summary>The current pixels. The same instance comes back until the
    /// next write. The caller does not dispose it.</summary>
    DecodedImage Snapshot();
}

/// <summary>A rectangle with a positive width and height.</summary>
public readonly record struct CanvasRect(double X, double Y, double Width, double Height);
