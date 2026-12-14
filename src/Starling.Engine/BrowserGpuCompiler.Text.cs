// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;

namespace Starling.Engine;

internal sealed partial class BrowserGpuCompiler
{
    private sealed partial class Builder
    {
        private void Text(Surface target, DrawText text, Matrix2D transform)
        {
            if (!string.IsNullOrEmpty(text.Text))
            {
                var run = glyphs.GetGlyphs(text, fonts, transform, transform, _scale, 0);
                DrawGlyphs(target, run, Straight(text.Color), false);
            }
        }

        private void DrawGlyphs(Surface target, GlyphMaskSource.Glyphs run, Vector4 color, bool intermediate)
        {
            double unit = 1d / _scale;
            if (run is GlyphMaskSource.Masks masks)
            {
                foreach (var glyph in masks.Items)
                {
                    var bounds = new Rect(glyph.X * unit, glyph.Y * unit, glyph.Width * unit, glyph.Height * unit);
                    Draw(target, bounds, Effect.Source, color, first: Glyph(glyph), intermediate: intermediate);
                }

                return;
            }

            foreach (var glyph in ((GlyphMaskSource.Images)run).Items)
            {
                var bounds = new Rect(glyph.X * unit, glyph.Y * unit, glyph.Width * unit, glyph.Height * unit);
                var visible = Intersect(bounds, target.Area);
                if (visible.Width <= 0 || visible.Height <= 0)
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                CheckSource(glyph.Width, glyph.Height);
                var source = new BrowserSource(glyph.Width, glyph.Height, glyph.Rasterize());
                Draw(target, bounds, Effect.Source, Vector4.One, first: Source(source), intermediate: intermediate);
            }
        }
    }
}
