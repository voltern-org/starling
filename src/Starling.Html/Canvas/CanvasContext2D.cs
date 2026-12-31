// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Collections.Frozen;
using System.Runtime.InteropServices;
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Css.Geometry;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Html.Canvas;

public enum ImageSmoothingQuality
{
    Low,
    Medium,
    High,
}

public enum CanvasTextAlign
{
    Start,
    End,
    Left,
    Right,
    Center,
}

public enum CanvasTextBaseline
{
    Top,
    Hanging,
    Middle,
    Alphabetic,
    Ideographic,
    Bottom,
}

public enum CanvasDirection
{
    Ltr,
    Rtl,
    Inherit,
}

public enum CanvasFontKerning
{
    Auto,
    Normal,
    None,
}

public enum CanvasFontStretch
{
    Normal,
    UltraCondensed,
    ExtraCondensed,
    Condensed,
    SemiCondensed,
    SemiExpanded,
    Expanded,
    ExtraExpanded,
    UltraExpanded,
}

public enum CanvasFontVariantCaps
{
    Normal,
    SmallCaps,
    AllSmallCaps,
    PetiteCaps,
    AllPetiteCaps,
    Unicase,
    TitlingCaps,
}

public enum CanvasTextRendering
{
    Auto,
    OptimizeSpeed,
    OptimizeLegibility,
    GeometricPrecision,
}

/// <summary>HTML §4.12.5.1.1 <c>CanvasRenderingContext2DSettings</c>.</summary>
public sealed record CanvasContextSettings(bool Alpha, bool Desynchronized, bool WillReadFrequently)
{
    public PredefinedColorSpace ColorSpace { get; init; }

    public bool Float16 { get; init; }

    public bool ExtendedToneMapping { get; init; }

    internal RgbPixelFormat Format => CanvasColors.Format(ColorSpace, Float16);

    public static CanvasContextSettings Default { get; } = new(Alpha: true, Desynchronized: false, WillReadFrequently: false);
}

/// <summary>
/// HTML §4.12.5.1: what the 2D contexts of a <c>&lt;canvas&gt;</c> element and
/// of an <c>OffscreenCanvas</c> share. It keeps the drawing state, the current
/// default path and the output bitmap, and draws through the page's
/// <see cref="ICanvasRasterizer"/>.
/// </summary>
public abstract class CanvasContext2D
{
    private static readonly FrozenDictionary<string, CanvasCompositeOperation> CompositeOperations = new Dictionary<string, CanvasCompositeOperation>(StringComparer.Ordinal)
    {
        ["clear"] = CanvasCompositeOperation.Clear,
        ["source-over"] = CanvasCompositeOperation.SourceOver,
        ["source-in"] = CanvasCompositeOperation.SourceIn,
        ["source-out"] = CanvasCompositeOperation.SourceOut,
        ["source-atop"] = CanvasCompositeOperation.SourceAtop,
        ["destination-over"] = CanvasCompositeOperation.DestinationOver,
        ["destination-in"] = CanvasCompositeOperation.DestinationIn,
        ["destination-out"] = CanvasCompositeOperation.DestinationOut,
        ["destination-atop"] = CanvasCompositeOperation.DestinationAtop,
        ["lighter"] = CanvasCompositeOperation.Lighter,
        ["copy"] = CanvasCompositeOperation.Copy,
        ["xor"] = CanvasCompositeOperation.Xor,
        ["multiply"] = CanvasCompositeOperation.Multiply,
        ["screen"] = CanvasCompositeOperation.Screen,
        ["overlay"] = CanvasCompositeOperation.Overlay,
        ["darken"] = CanvasCompositeOperation.Darken,
        ["lighten"] = CanvasCompositeOperation.Lighten,
        ["color-dodge"] = CanvasCompositeOperation.ColorDodge,
        ["color-burn"] = CanvasCompositeOperation.ColorBurn,
        ["hard-light"] = CanvasCompositeOperation.HardLight,
        ["soft-light"] = CanvasCompositeOperation.SoftLight,
        ["difference"] = CanvasCompositeOperation.Difference,
        ["exclusion"] = CanvasCompositeOperation.Exclusion,
        ["hue"] = CanvasCompositeOperation.Hue,
        ["saturation"] = CanvasCompositeOperation.Saturation,
        ["color"] = CanvasCompositeOperation.Color,
        ["luminosity"] = CanvasCompositeOperation.Luminosity,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly Stack<DrawingState> _stack = new();
    private readonly CanvasPathBuilder _path = new();
    private DrawingState _state = new();
    // The bitmap, made at the first draw. Null until then and after a resize.
    // Its pixels are null once the realm that made it is gone.
    private PixelLease<ICanvasSurface>? _bitmap;

    private protected CanvasContext2D(CanvasHost host, CanvasContextSettings settings, int width, int height)
    {
        Host = host;
        Settings = host.Rasterizer.SupportsFormat(settings.Format) ? settings : settings with { ColorSpace = PredefinedColorSpace.Srgb, Float16 = false };
        (BitmapWidth, BitmapHeight) = (width, height);
    }

    public CanvasContextSettings Settings { get; }

    /// <summary>HTML §4.12.5.1: false once content from another origin was
    /// drawn, after which script cannot read the pixels back. Only
    /// <see cref="NewBitmap"/> sets it back to true.</summary>
    public bool OriginClean { get; private set; } = true;

    /// <summary>The bitmap width in pixels.</summary>
    public int BitmapWidth { get; private set; }

    /// <summary>The bitmap height in pixels.</summary>
    public int BitmapHeight { get; private set; }

    private protected CanvasHost Host { get; }

    /// <summary>The bitmap's pixels, or null while it is transparent black.</summary>
    public DecodedImage? Snapshot() => (Settings.Alpha ? _bitmap?.Pixels : Surface)?.Snapshot();

    /// <summary>Encodes <paramref name="image"/> as <c>toBlob</c> and
    /// <c>convertToBlob</c> do: as JPEG or WebP when <paramref name="type"/>
    /// names one, else as PNG.</summary>
    public static (byte[] Bytes, string MimeType) EncodeImage(CanvasHost host, DecodedImage image, string type, double? quality)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(type);
        var (format, mimeType) = type.ToLowerInvariant() switch
        {
            "image/jpeg" => (CanvasImageFormat.Jpeg, "image/jpeg"),
            "image/webp" => (CanvasImageFormat.Webp, "image/webp"),
            _ => (CanvasImageFormat.Png, "image/png"),
        };
        return (host.Rasterizer.Encode(image, format, quality), mimeType);
    }

