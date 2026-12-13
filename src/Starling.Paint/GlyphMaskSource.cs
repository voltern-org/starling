// SPDX-License-Identifier: Apache-2.0
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;

namespace Starling.Paint;

/// <summary>Device pixel position and row-major coverage in [0, 1]. Equal memory identifies a reused mask.</summary>
public readonly record struct PositionedMask(int X, int Y, int Width, int Height, ReadOnlyMemory<float> Coverage);

/// <summary>One cache per output. Rasterizes individual glyphs without a page surface.</summary>
public sealed class GlyphMaskSource
{
    private readonly GlyphRasterCache _cache = new(GlyphRasterCache.DefaultBudgetBytes);

    public ReadOnlySpan<PositionedMask> GetMasks(DrawText text, FontFaceRegistry? webFonts, double x, double baselineY, float scale)
    {
        var size = (float)text.FontSize;
        var run = text.Shaped is ImageSharpShapedRun prepared && prepared.CanReuseAtSize(size)
            ? prepared
            : ImageSharpTextMeasurer.ShapeRun(text.Text, FontSelector.For(webFonts).Resolve(text.Font, size),
                text.Font.DisableKerning, text.Shaped?.LetterSpacing ?? 0);
        var batch = new GlyphMaskBatch(_cache);
        var placed = ImageSharpBackend.PlaceText(run, x, baselineY, scale, _cache, batch);
        batch.Rasterize();
        var result = new PositionedMask[placed.Length];
        for (var i = 0; i < placed.Length; i++)
        {
            var glyph = placed[i];
            result[i] = new(glyph.X, glyph.Y, glyph.Mask.Width, glyph.Mask.Height, glyph.Mask.Coverage);
        }

        return result;
    }
}
