// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

namespace Starling.Engine;

internal sealed partial class BrowserGpuCompiler
{
    private sealed partial class Builder
    {
        private void Paths(Surface target, DisplayItem item, double x, double y)
        {
            var transform = Matrix2D.Translate(x, y);
            foreach (var fill in PathGeometrySource.GetFills(item, fonts))
            {
                Geometry(target, fill.Shape, transform, Straight(fill.Color), false);
            }
        }

        private void Vector(Surface target, DrawVectorImage vector, Matrix2D transform)
        {
            var image = vector.ImageRect;
            var bounds = vector.Bounds;
            if (image.Width <= 0 || image.Height <= 0 ||
                !DisplayItemBounds.TryProjectBounds(bounds, TransformMatrix.FromAffine(transform), out var projected) ||
                Intersect(projected, target.Area) is { Width: <= 0 } or { Height: <= 0 })
            {
                return;
            }

            var (width, height, deviceScale) = vector.RasterSize(transform, _scale);
            double sx = width / image.Width, sy = height / image.Height;
            var crop = ImageCrop(new Rect((vector.Bounds.X - image.X) * sx, (vector.Bounds.Y - image.Y) * sy,
                bounds.Width * sx, bounds.Height * sy), width, height);
            if (crop.Z <= 0 || crop.W <= 0)
            {
                return;
            }

            if (vector.Image is DocumentImage document)
            {
                var state = (_scale, fonts, _clip, _clipRadius);
                var nested = Compile(document.Plan, document.Transparent);
                (_scale, fonts, _clip, _clipRadius) = state;
                var extent = frame.Targets[nested.Slot - 1];
                SampleRaster(target, bounds, transform, nested.Slot, new Vector4(extent.Width, extent.Height, width, height), crop);
                Retire(nested);
                return;
            }

            if (vector.Image is not SvgImage svg)
            {
                // Custom sources expose pixels only. Keep the raster immutable while its version is cached.
                var raster = vector.Image.Rasterize(width, height, deviceScale);
                SampleRaster(target, bounds, transform, Image(raster), new Vector4(width, height, width, height), crop);
                return;
            }

            // Keep resampling taps around a partial repaint on the same source grid as a full draw.
            var drawn = new Rect(crop.X, crop.Y, crop.Z, crop.W);
            var part = drawn;
            if (transform is { A: > 0, D: > 0, B: 0, C: 0 })
            {
                var region = new Rect(((target.Area.X - transform.E) / transform.A - image.X) * sx,
                    ((target.Area.Y - transform.F) / transform.D - image.Y) * sy,
                    target.Area.Width * sx / transform.A, target.Area.Height * sy / transform.D);
                part = Intersect(drawn, Inflate(region, 4));
            }

            if (part.Width > 0 && part.Height > 0 && part != drawn)
            {
                double left = Math.Floor(part.X), top = Math.Floor(part.Y);
                double w = Math.Ceiling(part.Right) - left, h = Math.Ceiling(part.Bottom) - top;
                double dx = bounds.Width / crop.Z, dy = bounds.Height / crop.W;
                bounds = new Rect(bounds.X + (left - crop.X) * dx, bounds.Y + (top - crop.Y) * dy, w * dx, h * dy);
                drawn = new Rect(left, top, w, h);
            }

            var drawing = svg.GetDrawing(width, height, deviceScale, cancellationToken);
            // Filters can move content from outside the visible source window into it.
            var window = HasSvgFilters(drawing) ? new Rect(0, 0, width, height) : drawn;
            var scale = _scale;
            _scale = 1;
            var layer = Scratch(window);
            SvgContent(layer, drawing, null);
            _scale = scale;
            var texture = frame.Targets[layer.Slot - 1];
            var dimensions = new Vector4(texture.Width, texture.Height, texture.Width, texture.Height);
            SampleRaster(target, bounds, transform, layer.Slot, dimensions, Relative(drawn, layer.Area));
            Retire(layer);
        }

        private void Rounded(Surface target, Rect bounds, CornerRadii radii, Vector4 straightColor, bool intermediate)
        {
            var top = new Vector4((float)radii.TopLeftX, (float)radii.TopLeftY, (float)radii.TopRightX, (float)radii.TopRightY);
            var bottom = new Vector4((float)radii.BottomLeftX, (float)radii.BottomLeftY, (float)radii.BottomRightX, (float)radii.BottomRightY);
            Draw(target, bounds, Effect.EllipticalBox, straightColor * new Vector4(new Vector3(straightColor.W), 1),
                end: top * _scale, extra: bottom * _scale, intermediate: intermediate);
        }

        private void ClipGeometry(Surface target, ClipShape shape, Matrix2D transform)
            => Geometry(target, shape, transform, Vector4.One, true);