    /// <summary>Replaces the bitmap with transparent black pixels of the new
    /// size and resets the drawing state.</summary>
    private protected void ResizeBitmap(int width, int height)
    {
        (BitmapWidth, BitmapHeight) = (width, height);
        NewBitmap();
        ResetState();
    }

    /// <summary>Gives the bitmap away with its charge and starts a new
    /// transparent one of the same size, keeping the drawing state. Null when
    /// the bitmap cannot hold pixels.</summary>
    private protected (PixelLease<DecodedImage> Pixels, bool OriginClean)? TakeBitmap()
    {
        var originClean = OriginClean;
        if (Surface is not { } surface || _bitmap is not { } bitmap)
        {
            return null;
        }

        var image = surface.Snapshot();
        _bitmap = null;
        var moved = bitmap.MoveTo(image, ImageBitmap.BytesOf(image));
        NewBitmap();
        Changed();
        return moved is null ? null : (moved, originClean);
    }

    public bool IsContextLost() => false;

    public void Save() => _stack.Push(_state);

    public void Restore()
    {
        if (_stack.Count > 0)
        {
            _state = _stack.Pop();
        }
    }

    public void Reset()
    {
        _bitmap?.Pixels?.ClearAll();
        ResetState();
        Changed();
    }

    public DomMatrix GetTransform()
    {
        var m = _state.Transform;
        return AbstractMatrix.TryFromSequence([m.A, m.B, m.C, m.D, m.E, m.F], out var matrix)
            ? new DomMatrix(matrix)
            : throw new InvalidOperationException("A six-element sequence is always a matrix.");
    }

    public void Scale(double x, double y) => Transform(x, 0, 0, y, 0, 0);

    public void Rotate(double angle)
    {
        if (double.IsFinite(angle))
        {
            Transform(Math.Cos(angle), Math.Sin(angle), -Math.Sin(angle), Math.Cos(angle), 0, 0);
        }
    }

    public void Translate(double x, double y) => Transform(1, 0, 0, 1, x, y);

    public void Transform(double a, double b, double c, double d, double e, double f)
    {
        var matrix = new CanvasMatrix(a, b, c, d, e, f);
        if (matrix.IsFinite)
        {
            _state = _state with { Transform = _state.Transform.Multiply(matrix) };
        }
    }

    public void SetTransform(double a, double b, double c, double d, double e, double f) => SetTransform(new CanvasMatrix(a, b, c, d, e, f));

    /// <summary>Replaces the current transform. A matrix with a non-finite element is ignored.</summary>
    public void SetTransform(CanvasMatrix transform)
    {
        if (transform.IsFinite)
        {
            _state = _state with { Transform = transform };
        }
    }

    public void ResetTransform() => _state = _state with { Transform = CanvasMatrix.Identity };

    public double GlobalAlpha
    {
        get => _state.GlobalAlpha;
        set
        {
            if (value is >= 0 and <= 1)
            {
                _state = _state with { GlobalAlpha = value };
            }
        }
    }

    public string GlobalCompositeOperation
    {
        get => _state.CompositeName;
        set
        {
            if (CompositeOperations.TryGetValue(value, out var operation))
            {
                _state = _state with { Composite = operation, CompositeName = value };
            }
        }
    }

    public bool ImageSmoothingEnabled
    {
        get => _state.ImageSmoothingEnabled;
        set => _state = _state with { ImageSmoothingEnabled = value };
    }

    public ImageSmoothingQuality ImageSmoothingQuality
    {
        get => _state.ImageSmoothingQuality;
        set => _state = _state with { ImageSmoothingQuality = value };
    }

    public CanvasStyle StrokeStyle => _state.StrokeStyle;

    public CanvasStyle FillStyle => _state.FillStyle;

    /// <summary>Sets the stroke style from a CSS color; a value that does not parse is ignored.</summary>
    public void SetStrokeStyle(string color)
    {
        if (CanvasCssSyntax.TryParsePaintColor(color, PaintStyle, out var parsed))
        {
            _state = _state with { StrokeStyle = new CanvasColorStyle(parsed, Settings.Format) };
        }
    }

    public void SetStrokeStyle(CanvasGradient gradient) => _state = _state with { StrokeStyle = new CanvasGradientStyle(gradient) };

    public void SetStrokeStyle(CanvasPattern pattern)
    {
        Taint(pattern.OriginClean);
        _state = _state with { StrokeStyle = new CanvasPatternStyle(pattern) };
    }

    /// <summary>Sets the fill style from a CSS color; a value that does not parse is ignored.</summary>
    public void SetFillStyle(string color)
    {
        if (CanvasCssSyntax.TryParsePaintColor(color, PaintStyle, out var parsed))
        {
            _state = _state with { FillStyle = new CanvasColorStyle(parsed, Settings.Format) };
        }
    }

    public void SetFillStyle(CanvasGradient gradient) => _state = _state with { FillStyle = new CanvasGradientStyle(gradient) };

