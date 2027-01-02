// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Starling.Css.Transforms;
using Starling.Layout.Text;
using Starling.Paint.Compositing;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Svg;

/// <summary>
/// Draws a retained SVG render tree with ImageSharp.Drawing. Both the SVG
/// image decoder and inline svg draw through it.
/// </summary>
internal static partial class SvgRenderer
{
    /// <summary>The largest pattern tile edge in device pixels.</summary>
    private const int MaxTileDimension = 4096;

    /// <summary>Bounds reference nesting through use, pattern, marker and clip chains, which also stops a cycle.</summary>
    private const int MaxRefDepth = 24;

    private const int MaxBoundingBoxDepth = 64;

    private const int MaxClipDepth = 16;

    /// <summary>
    /// Draws the tree of <paramref name="root"/> onto <paramref name="canvas"/>
    /// through <paramref name="rootTransform"/>, the map from root user space
    /// to the device.
    /// </summary>
    public static void Draw(DrawingCanvas canvas, SvgNode root, SvgStyle rootStyle, Matrix3x2 rootTransform, SvgRenderContext ctx)
    {
        var style = StyleOf(root, rootStyle, ctx);
        if (style.BackgroundColor is { } background && ctx.DeviceWidth > 0 && ctx.DeviceHeight > 0)
        {
            canvas.Fill(Brushes.Solid(background), new RectanglePolygon(new RectangleF(0, 0, ctx.DeviceWidth, ctx.DeviceHeight)));
        }

        RenderElement(canvas, root, rootStyle, rootTransform, ctx);
    }

    private static void RenderChildren(DrawingCanvas canvas, SvgNode parent, SvgStyle parentStyle, Matrix3x2 transform, SvgRenderContext ctx)
    {
        foreach (var child in parent.Children)
        {
            RenderElement(canvas, child, parentStyle, transform, ctx);
        }
    }

    // The node's style: cached when drawn in its own place, fresh when drawn for a reference.
    private static SvgStyle StyleOf(SvgNode node, SvgStyle parentStyle, SvgRenderContext ctx)
        => ctx.Indirect == 0 ? node.StyleUnder(parentStyle) : node.Declared.ApplyTo(parentStyle, node.NonScalingStroke);

    private static void RenderElement(DrawingCanvas canvas, SvgNode node, SvgStyle parentStyle, Matrix3x2 parentTransform, SvgRenderContext ctx)
    {
        if (ctx.Cull is { } cull && ctx.RootToDevice is { } rootToDevice && ctx.Indirect == 0
            && node.Retained is { } retained && retained.Viewport == ctx.Viewport
            && !Pad(TransformBounds(retained.Root, rootToDevice), 2f).IntersectsWith(cull))
        {
            return;
        }

        // Resources draw only where something references them; <symbol> draws through <use>.
        if (node is SvgNode.Group { Kind: SvgGroupKind.Defs or SvgGroupKind.Symbol } or SvgNode.PaintServer or SvgNode.ClipPath
            or SvgNode.Mask or SvgNode.Marker or SvgNode.Filter or SvgNode.Stop or SvgNode.FilterPrimitive or SvgNode.TextChunk
            or SvgNode.TextSpan)
        {
            return;
        }

        var style = StyleOf(node, parentStyle, ctx);
        if (style.DisplayNone)
        {
            return;
        }

        // A point is mapped by the local transform first, so for row-vector matrices it composes on the left.
        var transform = LocalTransform(node, ctx.Viewport, style) * parentTransform;

        var savedClip = ctx.ClipDevice;
        PushClipPath(node, transform, ctx);
        try
        {
            if (!ctx.ActiveEffects.Contains(node) && TryRenderWithEffects(canvas, node, style, transform, ctx))
            {
                return;
            }

            RenderContent(canvas, node, style, transform, ctx);
        }
        finally
        {
            ctx.ClipDevice = savedClip;
        }
    }

    private static void RenderContent(DrawingCanvas canvas, SvgNode node, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        switch (node)
        {
            case SvgNode.Group { Kind: SvgGroupKind.Switch }:
                // SVG 1.1 §5.8: only the first child whose conditions pass draws.
                foreach (var child in node.Children)
                {
                    if (child.PassesConditions)
                    {
                        RenderElement(canvas, child, style, transform, ctx);
                        break;
                    }
                }

                break;
            case SvgNode.Viewport viewport:
                RenderNestedSvg(canvas, viewport, style, transform, ctx);
                break;
            case SvgNode.Group { Kind: SvgGroupKind.G } when style.GroupOpacity < 1f - float.Epsilon:
                // Compositing and Blending 1 §7: a group with opacity is an isolated group.
                if (ctx.Cull is not null)
                {
                    ctx.NeedsFullDraw = true;
                }
                else
                {
                    RenderGroupWithOpacity(canvas, node, style, transform, ctx);
                }

                break;
            case SvgNode.Use use:
                RenderUse(canvas, use, style, transform, ctx);
                break;
            case SvgNode.Text text:
                RenderText(canvas, text, style, transform, ctx);
                break;
            case SvgNode.Image image when style.Visible && PlaceImage(image, ctx.Viewport, transform) is { } placed:
                RenderImage(canvas, placed, style.Opacity, ctx);
                break;
            case SvgNode.Shape shape:
                var path = shape.PathFor(ctx.Viewport);
                DrawShape(canvas, path, style, transform, ctx, strokeOnly: shape.Geometry is SvgGeometry.Line, owner: shape);
                if (shape.TakesMarkers)
                {
                    RenderMarkers(canvas, path, style, transform, ctx);
                }

                break;
            default:
                RenderChildren(canvas, node, style, transform, ctx);
                break;
        }
    }

    private static void RenderGroupWithOpacity(DrawingCanvas canvas, SvgNode group, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        canvas.SaveLayer(new GraphicsOptions { BlendPercentage = Math.Clamp(style.GroupOpacity, 0f, 1f) });

        // The layer applies the group's opacity once, so children draw opaque inside it.
        var childStyle = style.Clone();
        childStyle.Opacity = 1f;
        childStyle.GroupOpacity = 1f;
        RenderChildren(canvas, group, childStyle, transform, ctx);
        canvas.Restore();
    }

    /// <summary>SVG 1.1 §5.6: draws the element a <c>&lt;use&gt;</c> references
    /// at its x and y; a <c>&lt;symbol&gt;</c> draws its children.</summary>
    private static void RenderUse(DrawingCanvas canvas, SvgNode.Use use, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        if (ctx.RefDepth >= MaxRefDepth || use.Href is not { } id || ctx.Refs.ElementById(id) is not { } target)
        {
            return;
        }

        ctx.Track(use, target);
        var useTransform = Matrix3x2.CreateTranslation(use.X?.Resolve(ctx.Viewport.X) ?? 0, use.Y?.Resolve(ctx.Viewport.Y) ?? 0) * transform;

        // A target already being expanded on this chain is a cycle.
        if (!ctx.ActiveRefs.Add(target))
        {
            return;
        }

        ctx.RefDepth++;
        ctx.Indirect++;
        try
        {
            if (target is SvgNode.Group { Kind: SvgGroupKind.Symbol })
            {
                RenderChildren(canvas, target, style, useTransform, ctx);
            }
            else
            {
                RenderElement(canvas, target, style, useTransform, ctx);
            }
        }
        finally
        {
            ctx.Indirect--;
            ctx.RefDepth--;
            ctx.ActiveRefs.Remove(target);
        }
    }