        private void Geometry(Surface target, ClipShape shape, Matrix2D transform, Vector4 color, bool intermediate)
        {
            if (color.W == 0 || shape is ClipShape.Empty)
            {
                return;
            }

            if (shape is ClipShape.RoundedBox or ClipShape.Ellipse && transform is { A: > 0, B: 0, C: 0, D: > 0 })
            {
                var bounds = shape.BoundingBox;
                var origin = transform.Transform(bounds.X, bounds.Y);
                double sx = transform.A, sy = transform.D;
                var area = new Rect(origin.X, origin.Y, bounds.Width * sx, bounds.Height * sy);
                var radii = shape is ClipShape.RoundedBox { Radii: var r }
                    ? new CornerRadii(r.TopLeftX * sx, r.TopLeftY * sy, r.TopRightX * sx, r.TopRightY * sy,
                        r.BottomRightX * sx, r.BottomRightY * sy, r.BottomLeftX * sx, r.BottomLeftY * sy)
                    : new CornerRadii(area.Width / 2, area.Height / 2, area.Width / 2, area.Height / 2,
                        area.Width / 2, area.Height / 2, area.Width / 2, area.Height / 2);
                Rounded(target, area, radii, color, intermediate);
                return;
            }

            if (PathGeometrySource.Flatten(shape) is not { } polygon)
            {
                return;
            }

            var edges = new List<PathEdge>();
            foreach (var contour in polygon.Contours)
            {
                if (contour.Count < 3)
                {
                    continue;
                }

                var a = transform.Transform(contour[^1].X, contour[^1].Y);
                foreach (var point in contour)
                {
                    var b = transform.Transform(point.X, point.Y);
                    if (!double.IsFinite(b.X) || !double.IsFinite(b.Y) || edges.Count >= MaxCommands)
                    {
                        throw new NotSupportedException("Invalid or excessive GPU path geometry.");
                    }

                    if (a.Y != b.Y)
                    {
                        edges.Add(a.Y < b.Y ? new PathEdge(a, b, 1) : new PathEdge(b, a, -1));
                    }

                    a = b;
                }
            }

            if (edges.Count > 0)
            {
                Sweep(target, edges, polygon.EvenOdd, color * new Vector4(new Vector3(color.W), 1), intermediate);
            }
        }

        private readonly record struct PathEdge((double X, double Y) Start, (double X, double Y) End, int Winding)
        {
            public double Slope => (End.X - Start.X) / (End.Y - Start.Y);
            public double At(double y) => Start.X + (y - Start.Y) * Slope;
        }

        // Split at vertices and crossings so the winding order is constant throughout each band.
        private void Sweep(Surface target, List<PathEdge> edges, bool evenOdd, Vector4 color, bool intermediate)
        {
            edges.Sort(static (a, b) => a.Start.Y.CompareTo(b.Start.Y));
            var events = new SortedSet<double>();
            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            foreach (var edge in edges)
            {
                events.Add(edge.Start.Y);
                events.Add(edge.End.Y);
                minX = Math.Min(minX, Math.Min(edge.Start.X, edge.End.X));
                maxX = Math.Max(maxX, Math.Max(edge.Start.X, edge.End.X));
            }

            double top = events.Min, bottom = events.Max;
            var bounds = Intersect(new Rect(minX, top, maxX - minX, bottom - top), intermediate ? target.Area : _clip);
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return;
            }

            // Zero source alpha makes premultiplied source-over add the disjoint areas
            // in red. Apply the fill once, even where several bands share a pixel.
            var coverage = Scratch(bounds);
            var active = new List<PathEdge>();
            int index = 0, budget = MaxCommands * 64;
            double y = top, middle = top;
            Predicate<PathEdge> expired = edge => edge.End.Y <= y;
            Comparison<PathEdge> byPosition = (a, b) => a.At(middle).CompareTo(b.At(middle));
            while (events.Count > 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                y = events.Min;
                events.Remove(y);
                active.RemoveAll(expired);
                while (index < edges.Count && edges[index].Start.Y == y)
                {
                    var edge = edges[index++];
                    foreach (var other in active)
                    {
                        if (--budget < 0 || events.Count > MaxCommands * 2)
                        {
                            throw new NotSupportedException("GPU path intersection budget exceeded.");
                        }

                        if (other.Slope != edge.Slope)
                        {
                            double crossing = y + (other.At(y) - edge.Start.X) / (edge.Slope - other.Slope);
                            if (crossing > y && crossing < Math.Min(edge.End.Y, other.End.Y))
                            {
                                events.Add(crossing);
                            }
                        }
                    }

                    active.Add(edge);
                }

                budget -= active.Count;
                if (budget < 0)
                {
                    throw new NotSupportedException("GPU path sweep budget exceeded.");
                }

                double next = events.Min;
                middle = (y + next) / 2;
                active.Sort(byPosition);
                int winding = 0;
                PathEdge left = default;
                foreach (var edge in active)
                {
                    if (winding == 0)
                    {
                        left = edge;
                    }

                    winding = evenOdd ? winding ^ 1 : winding + edge.Winding;
                    if (winding != 0)
                    {
                        continue;
                    }

                    double x0 = left.At(y), x1 = edge.At(y), x2 = left.At(next), x3 = edge.At(next);
                    double x = Math.Min(x0, x2), width = Math.Max(x1, x3) - x;
                    if (width <= 0 || left.At(middle) >= edge.At(middle))
                    {
                        continue;
                    }

                    var span = new Vector4((float)(x0 - x), (float)(x1 - x), (float)(x2 - x), (float)(x3 - x));
                    Draw(coverage, new Rect(x, y, width, next - y), Effect.Trapezoid, Vector4.UnitX,
                        end: span * _scale, intermediate: true);
                }
            }

            Draw(target, coverage.Area, Effect.ResolveCoverage, color, first: coverage.Slot, intermediate: intermediate);
            Retire(coverage);
        }
    }
}