    public void SetFillStyle(CanvasPattern pattern)
    {
        Taint(pattern.OriginClean);
        _state = _state with { FillStyle = new CanvasPatternStyle(pattern) };
    }

    public CanvasGradient CreateLinearGradient(double x0, double y0, double x1, double y1) => CanvasGradient.Linear(x0, y0, x1, y1);

    public CanvasGradient CreateRadialGradient(double x0, double y0, double r0, double x1, double y1, double r1) =>
        CanvasGradient.Radial(x0, y0, r0, x1, y1, r1);

    public CanvasGradient CreateConicGradient(double startAngle, double x, double y) => CanvasGradient.Conic(startAngle, x, y);

    /// <summary>
    /// HTML §4.12.5.1.8 <c>createPattern</c>. Returns null while the image is
    /// not available and when the page's pixel budget has no room for its
    /// pixels. Throws <c>InvalidStateError</c> for a broken image or a
    /// canvas without pixels, and <c>SyntaxError</c> for an unknown repetition.
    /// </summary>
    public CanvasPattern? CreatePattern(CanvasSource image, string repetition)
    {
        ArgumentNullException.ThrowIfNull(repetition);
        if (ResolveImage(image) is not { } source)
        {
            return null;
        }

        var (repeatX, repeatY) = repetition switch
        {
            "" or "repeat" => (true, true),
            "repeat-x" => (true, false),
            "repeat-y" => (false, true),
            "no-repeat" => (false, false),
            _ => throw DomException.Create("SyntaxError", $"'{repetition}' is not a pattern repetition."),
        };
        // The source pixels never change, so the pattern shares them. Pixels
        // another holder pays for are not charged again.
        var pixels = source.Image.PixelsAtConcreteSize(BitmapWidth, BitmapHeight);
        var lease = Host.Pixels.TryLease(pixels, ImageBitmap.BytesOf(pixels));
        return lease is null ? null : new CanvasPattern(lease, repeatX, repeatY, source.OriginClean);
    }

    public double ShadowOffsetX
    {
        get => _state.ShadowOffsetX;
        set
        {
            if (double.IsFinite(value))
            {
                _state = _state with { ShadowOffsetX = value };
            }
        }
    }

    public double ShadowOffsetY
    {
        get => _state.ShadowOffsetY;
        set
        {
            if (double.IsFinite(value))
            {
                _state = _state with { ShadowOffsetY = value };
            }
        }
    }

    public double ShadowBlur
    {
        get => _state.ShadowBlur;
        set
        {
            if (double.IsFinite(value) && value >= 0)
            {
                _state = _state with { ShadowBlur = value };
            }
        }
    }

    public string ShadowColor
    {
        get => _state.ShadowColor.Serialized;
        set
        {
            if (CanvasCssSyntax.TryParsePaintColor(value, PaintStyle, out var parsed))
            {
                _state = _state with { ShadowColor = new CanvasColorStyle(parsed, Settings.Format) };
            }
        }
    }

    public string Filter
    {
        get => _state.Filter?.Text ?? "none";
        set
        {
            if (value == "none")
            {
                _state = _state with { Filter = null };
                return;
            }

            var style = ElementStyle();
            if (Host.Rasterizer.ParseFilter(value, style?.Color ?? CanvasColor.Black,
                style?.FontSizePx ?? CanvasFontBase.Default.FontSizePx,
                style?.RootFontSizePx ?? CanvasFontBase.Default.RootFontSizePx) is { } filter)
            {
                _state = _state with { Filter = filter };
            }
        }
    }

    public void ClearRect(double x, double y, double w, double h)
    {
        if (!Finite(x, y, w, h) || Surface is not { } surface)
        {
            return;
        }

        surface.Clear(RectPath(x, y, w, h), _state.Clip);
        Changed();
    }

    public void FillRect(double x, double y, double w, double h)
    {
        if (!Finite(x, y, w, h) || w == 0 || h == 0)
        {
            return;
        }

        FillDevice(RectPath(x, y, w, h), CanvasFillRule.Nonzero);
    }

    public void StrokeRect(double x, double y, double w, double h)
    {
        if (!Finite(x, y, w, h) || (w == 0 && h == 0))
        {
            return;
        }

        var builder = new CanvasPathBuilder();
        if (w == 0 || h == 0)
        {
            builder.MoveTo(x, y, _state.Transform);
            builder.LineTo(x + w, y + h, _state.Transform);
            builder.ClosePath();
        }
        else
        {
            builder.Rect(x, y, w, h, _state.Transform);
        }

        StrokeDevice(builder.Path);
    }

    public void BeginPath() => _path.Clear();

    public void Fill(CanvasFillRule fillRule) => FillDevice(_path.Path, fillRule);

    public void Fill(Path2D path, CanvasFillRule fillRule)
    {
        ArgumentNullException.ThrowIfNull(path);
        FillDevice(path.Builder.Path.Transformed(_state.Transform), fillRule);
    }

    public void Stroke() => StrokeDevice(_path.Path);

    public void Stroke(Path2D path)
    {
        ArgumentNullException.ThrowIfNull(path);
        StrokeDevice(path.Builder.Path.Transformed(_state.Transform));
    }

    public void Clip(CanvasFillRule fillRule) => ClipDevice(_path.Path, fillRule);

    public void Clip(Path2D path, CanvasFillRule fillRule)
    {
        ArgumentNullException.ThrowIfNull(path);
        ClipDevice(path.Builder.Path.Transformed(_state.Transform), fillRule);
    }

    /// <summary>Whether the canvas point (x, y), untouched by the current
    /// transform, is inside the current default path.</summary>
    public bool IsPointInPath(double x, double y, CanvasFillRule fillRule) =>
        double.IsFinite(x) && double.IsFinite(y) && _path.Path.Contains(x, y, fillRule);

