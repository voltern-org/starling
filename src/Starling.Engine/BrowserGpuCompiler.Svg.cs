// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;
using Starling.Paint.Gradients;
using Starling.Paint.Svg;

namespace Starling.Engine;

internal sealed partial class BrowserGpuCompiler
{
    private sealed partial class Builder
    {
        private static bool HasSvgFilters(IReadOnlyList<SvgDrawing> drawing)
        {
            foreach (var item in drawing)
            {
                if (item is SvgDrawing.Layer layer && (layer.Filters.Count > 0 || HasSvgFilters(layer.Children)
                    || (layer.Mask is { } mask && HasSvgFilters(mask))))
                {
                    return true;
                }
            }

            return false;
        }

        private void SvgContent(Surface target, IReadOnlyList<SvgDrawing> drawing, Surface? clip)
        {
            foreach (var item in drawing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (item)
                {
                    case SvgDrawing.Paint { Brush: SvgBrush.Solid solid, Overlap: null } paint when clip == null:
                        Geometry(target, paint.Shape, paint.Transform, Straight(solid.Color), true);
                        break;
                    case SvgDrawing.Paint paint:
                        var coverage = Scratch(target.Area);
                        ClipGeometry(coverage, paint.Shape, paint.Transform);
                        if (paint.Overlap is { } overlap)
                        {
                            var second = Scratch(target.Area);
                            ClipGeometry(second, overlap, paint.Transform);
                            var sum = Scratch(target.Area);
                            Draw(sum, sum.Area, Effect.Blend, new Vector4((int)BlendMode.PlusLighter), first: coverage.Slot,
                                second: second.Slot, extra: Relative(sum.Area, sum.Area), intermediate: true);
                            Retire(coverage);
                            Retire(second);
                            coverage = sum;
                        }

                        if (clip is { } region)
                        {
                            var clipped = Masked(coverage, region, false);
                            Retire(coverage);
                            coverage = clipped;
                        }

                        if (paint.Brush is SvgBrush.Pattern { Opacity: < 1 } pattern)
                        {
                            coverage = FilterChain(coverage, [new FilterFunction(FilterFunctionKind.Opacity, pattern.Opacity)]);
                        }

                        SvgPaintServer(target, paint.Brush, coverage);
                        Retire(coverage);
                        break;
                    case SvgDrawing.Image image:
                        var surface = clip is null ? target : Scratch(target.Area);
                        if (image.Source is DecodedImage raster)
                        {
                            ImageDraw(surface, new DrawImage(image.Bounds, raster), image.Transform);
                        }
                        else if (image.Source is VectorImage vector)
                        {
                            Vector(surface, new DrawVectorImage(image.Bounds, vector, image.Bounds), image.Transform);
                        }

                        if (clip is { } imageClip)
                        {
                            Draw(target, target.Area, Effect.TileMask, Vector4.One, first: surface.Slot,
                                second: imageClip.Slot, mask: target.Area, intermediate: true);
                            Retire(surface);
                        }

                        break;
                    case SvgDrawing.Layer layer:
                        SvgLayer(target, layer, clip);
                        break;
                }
            }
        }

        private void SvgPaintServer(Surface target, SvgBrush brush, Surface coverage)
        {
            var area = target.Area;
            if (brush is SvgBrush.Solid solid)
            {
                Draw(target, area, Effect.Tint, Premultiplied(solid.Color), first: coverage.Slot, intermediate: true);
                return;
            }

            if (brush is SvgBrush.Pattern pattern)
            {
                var texture = Scratch(new Rect(0, 0, pattern.Width, pattern.Height));
                SvgContent(texture, pattern.Children, null);
                var inset = new Vector2(0.5f / pattern.Width, 0.5f / pattern.Height);
                var limits = new Vector4(inset, 1 - inset.X, 1 - inset.Y);
                Draw(target, area, Effect.TileImage, new Vector4(0, 0, 1, 1), first: texture.Slot, second: coverage.Slot,
                    source: texture.Area, end: limits, extra: Vector4.One, intermediate: true);
                Retire(texture);
                return;
            }

            // The tile shader maps one normalized tile onto the whole coverage texture.
            // SVG has already resolved the axis, so only the color table comes from CSS.
            var gradient = (SvgBrush.Gradient)brush;
            var axis = gradient.Axis;
            var origin = gradient.Origin;
            var mapping = new Vector4((float)(area.X - origin.X) * axis.X, (float)(area.Y - origin.Y) * axis.Y,
                (float)area.Width * axis.X, (float)area.Height * axis.Y);
            double length = Math.Clamp(1 / axis.Length(), 256, 4096);
            if (GradientRamp.Create(gradient.Ramp, length, length, 1) is not { } ramp)
            {
                return;
            }

            int width = ramp.Rgba.Length / 4;
            int slot = Source(new BrowserSource(width, 1, ramp.Rgba));
            var effect = gradient.Ramp.Kind == CssGradientKind.Linear ? Effect.LinearGradient : Effect.RadialGradient;
            var interval = new Vector4((float)ramp.First, (float)ramp.Span, 0, gradient.Ramp.Repeating ? -(width - 3) : width - 3);
            Draw(target, area, effect, mapping, first: slot, second: coverage.Slot,
                end: interval, extra: new Vector4(0, 0, 1, 1), intermediate: true);
        }

