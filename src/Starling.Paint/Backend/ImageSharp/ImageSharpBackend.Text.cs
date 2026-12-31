// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using Starling.Css.Values;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Backend;

internal sealed partial class ImageSharpBackend
{
    private GlyphRasterCache Glyphs => Caches.Glyphs;

    private GlyphMaskBatch GlyphBatch => _glyphBatch ??= new GlyphMaskBatch(Glyphs);

    private GlyphMaskBatch? _glyphBatch;

    /// <summary>
    /// Draws <paramref name="text"/> with its baseline origin at (<paramref name="x"/>, <paramref name="baselineY"/>)
    /// in the coordinates <paramref name="toDevice"/> maps to the canvas's device pixels.
    /// </summary>
    private void DrawTextRun(DrawingCanvas canvas, string text, ShapedRun? shaped, FontSpec spec, float size,
        double x, double baselineY, Matrix4x4 toDevice, Color color, GlyphFitX? fit = null, double offsetX = 0)
    {
        var run = shaped is ImageSharpShapedRun prepared && prepared.CanReuseAtSize(size)
            ? prepared
            : ImageSharpTextMeasurer.ShapeRun(text, ResolveFont(spec, size), spec.DisableKerning, shaped?.LetterSpacing ?? 0, spec.RightToLeft);
        // WebGPU accepts built-in brushes only. GlyphRunBrush needs a CPU pixel buffer.
        if (!_useWebGpu && TryDrawGlyphMasks(canvas, run, x, baselineY, toDevice, color, fit, offsetX))
        {
            return;
        }

        var origin = new Vector2((float)(x + offsetX), (float)baselineY);
        var foreground = Brushes.Solid(color);
        canvas.Save(new DrawingOptions { Transform = toDevice, IntersectionRule = IntersectionRule.NonZero });
        if (ColorGlyphs.HasLayers(run))
        {
            foreach (var glyph in run.PaintGlyphs)
            {
                var position = origin + new Vector2(glyph.X, glyph.Y);
                foreach (var layer in ColorGlyphs.PaintLayers(run.Faces[glyph.Face], glyph.GlyphId, position, foreground))
                {
                    canvas.Fill(layer.Fill, layer.Paths);
                }
            }
        }
        else
        {
            canvas.Fill(foreground, BloodFonts.Paths(run, origin));
        }

        canvas.Restore();
    }

    private bool TryDrawGlyphMasks(DrawingCanvas canvas, ImageSharpShapedRun run, double x, double baselineY,
        Matrix4x4 toDevice, Color color, GlyphFitX? fit, double offsetX)
    {
        var placed = PlaceGlyphs(run, x, baselineY, toDevice, fit, offsetX, Glyphs, GlyphBatch);
        if (placed is null)
        {
            return false;
        }

        FillMasks(canvas, placed, color);
        return true;
    }

    // Layout splits lines into words. Keep their individual origins and paint order in one canvas fill.
    private int DrawLineMasks(DrawingCanvas canvas, DrawText first, IReadOnlyList<DisplayItem> items,
        int start, int end, Matrix2D transform, float scale)
    {
        var stop = start;
        var count = 0;
        while (stop < end && items[stop] is DrawText text && text.BaselineY == first.BaselineY
            && text.Color == first.Color && Math.Abs(text.X - first.X) <= 2048
            && text.Shaped is ImageSharpShapedRun run && run.CanReuseAtSize((float)text.FontSize)
            && count + run.PaintGlyphs.Length <= 256)
        {
            count += run.PaintGlyphs.Length;
            stop++;
        }

        if (stop - start < 2)
        {
            return start;
        }

        var line = new PlacedGlyph[count];
        var written = 0;
        var device = ToCanvasMatrix(transform, scale);
        var fit = GlyphFitX.ForTranslation(transform, scale);
        var i = start;
        for (; i < stop; i++)
        {
            var word = (DrawText)items[i];
            var placed = PlaceGlyphs((ImageSharpShapedRun)word.Shaped!, word.X, word.BaselineY, device, fit, 0, Glyphs, GlyphBatch);
            if (placed is null)
            {
                break;
            }

            placed.CopyTo(line, written);
            written += placed.Length;
        }

        FillMasks(canvas, written == count ? line : line[..written], ToColor(first.Color));
        return i;
    }

    private void FillMasks(DrawingCanvas canvas, PlacedGlyph[] placed, Color color)
    {
        if (placed.Length > 0)
        {
            int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
            foreach (var glyph in placed)
            {
                left = Math.Min(left, glyph.X);
                top = Math.Min(top, glyph.Y);
                right = Math.Max(right, glyph.X + glyph.Mask.Width);
                bottom = Math.Max(bottom, glyph.Y + glyph.Mask.Height);
            }

            canvas.Save(new DrawingOptions());
            canvas.Fill(new GlyphRunBrush(color, placed, GlyphBatch), new RectanglePolygon(left, top, right - left, bottom - top));
            canvas.Restore();
        }
    }

