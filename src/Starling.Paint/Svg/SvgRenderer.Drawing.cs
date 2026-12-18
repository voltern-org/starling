// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Svg;

internal static partial class SvgRenderer
{
    internal sealed class DrawingBuilder(SvgRenderContext ctx, CancellationToken cancellationToken)
    {
        private int _visits;

        public IReadOnlyList<SvgDrawing> Build(SvgNode root, SvgStyle parent, Matrix3x2 transform)
        {
            var result = new List<SvgDrawing>();
            Visit(result, root, parent, transform);
            return result;
        }

        private void Children(List<SvgDrawing> output, SvgNode node, SvgStyle style, Matrix3x2 transform)
        {
            bool firstMatch = node is SvgNode.Group { Kind: SvgGroupKind.Switch };
            foreach (var child in node.Children)
            {
                if (firstMatch && !child.PassesConditions)
                {
                    continue;
                }

                Visit(output, child, style, transform);
                if (firstMatch)
                {
                    break;
                }
            }
        }

        private void Reference(List<SvgDrawing> output, SvgNode node, SvgStyle style, Matrix3x2 transform)
        {
            if (ctx.RefDepth >= MaxRefDepth || !ctx.ActiveRefs.Add(node))
            {
                return;
            }

            ctx.RefDepth++;
            if (node is SvgNode.Group { Kind: SvgGroupKind.Symbol } or SvgNode.Marker or SvgNode.Mask or SvgNode.PaintServer.Pattern)
            {
                Children(output, node, style, transform);
            }
            else
            {
                Visit(output, node, style, transform);
            }

            ctx.RefDepth--;
            ctx.ActiveRefs.Remove(node);
        }

        private void Visit(List<SvgDrawing> output, SvgNode node, SvgStyle parent, Matrix3x2 placement)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++_visits > 65536)
            {
                throw new NotSupportedException("SVG reference expansion exceeds 65536 nodes.");
            }

            if (node is SvgNode.Group { Kind: SvgGroupKind.Defs or SvgGroupKind.Symbol } or SvgNode.PaintServer or SvgNode.ClipPath
                or SvgNode.Mask or SvgNode.Marker or SvgNode.Filter or SvgNode.Stop or SvgNode.FilterPrimitive or SvgNode.TextChunk or SvgNode.TextSpan)
            {
                return;
            }

            var style = node.Declared.ApplyTo(parent, node.NonScalingStroke);
            if (style.DisplayNone || style.Opacity == 0)
            {
                return;
            }

            var transform = LocalTransform(node, ctx.Viewport) * placement;
            var clip = ReferencedClip(node, ctx.Refs, ctx.Viewport,
                node.ClipPathRef is null ? default : ObjectBoundingBox(node, ctx.Viewport, 0) ?? default, transform, ctx, 0);
            if (clip is ClipShape.Empty)
            {
                return;
            }

            if (node is SvgNode.Viewport nested)
            {
                float w = nested.Width?.Resolve(ctx.Viewport.X) ?? ctx.Viewport.X;
                float h = nested.Height?.Resolve(ctx.Viewport.Y) ?? ctx.Viewport.Y;
                if (w <= 0 || h <= 0)
                {
                    return;
                }

                var rect = new RectanglePolygon(nested.X?.Resolve(ctx.Viewport.X) ?? 0, nested.Y?.Resolve(ctx.Viewport.Y) ?? 0, w, h);
                var viewport = Region(rect, false, transform);
                clip = clip is null ? viewport : new ClipShape.Intersection(clip, viewport);
                transform = NestedViewport(nested, ctx.Viewport) * transform;
            }

            var placed = node is SvgNode.Image image && style.Visible ? PlaceImage(image, ctx.Viewport, transform) : null;
            if (placed?.Clip is { } imageClip)
            {
                var region = Region(imageClip, false, transform);
                clip = clip is null ? region : new ClipShape.Intersection(clip, region);
            }

            var filters = node.FilterRef is { } filterId && ctx.Refs.ElementById(filterId) is SvgNode.Filter filter
                ? Filters(node, transform, filter) : null;
            List<SvgDrawing>? mask = null;
            if (node.MaskRef is { } id && ctx.Refs.ElementById(id) is SvgNode.Mask resource && !ctx.ActiveRefs.Contains(resource))
            {
                if (MaskRegion(node, resource, ctx.Viewport) is { } rect)
                {
                    if (rect.Width <= 0 || rect.Height <= 0)
                    {
                        return;
                    }

                    var region = Region(new RectanglePolygon(rect), false, transform);
                    clip = clip is null ? region : new ClipShape.Intersection(clip, region);
                }

                mask = [];
                Reference(mask, resource, new SvgStyle { CurrentColor = style.CurrentColor }, transform);
            }

