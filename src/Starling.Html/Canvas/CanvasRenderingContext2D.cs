// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Dom;

namespace Starling.Html.Canvas;

/// <summary>HTML §4.12.5.1: the 2D context of a <c>&lt;canvas&gt;</c> element.</summary>
public sealed class CanvasRenderingContext2D : CanvasContext2D, ICanvasElementContext
{
    private CanvasRenderingContext2D(Element canvas, CanvasHost host, CanvasContextSettings settings, (int Width, int Height) size)
        : base(host, settings, size.Width, size.Height)
    {
        Canvas = canvas;
    }

    /// <summary>The canvas element this context draws on.</summary>
    public Element Canvas { get; }

    /// <summary>
    /// HTML §4.12.5 <c>getContext("2d")</c>: the element's 2D context,
    /// created with <paramref name="settings"/> on the first call. Returns
    /// null when the element already has a context of another kind.
    /// </summary>
    public static CanvasRenderingContext2D? GetOrCreate(Element canvas, CanvasHost host, CanvasContextSettings settings)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(settings);
        return CanvasElements.Bind(canvas, new CanvasRenderingContext2D(canvas, host, settings, SizeOf(canvas))) as CanvasRenderingContext2D;
    }

    /// <summary>HTML §4.12.5: the bitmap size the <c>width</c> and
    /// <c>height</c> attributes give, 300 by 150 when absent or invalid.</summary>
    public static (int Width, int Height) SizeOf(Element canvas)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        return (Dimension(canvas.GetAttribute("width"), 300), Dimension(canvas.GetAttribute("height"), 150));
    }

    /// <summary>
    /// HTML §4.12.5 <c>toDataURL</c> for <paramref name="canvas"/>: the
    /// bitmap encoded as PNG, or as JPEG or WebP when <paramref name="type"/>
    /// names one. A canvas without pixels gives <c>data:,</c>. Throws
    /// <c>SecurityError</c> once content from another origin was drawn.
    /// </summary>
    public static string ToDataUrl(Element canvas, CanvasHost host, string type, double? quality)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (Encode(canvas, host, type, quality) is not { } encoded)
        {
            return "data:,";
        }

        return $"data:{encoded.MimeType};base64,{Convert.ToBase64String(encoded.Bytes)}";
    }

    /// <summary>The bitmap of <paramref name="canvas"/> encoded as <c>toBlob</c>
    /// does, or null for a canvas without pixels. Throws <c>SecurityError</c>
    /// once content from another origin was drawn.</summary>
    public static (byte[] Bytes, string MimeType)? Encode(Element canvas, CanvasHost host, string type, double? quality)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(type);
        var context = CanvasElements.ContextOf(canvas);
        if (context is CanvasRenderingContext2D { OriginClean: false })
        {
            throw DomException.Create("SecurityError", "The canvas holds content from another origin.");
        }

        var (width, height) = BitmapSizeOf(canvas);
        if (!CanvasSources.IsDrawableSize(width, height))
        {
            return null;
        }

        var image = ReadableImage(context) ?? DecodedImage.FromBuffer(width, height, new byte[width * height * 4]);
        return EncodeImage(host, image, type, quality);
    }

    /// <summary>The pixels script reads from a canvas context: the 2D bitmap,
    /// or the WebGL drawing buffer rather than the frame the page shows.</summary>
    internal static DecodedImage? ReadableImage(ICanvasElementContext? context) =>
        context is WebGL.WebGLRenderingContext webgl ? webgl.DrawingBufferImage() : context?.Snapshot();

    /// <summary>The bitmap size of the canvas's context: the 2D bitmap or the
    /// WebGL drawing buffer, or the size attributes give without a context.</summary>
    public static (int Width, int Height) BitmapSizeOf(Element canvas) => CanvasElements.ContextOf(canvas) switch
    {
        CanvasRenderingContext2D context => (context.BitmapWidth, context.BitmapHeight),
        WebGL.WebGLRenderingContext webgl => (webgl.DrawingBufferWidth, webgl.DrawingBufferHeight),
        _ => SizeOf(canvas),
    };

    public void ResetToSizeAttributes()
    {
        var (width, height) = SizeOf(Canvas);
        ResizeBitmap(width, height);
    }

    private protected override void Changed() => CanvasElements.NoteContentChanged(Canvas);

    private protected override Document? FilterDocument => Canvas.OwnerDocument;

    // HTML §4.12.5.1.4: style values resolve against the canvas element's
    // computed style while it is connected.
    private protected override CanvasElementStyle? ElementStyle() => Canvas.IsConnected ? Host.StyleOf?.Invoke(Canvas) : null;

    private static int Dimension(string? value, int fallback)
    {
        if (value is null)
        {
            return fallback;
        }

        var span = value.AsSpan().TrimStart(" \t\n\f\r");
        if (span.Length > 0 && span[0] == '+')
        {
            span = span[1..];
        }

        long result = 0;
        var digits = 0;
        while (digits < span.Length && char.IsAsciiDigit(span[digits]))
        {
            result = result * 10 + (span[digits] - '0');
            if (result > int.MaxValue)
            {
                return fallback;
            }

            digits++;
        }

        return digits == 0 ? fallback : (int)result;
    }
}
