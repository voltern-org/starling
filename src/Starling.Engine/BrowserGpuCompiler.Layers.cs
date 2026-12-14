// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;

namespace Starling.Engine;

internal sealed partial class BrowserGpuCompiler
{
    private sealed partial class Builder
    {
        private int _passes;
        private readonly Dictionary<long, Matrix2D> _toParent = [];

        public Surface Compile(RenderPlan plan, bool transparent)
        {
            if (plan.Passes.Count > MaxCommands - _passes)
            {
                throw new NotSupportedException("GPU plan pass budget exceeded.");
            }

            _passes += plan.Passes.Count;
            _scale = plan.Scale;
            fonts = plan.WebFonts;
            var viewport = new Rect(0, 0, plan.Extent.Width / (double)_scale, plan.Extent.Height / (double)_scale);
            var root = frame.Passes.Count == 0 ? new Surface(0, viewport) : Scratch(viewport);
            if (root.Slot == 0 || !transparent)
            {
                frame.Passes.Add(new(root.Slot, transparent ? Vector4.Zero : Vector4.One));
            }

            var lastPiece = new Dictionary<long, RenderPass>();
            var filters = new Dictionary<long, Rect>();
            var offsets = new Dictionary<long, Matrix2D>
            {
                [plan.Passes[0].Writes.SourceId] = Matrix2D.Translate(-plan.Viewport.X, -plan.Viewport.Y),
            };
            foreach (var pass in plan.Passes)
            {
                if (pass.Item is PushPlane)
                {
                    lastPiece[pass.Reads[1].SourceId] = pass;
                }
                else if (pass.Item is PushFilter)
                {
                    filters[pass.Reads[1].SourceId] = default;
                }
                else if (pass.Item is PushMask mask)
                {
                    var area = Pixels(mask.Bounds);
                    offsets[pass.Reads[1].SourceId] = Matrix2D.Translate(area.X - mask.Bounds.X, area.Y - mask.Bounds.Y);
                }
            }

            foreach (var pass in plan.Passes)
            {
                if (pass.Item != null)
                {
                    continue;
                }

                if (filters.ContainsKey(pass.Writes.SourceId))
                {
                    filters[pass.Writes.SourceId] = pass.Bounds;
                }
                else if (!lastPiece.ContainsKey(pass.Writes.SourceId))
                {
                    continue;
                }

                offsets[pass.Writes.SourceId] = Matrix2D.Translate(-pass.Bounds.X, -pass.Bounds.Y);
            }

            foreach (var original in plan.Passes)
            {
                if (original.Item is PushMask or PushFilter or PushBlendGroup)
                {
                    var parent = offsets.GetValueOrDefault(original.Writes.SourceId, Matrix2D.Identity);
                    var offset = offsets.GetValueOrDefault(original.Reads[1].SourceId, Matrix2D.Identity);
                    var map = parent.Multiply(original.Transform).Multiply(Matrix2D.Translate(-offset.E, -offset.F));
                    if (filters.TryGetValue(original.Reads[1].SourceId, out var bounds))
                    {
                        var raster = Pixels(new Rect(0, 0, bounds.Width, bounds.Height));
                        map = map.Multiply(Matrix2D.Scale(bounds.Width / raster.Width, bounds.Height / raster.Height));
                    }

                    _toParent[original.Reads[1].SourceId] = map;
                }
            }

            foreach (var original in plan.Passes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pass = original;
                if (pass.Item == null)
                {
                    _layers[pass.Writes.SourceId] = ReferenceEquals(pass, plan.Passes[0])
                        ? root
                        : lastPiece.ContainsKey(pass.Writes.SourceId)
                            ? PlaneScratch(pass)
                            : filters.ContainsKey(pass.Writes.SourceId)
                                ? Scratch(new Rect(0, 0, pass.Bounds.Width, pass.Bounds.Height))
                                : Scratch(pass.Bounds);
                    continue;
                }

                var target = _layers[pass.Writes.SourceId];
                _clip = target.Area;
                _clipRadius = 0;
                var complex = pass.Clip;
                if (offsets.TryGetValue(pass.Writes.SourceId, out var shift) && !shift.IsIdentity)
                {
                    pass = pass with { Transform = shift.Multiply(pass.Transform), Bounds = Move(pass.Bounds, shift.E, shift.F) };
                    complex = null;
                    for (var node = pass.Clip; node != null; node = node.Parent)
                    {
                        complex = new RenderClip(node.Shape, shift.Multiply(node.Transform), complex);
                    }
                }

                while (complex is { Shape: ClipShape.RoundedBox { Radii.IsZero: true } box, Transform: { A: 1, B: 0, C: 0, D: 1 } })
                {
                    _clip = Intersect(_clip, Move(box.Bounds, complex.Transform.E, complex.Transform.F));
                    complex = complex.Parent;
                }

                if (pass.Item is DrawBackdropFilter backdrop && pass.Transform is not { A: 1, B: 0, C: 0, D: 1 })
                {
                    // The filter samples the device-aligned patch, then the transformed path clips its result.
                    var shape = new ClipShape.RoundedBox(backdrop.Bounds, backdrop.Radii);
                    var patch = backdrop with { Bounds = Pixels(PathGeometrySource.TransformedBounds(shape, pass.Transform)), Radii = CornerRadii.None };
                    Clipped(pass with { Item = patch, Transform = Matrix2D.Identity }, target, new RenderClip(shape, pass.Transform, complex));
                }
                else if (complex == null)
                {
                    Place(pass, target);
                }
                else
                {
                    Clipped(pass, target, complex);
                }

                if (pass.Item is PushPlane && ReferenceEquals(lastPiece[pass.Reads[1].SourceId], original))
                {
                    Retire(_layers[pass.Reads[1].SourceId]);
                }
            }

            return root;
        }