    /// <summary>
    /// CSS Transforms 1 §7 and CSS Transforms 2 §6: the element's local
    /// transform from its individual <c>translate</c>, <c>rotate</c> and
    /// <c>scale</c> properties and its <c>transform</c> list or attribute,
    /// about <c>transform-origin</c> in its <c>transform-box</c> reference box.
    /// </summary>
    internal static Matrix3x2 LocalTransform(SvgNode node, Vector2 viewport, SvgStyle? style)
    {
        var hasIndividual = node.Translate is not null || node.Rotate is not null || node.Scale is not null;
        if (node.Transform is SvgTransform.None && !hasIndividual)
        {
            return Matrix3x2.Identity;
        }

        var box = ReferenceBox(node, viewport, style);
        var context = new TransformContext(box.Width, box.Height);
        var local = TransformMatrix.Identity;
        if (node.Translate is { } translate)
        {
            local = local.Multiply(translate.ToMatrix(context));
        }

        if (node.Rotate is { } rotate)
        {
            local = local.Multiply(rotate.ToMatrix());
        }

        if (node.Scale is { } scale)
        {
            local = local.Multiply(scale.ToMatrix());
        }

        switch (node.Transform)
        {
            case SvgTransform.Css { List: var list }:
                local = local.Multiply(list.ToMatrix(context));
                break;
            case SvgTransform.Attribute { Matrix: var matrix }:
                local = local.Multiply(matrix);
                break;
        }

        if (local.IsIdentity)
        {
            return Matrix3x2.Identity;
        }

        var (originX, originY, _) = node.TransformOrigin is null ? (0d, 0d, 0d) : TransformOrigin.Resolve(node.TransformOrigin, box.Width, box.Height);
        local = local.About(box.X + originX, box.Y + originY);
        if (!local.Is2D && node.Parent?.Perspective is { } perspective)
        {
            var (x, y, _) = TransformOrigin.Resolve(perspective.Origin, viewport.X, viewport.Y);
            var projected = TransformMatrix.Perspective(perspective.Depth).About(x, y).Multiply(local);
            // The SVG raster path can represent a projected plane only at constant depth.
            if (projected.IsAffineOnPlane && projected.M44 > 0)
            {
                local = projected;
            }
        }

        return SvgElementTransform.ToRaster(local);
    }

    /// <summary>The <c>transform-box</c> reference box in user space: the
    /// nearest viewport, the object bounding box, or the stroke bounding box.</summary>
    private static RectangleF ReferenceBox(SvgNode node, Vector2 viewport, SvgStyle? style)
        => node.TransformBox switch
        {
            SvgTransformBox.FillBox => ObjectBoundingBox(node, viewport, depth: 0) ?? RectangleF.Empty,
            SvgTransformBox.StrokeBox => StrokeBoundingBox(node, viewport, style, depth: 0) ?? RectangleF.Empty,
            _ => new RectangleF(0, 0, viewport.X, viewport.Y),
        };

    /// <summary>
    /// SVG 2 stroke bounding box: a shape's geometry and stroke outline, or for
    /// a container the union of its children's stroke boxes after their
    /// transforms.
    /// </summary>
    private static RectangleF? StrokeBoundingBox(SvgNode node, Vector2 viewport, SvgStyle? style, int depth)
    {
        if (node is SvgNode.Shape shape)
        {
            if (shape.PathFor(viewport) is not { } path)
            {
                return ObjectBoundingBox(node, viewport, depth);
            }

            var bounds = path.Bounds;
            var stroke = style is not null
                ? (Width: style.StrokeWidth, Has: style.Stroke is not null || style.StrokeRef is not null)
                : (Width: node.Declared.StrokeWidth ?? 1f, Has: node.Declared.Stroke is not null);
            if (node.NonScalingStroke || style?.NonScalingStroke == true)
            {
                stroke = default;
            }

            if (stroke.Has && stroke.Width > 0)
            {
                bounds = Pad(bounds, stroke.Width / 2f);
            }

            return bounds;
        }

        if (depth > MaxBoundingBoxDepth
            || node is not (SvgNode.Group { Kind: SvgGroupKind.G or SvgGroupKind.Anchor or SvgGroupKind.Switch } or SvgNode.OuterSvg or SvgNode.Viewport))
        {
            return node is SvgNode.Image or SvgNode.Text ? ObjectBoundingBox(node, viewport, depth) : null;
        }

        var childSize = node is SvgNode.Viewport container ? container.UserSize(viewport) : viewport;
        RectangleF? union = null;
        foreach (var child in node.Children)
        {
            var childStyle = style is not null ? child.StyleUnder(style) : null;
            if (StrokeBoundingBox(child, childSize, childStyle, depth + 1) is not { } bounds)
            {
                continue;
            }

            var transform = LocalTransform(child, childSize, childStyle);
            if (child is SvgNode.Viewport nested)
            {
                transform = NestedViewport(nested, childSize) * transform;
            }

            var mapped = TransformBounds(bounds, transform);
            union = union is { } u ? RectangleF.Union(u, mapped) : mapped;
        }

        return union;
    }

    /// <summary>
    /// SVG 2 §8.10 object bounding box: a shape's geometry bounds, or for a
    /// container the union of its children's boxes after their transforms.
    /// Null when nothing has geometry.
    /// </summary>
    internal static RectangleF? ObjectBoundingBox(SvgNode node, Vector2 viewport, int depth)
    {
        if (node is SvgNode.Shape shape)
        {
            if (shape.PathFor(viewport) is { } path)
            {
                return path.Bounds;
            }

            // A lone point has a position even when there is no drawable segment.
            return shape.Geometry switch
            {
                SvgGeometry.PathData { Start: { } start } => new RectangleF(start.X, start.Y, 0, 0),
                SvgGeometry.Poly { Points: [var point] } => new RectangleF(point.X, point.Y, 0, 0),
                _ => null,
            };
        }

        if (node is SvgNode.Image image)
        {
            var area = ImageArea(image, viewport).Bounds;
            return area.Width > 0 && area.Height > 0 ? area : null;
        }

        if (depth > MaxBoundingBoxDepth || node is not (SvgNode.Group { Kind: SvgGroupKind.G or SvgGroupKind.Anchor or SvgGroupKind.Switch } or SvgNode.OuterSvg or SvgNode.Viewport))
        {
            return null;
        }

        var childSize = node is SvgNode.Viewport container ? container.UserSize(viewport) : viewport;
        RectangleF? union = null;
        foreach (var child in node.Children)
        {
            if (ObjectBoundingBox(child, childSize, depth + 1) is not { } bounds)
            {
                continue;
            }

            var transform = LocalTransform(child, childSize, style: null);
            if (child is SvgNode.Viewport nested)
            {
                transform = NestedViewport(nested, childSize) * transform;
            }

            var mapped = TransformBounds(bounds, transform);
            union = union is { } u ? RectangleF.Union(u, mapped) : mapped;
        }

        return union;
    }

