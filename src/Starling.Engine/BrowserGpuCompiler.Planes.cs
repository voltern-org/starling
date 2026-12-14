// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Css.Transforms;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;

namespace Starling.Engine;

internal sealed partial class BrowserGpuCompiler
{
    private sealed partial class Builder
    {
        private readonly Dictionary<long, Rect> _planeBounds = [];

        private Surface PlaneScratch(RenderPass pass)
        {
            // The plane's first texel starts at its exact content origin. Snapping
            // the origin filters fractional edges twice, once here and once in the warp.
            var bounds = pass.Bounds;
            _planeBounds[pass.Writes.SourceId] = bounds;
            return Scratch(new Rect(0, 0, bounds.Width, bounds.Height));
        }

        private void Plane(RenderPass pass, Surface target, PushPlane plane)
        {
            var layer = _layers[pass.Reads[1].SourceId];
            var area = _planeBounds[pass.Reads[1].SourceId];
            var map = TransformMatrix.FromAffine(pass.Transform).Multiply(plane.Matrix);
            var piece = plane.Clip is { } clip ? Intersect(area, clip.Bounds) : area;
            var bounds = DisplayItemBounds.TryProjectBounds(piece, map, out var projected)
                ? Intersect(Inflate(projected, 1d / _scale), target.Area) : target.Area;
            if (piece.Width <= 0 || piece.Height <= 0 || bounds.Width <= 0 || bounds.Height <= 0)
            {
                return;
            }

            var window = Pixels(bounds);
            // Use the same pixel grid for both pieces, even when their scratch windows differ.
            var origin = target.Area;
            var device = TransformMatrix.FromAffine(_scale, 0, 0, _scale, -origin.X * _scale, -origin.Y * _scale)
                .Multiply(map).Multiply(TransformMatrix.FromAffine(1d / _scale, 0, 0, 1d / _scale, area.X, area.Y));
            if (!PlaneInverse.TryCreate(device, out var m))
            {
                return;
            }

            var output = plane.Clip == null ? target : Scratch(window);
            var size = frame.Targets[layer.Slot - 1];
            var sign = new Vector4(new Vector3((float)m.Sign), 1);
            var u = new Vector4((float)m.A, (float)m.B, (float)m.C, size.Width) * sign;
            var v = new Vector4((float)m.D, (float)m.E, (float)m.F, size.Height) * sign;
            var maximum = Math.Min(PlaneFootprint(device, m, size.Width, size.Height), Math.Max(size.Width, size.Height));
            var fine = layer;
            for (var factor = 1; ; factor *= 2)
            {
                // Each draw owns one interval of trilinear LODs. The last also owns the coarsest level.
                var last = !(factor * 2 < maximum);
                var coarse = fine;
                if (factor < maximum)
                {
                    var extent = frame.Targets[fine.Slot - 1];
                    coarse = Scratch(new Rect(0, 0, ((extent.Width + 1) / 2) / (double)_scale,
                        ((extent.Height + 1) / 2) / (double)_scale));
                    Draw(coarse, coarse.Area, Effect.PlaneReduce, new Vector4(extent.Width, extent.Height, 0, 0),
                        first: fine.Slot, intermediate: true);
                }

                var w = new Vector4((float)(m.G * m.Sign), (float)(m.H * m.Sign), (float)(m.I * m.Sign), last ? -factor : factor);
                Draw(output, window, Effect.PlaneWarp, u, first: fine.Slot, second: coarse.Slot, end: v, extra: w,
                    shape: origin, intermediate: plane.Clip != null);
                if (fine != layer)
                {
                    Retire(fine);
                }

                if (last)
                {
                    if (coarse != layer)
                    {
                        Retire(coarse);
                    }

                    break;
                }

                fine = coarse;
            }

            if (plane.Clip is { } polygon)
            {
                ClipPlane(target, output, polygon, area, m);
                Retire(output);
            }
        }

        private static double PlaneFootprint(TransformMatrix map, PlaneInverse m, int width, int height)
        {
            // The inverse derivative is an affine numerator times forward w / determinant.
            // Bound each factor at the corners, including the transparent half-texel fringe.
            var determinant = map.M11 * m.A + map.M21 * m.D + map.M41 * m.G;
            double weight = 0, length = 0;
            for (var i = 0; i < 4; i++)
            {
                var x = (i & 1) == 0 ? -0.5 : width + 0.5;
                var y = (i & 2) == 0 ? -0.5 : height + 0.5;
                weight = Math.Max(weight, map.M14 * x + map.M24 * y + map.M44);
                length = Math.Max(length, Math.Max(double.Hypot(m.A - x * m.G, m.D - y * m.G),
                    double.Hypot(m.B - x * m.H, m.E - y * m.H)));
            }

            return length * weight / Math.Abs(determinant);
        }

        private void ClipPlane(Surface target, Surface warped, PlaneClip clip, Rect area, PlaneInverse m)
        {
            var vertices = clip.Vertices;
            double winding = 0;
            for (var i = 0; i < vertices.Count; i++)
            {
                var a = vertices[i];
                var b = vertices[(i + 1) % vertices.Count];
                winding += a.X * b.Y - b.X * a.Y;
            }

            Vector4 Edge(int index)
            {
                if (index >= vertices.Count)
                {
                    return default;
                }

                // Transform the inward half-plane by the inverse transpose. Normalizing
                // in device pixels preserves the split width even under perspective.
                var a = vertices[index];
                var b = vertices[(index + 1) % vertices.Count];
                var x = a.Y - b.Y;
                var y = b.X - a.X;
                if (x == 0 && y == 0)
                {
                    return default;
                }

                var z = ((area.X - a.X) * x + (area.Y - a.Y) * y) * _scale;
                var nx = x * m.A + y * m.D + z * m.G;
                var ny = x * m.B + y * m.E + z * m.H;
                var offset = x * m.C + y * m.F + z * m.I;
                var scale = (winding < 0 ? -m.Sign : m.Sign) / Math.Max(double.Hypot(nx, ny), 1e-20);
                return new Vector4((float)(nx * scale), (float)(ny * scale), (float)(offset * scale), (int)a.EdgeToNext);
            }

            // Test every split against the original sample alpha, not a previous edge's coverage.
            Surface? mask = null;
            for (var i = 0; i < vertices.Count; i += 3)
            {
                var next = Scratch(warped.Area);
                Draw(next, next.Area, Effect.PlaneEdges, Edge(i), first: mask?.Slot, second: warped.Slot,
                    end: Edge(i + 1), extra: Edge(i + 2), shape: target.Area, intermediate: true);
                if (mask is { } previous)
                {
                    Retire(previous);
                }

                mask = next;
            }

            if (mask is { } result)
            {
                Draw(target, warped.Area, Effect.Mask, Vector4.One, first: warped.Slot, second: result.Slot, mask: result.Area);
                Retire(result);
            }
        }
    }
}