            // Composite fill, stroke, markers and descendants together before applying opacity.
            float opacity = style.Opacity;
            style.Opacity = style.GroupOpacity = 1;
            var content = opacity < 1 || style.BlendMode != BlendMode.Normal || clip != null || mask != null || filters is { Count: > 0 }
                ? new List<SvgDrawing>() : output;
            switch (node)
            {
                case SvgNode.Image:
                    if (placed is { } placementInfo)
                    {
                        content.Add(placementInfo.Drawing);
                    }

                    break;
                case SvgNode.Use use:
                    if (use.Href is { } href && ctx.Refs.ElementById(href) is { } target)
                    {
                        var offset = Matrix3x2.CreateTranslation(use.X?.Resolve(ctx.Viewport.X) ?? 0, use.Y?.Resolve(ctx.Viewport.Y) ?? 0);
                        Reference(content, target, style, offset * transform);
                    }

                    break;
                case SvgNode.Text text:
                    foreach (var run in TextRuns(text, ctx.Viewport))
                    {
                        var runStyle = run.Owner == text ? style : run.Owner.Declared.ApplyTo(style, run.Owner.NonScalingStroke);
                        if (!runStyle.Visible)
                        {
                            continue;
                        }

                        var options = new TextOptions(run.Options) { Origin = run.Origin };
                        foreach (var glyph in SixLabors.ImageSharp.Drawing.Text.TextBuilder.GeneratePaths(run.Text, options))
                        {
                            Paint(content, null, glyph, runStyle, transform);
                        }
                    }

                    break;
                case SvgNode.Shape shape:
                    if (style.Visible && shape.PathFor(ctx.Viewport) is { } path)
                    {
                        Paint(content, shape.Geometry, path, style, transform);
                        if (shape.TakesMarkers && (style.MarkerStart != null || style.MarkerMid != null || style.MarkerEnd != null))
                        {
                            foreach (var (marker, matrix) in MarkerPlacements(path, style, transform, ctx))
                            {
                                Reference(content, marker, new SvgStyle { CurrentColor = style.CurrentColor }, matrix);
                            }
                        }
                    }

                    break;
                case SvgNode.Viewport viewport:
                    var parentSize = ctx.Viewport;
                    ctx.Viewport = viewport.UserSize(parentSize);
                    Children(content, node, style, transform);
                    ctx.Viewport = parentSize;
                    break;
                default:
                    Children(content, node, style, transform);
                    break;
            }

