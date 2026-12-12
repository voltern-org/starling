// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.Fonts;
using Starling.Css.Transforms;
using Starling.Paint.Compositing;
using Starling.Paint.DisplayList;
using Starling.Paint.Vello;

namespace Starling.Paint.Svg;

/// <summary>
/// Draws a retained SVG render tree with Vello. Both the SVG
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
        => RenderElement(canvas, root, rootStyle, rootTransform, ctx);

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
        var transform = LocalTransform(node, ctx.Viewport) * parentTransform;

        var savedClip = ctx.ClipDevice;
        PushClipPath(node, transform, ctx);
        try
        {
            if (!ctx.ActiveEffects.Contains(node) && TryRenderWithEffects(canvas, node, style, transform, ctx))
            {
                return;
            }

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
        finally
        {
            ctx.ClipDevice = savedClip;
        }
    }

    private static void RenderGroupWithOpacity(DrawingCanvas canvas, SvgNode group, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        canvas.SaveLayer(Math.Clamp(style.GroupOpacity, 0f, 1f));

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
    /// CSS Transforms 1 §7: the element's local transform about its
    /// <c>transform-origin</c>, which defaults to 0 0 for SVG elements, in its
    /// <c>transform-box</c> reference box.
    /// </summary>
    internal static Matrix3x2 LocalTransform(SvgNode node, Vector2 viewport)
    {
        RectangleF? reference = null;
        TransformMatrix local;
        switch (node.Transform)
        {
            case SvgTransform.Css { List: var list }:
                reference = ReferenceBox(node, viewport);
                local = list.ToMatrix(new TransformContext(reference.Value.Width, reference.Value.Height));
                break;
            case SvgTransform.Attribute { Matrix: var matrix }:
                local = matrix;
                break;
            default:
                return Matrix3x2.Identity;
        }

        if (local.IsIdentity)
        {
            return Matrix3x2.Identity;
        }

        var box = reference ?? ReferenceBox(node, viewport);
        var (originX, originY, _) = node.TransformOrigin is null ? (0d, 0d, 0d) : TransformOrigin.Resolve(node.TransformOrigin, box.Width, box.Height);
        return SvgElementTransform.About(local, box.X + originX, box.Y + originY);
    }

    /// <summary>The <c>transform-box</c> reference box in user space: the
    /// nearest viewport, or the object bounding box without the stroke.</summary>
    private static RectangleF ReferenceBox(SvgNode node, Vector2 viewport)
        => node.TransformBoxIsObject
            ? ObjectBoundingBox(node, viewport, depth: 0) ?? RectangleF.Empty
            : new RectangleF(0, 0, viewport.X, viewport.Y);

    /// <summary>
    /// SVG 2 §8.10 object bounding box: a shape's geometry bounds, or for a
    /// container the union of its children's boxes after their transforms.
    /// Null when nothing has geometry.
    /// </summary>
    internal static RectangleF? ObjectBoundingBox(SvgNode node, Vector2 viewport, int depth)
    {
        if (node is SvgNode.Shape shape)
        {
            return shape.PathFor(viewport) is { } path ? GetPathBounds(path) : null;
        }

        if (depth > MaxBoundingBoxDepth || node is not (SvgNode.Group { Kind: SvgGroupKind.G or SvgGroupKind.Anchor or SvgGroupKind.Switch } or SvgNode.OuterSvg or SvgNode.Viewport))
        {
            return null;
        }

        RectangleF? union = null;
        foreach (var child in node.Children)
        {
            if (ObjectBoundingBox(child, viewport, depth + 1) is not { } bounds)
            {
                continue;
            }

            var mapped = TransformBounds(bounds, LocalTransform(child, viewport));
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
    internal static VectorPath? ShapePath(SvgNode node, Vector2 viewport) => node is SvgNode.Shape shape ? shape.PathFor(viewport) : null;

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

        var device = Backend.VelloBackend.ToPath(region);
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

            canvas.Clip(clip);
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
        VectorPath device = new RectanglePolygon(x, y, w, h).Transform(To4x4(transform));
        if (ctx.ClipDevice is { } outer)
        {
            device = device.Clip(BooleanOperation.Intersection, outer);
        }

        ctx.ClipDevice = device;
        RenderChildren(canvas, viewport, style, NestedViewport(viewport, ctx.Viewport) * transform, ctx);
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

        using var source = new RasterSurface(ctx.DeviceWidth, ctx.DeviceHeight);
        ctx.ActiveEffects.Add(node);
        try
        {
            // Drawn for its effect, the node resolves a fresh style and keeps no bounds.
            ctx.Indirect++;
            source.Paint(lc => RenderElement(lc, node, style, transform, ctx));
        }
        finally
        {
            ctx.Indirect--;
            ctx.ActiveEffects.Remove(node);
        }

        RasterSurface? filtered = null;
        try
        {
            if (filter is not null)
            {
                ctx.ActiveEffects.Add(filter);
                try
                {
                    filtered = ApplyFilter(source, filter, node, transform, ctx);
                }
                finally
                {
                    ctx.ActiveEffects.Remove(filter);
                }

                if (filtered is null)
                {
                    return false;
                }
            }

            if (mask is not null)
            {
                ctx.ActiveEffects.Add(mask);
                try
                {
                    ApplyMask(filtered ?? source, mask, style, transform, ctx);
                }
                finally
                {
                    ctx.ActiveEffects.Remove(mask);
                }
            }
        }
        catch
        {
            // An effect that fails draws the element without it rather than failing the image.
            filtered?.Dispose();
            return false;
        }

        using (filtered)
        {
            var layer = filtered ?? source;
            if (blend == BlendMode.Normal)
            {
                canvas.DrawImage(layer, layer.Bounds, new RectangleF(0, 0, layer.Width, layer.Height));
            }
            else
            {
                canvas.Save(new DrawingOptions { Transform = Matrix4x4.Identity });
                canvas.Apply(new RectanglePolygon(0, 0, layer.Width, layer.Height),
                    backdrop => LayerComposite.CompositeOnto(backdrop, layer, blend));
                canvas.Restore();
            }
        }

        return true;
    }

    /// <summary>
    /// Filter Effects 1 §9: runs the filter's primitives over a drawn layer.
    /// Each reads <c>in</c> and <c>in2</c>: <c>SourceGraphic</c>,
    /// <c>SourceAlpha</c>, an earlier <c>result</c>, or the previous output.
    /// Null when no primitive is supported, so the element draws unfiltered.
    /// </summary>
    private static RasterSurface? ApplyFilter(RasterSurface layer, SvgNode.Filter filter, SvgNode node, Matrix3x2 transform, SvgRenderContext ctx)
    {
        float scale = DeviceScale(transform);
        var results = new Dictionary<string, RasterSurface>(StringComparer.Ordinal);
        var outputs = new List<RasterSurface>();
        RasterSurface? sourceAlpha = null;
        RasterSurface? previous = null;

        RasterSurface Input(string? reference)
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

            RasterSurface? output = primitive.Effect switch
            {
                SvgFilterEffect.Blur blur => Blur(Input(primitive.In), blur.StdDeviation, scale),
                SvgFilterEffect.Offset offset => Offset(Input(primitive.In), offset, scale),
                SvgFilterEffect.Flood flood => Flood(layer, flood.Color, node, transform, ctx),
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

    private static RasterSurface Blur(RasterSurface input, float deviation, float scale)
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

    private static RasterSurface Offset(RasterSurface input, SvgFilterEffect.Offset offset, float scale)
    {
        var shifted = new RasterSurface(input.Width, input.Height);
        shifted.DrawImage(input, new Point((int)MathF.Round(offset.Dx * scale), (int)MathF.Round(offset.Dy * scale)), 1f);
        return shifted;
    }

    private static RasterSurface Flood(RasterSurface layer, Color color, SvgNode node, Matrix3x2 transform, SvgRenderContext ctx)
    {
        var region = ShapePath(node, ctx.Viewport) is { } path
            ? path.Transform(To4x4(transform)).Bounds
            : new RectangleF(0, 0, ctx.DeviceWidth, ctx.DeviceHeight);
        var flood = new RasterSurface(layer.Width, layer.Height);
        flood.Paint(c => c.Fill(Brushes.Solid(color), new RectanglePolygon(region)));
        return flood;
    }

    /// <summary>Filter Effects 1 §15.4 <c>feBlend</c>: the source blended over the backdrop.</summary>
    private static RasterSurface Blend(RasterSurface source, RasterSurface backdrop, BlendMode mode)
    {
        var output = backdrop.Clone();
        LayerComposite.CompositeOnto(output, source, mode);
        return output;
    }

    /// <summary>Filter Effects 1 §9.5 <c>SourceAlpha</c>: black with the source's alpha.</summary>
    private static RasterSurface AlphaOnly(RasterSurface layer)
    {
        var alpha = layer.Clone();
        for (var y = 0; y < alpha.Height; y++)
        {
            foreach (ref var pixel in alpha.Row(y))
            {
                pixel = new Rgba32(0, 0, 0, pixel.A);
            }
        }

        return alpha;
    }

    /// <summary>SVG 1.1 §14.4: multiplies the layer's alpha by the luminance
    /// times alpha of the mask's content.</summary>
    private static void ApplyMask(RasterSurface layer, SvgNode.Mask mask, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        using var maskLayer = new RasterSurface(layer.Width, layer.Height);
        var maskStyle = new SvgStyle { CurrentColor = style.CurrentColor };
        maskLayer.Paint(mc =>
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
        });

        for (var y = 0; y < layer.Height; y++)
        {
            var row = layer.Row(y);
            var maskRow = maskLayer.Row(y);
            for (var x = 0; x < row.Length; x++)
            {
                var m = maskRow[x];
                float lum = ((0.2126f * m.R) + (0.7152f * m.G) + (0.0722f * m.B)) / 255f;
                float maskAlpha = lum * (m.A / 255f);
                ref var px = ref row[x];
                px.A = (byte)Math.Clamp((int)MathF.Round(px.A * maskAlpha), 0, 255);
            }
        }
    }

    private static readonly string[] FallbackFontFamilies = ["Arial", "Helvetica", "Liberation Sans", "DejaVu Sans", "Segoe UI"];

    /// <summary>The first family of the declared list that the system has and
    /// the font library can read, at <paramref name="size"/>, else a common fallback.</summary>
    private static Font ResolveFont(string? families, float size)
    {
        if (size <= 0)
        {
            size = 16f;
        }

        if (families is not null)
        {
            foreach (var name in families.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (TryGetLoadableSystemFamily(name.Trim('\'', '"', ' '), out var family))
                {
                    return family.CreateFont(size, FontStyle.Regular);
                }
            }
        }

        foreach (var name in FallbackFontFamilies)
        {
            if (TryGetLoadableSystemFamily(name, out var family))
            {
                return family.CreateFont(size, FontStyle.Regular);
            }
        }

        foreach (var family in SystemFonts.Families)
        {
            if (LoadableFontFaces.CanLoad(family, FontStyle.Regular))
            {
                return family.CreateFont(size, FontStyle.Regular);
            }
        }

        return SystemFonts.Families.First().CreateFont(size, FontStyle.Regular);
    }

    private static bool TryGetLoadableSystemFamily(string name, out FontFamily family)
        => SystemFonts.TryGet(name, out family) && LoadableFontFaces.CanLoad(family, FontStyle.Regular);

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

                canvas.Save(new DrawingOptions { Transform = To4x4(transform) });
                canvas.DrawText(new TextBlock(run.Text, run.Options), run.Origin, -1, Brushes.Solid(runStyle.EffectiveFill() ?? Color.Black), null);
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
            var glyphs = new List<VectorPath>();
            foreach (var run in TextRuns(text, viewport))
            {
                var outline = TextPathRenderer.Outline(new TextBlock(run.Text, run.Options), run.Origin);
                if (!outline.Commands.IsEmpty)
                {
                    glyphs.Add(outline);
                }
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
            var advance = TextMeasurer.MeasureAdvance(run.Text, new TextOptions(run.Options) { Origin = Vector2.Zero });
            yield return (run.Owner, new RectangleF(run.Origin.X, run.Origin.Y, advance.Width, advance.Height));
        }
    }

    private readonly record struct TextRun(string Text, SvgNode Owner, TextOptions Options, PointF Origin);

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
            var options = new TextOptions(font) { FontFallbackResolver = FontLookup.SystemFallback };

            // SVG y is the baseline; SixLabors.Fonts lays out from the top, so lift by the ascent.
            float ascent = font.FontMetrics.HorizontalMetrics.Ascender / (float)font.FontMetrics.UnitsPerEm * font.Size;
            var run = new TextRun(data, owner, options, new PointF(penX, penY - ascent));
            penX += TextMeasurer.MeasureAdvance(data, options).Width;
            return run;
        }
    }

    /// <summary>
    /// SVG 1.1 §11.6: draws <c>marker-start</c>, <c>-mid</c> and <c>-end</c> at
    /// the vertices of the flattened outline. Mid markers are skipped on
    /// densely flattened curves so a long path cannot draw thousands.
    /// </summary>
    private static void RenderMarkers(DrawingCanvas canvas, VectorPath? path, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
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
                if (id is not null)
                {
                    RenderOneMarker(canvas, id, pts[i], style, transform, ctx);
                }
            }
        }
        catch
        {
            // Markers are best effort.
        }
    }

    private static void RenderOneMarker(DrawingCanvas canvas, string markerId, PointF point, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx)
    {
        if (ctx.Refs.ElementById(markerId) is not SvgNode.Marker marker || !ctx.ActiveRefs.Add(marker))
        {
            return;
        }

        try
        {
            float scale = marker.UserSpaceUnits ? 1f : style.StrokeWidth > 0 ? style.StrokeWidth : 1f;
            var mt = Matrix3x2.CreateTranslation(-(marker.RefX ?? 0), -(marker.RefY ?? 0))
                * Matrix3x2.CreateScale(scale)
                * Matrix3x2.CreateTranslation(point.X, point.Y)
                * transform;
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
    private static void DrawShape(DrawingCanvas canvas, VectorPath? path, SvgStyle style, Matrix3x2 transform, SvgRenderContext ctx, bool strokeOnly,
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
                        var pen = new Pen(brush, style.StrokeWidth, [], 0) { StrokeOptions = StrokeOptionsOf(style) };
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
                canvas.Draw(BuildPen(stroke, style, style.StrokeWidth * ctx.HostScale), path.Transform(To4x4(transform)));
                canvas.Restore();
            }
            else
            {
                SaveClipped(canvas, new DrawingOptions { Transform = To4x4(transform) }, ctx);
                canvas.Draw(BuildPen(stroke, style, style.StrokeWidth), path);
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
        // Pen patterns use multiples of the stroke width.
        if (style.StrokeDashArray is { Length: > 0 } dashes && DashPattern(dashes, style.StrokeDashOffset) is var (pattern, offset))
        {
            float unit = width > 0 ? width : 1f;
            for (int i = 0; i < pattern.Length; i++)
            {
                pattern[i] = Math.Max(0.001f, pattern[i]) / unit;
            }

            return new Pen(Brushes.Solid(color), width, pattern, offset / unit) { StrokeOptions = StrokeOptionsOf(style) };
        }

        return Pens.Solid(color, width) with { StrokeOptions = StrokeOptionsOf(style) };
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

    /// <summary>
    /// Paints the shape with a <c>&lt;pattern&gt;</c>: one tile drawn at the
    /// shape's device scale and repeated. A tile without a positive width and
    /// height paints nothing.
    /// </summary>
    private static void FillWithPattern(DrawingCanvas canvas, VectorPath path, SvgNode.PaintServer.Pattern pattern, SvgStyle style, Matrix3x2 transform,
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
        var contentStyle = new SvgStyle { CurrentColor = style.CurrentColor };

        if (!ctx.ActiveRefs.Add(pattern))
        {
            return;
        }

        using var tile = new RasterSurface(tilePxW, tilePxH);
        ctx.RefDepth++;
        ctx.Indirect++;
        try
        {
            tile.Paint(tileCanvas => RenderChildren(tileCanvas, pattern, contentStyle, tileTransform, ctx));
        }
        finally
        {
            ctx.Indirect--;
            ctx.RefDepth--;
            ctx.ActiveRefs.Remove(pattern);
        }

        SaveClipped(canvas, new DrawingOptions { IntersectionRule = style.FillEvenOdd ? IntersectionRule.EvenOdd : IntersectionRule.NonZero }, ctx);
        canvas.Fill(new PatternBrush(tile), path.Transform(To4x4(transform)));
        canvas.Restore();
    }

    /// <summary>
    /// SVG 1.1 §13: a gradient brush in device space, with
    /// <c>gradientUnits</c>, <c>gradientTransform</c>, <c>spreadMethod</c> and
    /// stops inherited through <c>href</c>. Null when there are no stops.
    /// </summary>
    private static Brush? BuildGradientBrush(SvgNode.PaintServer.Gradient gradient, VectorPath path, Matrix3x2 transform, SvgRenderContext ctx)
    {
        var stops = CollectGradientStops(StopsOf(gradient, ctx));
        if (stops.Length < 1)
        {
            return null;
        }

        if (stops.Length == 1)
        {
            return Brushes.Solid(stops[0].Color);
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

            return new LinearGradientBrush(p1, p2, repetition, stops);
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

        return new RadialGradientBrush(pc, r, repetition, stops);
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
    internal static RectangleF GetPathBounds(VectorPath path)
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
        var px = c.Pixel;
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