    internal static RectangleF TransformBounds(RectangleF bounds, Matrix3x2 transform)
    {
        if (transform.IsIdentity)
        {
            return bounds;
        }

        var a = Vector2.Transform(new Vector2(bounds.Left, bounds.Top), transform);
        var b = Vector2.Transform(new Vector2(bounds.Right, bounds.Top), transform);
        var c = Vector2.Transform(new Vector2(bounds.Left, bounds.Bottom), transform);
        var d = Vector2.Transform(new Vector2(bounds.Right, bounds.Bottom), transform);
        var min = Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d));
        var max = Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d));
        return RectangleF.FromLTRB(min.X, min.Y, max.X, max.Y);
    }

    /// <summary>The shape outline in local user space, or null for a node that is not a shape.</summary>
    internal static IPath? ShapePath(SvgNode node, Vector2 viewport) => node is SvgNode.Shape shape ? shape.PathFor(viewport) : null;

    /// <summary>
    /// CSS Masking 1 §6: sets <see cref="SvgRenderContext.ClipDevice"/> to the
    /// device region the node's <c>clip-path</c> lets through, intersected with
    /// any enclosing clip. The caller restores the previous region.
    /// </summary>
    private static void PushClipPath(SvgNode node, Matrix3x2 transform, SvgRenderContext ctx)
    {
        if (node.ClipPathRef is not { } id || ctx.Refs.ElementById(id) is not SvgNode.ClipPath clip)
        {
            return;
        }

        ctx.Track(node, clip);
        var objectBox = ObjectBoundingBox(node, ctx.Viewport, depth: 0) ?? RectangleF.Empty;
        var region = ClipPathRegion(clip, ctx.Refs, ctx.Viewport, objectBox, transform, ctx);
        if (region is ClipShape.Empty)
        {
            ctx.ClipDevice = EmptyPath.ClosedPath;
            return;
        }

        var device = Backend.ImageSharpBackend.ToPath(region);
        if (ctx.ClipDevice is { } outer)
        {
            device = device.Clip(BooleanOperation.Intersection, outer);
        }

        ctx.ClipDevice = device;
    }

    // canvas.Save that also clips to the active clip-path region.
    private static void SaveClipped(DrawingCanvas canvas, DrawingOptions options, SvgRenderContext ctx)
    {
        canvas.Save(options);
        if (ctx.ClipDevice is { } clip)
        {
            // Canvas.Clip maps through the active transform, but the region is in device space.
            if (Matrix4x4.Invert(options.Transform, out var toLocal))
            {
                clip = clip.Transform(toLocal);
            }

            canvas.Clip(ClipOperation.Intersection, clip);
        }
    }

    /// <summary>SVG 1.1 §7.9: a nested svg offsets its content by its x and y,
    /// maps its view box, and clips to its width and height.</summary>
    private static void RenderNestedSvg(DrawingCanvas canvas, SvgNode.Viewport viewport, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        float w = viewport.Width?.Resolve(ctx.Viewport.X) ?? ctx.Viewport.X;
        float h = viewport.Height?.Resolve(ctx.Viewport.Y) ?? ctx.Viewport.Y;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        float x = viewport.X?.Resolve(ctx.Viewport.X) ?? 0;
        float y = viewport.Y?.Resolve(ctx.Viewport.Y) ?? 0;
        IPath device = new RectanglePolygon(x, y, w, h).Transform(To4x4(transform));
        if (ctx.ClipDevice is { } outer)
        {
            device = device.Clip(BooleanOperation.Intersection, outer);
        }

        ctx.ClipDevice = device;
        var parentSize = ctx.Viewport;
        ctx.Viewport = viewport.UserSize(parentSize);
        RenderChildren(canvas, viewport, style, NestedViewport(viewport, parentSize) * transform, ctx);
        ctx.Viewport = parentSize;
    }

    /// <summary>A nested svg's own viewport transform: its x and y, then its view box.</summary>
    internal static Matrix3x2 NestedViewport(SvgNode.Viewport viewport, Vector2 outer)
    {
        var inner = Matrix3x2.CreateTranslation(viewport.X?.Resolve(outer.X) ?? 0, viewport.Y?.Resolve(outer.Y) ?? 0);
        if (viewport.ViewBox is { } v)
        {
            var w = viewport.Width?.Resolve(outer.X) ?? outer.X;
            var h = viewport.Height?.Resolve(outer.Y) ?? outer.Y;
            var (sx, sy, tx, ty) = Dom.Svg.SvgViewport.ViewBoxTransform(v, viewport.PreserveAspectRatio, w, h);
            inner = new Matrix3x2((float)sx, 0, 0, (float)sy, (float)tx, (float)ty) * inner;
        }

        return inner;
    }

    private static float DeviceScale(Matrix3x2 m)
    {
        float s = MathF.Sqrt((m.M11 * m.M11) + (m.M12 * m.M12));
        return s <= 0 ? 1f : s;
    }

    /// <summary>
    /// When the node has a <c>filter</c>, <c>mask</c> or blend mode, draws its
    /// content into a device-size layer, applies them, composites the layer and
    /// returns true. False draws the node normally.
    /// </summary>
    private static bool TryRenderWithEffects(DrawingCanvas canvas, SvgNode node, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        var filter = node.FilterRef is { } filterId && ctx.Refs.ElementById(filterId) is SvgNode.Filter f && !ctx.ActiveEffects.Contains(f) ? f : null;
        var mask = node.MaskRef is { } maskId && ctx.Refs.ElementById(maskId) is SvgNode.Mask m && !ctx.ActiveEffects.Contains(m) ? m : null;
        if (filter is not null)
        {
            ctx.Track(node, filter);
        }

        if (mask is not null)
        {
            ctx.Track(node, mask);
        }

        var blend = style.BlendMode;
        if (filter is null && mask is null && blend == BlendMode.Normal)
        {
            return false;
        }

        if (ctx.Cull is not null)
        {
            ctx.NeedsFullDraw = true;
            return true;
        }

        if (ctx.DeviceWidth <= 0 || ctx.DeviceHeight <= 0)
        {
            return false;
        }

        var layer = new Image<Rgba32>(ctx.DeviceWidth, ctx.DeviceHeight, new Rgba32(0, 0, 0, 0));
        // Filter Effects 1 §5: only descendant clips belong to SourceGraphic.
        var clip = ctx.ClipDevice;
        ctx.ClipDevice = null;
        ctx.ActiveEffects.Add(node);
        try
        {
            ctx.Indirect++;
            layer.Mutate(c => c.Paint(lc => RenderContent(lc, node, style, transform, ctx)));
        }
        finally
        {
            ctx.Indirect--;
            ctx.ActiveEffects.Remove(node);
            ctx.ClipDevice = clip;
        }

        try
        {
            if (filter is not null)
            {
                ctx.ActiveEffects.Add(filter);
                Image<Rgba32>? filtered;
                try
                {
                    filtered = ApplyFilter(layer, filter, DeviceScale(transform), () =>
                        ShapePath(node, ctx.Viewport)?.Transform(To4x4(transform)).Bounds
                            ?? new RectangleF(0, 0, ctx.DeviceWidth, ctx.DeviceHeight));
                }
                finally
                {
                    ctx.ActiveEffects.Remove(filter);
                }

                if (filtered is null)
                {
                    layer.Dispose();
                    return false;
                }

                if (!ReferenceEquals(filtered, layer))
                {
                    layer.Dispose();
                    layer = filtered;
                }
            }

            if (mask is not null)
            {
                var region = MaskRegion(node, mask, ctx.Viewport);
                if (region is { Width: <= 0 } or { Height: <= 0 })
                {
                    layer.Dispose();
                    return true;
                }

                ctx.ActiveEffects.Add(mask);
                ctx.ClipDevice = region is { } rect ? new RectanglePolygon(rect).Transform(To4x4(transform)) : null;
                try
                {
                    ApplyMask(layer, mask, style, transform, ctx);
                }
                finally
                {
                    ctx.ClipDevice = clip;
                    ctx.ActiveEffects.Remove(mask);
                }
            }
        }
        catch
        {
            // An effect that fails draws the element without it rather than failing the image.
            layer.Dispose();
            return false;
        }

        SaveClipped(canvas, new DrawingOptions(), ctx);
        if (blend == BlendMode.Normal)
        {
            canvas.DrawImage(layer, new Rectangle(0, 0, ctx.DeviceWidth, ctx.DeviceHeight),
                new RectangleF(0, 0, ctx.DeviceWidth, ctx.DeviceHeight), KnownResamplers.NearestNeighbor);
        }
        else
        {
            BlendOntoCanvas(canvas, layer, blend);
        }

        canvas.Restore();
        ctx.Pending.Add(layer);
        return true;
    }

    private static void BlendOntoCanvas(DrawingCanvas canvas, Image<Rgba32> layer, BlendMode mode)
    {
        var width = layer.Width;
        var height = layer.Height;
        var pixels = new Rgba32[width * height];
        layer.CopyPixelDataTo(pixels);
        canvas.Apply(new RectanglePolygon(0, 0, width, height), c => c.ProcessPixelRowsAsVector4(
            (backdrop, offset) =>
            {
                if (offset.Y < 0 || offset.Y >= height || offset.X < 0 || offset.X >= width)
                {
                    return;
                }

                var count = Math.Min(backdrop.Length, width - offset.X);
                LayerComposite.CompositeRow(mode, pixels.AsSpan((offset.Y * width) + offset.X, count), backdrop[..count]);
            },
            PixelConversionModifiers.Premultiply));
    }

    /// <summary>
    /// Filter Effects 1 §9: runs the filter's primitives over a drawn layer.
    /// Each reads <c>in</c> and <c>in2</c>: <c>SourceGraphic</c>,
    /// <c>SourceAlpha</c>, an earlier <c>result</c>, or the previous output.
    /// Null when no primitive is supported, so the element draws unfiltered.
    /// </summary>
    internal static Image<Rgba32>? ApplyFilter(Image<Rgba32> layer, SvgNode.Filter filter, float scale, Func<RectangleF> floodRegion)
    {
        var results = new Dictionary<string, Image<Rgba32>>(StringComparer.Ordinal);
        var outputs = new List<Image<Rgba32>>();
        Image<Rgba32>? sourceAlpha = null;
        Image<Rgba32>? previous = null;

        Image<Rgba32> Input(string? reference)
        {
            switch (reference)
            {
                case "SourceGraphic":
                    return layer;
                case "SourceAlpha":
                    if (sourceAlpha is null)
                    {
                        sourceAlpha = AlphaOnly(layer);
                        outputs.Add(sourceAlpha);
                    }

                    return sourceAlpha;
                case { Length: > 0 } name when results.TryGetValue(name, out var named):
                    return named;
                default:
                    return previous ?? layer;
            }
        }

        foreach (var child in filter.Children)
        {
            if (child is not SvgNode.FilterPrimitive primitive)
            {
                continue;
            }

            Image<Rgba32>? output = primitive.Effect switch
            {
                SvgFilterEffect.Blur blur => Blur(Input(primitive.In), blur.StdDeviation, scale),
                SvgFilterEffect.Offset offset => Offset(Input(primitive.In), offset, scale),
                SvgFilterEffect.Flood flood => Flood(layer, flood.Color, floodRegion()),
                SvgFilterEffect.Blend blend => Blend(Input(primitive.In), Input(primitive.In2), blend.Mode),
                _ => null,
            };
            if (output is null)
            {
                continue;
            }

            outputs.Add(output);
            previous = output;
            if (primitive.Result is { } result)
            {
                results[result] = output;
            }
        }

        foreach (var image in outputs)
        {
            if (!ReferenceEquals(image, previous))
            {
                image.Dispose();
            }
        }

        return previous;
    }

    private static Image<Rgba32> Blur(Image<Rgba32> input, float deviation, float scale)
    {
        // A blur wider than the layer adds nothing visible, and a huge kernel can stall.
        var sigma = Math.Clamp(deviation * scale, 0f, Math.Max(input.Width, input.Height));
        var output = input.Clone();
        if (sigma > 0.01f)
        {
            try
            {
                LayerBlur.Blur(output, sigma, BlurEdge.Transparent);
            }
            catch
            {
                // The input stays unblurred.
            }
        }

        return output;
    }

    private static Image<Rgba32> Offset(Image<Rgba32> input, SvgFilterEffect.Offset offset, float scale)
    {
        var shifted = new Image<Rgba32>(input.Width, input.Height, new Rgba32(0, 0, 0, 0));
        var dx = MathF.Round(offset.Dx * scale);
        var dy = MathF.Round(offset.Dy * scale);
        if (MathF.Abs(dx) < input.Width && MathF.Abs(dy) < input.Height)
        {
            shifted.Mutate(x => x.DrawImage(input, new Point((int)dx, (int)dy), 1f));
        }

        return shifted;
    }

    private static Image<Rgba32> Flood(Image<Rgba32> layer, Color color, RectangleF region)
    {
        var flood = new Image<Rgba32>(layer.Width, layer.Height, new Rgba32(0, 0, 0, 0));
        flood.Mutate(x => x.Paint(c => c.Fill(Brushes.Solid(color), new RectanglePolygon(region))));
        return flood;
    }

    /// <summary>Filter Effects 1 §15.4 <c>feBlend</c>: the source blended over the backdrop.</summary>
    private static Image<Rgba32> Blend(Image<Rgba32> source, Image<Rgba32> backdrop, BlendMode mode)
    {
        var output = backdrop.Clone();
        LayerComposite.CompositeOnto(output, source, mode);
        return output;
    }

    /// <summary>Filter Effects 1 §9.5 <c>SourceAlpha</c>: black with the source's alpha.</summary>
    private static Image<Rgba32> AlphaOnly(Image<Rgba32> layer)
    {
        var alpha = layer.Clone();
        alpha.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < rows.Height; y++)
            {
                foreach (ref var pixel in rows.GetRowSpan(y))
                {
                    pixel = new Rgba32(0, 0, 0, pixel.A);
                }
            }
        });
        return alpha;
    }

    // CSS Masking 1 §9.1: the default region extends 10% beyond the geometry, excluding stroke.
    private static RectangleF? MaskRegion(SvgNode node, SvgNode.Mask mask, Vector2 viewport)
    {
        bool obb = !mask.UserSpaceUnits;
        var basis = obb ? ObjectBoundingBox(node, viewport, 0) : new RectangleF(0, 0, viewport.X, viewport.Y);
        if (basis is not { } box)
        {
            return null;
        }

        return new RectangleF(
            Coordinate(mask.X, obb, box.X, box.Width) ?? box.X - (0.1f * box.Width),
            Coordinate(mask.Y, obb, box.Y, box.Height) ?? box.Y - (0.1f * box.Height),
            Radius(mask.Width, obb, box.Width) ?? 1.2f * box.Width,
            Radius(mask.Height, obb, box.Height) ?? 1.2f * box.Height);
    }

    /// <summary>SVG 1.1 §14.4: multiplies the layer's alpha by the luminance
    /// times alpha of the mask's content.</summary>
    private static void ApplyMask(Image<Rgba32> layer, SvgNode.Mask mask, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        using var maskLayer = new Image<Rgba32>(layer.Width, layer.Height, new Rgba32(0, 0, 0, 0));
        var maskStyle = new SvgStyle { CurrentColor = style.CurrentColor };
        maskLayer.Mutate(c => c.Paint(mc =>
        {
            ctx.Indirect++;
            try
            {
                RenderChildren(mc, mask, maskStyle, transform, ctx);
            }
            finally
            {
                ctx.Indirect--;
            }
        }));

        int w = layer.Width, h = layer.Height;
        var mk = new byte[w * h * 4];
        maskLayer.CopyPixelDataTo(mk);
        layer.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < h; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < w; x++)
                {
                    int o = ((y * w) + x) * 4;
                    float lum = ((0.2126f * mk[o]) + (0.7152f * mk[o + 1]) + (0.0722f * mk[o + 2])) / 255f;
                    float maskAlpha = lum * (mk[o + 3] / 255f);
                    ref var px = ref row[x];
                    px.A = (byte)Math.Clamp((int)MathF.Round(px.A * maskAlpha), 0, 255);
                }
            }
        });
    }

    private static readonly string[] FallbackFontFamilies = ["Arial", "Helvetica", "Liberation Sans", "DejaVu Sans", "Segoe UI"];

    private static Font ResolveFont(string? families, float size)
    {
        var names = FallbackFontFamilies;
        if (!string.IsNullOrEmpty(families))
        {
            var requested = families.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < requested.Length; i++)
            {
                requested[i] = requested[i].Trim('\'', '"', ' ');
            }

            names = [.. requested, .. FallbackFontFamilies];
        }

        return FontSelector.For(null).Resolve(FontSpec.Default with { Families = names }, size > 0 ? size : 16f);
    }

    /// <summary>Draws a text's runs. Any failure leaves the text unpainted.</summary>
    private static void RenderText(DrawingCanvas canvas, SvgNode.Text text, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        try
        {
            SvgStyle? runStyle = null;
            SvgNode? runOwner = null;
            foreach (var run in TextRuns(text, ctx.Viewport))
            {
                if (!ReferenceEquals(run.Owner, runOwner))
                {
                    runOwner = run.Owner;
                    runStyle = ReferenceEquals(run.Owner, text) ? style : run.Owner.Declared.ApplyTo(style, run.Owner.NonScalingStroke);
                }

                if (!runStyle!.Visible)
                {
                    continue;
                }

                var paths = BloodFonts.Paths(run.Shaped, run.Origin);
                canvas.Save(new DrawingOptions { Transform = To4x4(transform), IntersectionRule = IntersectionRule.NonZero });
                canvas.Fill(Brushes.Solid(runStyle.EffectiveFill() ?? Color.Black), paths);
                canvas.Restore();
            }
        }
        catch
        {
            // Text is best effort: a font or layout failure never breaks the raster.
        }
    }

    /// <summary>The glyph outlines of a text in its user space, laid out as
    /// <see cref="RenderText"/> lays it out; null when it has none.</summary>
    internal static ComplexPolygon? TextOutline(SvgNode.Text text, Vector2 viewport)
    {
        try
        {
            var glyphs = new List<IPath>();
            foreach (var run in TextRuns(text, viewport))
            {
                glyphs.AddRange(BloodFonts.Paths(run.Shaped, run.Origin));
            }

            return glyphs.Count == 0 ? null : new ComplexPolygon(glyphs);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The glyph cells of each text run: its advance box, owned by
    /// the text or tspan that holds the run, in paint order.</summary>
    internal static IEnumerable<(SvgNode Owner, RectangleF Cell)> TextCells(SvgNode.Text text, Vector2 viewport)
    {
        foreach (var run in TextRuns(text, viewport))
        {
            var font = run.Shaped.Font;
            var metrics = font.FontMetrics.HorizontalMetrics;
            var scale = font.Size / font.FontMetrics.UnitsPerEm;
            var ascent = metrics.Ascender * scale;
            var descent = Math.Abs(metrics.Descender * scale);
            yield return (run.Owner, new RectangleF(run.Origin.X, run.Origin.Y - ascent, (float)run.Shaped.Advance, ascent + descent));
        }
    }

    private readonly record struct TextRun(ImageSharpShapedRun Shaped, SvgNode Owner, Vector2 Origin);

    // A first cut of SVG text layout: x and y on the text and its tspans, dx
    // and dy on tspans, one line, XML white space collapsed.
    private static IEnumerable<TextRun> TextRuns(SvgNode.Text text, Vector2 viewport)
    {
        float penX = text.X?.Resolve(viewport.X) ?? 0;
        float penY = text.Y?.Resolve(viewport.Y) ?? 0;
        float size = text.FontSize ?? 16f;
        foreach (var node in text.Children)
        {
            if (node is SvgNode.TextChunk chunk)
            {
                if (Run(chunk.Data, text, size, ref penX, penY) is { } run)
                {
                    yield return run;
                }
            }
            else if (node is SvgNode.TextSpan span && span.Declared.DisplayNone != true)
            {
                penX += span.Dx ?? 0;
                float runY = penY + (span.Dy ?? 0);
                if (span.X?.Resolve(viewport.X) is { } ax)
                {
                    penX = ax;
                }

                if (span.Y?.Resolve(viewport.Y) is { } ay)
                {
                    runY = ay;
                }

                float spanSize = span.FontSize ?? size;
                foreach (var child in span.Children)
                {
                    if (child is SvgNode.TextChunk spanChunk && Run(spanChunk.Data, span, spanSize, ref penX, runY) is { } run)
                    {
                        yield return run;
                    }
                }
            }
        }

        static TextRun? Run(string data, SvgNode owner, float size, ref float penX, float penY)
        {
            data = System.Text.RegularExpressions.Regex.Replace(data, "\\s+", " ");
            if (data.Length == 0 || data == " ")
            {
                return null;
            }

            var font = ResolveFont(owner.FontFamily, size);
            var shaped = ImageSharpTextMeasurer.ShapeRun(data, font, disableKerning: false, letterSpacing: 0);
            var run = new TextRun(shaped, owner, new Vector2(penX, penY));
            penX += (float)shaped.Advance;
            return run;
        }
    }

    /// <summary>
    /// SVG 1.1 §11.6: draws <c>marker-start</c>, <c>-mid</c> and <c>-end</c> at
    /// the vertices of the flattened outline. Mid markers are skipped on
    /// densely flattened curves so a long path cannot draw thousands.
    /// </summary>
    private static void RenderMarkers(DrawingCanvas canvas, IPath? path, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        if (path is null || (style.MarkerStart is null && style.MarkerMid is null && style.MarkerEnd is null))
        {
            return;
        }

        if (ctx.Cull is not null)
        {
            ctx.NeedsFullDraw = true;
            return;
        }

        try
        {
            foreach (var (marker, placement) in MarkerPlacements(path, style, transform, ctx))
            {
                RenderOneMarker(canvas, marker, style, placement, ctx);
            }
        }
        catch
        {
            // Markers are best effort.
        }
    }

    private static IEnumerable<(SvgNode.Marker Marker, Matrix3x2 Placement)> MarkerPlacements(IPath path, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        var pts = new List<PointF>();
        foreach (var sub in path.Flatten())
        {
            foreach (var point in sub.Points.Span)
            {
                pts.Add(point);
            }
        }

        bool doMid = style.MarkerMid is not null && pts.Count <= 200;
        for (int i = 0; i < pts.Count; i++)
        {
            var id = i == 0 ? style.MarkerStart : i == pts.Count - 1 ? style.MarkerEnd : doMid ? style.MarkerMid : null;
            if (id is null || ctx.Refs.ElementById(id) is not SvgNode.Marker marker)
            {
                continue;
            }

            float scale = marker.UserSpaceUnits ? 1f : style.StrokeWidth > 0 ? style.StrokeWidth : 1f;
            var mt = Matrix3x2.CreateTranslation(-(marker.RefX ?? 0), -(marker.RefY ?? 0))
                * Matrix3x2.CreateScale(scale)
                * Matrix3x2.CreateTranslation(pts[i].X, pts[i].Y)
                * transform;
            yield return (marker, mt);
        }
    }

    private static void RenderOneMarker(DrawingCanvas canvas, SvgNode.Marker marker, SvgStyle style, Matrix3x2 mt, SvgRenderContext ctx)
    {
        if (!ctx.ActiveRefs.Add(marker))
        {
            return;
        }

        try
        {
            var markerStyle = new SvgStyle { CurrentColor = style.CurrentColor };
            ctx.Indirect++;
            try
            {
                RenderChildren(canvas, marker, markerStyle, mt, ctx);
            }
            finally
            {
                ctx.Indirect--;
            }
        }
        finally
        {
            ctx.ActiveRefs.Remove(marker);
        }
    }

    // A shape drawn in its own place keeps its painted bounds, which a partial redraw culls by.
    private static void DrawShape(DrawingCanvas canvas, IPath? path, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx, bool strokeOnly,
        SvgNode.Shape owner)
    {
        if (path is null || !style.Visible)
        {
            return;
        }

        if (ctx.Cull is { } cull)
        {
            var reach = Pad(TransformBounds(path.Bounds, transform),
                style.StrokeReach * (style.NonScalingStroke ? ctx.HostScale : DeviceScale(transform)));
            Retain(owner, reach, style, ctx);
            if (!Pad(reach, 2f).IntersectsWith(cull))
            {
                return;
            }
        }
        else if (ctx.RootToDevice is not null)
        {
            Retain(owner, Pad(TransformBounds(path.Bounds, transform),
                style.StrokeReach * (style.NonScalingStroke ? ctx.HostScale : DeviceScale(transform))), style, ctx);
        }

        var fillRule = style.FillEvenOdd ? IntersectionRule.EvenOdd : IntersectionRule.NonZero;

        void PaintFill()
        {
            if (strokeOnly)
            {
                return;
            }

            if (style.FillRef is { } fillId)
            {
                if (ctx.Refs.PaintServerById(fillId) is { } server)
                {
                    ctx.Track(owner, server);
                    if (server is SvgNode.PaintServer.Pattern pattern)
                    {
                        FillWithPattern(canvas, path, pattern, style, transform, ctx);
                    }
                    else if (BuildGradientBrush((SvgNode.PaintServer.Gradient)server, path, transform, ctx) is { } brush)
                    {
                        SaveClipped(canvas, new DrawingOptions { IntersectionRule = fillRule }, ctx);
                        canvas.Fill(brush, path.Transform(To4x4(transform)));
                        canvas.Restore();
                    }
                }
                else if (style.FillFallback is { } fallback && ApplyAlpha(fallback, style.FillOpacity * style.Opacity) is { } fc)
                {
                    ctx.TrackMissing(owner, fillId);
                    SaveClipped(canvas, new DrawingOptions { Transform = To4x4(transform), IntersectionRule = fillRule }, ctx);
                    canvas.Fill(Brushes.Solid(fc), path);
                    canvas.Restore();
                }
                else
                {
                    ctx.TrackMissing(owner, fillId);
                }

                return;
            }

            if (style.EffectiveFill() is { } solid)
            {
                SaveClipped(canvas, new DrawingOptions { Transform = To4x4(transform), IntersectionRule = fillRule }, ctx);
                canvas.Fill(Brushes.Solid(solid), path);
                canvas.Restore();
            }
        }

        void PaintStroke()
        {
            if (style.StrokeRef is { } strokeId)
            {
                if (ctx.Refs.PaintServerById(strokeId) is { } server)
                {
                    ctx.Track(owner, server);
                    if (server is SvgNode.PaintServer.Gradient gradient && style.StrokeWidth > 0
                        && BuildGradientBrush(gradient, path, transform, ctx) is { } brush)
                    {
                        var pen = new SolidPen(new PenOptions(brush, style.StrokeWidth, []) { StrokeOptions = StrokeOptionsOf(style) });
                        SaveClipped(canvas, new DrawingOptions { Transform = To4x4(transform) }, ctx);
                        canvas.Draw(pen, path);
                        canvas.Restore();
                    }
                }
                else
                {
                    ctx.TrackMissing(owner, strokeId);
                }

                return;
            }

            if (style.EffectiveStroke() is not { } stroke || !(style.StrokeWidth > 0))
            {
                return;
            }

            if (style.NonScalingStroke)
            {
                // The outline moves to device space, where the width is host units at the device scale.
                SaveClipped(canvas, new DrawingOptions(), ctx);
                var devicePath = path.Transform(To4x4(transform));
                var deviceWidth = style.StrokeWidth * ctx.HostScale;
                var deviceJoins = DashJoinPath(devicePath, style, deviceWidth);
                canvas.Draw(BuildPen(stroke, style, deviceWidth), devicePath);
                if (deviceJoins is not null)
                {
                    canvas.Fill(Brushes.Solid(stroke), deviceJoins);
                }

                canvas.Restore();
            }
            else
            {
                var joins = DashJoinPath(path, style, style.StrokeWidth);
                SaveClipped(canvas, new DrawingOptions { Transform = To4x4(transform) }, ctx);
                canvas.Draw(BuildPen(stroke, style, style.StrokeWidth), path);
                if (joins is not null)
                {
                    canvas.Fill(Brushes.Solid(stroke), joins);
                }

                canvas.Restore();
            }
        }

        if (style.PaintOrderStrokeFirst)
        {
            PaintStroke();
            PaintFill();
        }
        else
        {
            PaintFill();
            PaintStroke();
        }
    }

    private static StrokeOptions StrokeOptionsOf(SvgStyle style) => new()
    {
        LineCap = style.StrokeLineCap,
        LineJoin = style.StrokeLineJoin,
        MiterLimit = style.StrokeMiterLimit,
    };

    /// <summary>A pen of <paramref name="width"/> with the style's caps, joins,
    /// miter limit and dashes, in the units of <paramref name="width"/>.</summary>
    internal static Pen BuildPen(Color color, SvgStyle style, float width)
    {
        // ImageSharp reads a pen pattern in multiples of the stroke width.
        if (style.StrokeDashArray is { Length: > 0 } dashes && DashPattern(dashes, style.StrokeDashOffset) is var (pattern, offset))
        {
            float unit = width > 0 ? width : 1f;
            for (int i = 0; i < pattern.Length; i++)
            {
                pattern[i] = Math.Max(0.001f, pattern[i]) / unit;
            }

            return new PatternPen(new PenOptions(color, width, pattern, offset / unit) { StrokeOptions = StrokeOptionsOf(style) });
        }

        return new SolidPen(new PenOptions(color, width) { StrokeOptions = StrokeOptionsOf(style) });
    }

    /// <summary>
    /// The join at the start vertex of each closed contour whose dash pattern
    /// runs continuously across the closing segment. ImageSharp dashing splits
    /// a closed contour into open dashes at its start, leaving the outer join
    /// of the wrapping dash unpainted.
    /// </summary>
    private static IPath? DashJoinPath(IPath path, SvgStyle style, float width)
    {
        if (!(width > 0) || style.StrokeDashArray is not { Length: > 0 } dashes
            || DashPattern(dashes, style.StrokeDashOffset) is not var (lengths, offset))
        {
            return null;
        }

        var total = 0f;
        foreach (var length in lengths)
        {
            total += length;
        }

        if (!(total > 0))
        {
            return null;
        }

        PathBuilder? builder = null;
        foreach (var simple in path.Flatten())
        {
            if (!simple.IsClosed)
            {
                continue;
            }

            var points = simple.Points.ToArray();
            if (points.Length < 3)
            {
                continue;
            }

            var perimeter = 0f;
            for (var i = 1; i < points.Length; i++)
            {
                perimeter += Vector2.Distance((Vector2)points[i - 1], (Vector2)points[i]);
            }

            perimeter += Vector2.Distance((Vector2)points[^1], (Vector2)points[0]);
            if (!(perimeter > 0) || !IsDashOn(lengths, total, offset)
                || !IsDashOn(lengths, total, offset + MathF.Max(0, perimeter - 0.001f)))
            {
                continue;
            }

            var origin = (Vector2)points[0];
            var previous = points.Length - 1;
            while (previous > 0 && Vector2.Distance((Vector2)points[previous], origin) < 1e-6f)
            {
                previous--;
            }

            var next = 1;
            while (next < points.Length && Vector2.Distance((Vector2)points[next], origin) < 1e-6f)
            {
                next++;
            }

            if (previous <= 0 || next >= points.Length)
            {
                continue;
            }

            var incoming = Vector2.Normalize(origin - (Vector2)points[previous]);
            var outgoing = Vector2.Normalize((Vector2)points[next] - origin);
            var cross = (incoming.X * outgoing.Y) - (incoming.Y * outgoing.X);
            if (MathF.Abs(cross) < 1e-6f)
            {
                continue;
            }

            var half = width / 2f;
            var normalIn = new Vector2(-incoming.Y, incoming.X);
            var normalOut = new Vector2(-outgoing.Y, outgoing.X);
            var side = cross > 0 ? -1f : 1f;
            var a = origin + (side * half * normalIn);
            var b = origin + (side * half * normalOut);
            builder ??= new PathBuilder();
            builder.StartFigure();
            builder.MoveTo(origin);
            builder.LineTo(a);

            switch (style.StrokeLineJoin)
            {
                case LineJoin.Round:
                    var dot = Vector2.Dot(side * normalIn, side * normalOut);
                    var sweep = MathF.Atan2(cross, dot);
                    var steps = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(sweep) / (MathF.PI / 8f)));
                    for (var i = 1; i < steps; i++)
                    {
                        var angle = sweep * i / steps;
                        var cos = MathF.Cos(angle);
                        var sin = MathF.Sin(angle);
                        var dir = side * normalIn;
                        var rotated = new Vector2((dir.X * cos) - (dir.Y * sin), (dir.X * sin) + (dir.Y * cos));
                        builder.LineTo(origin + (half * rotated));
                    }

                    break;
                case LineJoin.Miter:
                    var delta = b - a;
                    var t = ((delta.X * outgoing.Y) - (delta.Y * outgoing.X)) / cross;
                    var miter = a + (t * incoming);
                    var limit = (float)Math.Max(1, style.StrokeMiterLimit) * half;
                    if (float.IsFinite(t) && Vector2.Distance(miter, origin) <= limit + 1e-4f)
                    {
                        builder.LineTo(miter);
                    }

                    break;
            }

            builder.LineTo(b);
            builder.CloseFigure();
        }

        return builder?.Build();
    }

    private static bool IsDashOn(float[] lengths, float total, float phase)
    {
        phase %= total;
        if (phase < 0)
        {
            phase += total;
        }

        for (var i = 0; i < lengths.Length; i += 2)
        {
            if (phase < lengths[i])
            {
                return true;
            }

            phase -= lengths[i];
            if (i + 1 < lengths.Length)
            {
                if (phase < lengths[i + 1])
                {
                    return false;
                }

                phase -= lengths[i + 1];
            }
        }

        return false;
    }

    /// <summary>
    /// [Spec] SVG 2 §13.5.6: the dash lengths in user units, repeated once when
    /// odd in count, and the offset into them, wrapped into one period. Null
    /// when every length is zero, which strokes solid.
    /// </summary>
    internal static (float[] Lengths, float Offset)? DashPattern(float[] dashes, float offset)
    {
        var lengths = dashes.Length % 2 == 0 ? dashes.ToArray() : [.. dashes, .. dashes];
        var total = 0f;
        foreach (var d in lengths)
        {
            total += d;
        }

        if (!(total > 0))
        {
            return null;
        }

        var into = float.IsFinite(offset) ? offset % total : 0;
        return (lengths, into < 0 ? into + total : into);
    }

    /// <summary>Returns the tile size in device pixels and the map from pattern content to tile pixels.</summary>
    private static (int Width, int Height, Matrix3x2 Placement)? PatternTile(IPath path, SvgNode.PaintServer.Pattern pattern,
        Matrix3x2 transform, SvgRenderContext ctx)
    {
        if (ctx.RefDepth >= MaxRefDepth || pattern.Width is not > 0 || pattern.Height is not > 0)
        {
            return null;
        }

        var obb = pattern.BoundingBoxUnits;
        RectangleF bbox = obb ? GetPathBounds(path) : default;
        float tileW = pattern.Width.Value * (obb ? bbox.Width : 1);
        float tileH = pattern.Height.Value * (obb ? bbox.Height : 1);
        float scale = DeviceScale(transform);
        int tilePxW = Math.Clamp((int)MathF.Ceiling(tileW * scale), 1, MaxTileDimension);
        int tilePxH = Math.Clamp((int)MathF.Ceiling(tileH * scale), 1, MaxTileDimension);
        float patternX = pattern.X ?? 0;
        float patternY = pattern.Y ?? 0;
        if (obb)
        {
            patternX = bbox.X + (patternX * bbox.Width);
            patternY = bbox.Y + (patternY * bbox.Height);
        }

        var tileTransform = Matrix3x2.CreateTranslation(-patternX, -patternY) * Matrix3x2.CreateScale(scale);
        return (tilePxW, tilePxH, tileTransform);
    }

    private static void FillWithPattern(DrawingCanvas canvas, IPath path, SvgNode.PaintServer.Pattern pattern, SvgStyle style, Matrix3x2 transform,
        SvgRenderContext ctx)
    {
        if (ctx.RefDepth >= MaxRefDepth || pattern.Width is not > 0 || pattern.Height is not > 0)
        {
            return;
        }

        var obb = pattern.BoundingBoxUnits;
        RectangleF bbox = obb ? GetPathBounds(path) : default;
        float tileW = pattern.Width.Value * (obb ? bbox.Width : 1);
        float tileH = pattern.Height.Value * (obb ? bbox.Height : 1);
        if (!(tileW > 0) || !(tileH > 0))
        {
            return;
        }

        float patternX = pattern.X ?? 0;
        float patternY = pattern.Y ?? 0;
        if (obb)
        {
            patternX = bbox.X + (patternX * bbox.Width);
            patternY = bbox.Y + (patternY * bbox.Height);
        }

        var patternTransform = pattern.PatternTransform is { } patternMatrix
            ? SvgElementTransform.ToRaster(patternMatrix) : Matrix3x2.Identity;
        var patternToDevice = patternTransform * transform;
        if (!Matrix3x2.Invert(patternToDevice, out _))
        {
            return;
        }

        float scaleX = MathF.Sqrt((patternToDevice.M11 * patternToDevice.M11) + (patternToDevice.M12 * patternToDevice.M12));
        float scaleY = MathF.Sqrt((patternToDevice.M21 * patternToDevice.M21) + (patternToDevice.M22 * patternToDevice.M22));
        float scale = MathF.Max(scaleX, scaleY);
        if (!(scale > 0) || !float.IsFinite(scale))
        {
            scale = 1f;
        }

        int tilePxW = Math.Clamp((int)MathF.Ceiling(tileW * scale), 1, MaxTileDimension);
        int tilePxH = Math.Clamp((int)MathF.Ceiling(tileH * scale), 1, MaxTileDimension);
        var tileTransform = Matrix3x2.CreateTranslation(-patternX, -patternY)
            * Matrix3x2.CreateScale(tilePxW / tileW, tilePxH / tileH);
        var contentStyle = new SvgStyle { CurrentColor = style.CurrentColor };

        // The brush samples the tile after this returns, so it lives until the draw ends.
        var tile = new Image<Rgba32>(tilePxW, tilePxH, new Rgba32(0, 0, 0, 0));
        ctx.Pending.Add(tile);
        if (!ctx.ActiveRefs.Add(pattern))
        {
            return;
        }

        ctx.RefDepth++;
        ctx.Indirect++;
        var savedClip = ctx.ClipDevice;
        ctx.ClipDevice = null;
        try
        {
            tile.Mutate(c => c.Paint(tileCanvas => RenderChildren(tileCanvas, pattern, contentStyle, tileTransform, ctx)));
        }
        finally
        {
            ctx.ClipDevice = savedClip;
            ctx.Indirect--;
            ctx.RefDepth--;
            ctx.ActiveRefs.Remove(pattern);
        }

        var brush = new SvgPatternBrush(tile, patternToDevice, new Vector2(patternX, patternY), new Vector2(tileW, tileH));
        SaveClipped(canvas, new DrawingOptions { IntersectionRule = style.FillEvenOdd ? IntersectionRule.EvenOdd : IntersectionRule.NonZero }, ctx);
        canvas.Fill(brush, path.Transform(To4x4(transform)));
        canvas.Restore();
    }

    /// <summary>
    /// SVG 1.1 §13: a gradient brush in device space, with
    /// <c>gradientUnits</c>, <c>gradientTransform</c>, <c>spreadMethod</c> and
    /// stops inherited through <c>href</c>. Null when there are no stops.
    /// </summary>
    private static Brush? BuildGradientBrush(SvgNode.PaintServer.Gradient gradient, IPath path, Matrix3x2 transform, SvgRenderContext ctx)
    {
        var stops = CollectGradientStops(StopsOf(gradient, ctx));
        if (stops.Length < 1)
        {
            return null;
        }

        if (stops.Length == 1)
        {
            stops = [stops[0], stops[0]];
        }

        var repetition = Chain(gradient, ctx, static g => g.Spread) ?? GradientRepetitionMode.None;
        var obb = Chain(gradient, ctx, static g => g.BoundingBoxUnits) ?? true;
        var gradTransform = SvgElementTransform.About(Chain(gradient, ctx, static g => g.GradientTransform) ?? TransformMatrix.Identity, 0, 0);
        var bbox = GetPathBounds(path);

        // The device-space path is filled, so the gradient maps through gradientTransform and then the element's transform.
        var toDevice = gradTransform * transform;
        if (gradient is SvgNode.PaintServer.Gradient.Linear)
        {
            // SVG 1.1 §13.4.2 defaults: x1=0% y1=0% x2=100% y2=0%.
            float x1 = Coordinate(Chain(gradient, ctx, static g => (g as SvgNode.PaintServer.Gradient.Linear)?.X1), obb, bbox.X, bbox.Width) ?? (obb ? bbox.X : 0);
            float y1 = Coordinate(Chain(gradient, ctx, static g => (g as SvgNode.PaintServer.Gradient.Linear)?.Y1), obb, bbox.Y, bbox.Height) ?? (obb ? bbox.Y : 0);
            float x2 = Coordinate(Chain(gradient, ctx, static g => (g as SvgNode.PaintServer.Gradient.Linear)?.X2), obb, bbox.X, bbox.Width) ?? (obb ? bbox.X + bbox.Width : bbox.Width);
            float y2 = Coordinate(Chain(gradient, ctx, static g => (g as SvgNode.PaintServer.Gradient.Linear)?.Y2), obb, bbox.Y, bbox.Height) ?? (obb ? bbox.Y : 0);
            var p1 = Vector2.Transform(new Vector2(x1, y1), toDevice);
            var p2 = Vector2.Transform(new Vector2(x2, y2), toDevice);
            if (MathF.Abs(p2.X - p1.X) < 0.001f && MathF.Abs(p2.Y - p1.Y) < 0.001f)
            {
                return Brushes.Solid(stops[^1].Color);
            }

            return new LinearGradientBrush(new PointF(p1.X, p1.Y), new PointF(p2.X, p2.Y), repetition, stops);
        }

        // SVG 1.1 §13.4.3 defaults: cx=50% cy=50% r=50%.
        float cx = Coordinate(Chain(gradient, ctx, static g => (g as SvgNode.PaintServer.Gradient.Radial)?.Cx), obb, bbox.X, bbox.Width) ?? (bbox.X + (bbox.Width * 0.5f));
        float cy = Coordinate(Chain(gradient, ctx, static g => (g as SvgNode.PaintServer.Gradient.Radial)?.Cy), obb, bbox.Y, bbox.Height) ?? (bbox.Y + (bbox.Height * 0.5f));
        float r = Radius(Chain(gradient, ctx, static g => (g as SvgNode.PaintServer.Gradient.Radial)?.R), obb,
            MathF.Sqrt((bbox.Width * bbox.Width) + (bbox.Height * bbox.Height)) * 0.5f) ?? (MathF.Min(bbox.Width, bbox.Height) * 0.5f);
        var pc = Vector2.Transform(new Vector2(cx, cy), toDevice);
        float rs = MathF.Sqrt((toDevice.M11 * toDevice.M11) + (toDevice.M12 * toDevice.M12));
        if (rs > 0)
        {
            r *= rs;
        }

        if (r <= 0)
        {
            return Brushes.Solid(stops[^1].Color);
        }

        return new RadialGradientBrush(new PointF(pc.X, pc.Y), r, repetition, stops);
    }

    // A gradient coordinate: in objectBoundingBox units a fraction of the box, else user units.
    private static float? Coordinate(SvgLength? value, bool obb, float origin, float size) => value switch
    {
        null => null,
        { Percent: true } pct => obb ? origin + (pct.Value / 100f * size) : pct.Value / 100f * size,
        { } raw => obb ? origin + (raw.Value * size) : raw.Value,
    };

    // A gradient radius: in objectBoundingBox units a fraction of the reference length.
    private static float? Radius(SvgLength? value, bool obb, float reference) => value switch
    {
        null => null,
        { Percent: true } pct => pct.Value / 100f * reference,
        { } raw => obb ? raw.Value * reference : raw.Value,
    };

    /// <summary>SVG 1.1 §13.2.3: a gradient attribute the gradient leaves
    /// out comes from the gradient its <c>href</c> names, up to 10 hops.</summary>
    private static T? Chain<T>(SvgNode.PaintServer.Gradient gradient, SvgRenderContext ctx, Func<SvgNode.PaintServer.Gradient, T?> pick)
        where T : struct
    {
        var current = gradient;
        for (var hop = 0; hop < 10; hop++)
        {
            if (pick(current) is { } value)
            {
                return value;
            }

            if (current.Href is not { } href || ctx.Refs.PaintServerById(href) is not SvgNode.PaintServer.Gradient next)
            {
                break;
            }

            ctx.Track(gradient, next);
            current = next;
        }

        return null;
    }

    // The gradient whose stops apply: the first along the href chain that has any.
    private static SvgNode StopsOf(SvgNode.PaintServer.Gradient gradient, SvgRenderContext ctx)
    {
        SvgNode current = gradient;
        for (var hop = 0; hop < 10; hop++)
        {
            foreach (var child in current.Children)
            {
                if (child is SvgNode.Stop)
                {
                    return current;
                }
            }

            if (current is not SvgNode.PaintServer.Gradient { Href: { } href } || ctx.Refs.PaintServerById(href) is not { } next)
            {
                break;
            }

            ctx.Track(gradient, next);
            current = next;
        }

        return current;
    }

    // SVG 1.1 §13.2.4: offsets never decrease.
    private static ColorStop[] CollectGradientStops(SvgNode gradient)
    {
        var result = new List<ColorStop>();
        float? previous = null;
        foreach (var child in gradient.Children)
        {
            if (child is not SvgNode.Stop stop)
            {
                continue;
            }

            var offset = previous is { } p && stop.Offset < p ? p : stop.Offset;
            previous = offset;
            result.Add(new ColorStop(offset, stop.Color));
        }

        return [.. result];
    }

    /// <summary>A path's bounds in its own space, at least 1 unit on each axis.</summary>
    internal static RectangleF GetPathBounds(IPath path)
    {
        var b = path.Bounds;
        return new RectangleF(b.Left, b.Top, b.Width <= 0 ? 1f : b.Width, b.Height <= 0 ? 1f : b.Height);
    }

    internal static Matrix4x4 To4x4(Matrix3x2 m) => new(
        m.M11, m.M12, 0f, 0f,
        m.M21, m.M22, 0f, 0f,
        0f, 0f, 1f, 0f,
        m.M31, m.M32, 0f, 1f);

    private static Color? ApplyAlpha(Color c, float alphaScale)
    {
        var px = c.ToPixel<Rgba32>();
        float a = px.A / 255f * Math.Clamp(alphaScale, 0f, 1f);
        if (a <= 0f)
        {
            return null;
        }

        px.A = (byte)Math.Clamp((int)Math.Round(a * 255f), 0, 255);
        return Color.FromPixel(px);
    }

    internal static RectangleF Pad(RectangleF rect, float pad)
        => new(rect.X - pad, rect.Y - pad, rect.Width + (2 * pad), rect.Height + (2 * pad));

    // Keeps a shape's painted device bounds in root user space for later
    // partial redraws. Only a shape that paints inside them qualifies: a
    // non-scaling stroke's reach depends on the raster scale, and markers and
    // effects reach past the outline.
    private static void Retain(SvgNode.Shape owner, RectangleF device, SvgStyle style, SvgRenderContext ctx)
    {
        if (ctx.Indirect != 0 || ctx.ActiveEffects.Count != 0 || style.NonScalingStroke
            || style.MarkerStart is not null || style.MarkerMid is not null || style.MarkerEnd is not null
            || ctx.RootToDevice is not { } rootToDevice || !Matrix3x2.Invert(rootToDevice, out var deviceToRoot))
        {
            return;
        }

        owner.Retained = new SvgRetainedBounds(TransformBounds(device, deviceToRoot), ctx.Viewport);
    }
}
