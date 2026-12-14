// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;
using Starling.Paint.Gradients;

namespace Starling.Engine;

internal sealed partial class BrowserGpuCompiler
{
    private sealed partial class Builder
    {
        private void Tiles(RenderPass pass, Surface target, double x, double y)
        {
            switch (pass.Item)
            {
                case DrawBackgroundLayer layer:
                    Tile(target, layer.PaintingArea, layer.Radii, layer.Image, layer.Tiling, x, y);
                    break;
                case DrawBorderImage border:
                    var image = new Rect(0, 0, border.ImageWidth, border.ImageHeight);
                    foreach (var region in border.Regions)
                    {
                        Tile(target, region.Area, CornerRadii.None, border.Image, region.Tiling, x, y, image, region.Slice);
                    }

                    break;
                case PushMask mask:
                    var child = _layers[pass.Reads[1].SourceId];
                    var box = mask.Bounds;
                    if (box.Width <= 0 || box.Height <= 0)
                    {
                        Retire(child);
                        break;
                    }

                    // The mask fills the whole local layer, including its last partial device pixel.
                    var coverage = Scratch(new Rect(0, 0, box.Width, box.Height));
                    double sx = coverage.Area.Width / box.Width, sy = coverage.Area.Height / box.Height;
                    var clip = (_clip, _clipRadius);
                    (_clip, _clipRadius) = (coverage.Area, 0);
                    switch (mask.Source)
                    {
                        case MaskSource.Tiled tiled:
                            var tiling = new BackgroundTiling(Local(tiled.Tiling.X, box.X, sx), Local(tiled.Tiling.Y, box.Y, sy));
                            var cssBox = new Rect(0, 0, tiled.Tiling.X.Size, tiled.Tiling.Y.Size);
                            Tile(coverage, coverage.Area, mask.Radii, tiled.Image, tiling, 0, 0, cssBox);
                            break;
                        case MaskSource.Glyphs text:
                            foreach (var run in text.Runs)
                            {
                                if (!string.IsNullOrEmpty(run.Text))
                                {
                                    var item = new DrawText
                                    {
                                        Text = run.Text,
                                        Shaped = run.Shaped,
                                        X = run.X,
                                        BaselineY = run.BaselineY,
                                        FontSize = run.FontSize,
                                        Font = run.Font,
                                        Color = new CssColor(255, 255, 255),
                                    };
                                    var toLayer = Matrix2D.Scale(sx, sy).Multiply(Matrix2D.Translate(-box.X, -box.Y));
                                    var ink = glyphs.GetGlyphs(item, fonts, toLayer, Matrix2D.Translate(x, y), _scale, 0);
                                    DrawGlyphs(coverage, ink, Vector4.One, true);
                                }
                            }

                            if (!mask.Radii.IsZero)
                            {
                                var corners = Scratch(coverage.Area);
                                Rounded(corners, coverage.Area, mask.Radii, Vector4.One, true);
                                var clipped = Masked(coverage, corners, false);
                                Retire(corners);
                                Retire(coverage);
                                coverage = clipped;
                            }

                            break;
                    }

                    (_clip, _clipRadius) = clip;
                    var bounds = Move(box, x, y);
                    var pixels = Pixels(bounds);
                    var source = Move(coverage.Area, pixels.X, pixels.Y);
                    var ratio = new Vector4((float)(coverage.Area.Width / child.Area.Width),
                        (float)(coverage.Area.Height / child.Area.Height), 0, mask.Mode == MaskModeKind.Luminance ? 1 : 0);
                    Draw(target, bounds, Effect.TileMask, ratio, first: child.Slot, second: coverage.Slot, source: source);
                    Retire(coverage);
                    Retire(child);
                    break;
            }

            static BackgroundTileAxis Local(BackgroundTileAxis axis, double origin, double scale)
                => new((axis.Origin - origin) * scale, axis.Size * scale, axis.Step * scale, axis.Repeats);
        }

