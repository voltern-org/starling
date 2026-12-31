// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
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
        var (run, factor) = Shape(text, font, options);
        var ink = BloodFonts.Paths(run, Vector2.Zero).Bounds;
        var resolved = run.Font;
        var metrics = resolved.FontMetrics;
        var scale = resolved.Size / metrics.UnitsPerEm * factor;
        var ascent = metrics.HorizontalMetrics.Ascender * scale;
        var descent = Math.Abs(metrics.HorizontalMetrics.Descender * scale);

        // The em box splits in the ratio of the font's ascent and descent;
        // the hanging baseline sits at 80% of the ascent, as in Chromium.
        var emAscent = ascent + descent > 0 ? font.SizePx * ascent / (ascent + descent) : font.SizePx;
        return new CanvasTextMeasure
        {
            Advance = run.Advance * factor,
            InkLeft = ink.IsEmpty ? 0 : -ink.Left * factor,
            InkRight = ink.IsEmpty ? 0 : ink.Right * factor,
            InkAscent = ink.IsEmpty ? 0 : -ink.Top * factor,
            InkDescent = ink.IsEmpty ? 0 : ink.Bottom * factor,
            FontAscent = ascent,
            FontDescent = descent,
            EmAscent = emAscent,
            EmDescent = font.SizePx - emAscent,
            HangingBaseline = ascent * 0.8,
            IdeographicBaseline = descent,
        };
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
        using var bitmap = SixLabors.ImageSharp.Image.LoadPixelData<Rgba32>(reader.Pixels.Span, reader.Width, reader.Height);
        using var output = new MemoryStream();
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

    internal readonly record struct TextOutline(IPathCollection Paths, CanvasMatrix ToDevice, double Factor);

    internal TextOutline Outline(CanvasTextRun run, CanvasMatrix transform)
    {
        var (shaped, factor) = Shape(run.Text, run.Font, run.Options);
        var local = transform.Multiply(new CanvasMatrix(run.ScaleX * factor, 0, 0, factor, run.X, run.Y));
        return new TextOutline(BloodFonts.Paths(shaped, Vector2.Zero), local, factor);
    }

    /// <summary>Device-space bounds that hold every pixel the text can touch.</summary>
    internal static RectangleF TextDeviceBounds(TextOutline outline, CanvasStrokeStyle? stroke)
    {
        var ink = outline.Paths.Bounds;
        var pad = (Math.Min(stroke?.LineWidth ?? 0, CanvasGeometry.MaxLineWidth) * Math.Max(1, stroke?.MiterLimit ?? 1) + 1) / outline.Factor;
        double left = ink.Left - pad, top = ink.Top - pad, right = ink.Right + pad, bottom = ink.Bottom + pad;
        var local = outline.ToDevice;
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

    internal static CanvasCoverage RasterizeText(Rectangle area, TextOutline outline, CanvasStrokeStyle? stroke)
    {
        var toDevice = CanvasGeometry.ToMatrix(outline.ToDevice);
        return CanvasCoverage.Rasterize(area, toDevice, IntersectionRule.NonZero, canvas =>
        {
            if (stroke is null)
            {
                canvas.Fill(Brushes.Solid(Color.White), outline.Paths);
                return;
            }

            var pen = new SolidPen(new PenOptions(Color.White, (float)(Math.Min(stroke.LineWidth, CanvasGeometry.MaxLineWidth) / outline.Factor))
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
            canvas.Draw(pen, outline.Paths);
        });
    }

    private (ImageSharpShapedRun Run, double Factor) Shape(string text, CanvasFont font, CanvasTextOptions options)
    {
        var spec = new FontSpec(font.Families, font.Selection, []);
        var size = (float)Math.Min(font.SizePx, MaxOutlineSize);
        var resolved = FontSelector.For(_webFonts).Resolve(spec, size);
        var factor = font.SizePx / size;
        var shaped = ImageSharpTextMeasurer.ShapeRun(text, resolved, !options.Kerning,
            options.LetterSpacing / factor, options.RightToLeft, options.WordSpacing / factor);
        return (shaped, factor);
    }
}