        private void SvgLayer(Surface target, SvgDrawing.Layer layer, Surface? parentClip)
        {
            var area = target.Area;
            var active = parentClip;
            if (layer.Clip is { } clip)
            {
                var coverage = Scratch(area);
                ClipGeometry(coverage, clip, Matrix2D.Identity);
                if (parentClip is { } outer)
                {
                    active = Masked(coverage, outer, false);
                    Retire(coverage);
                }
                else
                {
                    active = coverage;
                }
            }

            // Compositing and Blending 1 §3.3: a clip alone preserves the group's backdrop.
            if (layer.Opacity == 1 && layer.Blend == BlendMode.Normal && layer.Filters.Count == 0 && layer.Mask is null)
            {
                SvgContent(target, layer.Children, active);
                if (layer.Clip != null && active is { } ownedClip)
                {
                    Retire(ownedClip);
                }

                return;
            }

            var content = Scratch(area);
            SvgContent(content, layer.Children, null);
            if (layer.Filters.Count > 0)
            {
                content = SvgFilters(content, layer.Filters);
            }

            if (active is { } region)
            {
                var clipped = Masked(content, region, false);
                Retire(content);
                content = clipped;
                if (layer.Clip != null)
                {
                    Retire(region);
                }
            }

            if (layer.Mask is { } mask)
            {
                var coverage = Scratch(area);
                SvgContent(coverage, mask, null);
                var masked = Scratch(area);
                Draw(masked, area, Effect.TileMask, Vector4.One, first: content.Slot, second: coverage.Slot, mask: area, intermediate: true);
                Retire(coverage);
                Retire(content);
                content = masked;
            }

            if (layer.Blend == BlendMode.Normal)
            {
                Draw(target, area, Effect.Layer, new Vector4(layer.Opacity), first: content.Slot, intermediate: true);
            }
            else
            {
                if (layer.Opacity < 1)
                {
                    content = FilterChain(content, [new FilterFunction(FilterFunctionKind.Opacity, layer.Opacity)]);
                }

                var state = (_clip, _clipRadius);
                (_clip, _clipRadius) = (area, 0);
                Rebuild(target, content, area, CornerRadii.None, layer.Blend);
                (_clip, _clipRadius) = state;
            }

            Retire(content);
        }

        private Surface SvgFilters(Surface source, IReadOnlyList<SvgFilter> filters)
        {
            var area = source.Area;
            var outputs = new List<Surface> { source };
            var named = new Dictionary<string, Surface>(StringComparer.Ordinal);
            var previous = source;

            Surface Input(string? name)
            {
                if (name == "SourceGraphic")
                {
                    return source;
                }

                if (!string.IsNullOrEmpty(name) && named.TryGetValue(name, out var result))
                {
                    return result;
                }

                if (name != "SourceAlpha")
                {
                    return previous;
                }

                var alpha = Scratch(area);
                Draw(alpha, area, Effect.Tint, Premultiplied(CssColor.Black), first: source.Slot, intermediate: true);
                outputs.Add(alpha);
                named.Add(name, alpha);
                return alpha;
            }

            foreach (var filter in filters)
            {
                var output = Scratch(area);
                switch (filter)
                {
                    case SvgFilter.Blur blur:
                        double sigma = Math.Min(blur.Sigma, Math.Max(area.Width, area.Height));
                        var padded = Scratch(Inflate(area, Math.Ceiling(3 * sigma) + 1));
                        Draw(padded, area, Effect.Layer, Vector4.One, first: Input(blur.Input).Slot, intermediate: true);
                        var blurred = Blur(padded, sigma);
                        Draw(output, area, Effect.Layer, Vector4.One, first: blurred.Slot, source: blurred.Area, intermediate: true);
                        Retire(blurred);
                        break;
                    case SvgFilter.Offset offset:
                        Draw(output, Move(area, offset.X, offset.Y), Effect.Layer, Vector4.One, first: Input(offset.Input).Slot, intermediate: true);
                        break;
                    case SvgFilter.Flood flood:
                        Draw(output, flood.Bounds, Effect.Source, Straight(flood.Color), intermediate: true);
                        break;
                    case SvgFilter.Blend blend:
                        var foreground = Input(blend.Input);
                        var backdrop = Input(blend.Backdrop);
                        if (blend.Mode == BlendMode.Normal)
                        {
                            Draw(output, area, Effect.Layer, Vector4.One, first: backdrop.Slot, intermediate: true);
                            Draw(output, area, Effect.Layer, Vector4.One, first: foreground.Slot, intermediate: true);
                        }
                        else
                        {
                            Draw(output, area, Effect.Blend, new Vector4((int)blend.Mode), first: foreground.Slot, second: backdrop.Slot,
                                extra: Relative(area, area), intermediate: true);
                        }

                        break;
                }

                if (filter.Result is { Length: > 0 } name and not ("SourceAlpha" or "SourceGraphic"))
                {
                    named[name] = output;
                }

                outputs.Add(output);
                previous = output;
            }

            // Named inputs can branch; the final primitive alone survives this graph.
            foreach (var output in outputs)
            {
                if (output != previous)
                {
                    Retire(output);
                }
            }

            return previous;
        }
    }
}