        private void Tile(Surface target, Rect area, CornerRadii radii, BackgroundTileImage image, BackgroundTiling tiling,
            double x, double y, Rect? imageBox = null, Rect? window = null)
        {
            var bounds = Move(area, x, y);
            var visible = Intersect(Intersect(bounds, target.Area), _clip);
            var box = imageBox ?? new Rect(0, 0, tiling.X.Size, tiling.Y.Size);
            var slice = window ?? box;
            if (visible.Width <= 0 || visible.Height <= 0 || slice.Width <= 0 || slice.Height <= 0 || box.Width <= 0 || box.Height <= 0)
            {
                return;
            }

            int slot;
            Effect effect;
            Vector4 mapping, limits;
            Surface? vectorTile = null;
            double columns = Math.Max(1, Math.Round(tiling.X.Size * _scale));
            double rows = Math.Max(1, Math.Round(tiling.Y.Size * _scale));
            bool sampleCenters = true;
            if (image is BackgroundTileImage.Gradient gradient)
            {
                // BackgroundLayerBrush samples cached gradients at tile pixel centers, but evaluates
                // border slices and oversized gradients continuously in the original gradient box.
                sampleCenters = window == null && columns * rows <= 1L << 22;
                double scale = sampleCenters ? Math.Max(columns / box.Width, rows / box.Height) : _scale;
                var ramp = GradientRamp.Create(gradient.Value, box.Width, box.Height, scale);
                if (ramp == null)
                {
                    return;
                }

                int width = ramp.Rgba.Length / 4;
                slot = Source(new BrowserSource(width, 1, ramp.Rgba));
                effect = gradient.Value.Kind switch
                {
                    CssGradientKind.Linear => Effect.LinearGradient,
                    CssGradientKind.Radial => Effect.RadialGradient,
                    CssGradientKind.Conic => Effect.ConicGradient,
                    _ => throw new NotSupportedException(gradient.Value.Kind.ToString()),
                };

                // Linear and radial use normalized distances. Conic filtering needs a radius in pixels.
                var (ax, ay) = gradient.Value.Kind == CssGradientKind.Conic ? (Math.Max(1, scale), Math.Max(1, scale)) : ramp.Axis;
                mapping = new Vector4((float)((slice.X - ramp.Origin.X) * ax), (float)((slice.Y - ramp.Origin.Y) * ay),
                    (float)(slice.Width * ax), (float)(slice.Height * ay));
                int steps = width - 3;
                limits = new Vector4((float)ramp.First, (float)ramp.Span, (float)(ramp.FromTurns % 1),
                    gradient.Value.Repeating ? -steps : steps);
            }
            else
            {
                effect = Effect.TileImage;
                double width, height;
                if (image is BackgroundTileImage.Raster raster)
                {
                    width = raster.Source.Width;
                    height = raster.Source.Height;
                    slot = Image(raster.Source);
                }
                else
                {
                    var vector = (BackgroundTileImage.Vector)image;
                    width = Math.Ceiling(box.Width * columns / slice.Width);
                    height = Math.Ceiling(box.Height * rows / slice.Height);
                    var texture = Scratch(new Rect(0, 0, width / _scale, height / _scale));
                    var clip = (_clip, _clipRadius);
                    (_clip, _clipRadius) = (texture.Area, 0);
                    Vector(texture, new DrawVectorImage(texture.Area, vector.Source, texture.Area), Matrix2D.Identity);
                    (_clip, _clipRadius) = clip;
                    vectorTile = texture;
                    slot = texture.Slot;
                }

                // Clamp at the first and last texel centers so filtering cannot bleed into adjacent slices.
                double left = Math.Clamp(Math.Round(slice.X * width / box.Width), 0, width);
                double top = Math.Clamp(Math.Round(slice.Y * height / box.Height), 0, height);
                double right = Math.Clamp(Math.Round(slice.Right * width / box.Width), left, width);
                double bottom = Math.Clamp(Math.Round(slice.Bottom * height / box.Height), top, height);
                if (right <= left || bottom <= top)
                {
                    if (vectorTile is { } empty)
                    {
                        Retire(empty);
                    }

                    return;
                }

                mapping = new Vector4((float)(left / width), (float)(top / height),
                    (float)((right - left) / width), (float)((bottom - top) / height));
                if (columns * rows > 1L << 24)
                {
                    columns = right - left;
                    rows = bottom - top;
                }

                // Negative dimensions select the normalized bicubic resize kernel rather than a clamped blit.
                limits = columns == right - left && rows == bottom - top
                    ? new Vector4((float)((left + 0.5) / width), (float)((top + 0.5) / height),
                        (float)((right - 0.5) / width), (float)((bottom - 0.5) / height))
                    : new Vector4(0, 0, -(float)width, -(float)height);
            }

            Surface? corners = null;
            if (!radii.IsZero)
            {
                var shape = Scratch(visible);
                Rounded(shape, bounds, radii, Vector4.One, true);
                corners = shape;
            }

            // Work in tile pixels so gaps and negative repeats retain the original CSS period.
            double dx = tiling.X.Size / columns, dy = tiling.Y.Size / rows;
            var origin = new Rect(tiling.X.Origin + x, tiling.Y.Origin + y, dx, dy);
            var geometry = new Vector4(tiling.X.Repeats ? (float)(tiling.X.Step / dx) : 0,
                tiling.Y.Repeats ? (float)(tiling.Y.Step / dy) : 0, (float)(sampleCenters ? -columns : columns), (float)rows);
            Draw(target, bounds, effect, mapping, first: slot, second: corners?.Slot, source: origin,
                extra: geometry, end: limits, shape: corners?.Area);
            if (corners is { } rounded)
            {
                Retire(rounded);
            }

            if (vectorTile is { } rendered)
            {
                Retire(rendered);
            }
        }
    }
}