        private Surface Masked(Surface input, Surface mask, bool invert)
        {
            var output = Scratch(input.Area);
            Draw(output, output.Area, invert ? Effect.InverseMask : Effect.Mask, Vector4.One,
                first: input.Slot, second: mask.Slot, source: input.Area, mask: mask.Area, intermediate: true);
            return output;
        }

        private void Clipped(RenderPass pass, Surface target, RenderClip node)
        {
            var replaces = pass.Item is DrawBackdropFilter or PushBlendGroup { Mode: not BlendMode.Normal };
            var window = target.Area;
            if (!replaces)
            {
                window = _clip;
                for (var clip = node; clip != null; clip = clip.Parent)
                {
                    if (DisplayItemBounds.TryProjectBounds(clip.Shape.BoundingBox, TransformMatrix.FromAffine(clip.Transform), out var bounds))
                    {
                        window = Intersect(window, bounds);
                    }
                }

                if (window.Width <= 0 || window.Height <= 0)
                {
                    if (pass.Item is PushFilter or PushMask or PushBlendGroup)
                    {
                        Retire(_layers[pass.Reads[1].SourceId]);
                    }

                    return;
                }
            }

            var content = Scratch(window);
            if (replaces)
            {
                Draw(content, content.Area, Effect.Layer, Vector4.One, first: target.Slot, intermediate: true);
            }

            var saved = _clip;
            _clip = Intersect(_clip, content.Area);
            Place(pass, content);
            _clip = saved;
            var mask = Scratch(content.Area);
            ClipGeometry(mask, node.Shape, node.Transform);
            for (var parent = node.Parent; parent != null; parent = parent.Parent)
            {
                var next = Scratch(content.Area);
                ClipGeometry(next, parent.Shape, parent.Transform);
                var intersection = Masked(mask, next, false);
                Retire(next);
                Retire(mask);
                mask = intersection;
            }

            if (replaces)
            {
                var inside = Masked(content, mask, false);
                var outside = Masked(target, mask, true);
                frame.Passes.Add(new(target.Slot, Vector4.Zero));
                Draw(target, target.Area, Effect.Blend, new Vector4((int)BlendMode.PlusLighter), first: inside.Slot,
                    second: outside.Slot, extra: Relative(target.Area, target.Area) * _scale, intermediate: true);
                Retire(inside);
                Retire(outside);
            }
            else
            {
                Draw(target, content.Area, Effect.Mask, Vector4.One, first: content.Slot, second: mask.Slot,
                    mask: mask.Area, intermediate: true);
            }

            Retire(content);
            Retire(mask);
        }