    internal static PlacedGlyph[]? PlaceText(ImageSharpShapedRun run, double x, double baselineY,
        Matrix2D transform, Matrix2D foreground, float scale, double offsetX, GlyphRasterCache cache, GlyphMaskBatch batch,
        out Matrix4x4 toDevice)
    {
        toDevice = ToCanvasMatrix(transform, scale);
        return PlaceGlyphs(run, x, baselineY, toDevice, GlyphFitX.ForTranslation(foreground, scale), offsetX, cache, batch);
    }

    private static PlacedGlyph[]? PlaceGlyphs(ImageSharpShapedRun run, double x, double baselineY,
        Matrix4x4 toDevice, GlyphFitX? fit, double offsetX, GlyphRasterCache cache, GlyphMaskBatch batch)
    {
        if (Math.Abs(toDevice.M12) > GlyphFitX.ZeroTolerance * toDevice.M11
            || Math.Abs(toDevice.M21) > GlyphFitX.ZeroTolerance * toDevice.M11
            || !(toDevice.M11 > 0) || toDevice.M11 != toDevice.M22 || ColorGlyphs.HasLayers(run))
        {
            return null;
        }

        var glyphs = run.PaintGlyphs;
        if (glyphs.Length == 0)
        {
            return [];
        }

        var scale = toDevice.M11;
        var keys = ArrayPool<GlyphRasterKey>.Shared.Rent(glyphs.Length);
        var masks = ArrayPool<GlyphMask>.Shared.Rent(glyphs.Length);
        var origins = ArrayPool<(int X, int Y)>.Shared.Rent(glyphs.Length);
        try
        {
            for (var i = 0; i < glyphs.Length; i++)
            {
                var glyph = glyphs[i];
                var glyphX = x + glyph.X;
                if (fit is { } grid)
                {
                    glyphX += grid.Correction(glyphX);
                }

                var (pixelX, phaseX) = Snap(((glyphX + offsetX) * scale) + toDevice.M41);
                var (pixelY, phaseY) = Snap(((baselineY + glyph.Y) * scale) + toDevice.M42);
                keys[i] = new GlyphRasterKey(run.Faces[glyph.Face], glyph.GlyphId, scale, phaseX, phaseY);
                origins[i] = (pixelX, pixelY);
            }

            cache.GetMasks(keys.AsSpan(0, glyphs.Length), masks.AsSpan(0, glyphs.Length), batch);

            var count = 0;
            for (var i = 0; i < glyphs.Length; i++)
            {
                if (masks[i].Width > 0)
                {
                    count++;
                }
            }

            if (count == 0)
            {
                return [];
            }

            var placed = new PlacedGlyph[count];
            var next = 0;
            for (var i = 0; i < glyphs.Length; i++)
            {
                var mask = masks[i];
                if (mask.Width == 0)
                {
                    continue;
                }

                placed[next++] = new PlacedGlyph(origins[i].X + mask.Left, origins[i].Y + mask.Top, mask);
            }

            // Compositing partially covered pixels rounds each blend.
            // For an RTL sequence use the same order as separate text
            // boxes. Keep marks and mixed-direction runs in shaper order.
            if (placed.Length > 1 && !run.VisualLatin && run.SourceIndices is { } indices && IsReversed(indices))
            {
                Array.Reverse(placed);
            }
            return placed;
        }
        finally
        {
            ArrayPool<GlyphRasterKey>.Shared.Return(keys, clearArray: true);
            ArrayPool<GlyphMask>.Shared.Return(masks, clearArray: true);
            ArrayPool<(int X, int Y)>.Shared.Return(origins);
        }
    }

    private static bool IsReversed(ReadOnlySpan<int> indices)
    {
        for (var i = 1; i < indices.Length; i++)
        {
            if (indices[i - 1] <= indices[i])
            {
                return false;
            }
        }

        return true;
    }

    // Offscreen glyph masks use the foreground's device grid. A layer can
    // have a different raster scale and its origin can lie between pixels.
    private readonly record struct GlyphFitX(double Scale, double Origin)
    {
        // Whole turns can leave a sine residue in the computed transform.
        public const double ZeroTolerance = 1e-14;

        public static GlyphFitX? ForTranslation(Matrix2D matrix, float scale, double cssOffset = 0)
            => matrix.A == 1 && matrix.D == 1 && Math.Abs(matrix.B) < ZeroTolerance && Math.Abs(matrix.C) < ZeroTolerance
                ? new GlyphFitX(scale, (float)(matrix.E * scale) + cssOffset * scale)
                : null;

        public double Correction(double x)
        {
            var device = x * Scale + Origin;
            return (Math.Floor(device * 4 + 0.5) / 4 - device) / Scale;
        }
    }

    /// <summary>The device pixel holding <paramref name="position"/> and its offset in it, in steps of the rasterizer's grid.</summary>
    private static (int Pixel, byte Phase) Snap(double position)
    {
        var pixel = Math.Floor(position);
        var phase = (int)Math.Round((position - pixel) * GlyphRasterCache.Grid, MidpointRounding.AwayFromZero);
        if (phase == GlyphRasterCache.Grid)
        {
            pixel++;
            phase = 0;
        }

        return ((int)pixel, (byte)phase);
    }
}
