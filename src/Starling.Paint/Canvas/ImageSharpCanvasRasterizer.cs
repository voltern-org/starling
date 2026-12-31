// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.InteropServices;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Css.Parser;
using Starling.Css.Tokenizer;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Html.Canvas;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Canvas;

/// <summary>
/// The CPU canvas rasterizer. It shares the font lookup of page paint, so a
/// canvas finds the same bundled, system and <c>@font-face</c> fonts as text
/// in the page.
/// </summary>
public sealed class ImageSharpCanvasRasterizer : ICanvasRasterizer
{
    /// <summary>The largest size a glyph outline is built at. Larger text
    /// scales this outline, so a huge font size costs no more than this one.</summary>
    public const float MaxOutlineSize = 1024;

    private readonly FontFaceRegistry? _webFonts;

    /// <summary>Creates a rasterizer that also finds the page's web fonts.</summary>
    /// <param name="webFonts">The page's <c>@font-face</c> fonts, or null for none.</param>
    public ImageSharpCanvasRasterizer(FontFaceRegistry? webFonts)
    {
        _webFonts = webFonts;
    }

    public ICanvasSurface CreateSurface(int width, int height, bool opaque) => new ImageSharpCanvasSurface(this, width, height, opaque);

    public bool SupportsFormat(RgbPixelFormat format) => true;

    public ICanvasSurface CreateSurface(int width, int height, bool opaque, RgbPixelFormat format) =>
        new ImageSharpCanvasSurface(this, width, height, opaque, format);

    public CanvasFilter? ParseFilter(string text, CanvasColor currentColor, double fontSizePx, double rootFontSizePx)
    {
        var components = new CssParser(text).ParseComponentValueList();
        foreach (var component in components)
        {
            // The general value parser keeps only the first argument of a quoted URL.
            if (component is CssFunction fn && fn.Name.Equals("url", StringComparison.OrdinalIgnoreCase)
                && fn.Values.Any(static part => part is CssTokenValue { Token.Type: CssTokenType.Comma }))
            {
                return null;
            }
        }

        var parsed = CssValueParser.Parse(components);
        var value = CssCalcResolver.Resolve(parsed, CssResolutionContext.Default with
        {
            FontSizePx = fontSizePx,
            RootFontSizePx = rootFontSizePx,
            XHeightPx = fontSizePx / 2,
        });
        var color = new CssColor(currentColor.R, currentColor.G, currentColor.B, (byte)Math.Round(currentColor.Alpha * 255));
        if (value is CssUrl url)
        {
            return new CanvasDocumentFilter(text, document => CanvasFilterChain.ResolveSvg(text, document, url.Value));
        }

        if (value is CssValueList list && list.Values.Any(static item => item is CssUrl))
        {
            var steps = new Func<Document, CanvasFilterChain?>[list.Values.Count];
            for (var i = 0; i < steps.Length; i++)
            {
                if (list.Values[i] is CssUrl reference)
                {
                    steps[i] = document => CanvasFilterChain.ResolveSvg(text, document, reference.Value);
                }
                else if (CssFilter(text, list.Values[i], color) is { } css)
                {
                    steps[i] = _ => css;
                }
                else
                {
                    return null;
                }
            }

            return new CanvasDocumentFilter(text, document => CanvasFilterChain.ResolveList(text, document, steps));
        }

        return CssFilter(text, value, color);
    }

    private static CanvasFilterChain.Css? CssFilter(string text, CssValue value, CssColor color)
    {
        if (DisplayListBuilder.ResolveFilterFunctions(value, color) is not { } functions)
        {
            return null;
        }

        for (var i = 0; i < functions.Length; i++)
        {
            var function = functions[i];
            if (!double.IsFinite(function.Amount) || !double.IsFinite(function.OffsetX) || !double.IsFinite(function.OffsetY))
            {
                return null;
            }

            if (function.Kind is FilterFunctionKind.Blur or FilterFunctionKind.DropShadow)
            {
                var limit = function.Kind == FilterFunctionKind.Blur ? CanvasBlur.MaxSigma : 2 * CanvasBlur.MaxSigma;
                functions[i] = function with { Amount = Math.Min(function.Amount, limit) };
            }
        }

        return new CanvasFilterChain.Css(text, functions);
    }

