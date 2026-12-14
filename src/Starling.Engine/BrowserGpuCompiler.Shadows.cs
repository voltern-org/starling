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
        private Rect ShadowHalo(Surface target, Rect bounds, double sigma)
        {
            double padding = (Math.Ceiling(3 * sigma * _scale) + 1) / _scale;
            return Intersect(Inflate(bounds, padding), Inflate(target.Area, padding));
        }

        private void Shadow(Surface target, DisplayItem item, double x, double y)
        {
            if (item is DrawTextShadow text)
            {
                TextShadow(target, text, x, y);
                return;
            }

            var shadow = (DrawBoxShadow)item;
            var box = Move(shadow.Bounds, x, y);
            if (shadow.Color.A == 0 || box.Width <= 0 || box.Height <= 0)
            {
                return;
            }

            // The CPU blit aligns the raster origin, not its far edge. For inset shadows
            // the raster starts at the padding box; for outer shadows it follows the cast.
            Rect Align(Rect bounds) => new(Math.Floor(bounds.X * _scale) / _scale,
                Math.Floor(bounds.Y * _scale) / _scale, bounds.Width, bounds.Height);

            if (shadow.Inset)
            {
                box = Align(box);
            }

            double spread = shadow.Inset ? -shadow.Spread : shadow.Spread;
            var silhouette = Inflate(Move(box, shadow.OffsetX, shadow.OffsetY), spread);
            if (!shadow.Inset)
            {
                silhouette = Align(silhouette);
            }

            if (silhouette.Width <= 0 || silhouette.Height <= 0)
            {
                if (shadow.Inset)
                {
                    Rounded(target, box, shadow.Radii, Straight(shadow.Color), false);
                }

                return;
            }

            double sigma = shadow.Blur / 2;
            var halo = ShadowHalo(target, shadow.Inset ? box : silhouette, sigma);
            if (halo.Width <= 0 || halo.Height <= 0)
            {
                return;
            }

            var coverage = Scratch(halo);
            var color = Straight(shadow.Color);
            var radii = ShadowRadii(shadow.Radii, spread);
            double radius = shadow.Radii.TopLeftX;
            bool simple = !shadow.Inset && shadow.Radii == CornerRadii.Uniform(radius, radius, radius, radius);
            if (simple)
            {
                Draw(coverage, silhouette, Effect.Source, Vector4.One, (float)radii.TopLeftX, intermediate: true);
            }
            else
            {
                Rounded(coverage, silhouette, radii, shadow.Inset ? Vector4.One : color, true);
            }

            var blurred = sigma == 0 ? coverage : FilterBlur(coverage, sigma);
            if (simple)
            {
                Draw(target, blurred.Area, Effect.Shadow, Premultiplied(shadow.Color), (float)radius,
                    blurred.Slot, shape: box);
            }
            else
            {
                // Inset: box × (1 − blurred hole). Outer: blurred silhouette × (1 − box).
                var edge = Scratch(blurred.Area);
                Rounded(edge, box, shadow.Radii, shadow.Inset ? color : Vector4.One, true);
                var source = shadow.Inset ? edge : blurred;
                var mask = shadow.Inset ? blurred : edge;
                Draw(target, edge.Area, Effect.InverseMask, Vector4.One, first: source.Slot, second: mask.Slot,
                    source: source.Area, mask: mask.Area);
                Retire(edge);
            }

            Retire(blurred);
        }

        private static CornerRadii ShadowRadii(CornerRadii radii, double spread)
        {
            double Adjust(double radius) => radius <= 0 ? 0 : Math.Max(0, radius + spread);

            return new CornerRadii(
                Adjust(radii.TopLeftX), Adjust(radii.TopLeftY),
                Adjust(radii.TopRightX), Adjust(radii.TopRightY),
                Adjust(radii.BottomRightX), Adjust(radii.BottomRightY),
                Adjust(radii.BottomLeftX), Adjust(radii.BottomLeftY));
        }

        private void TextShadow(Surface target, DrawTextShadow shadow, double x, double y)
        {
            if (shadow.Color.A == 0 || shadow.Text.Length == 0)
            {
                return;
            }

            var text = new DrawText
            {
                Text = shadow.Text,
                X = shadow.X,
                BaselineY = shadow.BaselineY + shadow.OffsetY,
                FontSize = shadow.FontSize,
                Color = shadow.Color,
                Font = shadow.Font,
                Shaped = shadow.Shaped,
            };
            var transform = Matrix2D.Translate(x, y);
            var run = glyphs.GetGlyphs(text, fonts, transform, transform, _scale, shadow.OffsetX);
            if (shadow.Blur <= 0)
            {
                DrawGlyphs(target, run, Straight(shadow.Color), false);
                return;
            }

            double scale = _scale;
            double left = double.PositiveInfinity, top = double.PositiveInfinity;
            double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
            void Include(int gx, int gy, int width, int height)
            {
                left = Math.Min(left, gx);
                top = Math.Min(top, gy);
                right = Math.Max(right, (double)gx + width);
                bottom = Math.Max(bottom, (double)gy + height);
            }

            if (run is GlyphMaskSource.Masks masks)
            {
                foreach (var glyph in masks.Items)
                {
                    Include(glyph.X, glyph.Y, glyph.Width, glyph.Height);
                }
            }
            else if (run is GlyphMaskSource.Images images)
            {
                foreach (var glyph in images.Items)
                {
                    Include(glyph.X, glyph.Y, glyph.Width, glyph.Height);
                }
            }

            if (right <= left || bottom <= top)
            {
                return;
            }

            // CPU text shadows use the blur length directly as sigma, unlike box shadows.
            double sigma = shadow.Blur;
            var ink = new Rect(left / scale, top / scale, (right - left) / scale, (bottom - top) / scale);
            var halo = ShadowHalo(target, ink, sigma);
            if (halo.Width <= 0 || halo.Height <= 0)
            {
                return;
            }

            var coverage = Scratch(halo);
            DrawGlyphs(coverage, run, Vector4.One, true);
            var blurred = FilterBlur(coverage, sigma);
            var tint = run is GlyphMaskSource.Masks;
            Draw(target, blurred.Area, tint ? Effect.Tint : Effect.Layer,
                tint ? Premultiplied(shadow.Color) : Vector4.One, first: blurred.Slot);
            Retire(blurred);
        }
    }
}
