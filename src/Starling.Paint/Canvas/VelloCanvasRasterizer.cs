// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Layout.Text;
using Starling.Paint.Vello;

namespace Starling.Paint.Canvas;

/// <summary>
/// The CPU canvas rasterizer. It shares the font lookup of page paint, so a
/// canvas finds the same bundled, system and <c>@font-face</c> fonts as text
/// in the page.
/// </summary>
public sealed class VelloCanvasRasterizer : ICanvasRasterizer
{
    /// <summary>The largest size a glyph outline is built at. Larger text
    /// scales this outline, so a huge font size costs no more than this one.</summary>
    public const float MaxOutlineSize = 1024;

    private readonly FontFaceRegistry? _webFonts;

    /// <summary>Creates a rasterizer that also finds the page's web fonts.</summary>
    /// <param name="webFonts">The page's <c>@font-face</c> fonts, or null for none.</param>
    public VelloCanvasRasterizer(FontFaceRegistry? webFonts)
    {
        _webFonts = webFonts;
    }

    public ICanvasSurface CreateSurface(int width, int height, bool opaque) => new VelloCanvasSurface(this, width, height, opaque);

    public CanvasTextMeasure MeasureText(string text, CanvasFont font, CanvasTextOptions options)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(options);
        var (resolved, factor) = ResolveFont(font);
        var shaped = text.Length == 0 ? null : Shape(text, resolved, font, options);
        var ink = shaped is null ? RectangleF.Empty : TextPathRenderer.Outline(shaped, default).Bounds;
        var scale = resolved.Size / resolved.UnitsPerEm * factor;
        var ascent = resolved.Ascender * scale;
        var descent = Math.Abs(resolved.Descender * scale);

        // The em box splits in the ratio of the font's ascent and descent;
        // the hanging baseline sits at 80% of the ascent, as in Chromium.
        var emAscent = ascent + descent > 0 ? font.SizePx * ascent / (ascent + descent) : font.SizePx;
        return new CanvasTextMeasure
        {
            Advance = (shaped?.Advance ?? 0) * factor,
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
        return RasterImageEncoder.Encode(image, format, quality);
    }

    /// <summary>Device-space bounds that hold every pixel the text can touch.</summary>
    internal RectangleF TextDeviceBounds(CanvasTextRun run, CanvasStrokeStyle? stroke, CanvasMatrix transform)
    {
        var (font, factor) = ResolveFont(run.Font);
        var ink = TextPathRenderer.Outline(Shape(run.Text, font, run.Font, run.Options), default).Bounds;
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

    internal CanvasCoverage RasterizeText(Rectangle area, CanvasTextRun run, CanvasStrokeStyle? stroke, CanvasMatrix transform)
    {
        var (font, factor) = ResolveFont(run.Font);
        var shaped = Shape(run.Text, font, run.Font, run.Options);
        var toDevice = CanvasGeometry.ToMatrix(RunTransform(run, transform, factor));
        return CanvasCoverage.RasterizeText(area, toDevice, canvas =>
        {
            if (stroke is null)
            {
                canvas.DrawText(shaped, default, Brushes.Solid(Color.White), null);
                return;
            }

            var pen = Pens.Solid(Color.White, (float)(Math.Min(stroke.LineWidth, CanvasGeometry.MaxLineWidth) / factor)) with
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
            };
            canvas.DrawText(shaped, default, null, pen);
        });
    }

    // The run's own scale and position, then the outline factor that brings a
    // capped outline size up to the requested one.
    private static CanvasMatrix RunTransform(CanvasTextRun run, CanvasMatrix transform, double factor) =>
        transform.Multiply(new CanvasMatrix(run.ScaleX * factor, 0, 0, factor, run.X, run.Y));

    private static VelloShapedRun Shape(string text, Font font, CanvasFont requested, CanvasTextOptions options) =>
        VelloTextMeasurer.ShapeRun(text, font, !options.Kerning,
            requested.SizePx > 0 ? options.LetterSpacing * font.Size / requested.SizePx : 0, options.RightToLeft);

    // The font at its outline size, and the factor from that size to the requested one.
    private (Font Font, double Factor) ResolveFont(CanvasFont font)
    {
        var spec = new FontSpec(font.Families, font.Selection, []);
        var size = (float)Math.Min(font.SizePx, MaxOutlineSize);
        return (FontSelector.For(_webFonts).Resolve(spec, size), font.SizePx / size);
    }
}