    public CanvasTextMeasure MeasureText(string text, CanvasFont font, CanvasTextOptions options)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(options);
        var layout = LayoutText(text, font, options);
        var resolved = layout.Font;
        var factor = layout.Factor;
        var advance = layout.Advance * factor;
        var ink = layout.Ink;
        var f = (float)factor;
        ink = new FontRectangle(ink.X * f, ink.Y * f, ink.Width * f, ink.Height * f);
        Span<double> baselines = stackalloc double[6];
        MeasureBaselines(resolved, factor, font.SizePx, baselines);
        return new CanvasTextMeasure
        {
            Advance = advance,
            InkLeft = ink.IsEmpty ? 0 : -ink.Left,
            InkRight = ink.IsEmpty ? 0 : ink.Right,
            InkAscent = ink.IsEmpty ? 0 : -ink.Top,
            InkDescent = ink.IsEmpty ? 0 : ink.Bottom,
            FontAscent = baselines[0],
            FontDescent = baselines[1],
            EmAscent = baselines[2],
            EmDescent = baselines[3],
            HangingBaseline = baselines[4],
            IdeographicBaseline = baselines[5],
        };
    }

    private static void MeasureBaselines(Font font, double factor, double size, Span<double> result)
    {
        var metrics = font.FontMetrics;
        var overrides = ImageSharpFontLookup.MetricsFor(font);
        // Keep scale in double precision, including for non-power-of-two em sizes.
        var adjusted = font.Size * factor;
        var horizontal = metrics.HorizontalMetrics;
        var (roman, hanging, ideographic) = CanvasFontBaselines.For(metrics);
#if STARLING_BLOOD_ENGINE
        ReadOnlySpan<double> data = [size, adjusted, metrics.UnitsPerEm, horizontal.Ascender, horizontal.Descender,
            overrides?.Ascent ?? double.NaN, overrides?.Descent ?? double.NaN, roman, hanging, ideographic];
        if (Starling.Codecs.BloodNative.TryCanvasBaselines(data, result))
        {
            return;
        }
#endif
        var scale = adjusted / metrics.UnitsPerEm;
        var ascent = overrides?.Ascent * adjusted is >= 0 and < double.PositiveInfinity and var a
            ? a : horizontal.Ascender * scale;
        var descent = overrides?.Descent * adjusted is >= 0 and < double.PositiveInfinity and var d
            ? d : Math.Abs(horizontal.Descender * scale);
        var emAscent = ascent + descent > 0 ? size * ascent / (ascent + descent) : size;
        var origin = double.IsNaN(roman) ? 0 : roman;
        result[0] = ascent;
        result[1] = descent;
        result[2] = emAscent;
        result[3] = size - emAscent;
        result[4] = double.IsNaN(hanging) ? ascent * 0.8 : (hanging - origin) * scale;
        result[5] = double.IsNaN(ideographic) ? descent : (origin - ideographic) * scale;
    }

    public bool StrokeContains(CanvasPath path, CanvasStrokeStyle style, CanvasMatrix transform, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(style);
        return CanvasGeometry.StrokeOutline(path, style, transform) is { } outline
            && outline.Contains(new PointF((float)x, (float)y), IntersectionRule.NonZero, Vector2.One);
    }

    public byte[] Encode(DecodedImage image, CanvasImageFormat format, double? quality)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var reader = image.BorrowPixels();
        using var output = new MemoryStream();
        var source = reader.SourceFormat;
        if (format == CanvasImageFormat.Png && source.Float16)
        {
            using var precise = new Image<Rgba64>(reader.Width, reader.Height);
            precise.Metadata.IccProfile = CanvasColorProfile.For(source);
            precise.ProcessPixelRows(rows =>
            {
                var channels = MemoryMarshal.Cast<byte, Half>(reader.SourcePixels.Span);
                for (int y = 0; y < rows.Height; y++)
                {
                    var target = MemoryMarshal.Cast<Rgba64, ushort>(rows.GetRowSpan(y));
                    for (int i = 0; i < target.Length; i++)
                    {
                        float value = (float)channels[y * target.Length + i];
                        target[i] = (ushort)MathF.Round(Math.Clamp(value, 0, 1) * ushort.MaxValue);
                    }
                }
            });
            precise.SaveAsPng(output, new PngEncoder { BitDepth = PngBitDepth.Bit16, ColorType = PngColorType.RgbWithAlpha });
            return output.ToArray();
        }

        // Lossy 8-bit encoders preserve more levels in a nonlinear transfer curve.
        var targetFormat = format == CanvasImageFormat.Png ? source : source with { Linear = false, Float16 = false };
        using var bitmap = new Image<Rgba32>(reader.Width, reader.Height);
        bitmap.Metadata.IccProfile = CanvasColorProfile.For(targetFormat);
        bitmap.ProcessPixelRows(rows =>
        {
            int stride = reader.Width * source.BytesPerPixel;
            var samples = reader.SourcePixels.Span;
            for (int y = 0; y < rows.Height; y++)
            {
                CanvasColors.ConvertPixels(samples.Slice(y * stride, stride), source,
                    MemoryMarshal.AsBytes(rows.GetRowSpan(y)), targetFormat);
            }
        });
        var level = quality is { } q && q >= 0 && q <= 1 ? (int?)Math.Round(q * 100) : null;
        switch (format)
        {
            case CanvasImageFormat.Jpeg:
                // JPEG has no alpha: canvas serialization composites onto opaque black.
                bitmap.Mutate(static context => context.BackgroundColor(Color.Black));
                bitmap.SaveAsJpeg(output, new JpegEncoder { Quality = level ?? 92 });
                break;
            case CanvasImageFormat.Webp:
                bitmap.SaveAsWebp(output, new WebpEncoder { FileFormat = WebpFileFormatType.Lossy, Quality = level ?? 80 });
                break;
            default:
                bitmap.SaveAsPng(output, new PngEncoder());
                break;
        }

        return output.ToArray();
    }

    /// <summary>Device-space bounds that hold every pixel the text can touch.</summary>
    internal static RectangleF TextDeviceBounds(CanvasTextRun run, CanvasTextLayout layout, CanvasStrokeStyle? stroke, CanvasMatrix transform)
    {
        var factor = layout.Factor;
        var ink = layout.Ink;
        var pad = (Math.Min(stroke?.LineWidth ?? 0, CanvasGeometry.MaxLineWidth) * Math.Max(1, stroke?.MiterLimit ?? 1) + 1) / factor;
        double left = ink.Left - pad, top = ink.Top - pad, right = ink.Right + pad, bottom = ink.Bottom + pad;
        var local = RunTransform(run, transform, factor);
        Span<(double X, double Y)> corners = [local.Apply(left, top), local.Apply(right, top), local.Apply(left, bottom), local.Apply(right, bottom)];
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var (x, y) in corners)
        {
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        return RectangleF.FromLTRB((float)minX, (float)minY, (float)maxX, (float)maxY);
    }

    internal static CanvasCoverage RasterizeText(Rectangle area, CanvasTextRun run, CanvasTextLayout layout, CanvasStrokeStyle? stroke, CanvasMatrix transform)
    {
        var factor = layout.Factor;
        var toDevice = CanvasGeometry.ToMatrix(RunTransform(run, transform, factor));
        return CanvasCoverage.Rasterize(area, toDevice, IntersectionRule.NonZero, canvas =>
        {
            var white = Brushes.Solid(Color.White);
            if (stroke is null)
            {
                layout.Draw(canvas, white, null);
                return;
            }

            var pen = new SolidPen(new PenOptions(Color.White, (float)(Math.Min(stroke.LineWidth, CanvasGeometry.MaxLineWidth) / factor))
            {
                StrokeOptions = new StrokeOptions
                {
                    LineJoin = stroke.LineJoin switch
                    {
                        Common.Canvas.CanvasLineJoin.Round => LineJoin.Round,
                        Common.Canvas.CanvasLineJoin.Bevel => LineJoin.Bevel,
                        _ => LineJoin.MiterRevert,
                    },
                    LineCap = stroke.LineCap switch
                    {
                        Common.Canvas.CanvasLineCap.Round => LineCap.Round,
                        Common.Canvas.CanvasLineCap.Square => LineCap.Square,
                        _ => LineCap.Butt,
                    },
                    MiterLimit = stroke.MiterLimit,
                },
            });
            layout.Draw(canvas, null, pen);
        });
    }

    // The run's own scale and position, then the outline factor that brings a
    // capped outline size up to the requested one.
    private static CanvasMatrix RunTransform(CanvasTextRun run, CanvasMatrix transform, double factor) =>
        transform.Multiply(new CanvasMatrix(run.ScaleX * factor, 0, 0, factor, run.X, run.Y));

    internal CanvasTextLayout LayoutText(string text, CanvasFont font, CanvasTextOptions options)
    {
        var spec = new FontSpec(font.Families, font.Selection, [])
        {
            Features = options.VariantCaps is { } variant ? FontFeatures.FromVariant(variant) : [],
            LanguageOverride = FontLanguage.FromContent(options.Language),
        };
        var size = (float)Math.Min(font.SizePx, MaxOutlineSize);
        return new CanvasTextLayout(text, FontSelector.For(_webFonts).Resolve(spec, size), font.SizePx / size, options);
    }
}