            if (content != output)
            {
                output.Add(new SvgDrawing.Layer(content, opacity, style.BlendMode, clip, mask, filters ?? []));
            }
        }

        private void Paint(List<SvgDrawing> output, SvgGeometry? geometry, IPath path, SvgStyle style, Matrix3x2 transform)
        {
            for (int i = 0; i < 2; i++)
            {
                bool stroke = (i == 0) == style.PaintOrderStrokeFirst;
                if ((stroke && style.StrokeWidth <= 0) || (!stroke && geometry is SvgGeometry.Line)
                    || Brush(path, style, transform, stroke) is not { } paint)
                {
                    continue;
                }

                var matrix = transform;
                ClipShape shape;
                ClipShape? overlap = null;
                if (stroke)
                {
                    IPath outline;
                    // Under a similarity transform the pen stays circular. Flatten curves at
                    // device resolution before offsetting both sides of the centerline.
                    bool uniform = (transform.M11 == transform.M22 && transform.M12 == -transform.M21)
                        || (transform.M11 == -transform.M22 && transform.M12 == transform.M21);
                    if (style.NonScalingStroke || (uniform && style.StrokeDashArray is not { Length: > 0 }))
                    {
                        float scale = style.NonScalingStroke ? ctx.HostScale : DeviceScale(transform);
                        var pen = BuildPen(Color.Black, style, style.StrokeWidth * scale);
                        outline = pen.GeneratePath(path.Transform(To4x4(transform)));
                        matrix = Matrix3x2.Identity;
                    }
                    else
                    {
                        outline = StrokeOutline(path, style);
                    }

                    shape = Region(outline, false, Matrix3x2.Identity);
                    if (shape is ClipShape.Polygon polygon)
                    {
                        // The pen's inner joins can fold over themselves. Nonzero minus
                        // even-odd isolates the double winding without rasterizing it.
                        var odd = Backend.ImageSharpBackend.ToPath(polygon with { EvenOdd = true });
                        var doubled = outline.Clip(BooleanOperation.Difference, IntersectionRule.NonZero, odd);
                        overlap = Region(doubled, false, Matrix3x2.Identity) as ClipShape.Polygon;
                    }
                }
                else if (geometry is SvgGeometry.Rect)
                {
                    shape = SvgGeometrySource.Region(geometry, path, style.FillEvenOdd, ctx.Viewport);
                }
                else
                {
                    shape = Region(path.Transform(To4x4(transform)), style.FillEvenOdd, Matrix3x2.Identity);
                    matrix = Matrix3x2.Identity;
                }

                if (shape is not ClipShape.Empty)
                {
                    var map = new Matrix2D(matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.M31, matrix.M32);
                    output.Add(new SvgDrawing.Paint(shape, map, paint, overlap));
                }
            }
        }

        private SvgBrush? Brush(IPath path, SvgStyle style, Matrix3x2 transform, bool stroke)
        {
            if ((stroke ? style.StrokeRef : style.FillRef) is not { } id)
            {
                var color = stroke ? style.EffectiveStroke() : style.EffectiveFill();
                return color is { } c ? new SvgBrush.Solid(Css(c, 1)) : null;
            }

            float opacity = (stroke ? style.StrokeOpacity : style.FillOpacity) * style.Opacity;
            switch (ctx.Refs.PaintServerById(id))
            {
                case SvgNode.PaintServer.Pattern pattern when PatternTile(path, pattern, transform, ctx) is { } tile:
                    var children = new List<SvgDrawing>();
                    Reference(children, pattern, new SvgStyle { CurrentColor = style.CurrentColor }, tile.Placement);
                    return new SvgBrush.Pattern(tile.Width, tile.Height, children, opacity);
                case SvgNode.PaintServer.Gradient gradient:
                    return BuildGradientBrush(gradient, path, transform, ctx) switch
                    {
                        SolidBrush solid => new SvgBrush.Solid(Css(solid.Color, opacity)),
                        GradientBrush brush => Gradient(brush, opacity),
                        _ => null,
                    };
                default:
                    return !stroke && style.FillFallback is { } fallback ? new SvgBrush.Solid(Css(fallback, opacity)) : null;
            }
        }

        private static SvgBrush.Gradient Gradient(GradientBrush brush, float opacity)
        {
            bool reflect = brush.RepetitionMode == GradientRepetitionMode.Reflect;
            var stops = new List<CssColorStop>();
            foreach (var stop in brush.ColorStops)
            {
                stops.Add(new CssColorStop(Css(stop.Color, opacity), CssGradientStopPosition.Percent(stop.Ratio * (reflect ? 50 : 100))));
            }

            // SVG repeats the whole interval, including the pad before and after the specified stops.
            if (stops[0].Position!.Value.ResolveFraction(1) > 0)
            {
                stops.Insert(0, new CssColorStop(stops[0].Color, CssGradientStopPosition.Percent(0)));
            }

            if (reflect)
            {
                for (int i = stops.Count - 1; i >= 0; i--)
                {
                    var stop = stops[i];
                    stops.Add(new CssColorStop(stop.Color, CssGradientStopPosition.Percent(100 * (1 - stop.Position!.Value.ResolveFraction(1)))));
                }
            }
            else if (stops[^1].Position!.Value.ResolveFraction(1) < 1)
            {
                stops.Add(new CssColorStop(stops[^1].Color, CssGradientStopPosition.Percent(100)));
            }

            float factor = reflect ? 0.5f : 1;
            bool repeat = brush.RepetitionMode != GradientRepetitionMode.None;
            if (brush is LinearGradientBrush linear)
            {
                Vector2 start = linear.StartPoint;
                var direction = (Vector2)linear.EndPoint - start;
                return new SvgBrush.Gradient(start, direction * (factor / direction.LengthSquared()), new CssGradient(CssGradientKind.Linear, repeat, stops));
            }

            var radial = (RadialGradientBrush)brush;
            return new SvgBrush.Gradient(radial.Center0, new Vector2(factor / radial.Radius0), new CssGradient(CssGradientKind.Radial, repeat, stops));
        }

        private List<SvgFilter> Filters(SvgNode node, Matrix3x2 transform, SvgNode.Filter filter)
        {
            var effects = new List<SvgFilter>();
            float scale = DeviceScale(transform);
            foreach (var child in filter.Children)
            {
                if (child is not SvgNode.FilterPrimitive p)
                {
                    continue;
                }

                switch (p.Effect)
                {
                    case SvgFilterEffect.Blur blur:
                        effects.Add(new SvgFilter.Blur(p.In, Math.Max(0, blur.StdDeviation * scale)) { Result = p.Result });
                        break;
                    case SvgFilterEffect.Offset offset:
                        effects.Add(new SvgFilter.Offset(p.In, MathF.Round(offset.Dx * scale), MathF.Round(offset.Dy * scale)) { Result = p.Result });
                        break;
                    case SvgFilterEffect.Flood flood:
                        var bounds = ShapePath(node, ctx.Viewport)?.Transform(To4x4(transform)).Bounds ?? new RectangleF(0, 0, ctx.DeviceWidth, ctx.DeviceHeight);
                        effects.Add(new SvgFilter.Flood(new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height), Css(flood.Color, 1)) { Result = p.Result });
                        break;
                    case SvgFilterEffect.Blend blend:
                        effects.Add(new SvgFilter.Blend(p.In, p.In2, blend.Mode) { Result = p.Result });
                        break;
                }
            }

            return effects;
        }

        private static CssColor Css(Color color, float opacity)
        {
            var pixel = color.ToPixel<Rgba32>();
            return new CssColor(pixel.R, pixel.G, pixel.B, (byte)MathF.Round(pixel.A * opacity));
        }
    }
}