    public bool IsPointInPath(Path2D path, double x, double y, CanvasFillRule fillRule)
    {
        ArgumentNullException.ThrowIfNull(path);
        return double.IsFinite(x) && double.IsFinite(y) && path.Builder.Path.Transformed(_state.Transform).Contains(x, y, fillRule);
    }

    public bool IsPointInStroke(double x, double y) =>
        double.IsFinite(x) && double.IsFinite(y) && Host.Rasterizer.StrokeContains(_path.Path, StrokeStyleState(), _state.Transform, x, y);

    public bool IsPointInStroke(Path2D path, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(path);
        return double.IsFinite(x) && double.IsFinite(y)
            && Host.Rasterizer.StrokeContains(path.Builder.Path.Transformed(_state.Transform), StrokeStyleState(), _state.Transform, x, y);
    }

    public void FillText(string text, double x, double y, double? maxWidth) => DrawText(text, x, y, maxWidth, stroke: false);

    public void StrokeText(string text, double x, double y, double? maxWidth) => DrawText(text, x, y, maxWidth, stroke: true);

    public TextMetrics MeasureText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var prepared = PrepareText(text);
        var measure = Measure(prepared);
        var offset = BaselineOffset(measure);
        var anchor = AnchorOffset(measure.Advance);
        return new TextMetrics
        {
            Width = measure.Advance,
            ActualBoundingBoxLeft = measure.InkLeft + anchor,
            ActualBoundingBoxRight = measure.InkRight - anchor,
            FontBoundingBoxAscent = measure.FontAscent - offset,
            FontBoundingBoxDescent = measure.FontDescent + offset,
            ActualBoundingBoxAscent = measure.InkAscent - offset,
            ActualBoundingBoxDescent = measure.InkDescent + offset,
            EmHeightAscent = measure.EmAscent - offset,
            EmHeightDescent = measure.EmDescent + offset,
            HangingBaseline = measure.HangingBaseline - offset,
            AlphabeticBaseline = -offset,
            IdeographicBaseline = -measure.IdeographicBaseline - offset,
        };
    }

    public void DrawImage(CanvasSource image, double dx, double dy)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy) || ResolveImage(image) is not { } source)
        {
            return;
        }

        var (width, height) = source.Image.ConcreteSize(BitmapWidth, BitmapHeight);
        DrawImageRect(source, new CanvasRect(0, 0, width, height), new CanvasRect(dx, dy, width, height));
    }

    public void DrawImage(CanvasSource image, double dx, double dy, double dw, double dh)
    {
        if (!Finite(dx, dy, dw, dh) || ResolveImage(image) is not { } source)
        {
            return;
        }

        var (width, height) = source.Image.ConcreteSize(BitmapWidth, BitmapHeight);
        DrawImageRect(source, new CanvasRect(0, 0, width, height), new CanvasRect(dx, dy, dw, dh));
    }

    public void DrawImage(CanvasSource image, double sx, double sy, double sw, double sh, double dx, double dy, double dw, double dh)
    {
        if (!Finite(sx, sy, sw, sh) || !Finite(dx, dy, dw, dh) || ResolveImage(image) is not { } source)
        {
            return;
        }

        DrawImageRect(source, new CanvasRect(sx, sy, sw, sh), new CanvasRect(dx, dy, dw, dh));
    }

    /// <summary>New transparent pixels of |sw| by |sh|.</summary>
    public ImageData CreateImageData(long sw, long sh, PredefinedColorSpace? colorSpace,
        ImageDataPixelFormat pixelFormat = ImageDataPixelFormat.RgbaUnorm8) =>
        ImageData.Create(Math.Abs(sw), Math.Abs(sh), colorSpace ?? Settings.ColorSpace, Host.Pixels, pixelFormat);

    public ImageData CreateImageData(ImageData imageData)
    {
        ArgumentNullException.ThrowIfNull(imageData);
        return ImageData.Create(imageData.Width, imageData.Height, imageData.ColorSpace, Host.Pixels, imageData.PixelFormat);
    }

    /// <summary>
    /// HTML §4.12.5.1.17 <c>getImageData</c>. Pixels outside the bitmap are
    /// transparent black. Throws <c>IndexSizeError</c> for a zero side and
    /// <c>SecurityError</c> once content from another origin was drawn.
    /// </summary>
    public ImageData GetImageData(long sx, long sy, long sw, long sh, PredefinedColorSpace? colorSpace = null,
        ImageDataPixelFormat pixelFormat = ImageDataPixelFormat.RgbaUnorm8)
    {
        if (sw == 0 || sh == 0)
        {
            throw DomException.Create("IndexSizeError", "The width and height must not be zero.");
        }

        if (!OriginClean)
        {
            throw DomException.Create("SecurityError", "The canvas holds content from another origin.");
        }

        if (sw < 0)
        {
            sx += sw;
            sw = -sw;
        }

        if (sh < 0)
        {
            sy += sh;
            sh = -sh;
        }

        var result = ImageData.Create(sw, sh, colorSpace ?? Settings.ColorSpace, Host.Pixels, pixelFormat);
        if (sx < BitmapWidth && sy < BitmapHeight && sx + sw > 0 && sy + sh > 0)
        {
            var data = result.Pixels;
            int left = (int)Math.Max(0, -sx);
            int count = (int)Math.Min(sw, BitmapWidth - sx) - left;
            int top = (int)Math.Max(0, -sy);
            int bottom = (int)Math.Min(sh, BitmapHeight - sy);
            if (_bitmap?.Pixels is { } surface)
            {
                if (Settings.Format == result.Format)
                {
                    surface.ReadPixels((int)sx, (int)sy, (int)sw, (int)sh, data);
                }
                else
                {
                    int input = count * Settings.Format.BytesPerPixel;
                    int output = result.Format.BytesPerPixel;
                    var row = ArrayPool<byte>.Shared.Rent(input);
                    try
                    {
                        for (int y = top; y < bottom; y++)
                        {
                            surface.ReadPixels((int)sx + left, (int)sy + y, count, 1, row);
                            int offset = (y * (int)sw + left) * output;
                            CanvasColors.ConvertPixels(row.AsSpan(0, input), Settings.Format, data[offset..], result.Format);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(row);
                    }
                }
            }
            else if (!Settings.Alpha)
            {
                // Before the first draw, an opaque canvas is black. Pixels
                // outside its bounds are transparent even on opaque canvases.
                for (int y = top; y < bottom; y++)
                {
                    int row = (int)(y * sw + left) * 4;
                    for (int x = 0; x < count; x++)
                    {
                        int alpha = row + x * 4 + 3;
                        if (result.Format.Float16)
                        {
                            MemoryMarshal.Cast<byte, Half>(data)[alpha] = (Half)1;
                        }
                        else
                        {
                            data[alpha] = byte.MaxValue;
                        }
                    }
                }
            }
        }

        return result;
    }

    public void PutImageData(ImageData imageData, long dx, long dy) =>
        PutImageData(imageData, dx, dy, 0, 0, imageData?.Width ?? 0, imageData?.Height ?? 0);

    /// <summary>HTML §4.12.5.1.17 <c>putImageData</c>: copies the dirty
    /// rectangle of the image data to the bitmap without compositing.
    /// Throws <c>InvalidStateError</c> when script detached the data.</summary>
    public void PutImageData(ImageData imageData, long dx, long dy, long dirtyX, long dirtyY, long dirtyWidth, long dirtyHeight)
    {
        ArgumentNullException.ThrowIfNull(imageData);
        var pixels = imageData.Pixels;
        int pixelSize = imageData.Format.BytesPerPixel;
        if (pixels.Length < imageData.Width * imageData.Height * pixelSize)
        {
            throw DomException.Create("InvalidStateError", "The image data's buffer is detached.");
        }

        if (dirtyWidth < 0)
        {
            dirtyX += dirtyWidth;
            dirtyWidth = -dirtyWidth;
        }

        if (dirtyHeight < 0)
        {
            dirtyY += dirtyHeight;
            dirtyHeight = -dirtyHeight;
        }

        if (dirtyX < 0)
        {
            dirtyWidth += dirtyX;
            dirtyX = 0;
        }

        if (dirtyY < 0)
        {
            dirtyHeight += dirtyY;
            dirtyY = 0;
        }

        dirtyWidth = Math.Min(dirtyWidth, imageData.Width - dirtyX);
        dirtyHeight = Math.Min(dirtyHeight, imageData.Height - dirtyY);

        // Clip the destination to the bitmap.
        var left = Math.Max(dx + dirtyX, 0);
        var top = Math.Max(dy + dirtyY, 0);
        var right = Math.Min(dx + dirtyX + dirtyWidth, BitmapWidth);
        var bottom = Math.Min(dy + dirtyY + dirtyHeight, BitmapHeight);
        if (right <= left || bottom <= top || Surface is not { } surface)
        {
            return;
        }

        var sourceX = left - dx;
        var sourceY = top - dy;
        var stride = imageData.Width * pixelSize;
        int width = (int)(right - left);
        var start = pixels[(int)((sourceY * imageData.Width + sourceX) * pixelSize)..];
        if (imageData.Format == Settings.Format)
        {
            surface.WritePixels((int)left, (int)top, width, (int)(bottom - top), start, stride);
        }
        else
        {
            int output = width * Settings.Format.BytesPerPixel;
            var row = ArrayPool<byte>.Shared.Rent(output);
            try
            {
                for (int y = 0; y < bottom - top; y++)
                {
                    CanvasColors.ConvertPixels(start.Slice(y * stride, width * pixelSize), imageData.Format, row, Settings.Format);
                    surface.WritePixels((int)left, (int)top + y, width, 1, row, output);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(row);
            }
        }

        Changed();
    }

    public double LineWidth
    {
        get => _state.LineWidth;
        set
        {
            if (double.IsFinite(value) && value > 0)
            {
                _state = _state with { LineWidth = value };
            }
        }
    }

    public CanvasLineCap LineCap
    {
        get => _state.LineCap;
        set => _state = _state with { LineCap = value };
    }

    public CanvasLineJoin LineJoin
    {
        get => _state.LineJoin;
        set => _state = _state with { LineJoin = value };
    }

    public double MiterLimit
    {
        get => _state.MiterLimit;
        set
        {
            if (double.IsFinite(value) && value > 0)
            {
                _state = _state with { MiterLimit = value };
            }
        }
    }

    /// <summary>HTML §4.12.5.1.5: a list with a negative or non-finite value
    /// is ignored, and an odd list repeats once.</summary>
    public void SetLineDash(IReadOnlyList<double> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        foreach (var segment in segments)
        {
            if (!double.IsFinite(segment) || segment < 0)
            {
                return;
            }
        }

        double[] dash = segments.Count % 2 == 1 ? [.. segments, .. segments] : [.. segments];
        _state = _state with { Dash = dash };
    }

    public IReadOnlyList<double> GetLineDash() => [.. _state.Dash];

    public double LineDashOffset
    {
        get => _state.DashOffset;
        set
        {
            if (double.IsFinite(value))
            {
                _state = _state with { DashOffset = value };
            }
        }
    }

    public string Font
    {
        get => _state.Font.Serialized;
        set
        {
            if (CanvasCssSyntax.ParseFont(value, FontBase) is { } font)
            {
                _state = _state with { Font = font };
            }
        }
    }

    public CanvasTextAlign TextAlign
    {
        get => _state.TextAlign;
        set => _state = _state with { TextAlign = value };
    }

    public CanvasTextBaseline TextBaseline
    {
        get => _state.TextBaseline;
        set => _state = _state with { TextBaseline = value };
    }

    public CanvasDirection Direction
    {
        get => _state.Direction;
        set => _state = _state with { Direction = value };
    }

    public string Lang
    {
        get => _state.Lang;
        set => _state = _state with { Lang = value };
    }

    public CanvasFontStretch FontStretch
    {
        get => _state.Font.Stretch;
        set => _state = _state with { Font = _state.Font.WithStyles(value, FontVariantCaps) };
    }

    public CanvasFontVariantCaps FontVariantCaps
    {
        get => _state.Font.Variant;
        set => _state = _state with { Font = _state.Font.WithStyles(FontStretch, value) };
    }

    public string WordSpacing
    {
        get => _state.WordSpacing.Serialized;
        set
        {
            if (CanvasCssSyntax.ParseSpacing(value, _state.Font.Font.SizePx) is { } spacing)
            {
                _state = _state with { WordSpacing = spacing };
            }
        }
    }

    public string LetterSpacing
    {
        get => _state.LetterSpacing.Serialized;
        set
        {
            if (CanvasCssSyntax.ParseSpacing(value, _state.Font.Font.SizePx) is { } spacing)
            {
                _state = _state with { LetterSpacing = spacing };
            }
        }
    }

    public CanvasFontKerning FontKerning
    {
        get => _state.FontKerning;
        set => _state = _state with { FontKerning = value };
    }

    /// <summary>A rendering hint; every value renders with the same outlines.</summary>
    public CanvasTextRendering TextRendering
    {
        get => _state.TextRendering;
        set => _state = _state with { TextRendering = value };
    }

    public void ClosePath() => _path.ClosePath();

    public void MoveTo(double x, double y) => _path.MoveTo(x, y, _state.Transform);

    public void LineTo(double x, double y) => _path.LineTo(x, y, _state.Transform);

    public void QuadraticCurveTo(double cpx, double cpy, double x, double y) => _path.QuadraticCurveTo(cpx, cpy, x, y, _state.Transform);

    public void BezierCurveTo(double cp1x, double cp1y, double cp2x, double cp2y, double x, double y) =>
        _path.BezierCurveTo(cp1x, cp1y, cp2x, cp2y, x, y, _state.Transform);

    public void ArcTo(double x1, double y1, double x2, double y2, double radius) => _path.ArcTo(x1, y1, x2, y2, radius, _state.Transform);

    public void Rect(double x, double y, double w, double h) => _path.Rect(x, y, w, h, _state.Transform);

    public void RoundRect(double x, double y, double w, double h, IReadOnlyList<CanvasCornerRadius> radii) =>
        _path.RoundRect(x, y, w, h, radii, _state.Transform);

    public void Arc(double x, double y, double radius, double startAngle, double endAngle, bool counterclockwise) =>
        _path.Arc(x, y, radius, startAngle, endAngle, counterclockwise, _state.Transform);

    public void Ellipse(double x, double y, double radiusX, double radiusY, double rotation, double startAngle, double endAngle, bool counterclockwise) =>
        _path.Ellipse(x, y, radiusX, radiusY, rotation, startAngle, endAngle, counterclockwise, _state.Transform);

    // The bitmap to draw on, made when first needed. Null when it is too
    // large, when the page's pixel budget has no room, which a later draw
    // tries again, and once the realm that made it is gone. A bitmap that
    // cannot be made draws nothing and reads back transparent black.
    private ICanvasSurface? Surface
    {
        get
        {
            if (_bitmap is null && CanvasSources.IsDrawableSize(BitmapWidth, BitmapHeight))
            {
                _bitmap = Host.Pixels.TryLease(SurfaceBytes, () => Host.Rasterizer.CreateSurface(BitmapWidth, BitmapHeight, opaque: !Settings.Alpha, Settings.Format));
            }

            return _bitmap?.Pixels;
        }
    }

    // A surface holds its pixels and one snapshot of them.
    private long SurfaceBytes => (long)BitmapWidth * BitmapHeight * (Settings.Format.BytesPerPixel + 4);

    // HTML §4.12.5.4: a new bitmap starts origin-clean. The drawing state may
    // outlive the bitmap, so Paint taints again when a kept pattern is used.
    private void NewBitmap()
    {
        _bitmap?.Release();
        _bitmap = null;
        OriginClean = true;
    }

    private void Taint(bool sourceOriginClean) => OriginClean &= sourceOriginClean;

    private CanvasPaint Paint(CanvasStyle style)
    {
        if (style is CanvasPatternStyle { Pattern: var pattern })
        {
            Taint(pattern.OriginClean);
        }

        return style.ToPaint(Settings.Format);
    }

    private void ResetState()
    {
        _state = new DrawingState();
        _stack.Clear();
        _path.Clear();
    }

    private protected abstract void Changed();

    private CanvasPath RectPath(double x, double y, double w, double h)
    {
        var builder = new CanvasPathBuilder();
        builder.Rect(x, y, w, h, _state.Transform);
        return builder.Path;
    }

    private void FillDevice(CanvasPath path, CanvasFillRule rule)
    {
        var paint = Paint(_state.FillStyle);
        if (Surface is not { } surface)
        {
            return;
        }

        surface.Fill(path, rule, paint, DrawState());
        Changed();
    }

    private void StrokeDevice(CanvasPath path)
    {
        var paint = Paint(_state.StrokeStyle);
        if (Surface is not { } surface)
        {
            return;
        }

        surface.Stroke(path, StrokeStyleState(), paint, DrawState());
        Changed();
    }

    private void ClipDevice(CanvasPath path, CanvasFillRule rule)
    {
        if (Surface is not { } surface)
        {
            return;
        }

        _state = _state with { Clip = surface.IntersectClip(_state.Clip, path, rule) };
    }

    private CanvasStrokeStyle StrokeStyleState() => new(_state.LineWidth, _state.LineCap, _state.LineJoin, _state.MiterLimit)
    {
        Dash = _state.Dash,
        DashOffset = _state.DashOffset,
    };

    private CanvasDrawState DrawState() => new(_state.Transform, _state.GlobalAlpha, _state.Composite)
    {
        Filter = ResolveFilter(),
        Shadow = new CanvasShadow(_state.ShadowColor.Color, _state.ShadowOffsetX, _state.ShadowOffsetY, _state.ShadowBlur),
        Clip = _state.Clip,
        ImageFilter = _state.ImageSmoothingEnabled ? CanvasImageFilter.Smooth : CanvasImageFilter.Nearest,
    };

    private protected abstract Document? FilterDocument { get; }

    private CanvasFilter? ResolveFilter()
    {
        if (_state.Filter is not CanvasDocumentFilter filter)
        {
            return _state.Filter;
        }

        return FilterDocument is { } document ? filter.Resolve(document) : null;
    }

    // HTML §4.12.5.1.4: the computed style that currentcolor, relative font
    // sizes and direction: inherit resolve against. Null resolves them as for
    // a canvas without a computed style.
    private protected virtual CanvasElementStyle? ElementStyle() => null;

    private (CssColor Current, bool Dark, CssResolutionContext? Lengths) PaintStyle()
        => CanvasCssSyntax.ColorContext(ElementStyle());

    private protected virtual double? LengthUnit(string unit) => null;

    private CanvasFontBase FontBase() => ElementStyle() is { } style
        ? new CanvasFontBase(style.FontSizePx, style.RootFontSizePx) { Weight = style.FontWeight, UnitSize = LengthUnit }
        : CanvasFontBase.Default;

    private protected abstract string InheritedLanguage { get; }

    private protected virtual bool InheritedRightToLeft => ElementStyle()?.RightToLeft ?? false;

    private bool RightToLeft() => _state.Direction switch
    {
        CanvasDirection.Rtl => true,
        CanvasDirection.Ltr => false,
        _ => InheritedRightToLeft,
    };

    private CanvasImage? ResolveImage(CanvasSource image) => CanvasSources.Resolve(image, Host);

    private void DrawImageRect(CanvasImage source, CanvasRect from, CanvasRect to)
    {
        if (from.Width == 0 || from.Height == 0)
        {
            return;
        }

        var image = source.Image switch
        {
            VectorImage vector => RasterizeFor(vector, ref from, to),
            var raster => raster.PixelsAtConcreteSize(BitmapWidth, BitmapHeight),
        };
        if (CanvasSources.Clip(image, from, to) is not var (clippedFrom, clippedTo))
        {
            return;
        }

        Taint(source.OriginClean);
        if (Surface is not { } surface)
        {
            return;
        }

        surface.DrawImage(image, clippedFrom, clippedTo, DrawState());
        Changed();
    }

    /// <summary>
    /// HTML §4.12.5.1.15: an image without natural dimensions takes its
    /// concrete size in the canvas's size. Draws <paramref name="vector"/> so
    /// that a source pixel covers at least one bitmap pixel of the
    /// destination, and maps <paramref name="from"/> onto that raster.
    /// </summary>
    private DecodedImage RasterizeFor(VectorImage vector, ref CanvasRect from, CanvasRect to)
    {
        var (width, height) = vector.ConcreteSize(BitmapWidth, BitmapHeight);
        var m = _state.Transform;
        var transformScale = Math.Max(Math.Sqrt((m.A * m.A) + (m.B * m.B)), Math.Sqrt((m.C * m.C) + (m.D * m.D)));
        var scale = Math.Max(Math.Abs(to.Width / from.Width), Math.Abs(to.Height / from.Height)) * transformScale;
        if (!double.IsFinite(scale) || scale <= 0)
        {
            scale = 1;
        }

        var raster = vector.Rasterize(
            Math.Max(1, (int)Math.Min(int.MaxValue, Math.Ceiling(width * scale))),
            Math.Max(1, (int)Math.Min(int.MaxValue, Math.Ceiling(height * scale))),
            (float)scale);
        var unitX = raster.Width / width;
        var unitY = raster.Height / height;
        from = new CanvasRect(from.X * unitX, from.Y * unitY, from.Width * unitX, from.Height * unitY);
        return raster;
    }

    // HTML §4.12.5.1.10 "text preparation": ASCII whitespace becomes spaces.
    private PreparedText PrepareText(string text)
    {
        if (text.AsSpan().ContainsAny("\t\n\f\r"))
        {
            text = string.Create(text.Length, text, static (dst, src) =>
            {
                for (var i = 0; i < src.Length; i++)
                {
                    dst[i] = src[i] is '\t' or '\n' or '\f' or '\r' ? ' ' : src[i];
                }
            });
        }

        var font = _state.Font;
        var letterSpacing = Spacing(_state.LetterSpacing, font.Font.SizePx);
        var wordSpacing = Spacing(_state.WordSpacing, font.Font.SizePx);
        var options = new CanvasTextOptions(RightToLeft(), letterSpacing, wordSpacing, _state.FontKerning != CanvasFontKerning.None)
        {
            VariantCaps = font.VariantKeyword,
            Language = _state.Lang == "inherit" ? InheritedLanguage : _state.Lang,
        };
        return new PreparedText(text, font.Font, options);
    }

    private double Spacing(CanvasSpacingValue spacing, double fontSize)
    {
        if (spacing.Relative is not { } length)
        {
            return spacing.Pixels;
        }
        if (length.Unit is not (CssLengthUnit.Em or CssLengthUnit.Ex or CssLengthUnit.Ch or CssLengthUnit.Cap
            or CssLengthUnit.Ic or CssLengthUnit.Lh) && LengthUnit(length.Unit.ToCssText()) is { } size)
        {
            return length.Value * size;
        }
        return spacing.Resolve(fontSize);
    }

    private CanvasTextMeasure Measure(PreparedText text) => text.Font.SizePx > 0
        ? Host.Rasterizer.MeasureText(text.Text, text.Font, text.Options)
        : new CanvasTextMeasure
        {
            Advance = 0,
            InkLeft = 0,
            InkRight = 0,
            InkAscent = 0,
            InkDescent = 0,
            FontAscent = 0,
            FontDescent = 0,
            EmAscent = 0,
            EmDescent = 0,
            HangingBaseline = 0,
            IdeographicBaseline = 0,
        };

    // How far the textBaseline sits above the alphabetic baseline.
    private double BaselineOffset(CanvasTextMeasure measure) => _state.TextBaseline switch
    {
        CanvasTextBaseline.Top => measure.EmAscent,
        CanvasTextBaseline.Hanging => measure.HangingBaseline,
        CanvasTextBaseline.Middle => (measure.EmAscent - measure.EmDescent) / 2,
        CanvasTextBaseline.Ideographic => -measure.IdeographicBaseline,
        CanvasTextBaseline.Bottom => -measure.EmDescent,
        _ => 0,
    };

    // How far the alignment point sits right of the text's left edge.
    private double AnchorOffset(double width)
    {
        var rightToLeft = RightToLeft();
        return _state.TextAlign switch
        {
            CanvasTextAlign.Right => width,
            CanvasTextAlign.Center => width / 2,
            CanvasTextAlign.Start when rightToLeft => width,
            CanvasTextAlign.End when !rightToLeft => width,
            _ => 0,
        };
    }

    private void DrawText(string text, double x, double y, double? maxWidth, bool stroke)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!double.IsFinite(x) || !double.IsFinite(y) || maxWidth is { } limit && !(limit > 0))
        {
            return;
        }

        var prepared = PrepareText(text);
        var paint = Paint(stroke ? _state.StrokeStyle : _state.FillStyle);
        if (prepared.Font.SizePx <= 0 || Surface is not { } surface)
        {
            return;
        }

        var measure = Measure(prepared);
        var scaleX = maxWidth is { } max && measure.Advance > max ? max / measure.Advance : 1;
        var left = x - AnchorOffset(measure.Advance) * scaleX;
        var run = new CanvasTextRun(prepared.Text, prepared.Font, prepared.Options, left, y + BaselineOffset(measure), scaleX);
        if (stroke)
        {
            surface.StrokeText(run, StrokeStyleState(), paint, DrawState());
        }
        else
        {
            surface.FillText(run, paint, DrawState());
        }

        Changed();
    }

    private static bool Finite(double a, double b, double c, double d) =>
        double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && double.IsFinite(d);

    // HTML §2.3.4.2 "rules for parsing non-negative integers", limited to
    // the values a reflected unsigned long can hold.
    private sealed record PreparedText(string Text, CanvasFont Font, CanvasTextOptions Options);

    private sealed record DrawingState
    {
        public CanvasMatrix Transform { get; init; } = CanvasMatrix.Identity;

        public CanvasClip? Clip { get; init; }

        public CanvasStyle FillStyle { get; init; } = new CanvasColorStyle(CanvasColor.Black);

        public CanvasStyle StrokeStyle { get; init; } = new CanvasColorStyle(CanvasColor.Black);

        public double GlobalAlpha { get; init; } = 1;

        public CanvasCompositeOperation Composite { get; init; } = CanvasCompositeOperation.SourceOver;

        public string CompositeName { get; init; } = "source-over";

        public bool ImageSmoothingEnabled { get; init; } = true;

        public ImageSmoothingQuality ImageSmoothingQuality { get; init; } = ImageSmoothingQuality.Low;

        public double LineWidth { get; init; } = 1;

        public CanvasLineCap LineCap { get; init; } = CanvasLineCap.Butt;

        public CanvasLineJoin LineJoin { get; init; } = CanvasLineJoin.Miter;

        public double MiterLimit { get; init; } = 10;

        public IReadOnlyList<double> Dash { get; init; } = [];

        public double DashOffset { get; init; }

        public double ShadowOffsetX { get; init; }

        public double ShadowOffsetY { get; init; }

        public double ShadowBlur { get; init; }

        public CanvasColorStyle ShadowColor { get; init; } = new(CanvasColor.TransparentBlack);

        public CanvasFilter? Filter { get; init; }

        public CanvasFontValue Font { get; init; } = CanvasFontValue.Default;

        public CanvasTextAlign TextAlign { get; init; } = CanvasTextAlign.Start;

        public CanvasTextBaseline TextBaseline { get; init; } = CanvasTextBaseline.Alphabetic;

        public CanvasDirection Direction { get; init; } = CanvasDirection.Inherit;

        public string Lang { get; init; } = "inherit";

        public CanvasSpacingValue WordSpacing { get; init; } = CanvasSpacingValue.Zero;

        public CanvasSpacingValue LetterSpacing { get; init; } = CanvasSpacingValue.Zero;

        public CanvasFontKerning FontKerning { get; init; } = CanvasFontKerning.Auto;

        public CanvasTextRendering TextRendering { get; init; } = CanvasTextRendering.Auto;
    }
}
