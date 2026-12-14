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
        private void Composite(RenderPass pass, Surface target, double x, double y)
        {
            if (pass.Item is DrawBackdropFilter backdrop)
            {
                Backdrop(pass, backdrop, target, Move(backdrop.Bounds, x, y));
                return;
            }

            var group = _layers[pass.Reads[1].SourceId];
            var bounds = Move(group.Area, x, y);
            if (pass.Item is PushBlendGroup { Mode: not BlendMode.Normal } blend)
            {
                Rebuild(target, group with { Area = bounds }, bounds, CornerRadii.None, blend.Mode);
            }
            else if (pass.Item is PushFilter filter)
            {
                bool translated = pass.Transform is { A: 1, B: 0, C: 0, D: 1 };
                var dest = translated ? pass.Bounds : bounds;
                // Match DrawImageWithinTarget: skip the canvas resize if it would lose
                // device detail or need a buffer larger than the target.
                double targetArea = target.Area.Width * target.Area.Height;
                bool resize = translated && dest != Pixels(dest) &&
                    Math.Max(dest.Width, dest.Height) * (_scale - 1) <= 0.5 &&
                    dest.Width * dest.Height <= targetArea * Math.Min(1, _scale * _scale);
                if (!resize && filter.Filters is [{ Kind: FilterFunctionKind.Opacity } fade])
                {
                    Draw(target, dest, Effect.Layer, new Vector4((float)Math.Clamp(fade.Amount, 0, 1)), first: group.Slot);
                }
                else
                {
                    group = FilterChain(group, filter.Filters);
                    if (resize)
                    {
                        // Like DrawImage, the canvas repeats the resized raster at fractional edges.
                        var size = frame.Targets[group.Slot - 1];
                        Draw(target, dest, Effect.SampleImage, new Vector4(size.Width, size.Height, size.Width, size.Height),
                            first: group.Slot, extra: new Vector4(0, 0, size.Width, size.Height));
                    }
                    else
                    {
                        Draw(target, dest, Effect.Layer, Vector4.One, first: group.Slot);
                    }
                }
            }
            else
            {
                Draw(target, bounds, Effect.Layer, Vector4.One, first: group.Slot);
            }

            Retire(group);
        }

        private void Backdrop(RenderPass pass, DrawBackdropFilter backdrop, Surface target, Rect region)
        {
            var patch = Intersect(region, target.Area);
            if (backdrop.Filters.Count == 0 || patch.Width <= 0 || patch.Height <= 0)
            {
                return;
            }

            // Only the root extends its edge pixels. Higher layers are transparent outside their bounds.
            var input = Scratch(patch);
            var maps = new Matrix2D[pass.Reads.Length];
            maps[0] = Matrix2D.Identity;
            for (int i = 1; i < maps.Length; i++)
            {
                maps[i] = _toParent[pass.Reads[i - 1].SourceId].Multiply(maps[i - 1]);
            }

            for (int i = pass.Reads.Length - 1; i >= 0; i--)
            {
                var layer = i == 0 ? target : _layers[pass.Reads[i].SourceId];
                var map = maps[i];
                bool clamp = i == maps.Length - 1;
                if (map is { A: 1, B: 0, C: 0, D: 1 })
                {
                    var area = Move(layer.Area, -map.E, -map.F);
                    Draw(input, clamp ? input.Area : area, Effect.Layer, Vector4.One, first: layer.Slot, source: area, intermediate: true);
                }
                else
                {
                    var inverse = new Starling.Paint.Backend.PlaneInverse(map.A, map.C, map.E, map.B, map.D, map.F, 0, 0, 1, 1);
                    SampleMapped(input, layer, input.Area, inverse, true, clamp);
                }
            }

            var filtered = FilterChain(input, backdrop.Filters);
            if (pass.Reads.Length == 1)
            {
                Rebuild(target, filtered, region, backdrop.Radii, BlendMode.Normal);
            }
            else
            {
                // A backdrop read through an enclosing group paints into that group, not its root.
                var mask = Scratch(filtered.Area);
                Rounded(mask, region, backdrop.Radii, Vector4.One, true);
                Draw(target, filtered.Area, Effect.Mask, Vector4.One, first: filtered.Slot, second: mask.Slot, mask: mask.Area);
                Retire(mask);
            }

            Retire(filtered);
        }

        private void Rebuild(Surface target, Surface input, Rect shape, CornerRadii radii, BlendMode mode)
        {
            var visible = Intersect(shape, _clip);
            if (visible.Width <= 0 || visible.Height <= 0)
            {
                return;
            }

            // Source-over cannot lower destination alpha. Rebuild the entire cleared target,
            // including the pixels outside the clip, from an immutable snapshot.
            var snapshot = Scratch(target.Area);
            Draw(snapshot, snapshot.Area, Effect.Layer, Vector4.One, first: target.Slot, source: target.Area, intermediate: true);
            frame.Passes.Add(new(target.Slot, Vector4.Zero));
            var top = new Vector4((float)radii.TopLeftX, (float)radii.TopLeftY, (float)radii.TopRightX, (float)radii.TopRightY);
            var bottom = new Vector4((float)radii.BottomLeftX, (float)radii.BottomLeftY, (float)radii.BottomRightX, (float)radii.BottomRightY);
            Draw(target, target.Area, mode == BlendMode.Normal ? Effect.Replace : Effect.Blend,
                mode == BlendMode.Normal ? top * _scale : new Vector4((int)mode), _clipRadius, input.Slot, snapshot.Slot,
                source: input.Area, end: bottom * _scale, shape: shape, extra: Relative(_clip, target.Area) * _scale, intermediate: true);
            Retire(snapshot);
        }

        private Surface FilterChain(Surface input, IReadOnlyList<FilterFunction> filters)
        {
            for (int i = 0; i < filters.Count; i++)
            {
                var filter = filters[i];
                if (filter.Kind == FilterFunctionKind.Blur)
                {
                    if (filter.Amount > 0)
                    {
                        input = FilterBlur(input, filter.Amount);
                    }

                    continue;
                }

                var output = Scratch(input.Area);
                if (filter.Kind == FilterFunctionKind.DropShadow)
                {
                    var sigma = Math.Max(0, filter.Amount) / 2;
                    var shadow = Scratch(Inflate(input.Area, (Math.Ceiling(3 * sigma * _scale) + 1) / _scale));
                    Draw(shadow, input.Area, Effect.Tint, Premultiplied(filter.Color ?? CssColor.Black),
                        first: input.Slot, intermediate: true);
                    if (sigma > 0)
                    {
                        shadow = FilterBlur(shadow, sigma);
                    }

                    var shifted = Move(shadow.Area, Math.Round(filter.OffsetX * _scale) / _scale, Math.Round(filter.OffsetY * _scale) / _scale);
                    Draw(output, shifted, Effect.Layer, Vector4.One, first: shadow.Slot, intermediate: true);
                    Retire(shadow);
                    Draw(output, output.Area, Effect.Layer, Vector4.One, first: input.Slot, intermediate: true);
                }
                else if (filter.Kind == FilterFunctionKind.Opacity)
                {
                    Draw(output, output.Area, Effect.Layer, new Vector4((float)Math.Clamp(filter.Amount, 0, 1)),
                        first: input.Slot, intermediate: true);
                }
                else
                {
                    var (red, green, blue) = Rows(filter);
                    Draw(output, output.Area, Effect.ColorMatrix, red, first: input.Slot, end: green, extra: blue, intermediate: true);
                }

                Retire(input);
                input = output;
            }

            return input;
        }

        private Surface FilterBlur(Surface input, double sigma)
        {
            double deviation = sigma * _scale;
            if (deviation >= 8 || !double.IsFinite(deviation))
            {
                return Blur(input, sigma);
            }

            // Like LayerBlur, stay at device resolution below eight pixels. Gaussian
            // variances add, so each pass can fit the shader's four-pixel kernel.
            int passes = Math.Max(1, (int)Math.Ceiling(deviation * deviation / 16));
            deviation /= Math.Sqrt(passes);

            // A linear sample at the weighted midpoint evaluates two adjacent Gaussian taps.
            // Six pairs on each side keep the full 3σ support without reducing the layer.
            double radius = Math.Ceiling(3 * deviation);
            double Weight(int distance) => distance > radius ? 0 : Math.Exp(-0.5 * Math.Pow(distance / deviation, 2));

            Vector2 Pair(int distance)
            {
                double next = Weight(distance + 1);
                double sum = Weight(distance) + next;
                return new Vector2(sum > 0 ? (float)(distance + next / sum) : 0, (float)sum);
            }

            Vector4 Pack(int distance)
            {
                var second = Pair(distance + 2);
                return new Vector4(Pair(distance), second.X, second.Y);
            }

            var near = Pack(1);
            var middle = Pack(5);
            var far = Pack(9);
            for (int i = 0; i < passes; i++)
            {
                var horizontal = Scratch(input.Area);
                Draw(horizontal, input.Area, Effect.GaussianX, near, first: input.Slot, end: middle, extra: far, intermediate: true);
                Retire(input);
                input = Scratch(horizontal.Area);
                Draw(input, horizontal.Area, Effect.GaussianY, near, first: horizontal.Slot, end: middle, extra: far, intermediate: true);
                Retire(horizontal);
            }

            return input;
        }

        // Filter Effects 1 §10. Each row multiplies premultiplied RGBA, so offsets scale with alpha.
        private static (Vector4 Red, Vector4 Green, Vector4 Blue) Rows(FilterFunction filter)
        {
            float amount = (float)Math.Max(0, filter.Amount);
            float unit = Math.Min(1, amount);
            var r = Vector4.UnitX;
            var g = Vector4.UnitY;
            var b = Vector4.UnitZ;
            var luma = new Vector4(0.213f, 0.715f, 0.072f, 0);
            switch (filter.Kind)
            {
                case FilterFunctionKind.Brightness:
                    return (r * amount, g * amount, b * amount);
                case FilterFunctionKind.Contrast:
                case FilterFunctionKind.Invert:
                    float slope = filter.Kind == FilterFunctionKind.Invert ? 1 - 2 * unit : amount;
                    var bias = Vector4.UnitW * ((1 - slope) / 2);
                    return (r * slope + bias, g * slope + bias, b * slope + bias);
                case FilterFunctionKind.Grayscale:
                    var gray = new Vector4(0.2126f, 0.7152f, 0.0722f, 0);
                    return (Vector4.Lerp(r, gray, unit), Vector4.Lerp(g, gray, unit), Vector4.Lerp(b, gray, unit));
                case FilterFunctionKind.Saturate:
                    return (Vector4.Lerp(luma, r, amount), Vector4.Lerp(luma, g, amount), Vector4.Lerp(luma, b, amount));
                case FilterFunctionKind.Sepia:
                    return (Vector4.Lerp(r, new Vector4(0.393f, 0.769f, 0.189f, 0), unit),
                        Vector4.Lerp(g, new Vector4(0.349f, 0.686f, 0.168f, 0), unit),
                        Vector4.Lerp(b, new Vector4(0.272f, 0.534f, 0.131f, 0), unit));
                case FilterFunctionKind.HueRotate:
                    var (sin, cos) = MathF.SinCos((float)(filter.Amount % 360 * Math.PI / 180));
                    return (Vector4.Lerp(luma, r, cos) + sin * (b - luma),
                        Vector4.Lerp(luma, g, cos) + sin * new Vector4(0.143f, 0.140f, -0.283f, 0),
                        Vector4.Lerp(luma, b, cos) + sin * (luma - r));
                default:
                    throw new NotSupportedException(filter.Kind.ToString());
            }
        }
    }
}
