// SPDX-License-Identifier: Apache-2.0
using Starling.Paint.Vello;

namespace Starling.Paint.Backend;

/// <summary>A glyph mask placed with its top-left at a device pixel.</summary>
internal readonly record struct PlacedGlyph(int X, int Y, GlyphMask Mask);

/// <summary>Blends overlapping glyphs separately in drawing order.</summary>
internal sealed class GlyphRunBrush(Color color, PlacedGlyph[] glyphs) : Brush
{
    private static readonly float[] Contrast = CreateContrastTable();
    private readonly Rgba32 _color = color.Pixel;

    internal override void Apply(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, int y, float opacity)
    {
        var end = x + destination.Length;
        foreach (var glyph in glyphs)
        {
            var mask = glyph.Mask;
            var row = y - glyph.Y;
            if ((uint)row >= (uint)mask.Height || glyph.X >= end || glyph.X + mask.Width <= x)
            {
                continue;
            }

            var from = Math.Max(x, glyph.X);
            var to = Math.Min(end, glyph.X + mask.Width);
            var source = mask.Coverage.AsSpan((row * mask.Width) + (from - glyph.X), to - from);
            for (var i = 0; i < source.Length; i++)
            {
                var column = from - x + i;
                if (source[i] != 0 && coverage[column] != 0)
                {
                    PixelBlend.Over(ref destination[column], _color, Contrast[source[i]] * (coverage[column] / 255f) * opacity);
                }
            }
        }
    }

    private static float[] CreateContrastTable()
    {
        var table = new float[256];
        for (var i = 0; i < table.Length; i++)
        {
            var c = i / 255f;
            table[i] = c + (0.5f * c * (1f - c) * ((2f * c) - 1f));
        }

        return table;
    }
}