        private void Place(RenderPass pass, Surface target)
        {
            var transform = pass.Transform;
            if (pass.Item is PushPlane plane)
            {
                Plane(pass, target, plane);
                return;
            }

            if (pass.Item is DrawText text)
            {
                Text(target, text, transform);
                return;
            }

            if (pass.Item is DrawVectorImage vector)
            {
                Vector(target, vector, transform);
                return;
            }

            if (pass.Item is DrawImage image)
            {
                ImageDraw(target, image, transform);
                return;
            }

            if (transform is { A: 1, B: 0, C: 0, D: 1 })
            {
                Paint(pass, target, transform.E, transform.F);
                return;
            }

            if (pass.Item is FillRect fill)
            {
                if (fill.PixelAlignment == FillRectPixelAlignment.SnapToDevicePixels && transform is { B: 0, C: 0 })
                {
                    Paint(pass with { Item = fill with { Bounds = pass.Bounds } }, target, 0, 0);
                    return;
                }

                Geometry(target, new ClipShape.RoundedBox(fill.Bounds, CornerRadii.None), transform, Straight(fill.Color), false);
                return;
            }

            if (pass.Item is FillRoundedRect rounded)
            {
                Geometry(target, new ClipShape.RoundedBox(rounded.Bounds, rounded.Radii), transform, Straight(rounded.Color), false);
                return;
            }

            var bounds = pass.Item is PushMask or PushFilter or PushBlendGroup ? _layers[pass.Reads[1].SourceId].Area :
                DisplayItemBounds.TryGet(pass.Item!, out var local) ? local : throw new NotSupportedException();
            if (pass.Item is DrawTextShadow or DrawTextDecoration)
            {
                bounds = Inflate(bounds, bounds.Height);
            }

            var matrix = TransformMatrix.FromAffine(transform);
            if (pass.Item is PushFilter filter)
            {
                var sourceId = pass.Reads[1].SourceId;
                var filtered = FilterChain(_layers[sourceId], filter.Filters);
                Project(target, filtered, TransformMatrix.FromAffine(_toParent[sourceId]));
                Retire(filtered);
                return;
            }

            if (pass.Item is PushBlendGroup { Mode: not BlendMode.Normal } blend)
            {
                var projected = Scratch(target.Area);
                var child = _layers[pass.Reads[1].SourceId];
                Project(projected, child, matrix);
                Retire(child);
                Rebuild(target, projected, projected.Area, CornerRadii.None, blend.Mode);
                Retire(projected);
                return;
            }

            var layer = Scratch(bounds);
            var clip = _clip;
            _clip = layer.Area;
            Paint(pass, layer, 0, 0);
            _clip = clip;
            Project(target, layer, matrix);
            Retire(layer);
        }

        private void Project(Surface target, Surface source, TransformMatrix map)
        {
            var area = source.Area;
            if (area.Width <= 0 || area.Height <= 0 || !PlaneInverse.TryCreate(map, out var m))
            {
                return;
            }

            var bounds = DisplayItemBounds.TryProjectBounds(area, map, out var projected) ? projected : target.Area;
            SampleMapped(target, source, bounds, m, false, false);
        }

        private void SampleMapped(Surface target, Surface source, Rect bounds, PlaneInverse m, bool intermediate, bool clamp)
        {
            var area = source.Area;
            // Convert target-local device pixels to homogeneous source UVs. Keep the sign of w for near clipping.
            Vector4 Row(double a, double b, double c, double offset, double size)
            {
                double x = (a - offset * m.G) * m.Sign / size;
                double y = (b - offset * m.H) * m.Sign / size;
                double z = (c - offset * m.I) * m.Sign / size + target.Area.X * x + target.Area.Y * y;
                return new Vector4((float)(x / _scale), (float)(y / _scale), (float)z, (float)(size * _scale));
            }

            var denominator = Row(m.G, m.H, m.I, 0, 1);
            denominator.W = clamp ? 1 : 0;
            Draw(target, bounds, Effect.Project, Row(m.A, m.B, m.C, area.X, area.Width), first: source.Slot,
                end: Row(m.D, m.E, m.F, area.Y, area.Height), extra: denominator, intermediate: intermediate);
        }
    }
}
