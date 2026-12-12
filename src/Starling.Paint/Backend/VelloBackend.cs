using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using SixLabors.Fonts;
using Starling.Paint.Vello;
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Paint.Compositing;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using LayoutRect = Starling.Layout.Rect;
using LayoutSize = Starling.Layout.Size;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.Backend;

internal sealed partial class VelloBackend : IPaintBackend
{
    // Largest offscreen layer (or visible part of one) a single item may
    // rasterize: 64M px, 256 MB of RGBA.
    private const long MaxLayerPixels = 64L * 1024 * 1024;

    // Keeps whole-layer sizes inside int arithmetic even when only a small
    // window of the layer is rasterized.
    private const double MaxLayerAxisPixels = 1 << 29;
    private readonly FontSelector _fontSelector;

    public VelloBackend(FontResolver fonts, FontFaceRegistry? webFonts)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        _fontSelector = FontSelector.For(webFonts);
    }

    /// <summary>
    /// Rasters that outlive a frame. A backend made for one frame takes its
    /// owner's caches so the next frame reuses the rasters.
    /// </summary>
    // Made on first use: a backend that takes its owner's caches does not build its own.
    internal PaintCaches Caches
    {
        get => _caches ??= new PaintCaches();
        init => _caches = value;
    }

    private PaintCaches? _caches;

    private BackgroundTileCache BackgroundTiles => Caches.BackgroundTiles;

    public string Name => "vello-cpu";

    public RenderedBitmap Render(PaintList list, LayoutSize viewport, float scale = 1.0f)
        => Render(list, new LayoutRect(0, 0, viewport.Width, viewport.Height), scale);

    public RenderedBitmap Render(PaintList list, LayoutRect viewport, float scale = 1.0f)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            throw new ArgumentException("Viewport must have positive dimensions.", nameof(viewport));
        }

        if (!(scale > 0.0f))
        {
            throw new ArgumentException("Scale must be positive.", nameof(scale));
        }

        var width = DeviceExtent(viewport.Width, scale);
        var height = DeviceExtent(viewport.Height, scale);

        // viewport.X/Y is the page-coordinate scroll offset of the visible
        // region: a page-coord item at (viewport.X, viewport.Y) must land at
        // device (0,0). Express it as the outermost (ancestor) CSS-space
        // transform so it composes with per-item transforms and is folded into
        // the canvas matrix alongside the device scale by ToCanvasMatrix.
        var viewportTransform = Matrix2D.Translate(-viewport.X, -viewport.Y);

        Activity.Current?.SetTag("raster.width", width);
        Activity.Current?.SetTag("raster.height", height);
        Activity.Current?.SetTag("raster.scale", scale);
        Activity.Current?.SetTag("raster.items", list.Items.Count);

        return RenderCpu(list, width, height, scale, viewportTransform);
    }

    /// <summary>Device pixels covering <paramref name="length"/> CSS pixels at <paramref name="scale"/>, rounded up.</summary>
    internal static int DeviceExtent(double length, float scale) => (int)Math.Ceiling(length * scale);

    /// <summary>Rasterizes <paramref name="list"/> on the CPU over the whole <paramref name="viewport"/> and
    /// copies only the device pixel rows <paramref name="top"/> to <paramref name="bottom"/> and columns
    /// <paramref name="left"/> to <paramref name="right"/>, ends exclusive, into <paramref name="target"/>,
    /// an RGBA buffer the size of the viewport.</summary>
    internal void RenderCpuInto(PaintList list, LayoutRect viewport, float scale, byte[] target, int left, int top, int right, int bottom)
    {
        var width = DeviceExtent(viewport.Width, scale);
        var height = DeviceExtent(viewport.Height, scale);
        var length = checked(width * height * 4);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            buffer.AsSpan(0, length).Fill(255);
            using var image = new RasterSurface(buffer, width, height);
            using var frame = new FrameResources { Backdrops = PlanBackdrops(list.Items) };
            frame.Backdrops?.Frames.Add(new SurfaceFrame(null, image, Matrix3x2.Identity));
            PaintSurface(image, list.Items, 0, list.Items.Count, Matrix2D.Translate(-viewport.X, -viewport.Y),
                new LayoutRect(0, 0, width / scale, height / scale), scale, frame);

            for (var y = top; y < bottom; y++)
            {
                var row = MemoryMarshal.AsBytes(image.Row(y)[left..right]);
                row.CopyTo(target.AsSpan(((y * width) + left) * 4, row.Length));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private RenderedBitmap RenderCpu(PaintList list, int width, int height, float scale, Matrix2D viewportTransform)
    {
        byte[] pixels;
        RasterSurface image;
        var start = 0;
        using (StarlingTelemetry.Span("paint", "raster.surface_alloc"))
        {
            // The CPU canvas writes the buffer handed to the caller.
            pixels = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
            // An opaque first rectangle with exact device edges can supply the canvas color.
            if (viewportTransform.IsIdentity && list.Items.Count > 0
                && list.Items[0] is FillRect { PixelAlignment: FillRectPixelAlignment.Preserve, Color.A: 255 } fill
                && fill.Bounds.X == 0 && fill.Bounds.Y == 0
                && (double)((float)fill.Bounds.Width * scale) == width && (double)((float)fill.Bounds.Height * scale) == height)
            {
                MemoryMarshal.Cast<byte, Rgba32>(pixels.AsSpan()).Fill(new Rgba32(fill.Color.R, fill.Color.G, fill.Color.B, 255));
                start = 1;
            }
            else
            {
                pixels.AsSpan().Fill(255);
            }

            image = new RasterSurface(pixels.AsMemory(), width, height);
        }

        using (image)
        {
            using var frame = new FrameResources { Backdrops = PlanBackdrops(list.Items) };
            frame.Backdrops?.Frames.Add(new SurfaceFrame(null, image, Matrix3x2.Identity));

            using (StarlingTelemetry.Span("paint", "raster.command_record"))
            {
                PaintSurface(image, list.Items, start, list.Items.Count, viewportTransform,
                    new LayoutRect(0, 0, width / scale, height / scale), scale, frame);
            }

            using (StarlingTelemetry.Span("paint", "raster.readback"))
            {
                return new RenderedBitmap(width, height, pixels);
            }
        }
    }

    /// <summary>
    /// Applies item at <paramref name="idx"/> to <paramref name="canvas"/> and
    /// returns the next index to process. For most items this is idx+1; for
    /// <see cref="PushMask"/> it is the index past the matching
    /// <see cref="PopMask"/> (the bracketed items are composited internally).
    /// </summary>
    private int ApplyAt(DrawingCanvas canvas, IReadOnlyList<DisplayItem> items, int idx, float scale,
        FrameResources frame, Stack<Matrix2D> transforms, LayoutRect target)
    {
        var item = items[idx];

        if (item is PushMask pushMask)
        {
            // Find the matching PopMask (balanced nesting handles nested masks).
            var depth = 1;
            var end = idx + 1;
            while (end < items.Count && depth > 0)
            {
                if (items[end] is PushMask)
                {
                    depth++;
                }
                else if (items[end] is PopMask)
                {
                    depth--;
                }

                end++;
            }
            // end now points past the PopMask (or at items.Count if unbalanced).
            // Render the bracketed slice into an offscreen layer, apply mask, blit.
            ApplyMaskGroup(canvas, items, idx + 1, end - 1, pushMask, scale, frame, transforms, target);
            return end;
        }

        if (item is PushFilter pushFilter)
        {
            // Find the matching PopFilter (balanced nesting handles nested filters).
            var depth = 1;
            var end = idx + 1;
            while (end < items.Count && depth > 0)
            {
                if (items[end] is PushFilter)
                {
                    depth++;
                }
                else if (items[end] is PopFilter)
                {
                    depth--;
                }

                end++;
            }
            // Render the bracketed slice into an offscreen layer, run the
            // filter chain, blit the result (Filter Effects 1 §10).
            ApplyFilterGroup(canvas, items, idx + 1, end - 1, pushFilter, scale, frame, transforms, target);
            return end;
        }

        if (item is PushPlane pushPlane)
        {
            var end = DisplayItemBounds.MatchingPopPlane(items, idx);
            ApplyPlaneGroup(canvas, items, idx + 1, end - 1, pushPlane, scale, frame, transforms, target);
            return end;
        }

        if (item is PushBlendGroup pushBlendGroup)
        {
            var depth = 1;
            var end = idx + 1;
            while (end < items.Count && depth > 0)
            {
                if (items[end] is PushBlendGroup)
                {
                    depth++;
                }
                else if (items[end] is PopBlendGroup)
                {
                    depth--;
                }

                end++;
            }

            ApplyBlendGroup(canvas, items, idx + 1, end - 1, pushBlendGroup, scale, frame, transforms, target);
            return end;
        }

        Apply(canvas, item, scale, frame, transforms, target);
        return idx + 1;
    }

    /// <summary>
    /// Renders the items of a <see cref="PushPlane"/> group upright into a
    /// layer, then warps the layer onto the canvas through the plane's
    /// perspective map in one pass over premultiplied pixels. Each
    /// device pixel maps back onto the plane; pixels whose point lies behind
    /// the viewer or off the layer stay untouched. The active clip still
    /// applies. The pieces of a split plane share one layer per render.
    /// </summary>
    private void ApplyPlaneGroup(DrawingCanvas canvas, IReadOnlyList<DisplayItem> items, int start, int end,
        PushPlane pushPlane, float scale, FrameResources frame, Stack<Matrix2D> transforms, LayoutRect target)
    {
        var bounds = DisplayItemBounds.UnionGroupBounds(items, start, end, pushPlane.Bounds);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        // Device space is scale × current × plane map.
        var current = transforms.Peek();
        var s = scale > 0 ? scale : 1f;
        var toDevice = TransformMatrix.Scale(s, s, 1)
            .Multiply(TransformMatrix.FromAffine(current))
            .Multiply(pushPlane.Matrix);
        var deviceTarget = ToDeviceTarget(target, scale);
        var pieceBounds = pushPlane.Clip is { } clip ? Intersection(bounds, clip.Bounds) : bounds;
        if (!TryPlaneDeviceWindow(pieceBounds, toDevice, deviceTarget, out var visible))
        {
            return;
        }

        PlaneRaster raster;
        if (pushPlane.Layer is { } shared)
        {
            frame.PlaneLayers ??= new Dictionary<PlaneLayer, PlaneRaster>(ReferenceEqualityComparer.Instance);
            if (!frame.PlaneLayers.TryGetValue(shared, out raster!))
            {
                raster = RasterizePlane(items, start, end, pushPlane, bounds, s, scale, frame);
                frame.PlaneLayers[shared] = raster;
            }
        }
        else
        {
            using var whole = RasterizePlane(items, start, end, pushPlane, bounds, s, scale, frame);
            DrawWarped(canvas, WarpPlane(whole, toDevice, visible, pushPlane.Clip), visible);
            return;
        }

        DrawWarped(canvas, WarpPlane(raster, toDevice, visible, pushPlane.Clip), visible);
    }

    private static void DrawWarped(DrawingCanvas canvas, RasterSurface warped, Rectangle visible)
    {
        canvas.Save(new DrawingOptions());
        try
        {
            canvas.DrawImage(warped, warped.Bounds, visible);
        }
        finally
        {
            canvas.Restore();
            warped.Dispose();
        }
    }

    /// <summary>
    /// Renders a plane's items flat into a layer over <paramref name="bounds"/>.
    /// The layer resolution follows the device scale, reduced when the layer
    /// would exceed the pixel budget; a smaller layer still paints.
    /// </summary>
    private PlaneRaster RasterizePlane(IReadOnlyList<DisplayItem> items, int start, int end, PushPlane pushPlane,
        LayoutRect bounds, float s, float scale, FrameResources frame)
    {
        var layerScale = (double)s;
        var area = bounds.Width * bounds.Height * layerScale * layerScale;
        if (area > MaxLayerPixels)
        {
            layerScale *= Math.Sqrt(MaxLayerPixels / area);
        }

        var layerW = Math.Max(1, (int)Math.Ceiling(bounds.Width * layerScale));
        var layerH = Math.Max(1, (int)Math.Ceiling(bounds.Height * layerScale));
        using var layer = new RasterSurface(layerW, layerH);
        var layerTransform = Matrix2D.Scale(layerScale / s, layerScale / s).Multiply(Matrix2D.Translate(-bounds.X, -bounds.Y));
        var layerTarget = new LayoutRect(0, 0, layerW / (double)s, layerH / (double)s);
        using (EnterSurface(frame, pushPlane, layer, Matrix3x2.Identity))
        {
            PaintSurface(layer, items, start, end, layerTransform, layerTarget, scale, frame);
        }

        return new PlaneRaster(new PlaneSampler(layer), bounds, layerScale);
    }

    /// <summary>
    /// The device pixels the plane can cover inside <paramref name="deviceTarget"/>.
    /// A layer corner behind the viewer leaves the projection unbounded, so
    /// the whole target is searched.
    /// </summary>
    private static bool TryPlaneDeviceWindow(LayoutRect bounds, in TransformMatrix toDevice, Rectangle deviceTarget, out Rectangle visible)
    {
        visible = deviceTarget;
        if (DisplayItemBounds.TryProjectBounds(bounds, toDevice, out var projected))
        {
            var left = (int)Math.Max(Math.Floor(projected.X) - 1, deviceTarget.Left);
            var top = (int)Math.Max(Math.Floor(projected.Y) - 1, deviceTarget.Top);
            var right = (int)Math.Min(Math.Ceiling(projected.Right) + 1, deviceTarget.Right);
            var bottom = (int)Math.Min(Math.Ceiling(projected.Bottom) + 1, deviceTarget.Bottom);
            visible = Rectangle.FromLTRB(left, top, right, bottom);
        }

        return visible.Width > 0 && visible.Height > 0;
    }

    /// <summary>
    /// Inverse-maps each pixel centre of <paramref name="visible"/> onto the
    /// plane and resamples the layer in premultiplied alpha, so edges fade
    /// without dark fringes. Where the projection magnifies, the sample is
    /// bilinear. Where it shrinks the layer, the sample is trilinear over a
    /// box-filtered mip chain, with up to <see cref="PlaneSampler.MaxAnisotropy"/>
    /// taps along the longer axis of the pixel's footprint. Pixels whose
    /// plane point falls outside a boundary edge of <paramref name="clip"/>
    /// stay transparent; split edges antialias by device distance.
    /// </summary>
    private static RasterSurface WarpPlane(PlaneRaster raster, in TransformMatrix toDevice, Rectangle visible, PlaneClip? clip)
    {
        var result = new RasterSurface(visible.Width, visible.Height);
        if (!PlaneInverse.TryCreate(toDevice, out var inverse))
        {
            return result;
        }

        var sampler = raster.Sampler;
        var originX = raster.Bounds.X;
        var originY = raster.Bounds.Y;
        var layerScale = raster.LayerScale;
        var splits = clip is null ? [] : SplitEdgeLines(clip, toDevice);
        for (var y = 0; y < result.Height; y++)
        {
            var row = result.Row(y);
            var deviceY = visible.Top + y + 0.5;
            var deviceX = visible.Left + 0.5;

            // The three numerators are affine in device x, so they step by
            // a constant per pixel along the row.
            var nu = (inverse.A * deviceX) + (inverse.B * deviceY) + inverse.C;
            var nv = (inverse.D * deviceX) + (inverse.E * deviceY) + inverse.F;
            var nw = (inverse.G * deviceX) + (inverse.H * deviceY) + inverse.I;
            for (var x = 0; x < row.Length; x++, nu += inverse.A, nv += inverse.D, nw += inverse.G)
            {
                if (nw * inverse.Sign <= 0)
                {
                    continue;
                }

                var lx = nu / nw;
                var ly = nv / nw;
                if (clip is not null && !clip.ContainsWithinBoundaries(lx, ly))
                {
                    continue;
                }

                if (OutsideSplits(splits, deviceX + x, deviceY))
                {
                    continue;
                }

                // Layer pixel centres sit at half-pixel offsets.
                var u = ((lx - originX) * layerScale) - 0.5;
                var v = ((ly - originY) * layerScale) - 0.5;
                if (u <= -1 || v <= -1 || u >= sampler.Width || v >= sampler.Height)
                {
                    continue;
                }

                // The footprint of one device pixel in layer pixels: the
                // derivatives of (u, v) along device x and y.
                var scale = layerScale / nw;
                var dux = (inverse.A - (lx * inverse.G)) * scale;
                var dvx = (inverse.D - (ly * inverse.G)) * scale;
                var duy = (inverse.B - (lx * inverse.H)) * scale;
                var dvy = (inverse.E - (ly * inverse.H)) * scale;
                var sample = sampler.Sample(u, v, dux, dvx, duy, dvy);
                sample *= SplitCoverage(splits, deviceX + x, deviceY, opaque: sample.W >= 1 - (0.5f / 255f));
                if (sample.W <= 0.5f / 255f)
                {
                    continue;
                }

                var straight = new Vector4(sample.X, sample.Y, sample.Z, 1) * (255f / sample.W);
                row[x] = new Rgba32(
                    (byte)Math.Clamp(MathF.Round(straight.X), 0, 255),
                    (byte)Math.Clamp(MathF.Round(straight.Y), 0, 255),
                    (byte)Math.Clamp(MathF.Round(straight.Z), 0, 255),
                    (byte)Math.Clamp(MathF.Round(sample.W * 255f), 0, 255));
            }
        }
        return result;
    }

    /// <summary>True when the device pixel centred at (<paramref name="x"/>, <paramref name="y"/>) lies wholly outside a split edge.</summary>
    private static bool OutsideSplits(SplitEdgeLine[] splits, double x, double y)
    {
        foreach (var line in splits)
        {
            if ((line.A * x) + (line.B * y) + line.C < -0.5)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The coverage of the device pixel centred at (<paramref name="x"/>,
    /// <paramref name="y"/>) by the split edges. Both pieces sample the same
    /// layer point at a pixel, so they agree on whether it is
    /// <paramref name="opaque"/>. Over an opaque sample, the piece that
    /// paints first covers every pixel its edge touches and the later piece
    /// blends its edge over it by distance, which antialiases exactly. A
    /// translucent sample would blend twice that way, so the pixel goes
    /// whole to the piece that holds its centre, the first piece taking ties.
    /// </summary>
    private static float SplitCoverage(SplitEdgeLine[] splits, double x, double y, bool opaque)
    {
        var coverage = 1f;
        foreach (var line in splits)
        {
            var distance = (line.A * x) + (line.B * y) + line.C;
            if (opaque)
            {
                coverage *= line.PaintedFirst ? 1f : (float)Math.Clamp(distance + 0.5, 0, 1);
            }
            else if (line.PaintedFirst ? distance < 0 : distance <= 0)
            {
                return 0;
            }
        }

        return coverage;
    }

    /// <summary>
    /// The split edges of <paramref name="clip"/> as device-space lines whose
    /// distance is positive inside the piece. A projective map keeps lines
    /// straight, so the projected end points define them exactly.
    /// </summary>
    private static SplitEdgeLine[] SplitEdgeLines(PlaneClip clip, in TransformMatrix toDevice)
    {
        var vertices = clip.Vertices;
        var count = 0;
        foreach (var vertex in vertices)
        {
            count += vertex.EdgeToNext is PlaneEdge.SplitPaintedFirst or PlaneEdge.SplitPaintedLater ? 1 : 0;
        }

        if (count == 0)
        {
            return [];
        }

        double centreX = 0, centreY = 0;
        foreach (var vertex in vertices)
        {
            var (px, py, _) = toDevice.ProjectPoint(vertex.X, vertex.Y);
            centreX += px / vertices.Count;
            centreY += py / vertices.Count;
        }

        var lines = new SplitEdgeLine[count];
        var next = 0;
        for (var i = 0; i < vertices.Count; i++)
        {
            var edge = vertices[i].EdgeToNext;
            if (edge is not (PlaneEdge.SplitPaintedFirst or PlaneEdge.SplitPaintedLater))
            {
                continue;
            }

            var to = vertices[(i + 1) % vertices.Count];
            var (x0, y0, _) = toDevice.ProjectPoint(vertices[i].X, vertices[i].Y);
            var (x1, y1, _) = toDevice.ProjectPoint(to.X, to.Y);
            var length = Math.Sqrt(((x1 - x0) * (x1 - x0)) + ((y1 - y0) * (y1 - y0)));
            if (!(length > 1e-9))
            {
                // A degenerate edge bounds nothing.
                continue;
            }

            var (a, b) = (-(y1 - y0) / length, (x1 - x0) / length);
            var c = -((a * x0) + (b * y0));
            if ((a * centreX) + (b * centreY) + c < 0)
            {
                (a, b, c) = (-a, -b, -c);
            }

            lines[next++] = new SplitEdgeLine(a, b, c, edge is PlaneEdge.SplitPaintedFirst);
        }

        return next == count ? lines : lines[..next];
    }

    /// <summary>a·x + b·y + c is a device pixel's signed distance from a split edge.</summary>
    private readonly record struct SplitEdgeLine(double A, double B, double C, bool PaintedFirst);

    /// <summary>A plane's layer, ready to warp: its sampler, extent in plane coordinates, and resolution.</summary>
    private sealed record PlaneRaster(PlaneSampler Sampler, LayoutRect Bounds, double LayerScale) : IDisposable
    {
        public void Dispose() => Sampler.Dispose();
    }

    /// <summary>
    /// Renders display-list items from <paramref name="start"/> to
    /// <paramref name="end"/> (exclusive) into a transparent offscreen layer at
    /// the current viewport resolution, applies the mask from
    /// <paramref name="pushMask"/>, and blits the result through the current
    /// canvas transform. This implements CSS Masking 1 §5 whole-element
    /// compositing.
    /// </summary>
    private void ApplyMaskGroup(DrawingCanvas canvas, IReadOnlyList<DisplayItem> items, int start, int end,
        PushMask pushMask, float scale, FrameResources frame, Stack<Matrix2D> transforms, LayoutRect target)
    {
        // The group paints only inside the mask box, so a box that misses the
        // target skips the group and its children; the caller resumes past
        // the matching PopMask, which keeps the bracket stack balanced.
        var bounds = pushMask.Bounds;
        var current = transforms.Peek();
        if (!TryGetLayerWindow(bounds, scale, current, target, 0, out var px, out var py, out var window)
            || IsOversizedLayer(window))
        {
            return;
        }

        // Render the bracketed items upright into a transparent layer that
        // holds the window of the box. The enclosing transform is not
        // composed in: the blit maps the layer through it, as for filter groups.
        var layerViewportTransform = Matrix2D.Translate(-bounds.X - window.X / (double)scale, -bounds.Y - window.Y / (double)scale);
        using var contentLayer = new RasterSurface(window.Width, window.Height);
        var layerTarget = new LayoutRect(0, 0, window.Width / (double)scale, window.Height / (double)scale);

        using (EnterSurface(frame, pushMask, contentLayer, LayerToParent(bounds, px, py, window, current, scale)))
        {
            PaintSurface(contentLayer, items, start, end, layerViewportTransform, layerTarget, scale, frame);
        }

        // The mask layer covers the same window at the same resolution.
        using var maskLayer = new RasterSurface(window.Width, window.Height);
        var toLayer = PageToLayer(bounds, px, py, window);
        var glyphGrid = GlyphFitX.ForTranslation(current, scale);
        maskLayer.Paint(c =>
        {
            c.Save(new DrawingOptions { Transform = toLayer });
            switch (pushMask.Source)
            {
                case MaskSource.Tiled tiled:
                    c.Fill(new BackgroundLayerBrush(tiled.Image, tiled.Tiling, BackgroundTiles, Caches.Partition), ToRectPath(bounds));
                    break;
                case MaskSource.Glyphs glyphs:
                    DrawGlyphCoverage(c, glyphs.Runs, toLayer, glyphGrid);
                    break;
            }

            c.Restore();
        });

        if (pushMask.Mode == MaskModeKind.Luminance)
        {
            MultiplyAlphaByLuminanceMask(contentLayer, maskLayer);
        }
        else
        {
            MultiplyAlphaByMask(contentLayer, maskLayer);
        }

        // Corner-radius clipping.
        if (!pushMask.Radii.IsZero)
        {
            var deviceBounds = new LayoutRect(-window.X, -window.Y, px, py);
            var scaledRadii = ScaleRadii(pushMask.Radii, scale);
            var clipPath = BuildClipPath(deviceBounds, scaledRadii);
            ApplyClipMask(contentLayer, clipPath);
        }

        BlitLayerWindow(canvas, contentLayer, bounds, px, py, window);
    }

    /// <summary>
    /// Page CSS px to the pixels of an offscreen layer that renders
    /// <paramref name="bounds"/> at <paramref name="px"/> x <paramref name="py"/>
    /// device pixels and holds only its <paramref name="window"/>.
    /// </summary>
    private static Matrix4x4 PageToLayer(LayoutRect bounds, int px, int py, Rectangle window)
        => Matrix4x4.CreateTranslation((float)-bounds.X, (float)-bounds.Y, 0)
            * Matrix4x4.CreateScale((float)(px / bounds.Width), (float)(py / bounds.Height), 1)
            * Matrix4x4.CreateTranslation(-window.X, -window.Y, 0);

    /// <summary>Draws <paramref name="runs"/> in opaque white, positioned in page CSS px.</summary>
    private void DrawGlyphCoverage(DrawingCanvas canvas, IReadOnlyList<ClipGlyphRun> runs, Matrix4x4 toDevice, GlyphFitX? fit)
    {
        foreach (var run in runs)
        {
            if (string.IsNullOrEmpty(run.Text))
            {
                continue;
            }

            DrawTextRun(canvas, run.Text, run.Shaped, run.Font, (float)run.FontSize, run.X, run.BaselineY, toDevice, Color.White, fit);
        }
    }

    private void Apply(DrawingCanvas canvas, DisplayItem item, float scale, FrameResources frame,
        Stack<Matrix2D> transforms, LayoutRect target)
    {
        switch (item)
        {
            case PushTransform push:
                var matrix = transforms.Peek().Multiply(push.Matrix);
                transforms.Push(matrix);
                canvas.Save(new DrawingOptions
                {
                    Transform = ToCanvasMatrix(matrix, scale),
                });

                break;
            case DisplayList.PopTransform:
                canvas.Restore();
                transforms.Pop();
                break;
            case PushClip pushClip:
                ApplyPushClip(canvas, pushClip, transforms.Peek(), scale);
                break;
            case DisplayList.PopClip:
                canvas.Restore();
                break;
            case PushClipPath pushClipPath:
                ApplyPushClipPath(canvas, pushClipPath, transforms.Peek(), scale);
                break;
            case DisplayList.PopClipPath:
                canvas.Restore();
                break;
            case FillRect fill:
                if (fill.Bounds.Width <= 0 || fill.Bounds.Height <= 0)
                {
                    return;
                }

                var rectPath = fill.PixelAlignment == FillRectPixelAlignment.SnapToDevicePixels
                    ? ToSnappedLayoutRectPath(fill.Bounds, scale, transforms.Peek())
                    : ToRectPath(fill.Bounds);

                canvas.Fill(Brushes.Solid(ToColor(fill.Color)), rectPath);
                break;
            case StrokeRect stroke:
                {
                    var penWidth = (float)stroke.Width;
                    var pen = Pens.Solid(ToColor(stroke.Color), penWidth);
                    var r = ToRectPath(stroke.Bounds);
                    canvas.Draw(pen, r);
                }
                break;
            case StrokeSegments segments:
                if (segments.Width <= 0 || segments.Color.A == 0)
                {
                    return;
                }
                {
                    // Form-control glyph stroke (checkbox check / select
                    // chevron): a three-point open polyline drawn with a solid
                    // pen. PathBuilder keeps it a single figure so the joint
                    // renders as one continuous stroke.
                    var pb = new PathBuilder();
                    pb.AddLine(new PointF((float)segments.X0, (float)segments.Y0), new PointF((float)segments.X1, (float)segments.Y1));
                    pb.AddLine(new PointF((float)segments.X1, (float)segments.Y1), new PointF((float)segments.X2, (float)segments.Y2));
                    canvas.Draw(Pens.Solid(ToColor(segments.Color), (float)segments.Width), pb.Build());
                }
                break;
            case FillRoundedRect roundFill:
                if (roundFill.Bounds.Width <= 0 || roundFill.Bounds.Height <= 0)
                {
                    return;
                }
                {
                    var path = BuildRoundedRectPath(roundFill.Bounds, roundFill.Radii);
                    canvas.Fill(Brushes.Solid(ToColor(roundFill.Color)), path);
                }
                break;
            case StrokeRoundedRect roundStroke:
                if (roundStroke.Bounds.Width <= 0 || roundStroke.Bounds.Height <= 0 || roundStroke.Width <= 0)
                {
                    return;
                }
                {
                    var path = BuildRoundedRectPath(roundStroke.Bounds, roundStroke.Radii);
                    canvas.Draw(Pens.Solid(ToColor(roundStroke.Color), (float)roundStroke.Width), path);
                }
                break;
            case DrawBorderSides borderSides:
                DrawBorderSides(canvas, borderSides);
                break;
            case DrawBoxShadow shadow:
                if (!BoxShadowIntersectsTarget(shadow, transforms.Peek(), target))
                {
                    return;
                }

                DrawBoxShadow(canvas, shadow, scale, transforms.Peek());
                break;
            case DrawText text:
                DrawText(canvas, text, transforms.Peek(), scale);
                break;
            case DrawTextShadow shadow:
                DrawTextShadow(canvas, shadow, transforms.Peek(), scale, target);
                break;
            case DrawTextDecoration decoration:
                DrawTextDecoration(canvas, decoration);
                break;
            case DrawImage img:
                DrawImage(canvas, img, transforms.Peek(), target);
                break;
            case DrawVectorImage vector:
                DrawVectorImage(canvas, vector, scale, transforms.Peek(), target);
                break;
            case DrawBackgroundLayer layer:
                DrawBackgroundLayer(canvas, layer, transforms.Peek(), target);
                break;
            case DrawBorderImage borderImage:
                DrawBorderImage(canvas, borderImage, transforms.Peek(), target);
                break;
            // PushMask / PopMask are processed by ApplyAt / ApplyMaskGroup.
            // They should never arrive in the Apply dispatch (Apply is only called
            // for non-mask items), but guard defensively.
            case PushMask:
            case PopMask:
                break;
            // PushFilter / PopFilter are processed by ApplyAt / ApplyFilterGroup;
            // guard like the mask brackets.
            case PushFilter:
            case PopFilter:
            case PushBlendGroup:
            case PopBlendGroup:
                break;
            case PushPlane:
            case PopPlane:
                break;
            case DrawBackdropFilter backdrop:
                ApplyBackdropFilter(canvas, backdrop, transforms.Peek(), scale, target, frame);
                break;
        }
    }

    /// <summary>
    /// Pushes a (possibly rounded) rect clip onto the canvas state stack.
    /// <paramref name="composed"/> is the CSS-space transform in effect when
    /// the bracket opened — passed explicitly so the segmented backdrop replay
    /// can re-open a still-open bracket in a later Paint scope with the same
    /// matrix it was recorded with.
    /// </summary>
    private static void ApplyPushClip(DrawingCanvas canvas, PushClip pushClip, Matrix2D composed, float scale)
    {
        // Canvas.Clip maps the clip path through the active transform, so the
        // path stays in CSS space here. Intersection restricts later draws to
        // the clip region.
        canvas.Save(new DrawingOptions { Transform = ToCanvasMatrix(composed, scale) });
        // A zero-size clip keeps the saved state balanced without a clip.
        if (pushClip.Bounds.Width > 0 && pushClip.Bounds.Height > 0)
        {
            canvas.Clip(BuildClipPath(pushClip.Bounds, pushClip.Radii));
        }
    }

    /// <summary>
    /// CSS Masking 1 §7 — clip-path basic shapes. Resolve the shape against
    /// the element's reference box, build the VectorPath in CSS space, and push an
    /// Intersection clip onto the canvas stack. Like
    /// <see cref="ApplyPushClip"/>, <paramref name="composed"/> is explicit so
    /// the segmented backdrop replay can re-open the bracket.
    /// </summary>
    private static void ApplyPushClipPath(DrawingCanvas canvas, PushClipPath pushClipPath, Matrix2D composed, float scale)
    {
        canvas.Save(new DrawingOptions { Transform = ToCanvasMatrix(composed, scale) });
        canvas.Clip(ToPath(pushClipPath.Shape));
    }

    /// <summary>
    /// CSS Masking 1 §7: <paramref name="shape"/> as a Vello path in CSS
    /// px, built from the region hit testing also uses. A shape with no area
    /// is an empty path, which clips everything.
    /// </summary>
    internal static VectorPath ToPath(ClipShape shape) => shape switch
    {
        ClipShape.RoundedBox { Radii.IsZero: true } box => new RectanglePolygon((float)box.Bounds.X, (float)box.Bounds.Y, (float)box.Bounds.Width, (float)box.Bounds.Height),
        ClipShape.RoundedBox box => BuildRoundedRectPath(box.Bounds, box.Radii),
        ClipShape.Ellipse e => new EllipsePolygon((float)e.CenterX, (float)e.CenterY, 2 * (float)e.RadiusX, 2 * (float)e.RadiusY),
        ClipShape.Polygon polygon => ToPath(polygon),
        ClipShape.Union union => Combine(union.Parts, BooleanOperation.Union),
        ClipShape.Intersection both => Combine([both.First, both.Second], BooleanOperation.Intersection),
        _ => EmptyPath.ClosedPath,
    };

    // Empty parts add nothing to a union and empty an intersection; the
    // boolean operations are not given them.
    private static VectorPath Combine(IReadOnlyList<ClipShape> parts, BooleanOperation operation)
    {
        VectorPath? region = null;
        foreach (var part in parts)
        {
            if (part is ClipShape.Empty)
            {
                if (operation == BooleanOperation.Intersection)
                {
                    return EmptyPath.ClosedPath;
                }

                continue;
            }

            var path = ToPath(part);
            region = region is null ? path : region.Clip(operation, path);
        }

        return region ?? EmptyPath.ClosedPath;
    }

    // The canvas clips by the nonzero rule. An even-odd region is first
    // resolved into contours that nonzero fills the same way.
    private static VectorPath ToPath(ClipShape.Polygon polygon)
    {
        VectorPath region;
        if (polygon.Contours.Count == 1)
        {
            region = new Polygon(ToPoints(polygon.Contours[0]));
        }
        else
        {
            var pieces = new VectorPath[polygon.Contours.Count];
            for (var i = 0; i < pieces.Length; i++)
            {
                pieces[i] = new Polygon(ToPoints(polygon.Contours[i]));
            }

            region = new ComplexPolygon(pieces);
        }

        if (!polygon.EvenOdd)
        {
            return region;
        }

        var b = polygon.BoundingBox;
        var bounds = new RectanglePolygon((float)b.X - 1, (float)b.Y - 1, (float)b.Width + 2, (float)b.Height + 2);
        return region.Clip(BooleanOperation.Intersection, IntersectionRule.EvenOdd, bounds);
    }

    private static PointF[] ToPoints(IReadOnlyList<(double X, double Y)> points)
    {
        var result = new PointF[points.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = new PointF((float)points[i].X, (float)points[i].Y);
        }

        return result;
    }

    /// <summary>
    /// Paints one background layer: fills its painting area with a brush that
    /// tiles the layer image, so the work does not grow with the tile count.
    /// [Spec] CSS Backgrounds 3 §3: the layer composites source-over onto the
    /// layers and color already painted below it.
    /// </summary>
    private void DrawBackgroundLayer(DrawingCanvas canvas, DrawBackgroundLayer item, Matrix2D current, LayoutRect target)
    {
        var area = item.PaintingArea;
        if (area.Width <= 0 || area.Height <= 0 || !Intersects(TransformedAabb(area, current), target))
        {
            return;
        }

        var brush = new BackgroundLayerBrush(item.Image, item.Tiling, BackgroundTiles, Caches.Partition);
        var path = item.Radii.IsZero ? ToRectPath(area) : BuildRoundedRectPath(area, item.Radii);
        canvas.Fill(brush, path);
    }

    /// <summary>
    /// Paints a border image: fills each region with tiles of its slice.
    /// [Spec] CSS Backgrounds 3 §6.6: border-radius does not clip the image.
    /// </summary>
    private void DrawBorderImage(DrawingCanvas canvas, DrawBorderImage item, Matrix2D current, LayoutRect target)
    {
        if (!Intersects(TransformedAabb(item.Bounds, current), target))
        {
            return;
        }

        foreach (var region in item.Regions)
        {
            var area = region.Area;
            if (area.Width <= 0 || area.Height <= 0 || !Intersects(TransformedAabb(area, current), target))
            {
                continue;
            }

            var window = new TileWindow(region.Slice, item.ImageWidth, item.ImageHeight);
            var brush = new BackgroundLayerBrush(item.Image, region.Tiling, BackgroundTiles, Caches.Partition, window);
            canvas.Fill(brush, ToRectPath(area));
        }
    }

    /// <summary>
    /// Multiply each pixel's alpha in <paramref name="target"/> by the alpha of
    /// the matching pixel in <paramref name="mask"/> (both straight-alpha
    /// Rgba32, identical dimensions). Used by <c>background-clip: text</c> to
    /// keep the background paint only where a glyph was drawn, and by the default
    /// (<c>alpha</c>/<c>match-source</c>) mask-mode path.
    /// </summary>
    private static void MultiplyAlphaByMask(RasterSurface target, RasterSurface mask)
    {
        var height = Math.Min(target.Height, mask.Height);
        for (var y = 0; y < height; y++)
        {
            var targetRow = target.Row(y);
            var maskRow = mask.Row(y);
            var width = Math.Min(targetRow.Length, maskRow.Length);
            for (var x = 0; x < width; x++)
            {
                // mask alpha 0..255 scales the fill alpha; (a*m + 127)/255
                // rounds to nearest.
                var a = (targetRow[x].A * maskRow[x].A + 127) / 255;
                targetRow[x].A = (byte)a;
            }
        }
    }

    /// <summary>
    /// CSS Masking 1 §6.1 luminance masking: multiply each pixel's alpha in
    /// <paramref name="target"/> by the linearised luminance of the matching
    /// pixel in <paramref name="mask"/>. Luminance is computed as:
    /// <c>L = 0.2126·R + 0.7152·G + 0.0722·B</c> (Rec 709 coefficients) after
    /// gamma-decoding each sRGB channel with the standard piecewise expansion.
    /// The alpha of the mask pixel is applied too (opaque white → 100% mask;
    /// transparent → 0% mask), matching the CSS spec's "luminance × alpha"
    /// product (CSS Masking 1 §6.1 step 3).
    /// </summary>
    private static void MultiplyAlphaByLuminanceMask(RasterSurface target, RasterSurface mask)
    {
        var height = Math.Min(target.Height, mask.Height);
        for (var y = 0; y < height; y++)
        {
            var targetRow = target.Row(y);
            var maskRow = mask.Row(y);
            var width = Math.Min(targetRow.Length, maskRow.Length);
            for (var x = 0; x < width; x++)
            {
                var mp = maskRow[x];
                // CSS Masking 1 §6.1: luminanceMask = Luma(mask) × maskAlpha/255.
                // Luma uses Rec 709; sRGB gamma-decode with the standard piecewise.
                var mr = SrgbToLinear(mp.R);
                var mg = SrgbToLinear(mp.G);
                var mb = SrgbToLinear(mp.B);
                var luma = 0.2126 * mr + 0.7152 * mg + 0.0722 * mb; // 0..1
                                                                    // Combine luma with mask alpha.
                var maskVal = luma * mp.A / 255.0; // 0..1
                var a = (int)Math.Round(targetRow[x].A * maskVal);
                targetRow[x].A = (byte)Math.Clamp(a, 0, 255);
            }
        }
    }

    /// <summary>
    /// sRGB gamma-decode a byte channel value (0..255) to linear light (0..1)
    /// using the IEC 61966-2-1 piecewise function. Used by luminance masking.
    /// </summary>
    private static double SrgbToLinear(byte v)
    {
        var c = v / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    /// <summary>
    /// Clip the alpha channel of <paramref name="layer"/> to the shape described
    /// by <paramref name="clipPath"/> by rasterising the path into a temporary
    /// mask image and multiplying alphas. Used to apply border-radius clipping to
    /// a device-resolution offscreen layer before blitting it to the canvas.
    /// </summary>
    private static void ApplyClipMask(RasterSurface layer, VectorPath clipPath)
    {
        // Rasterize the clip path into a temporary mask at the same resolution:
        // fill the clip shape with solid white so alpha=255 inside, alpha=0 outside.
        var w = layer.Width;
        var h = layer.Height;
        using var clipMask = new RasterSurface(w, h);
        clipMask.Paint(c =>
            c.Fill(Brushes.Solid(Color.White), clipPath));

        // Multiply the layer's alpha by the clip mask's alpha channel.
        MultiplyAlphaByMask(layer, clipMask);
    }

    /// <summary>
    /// Scale a <see cref="CornerRadii"/> by the device pixel ratio
    /// <paramref name="scale"/> so the radii match the offscreen layer
    /// which is sized in device pixels, not CSS px.
    /// </summary>
    private static CornerRadii ScaleRadii(CornerRadii r, float scale)
        => new(
            r.TopLeftX * scale, r.TopLeftY * scale,
            r.TopRightX * scale, r.TopRightY * scale,
            r.BottomRightX * scale, r.BottomRightY * scale,
            r.BottomLeftX * scale, r.BottomLeftY * scale);

    private void DrawText(DrawingCanvas canvas, DrawText text, Matrix2D current, float scale)
    {
        if (string.IsNullOrEmpty(text.Text))
        {
            return;
        }

        DrawTextRun(canvas, text.Text, text.Shaped, text.Font, (float)text.FontSize, text.X, text.BaselineY, ToCanvasMatrix(current, scale),
            ToColor(text.Color), GlyphFitX.ForTranslation(current, scale));
    }

    // ---- CSS Text Decoration 3 (wp:M5-css-15) ----

    private void DrawTextDecoration(DrawingCanvas canvas, DrawTextDecoration d)
    {
        if (d.Width <= 0 || d.Lines == TextDecorationLines.None)
        {
            return;
        }

        var size = (float)d.FontSize;
        var font = ResolveFont(d.Font, size);
        var fm = font.FontMetrics;
        var unitsScale = fm.UnitsPerEm > 0 ? size / (float)fm.UnitsPerEm : size / 1000f;

        // Real font metrics (design units → CSS px). OpenType underline/strikeout
        // positions are measured from the baseline, positive = up.
        var ascender = Math.Abs(fm.HorizontalMetrics.Ascender) * unitsScale;
        var underlinePosFromBaseline = fm.UnderlinePosition * unitsScale; // typically negative (below)
        var underlineThickness = fm.UnderlineThickness * unitsScale;
        var strikeoutPosFromBaseline = fm.StrikeoutPosition * unitsScale; // positive (above baseline)

        // Resolved thickness: 0 sentinel means `auto`/`from-font` — prefer the
        // font's own underline thickness, falling back to ~1px-at-16px.
        var thickness = d.Thickness > 0
            ? d.Thickness
            : (underlineThickness > 0 ? underlineThickness : Math.Max(1f, size / 16f));

        var baseline = (float)d.BaselineY;
        var color = ToColor(d.Color);
        var x0 = (float)d.X;
        var x1 = (float)(d.X + d.Width);
        var offset = (float)d.UnderlineOffset;

        if ((d.Lines & TextDecorationLines.Underline) != 0)
        {
            // Underline sits just below the baseline. Honor text-underline-offset
            // (positive moves the line further from the text) on top of the
            // font's underline position.
            var yPos = underlinePosFromBaseline != 0
                ? baseline - (float)underlinePosFromBaseline + offset
                : baseline + Math.Max(1f, (float)thickness) + offset;
            DrawDecorationLine(canvas, x0, x1, yPos, (float)thickness, color, d.Style);
        }

        if ((d.Lines & TextDecorationLines.Overline) != 0)
        {
            // Overline rides above the text, at roughly the ascender / cap line.
            var yPos = baseline - (float)ascender;
            DrawDecorationLine(canvas, x0, x1, yPos, (float)thickness, color, d.Style);
        }

        if ((d.Lines & TextDecorationLines.LineThrough) != 0)
        {
            // Line-through crosses near the middle of the x-height. Prefer the
            // font's strikeout position; fall back to ~1/3 of the ascender.
            var yPos = strikeoutPosFromBaseline != 0
                ? baseline - (float)strikeoutPosFromBaseline
                : baseline - (float)ascender / 3f;
            DrawDecorationLine(canvas, x0, x1, yPos, (float)thickness, color, d.Style);
        }
    }

    private static void DrawDecorationLine(DrawingCanvas canvas, float x0, float x1, float y, float thickness, Color color, TextDecorationStyleKind style)
    {
        var w = Math.Max(0.5f, thickness);
        switch (style)
        {
            case TextDecorationStyleKind.Wavy:
                canvas.Draw(Pens.Solid(color, w), BuildWavyPath(x0, x1, y, w));
                break;
            case TextDecorationStyleKind.Double:
                // Two parallel lines separated by a gap of ~thickness.
                var gap = w + Math.Max(1f, w);
                canvas.Draw(Pens.Solid(color, w), HorizontalLine(x0, x1, y));
                canvas.Draw(Pens.Solid(color, w), HorizontalLine(x0, x1, y + gap));
                break;
            case TextDecorationStyleKind.Dotted:
                canvas.Draw(Pens.Dot(color, w), HorizontalLine(x0, x1, y));
                break;
            case TextDecorationStyleKind.Dashed:
                canvas.Draw(Pens.Dash(color, w), HorizontalLine(x0, x1, y));
                break;
            default:
                canvas.Draw(Pens.Solid(color, w), HorizontalLine(x0, x1, y));
                break;
        }
    }

    private static VectorPath HorizontalLine(float x0, float x1, float y)
    {
        var pb = new PathBuilder();
        pb.AddLine(new PointF(x0, y), new PointF(x1, y));
        return pb.Build();
    }

    private static VectorPath BuildWavyPath(float x0, float x1, float y, float thickness)
    {
        // Approximate the wavy underline as a sequence of cubic Bézier humps.
        // Wavelength scales with thickness so heavier underlines wave wider.
        var wavelength = Math.Max(4f, thickness * 4f);
        var amplitude = Math.Max(1f, thickness);
        var pb = new PathBuilder();
        pb.StartFigure();
        var x = x0;
        pb.MoveTo(new PointF(x, y));
        var up = true;
        while (x < x1)
        {
            var next = Math.Min(x1, x + wavelength / 2f);
            var dir = up ? -1f : 1f; // screen y grows downward; alternate humps
            var c1 = new PointF(x + (next - x) / 2f, y + dir * amplitude);
            var c2 = new PointF(x + (next - x) / 2f, y + dir * amplitude);
            pb.AddCubicBezier(new PointF(x, y), c1, c2, new PointF(next, y));
            x = next;
            up = !up;
        }
        return pb.Build();
    }

    private void DrawTextShadow(DrawingCanvas canvas, DrawTextShadow s, Matrix2D current, float scale, LayoutRect target)
    {
        if (string.IsNullOrEmpty(s.Text))
        {
            return;
        }

        var size = (float)s.FontSize;
        var font = ResolveFont(s.Font, size);
        var color = ToColor(s.Color);

        var originX = (float)(s.X + s.OffsetX);
        var originY = (float)(s.BaselineY + s.OffsetY);
        var toDevice = ToCanvasMatrix(current, scale);

        if (s.Blur <= 0)
        {
            // Sharp shadow: just an offset copy of the text in the shadow color.
            DrawTextRun(canvas, s.Text, s.Shaped, s.Font, size, s.X, originY, toDevice, color,
                GlyphFitX.ForTranslation(current, scale), offsetX: s.OffsetX);
            return;
        }

        // Blurred shadow: render the text into an off-screen transparent buffer,
        // Gaussian-blur it, then composite the result onto the canvas at the
        // shadow offset. The buffer is sized in CSS px (1:1) with padding for
        // the blur spread; the canvas transform handles device scaling when the
        // blurred bitmap is blitted back.
        var em = font.FontMetrics.UnitsPerEm > 0 ? size / (float)font.FontMetrics.UnitsPerEm : size / 1000f;
        var ascent = Math.Abs(font.FontMetrics.HorizontalMetrics.Ascender) * em;
        var descent = Math.Abs(font.FontMetrics.HorizontalMetrics.Descender) * em;
        var advance = TextMeasurer.MeasureAdvance(s.Text, FontLookup.BaselineTextOptions(font, s.Font.DisableKerning));
        var pad = MathF.Ceiling((float)s.Blur * 3) + 2;
        var layerWidth = Math.Ceiling(advance.Width) + 2d * pad;
        var layerHeight = Math.Ceiling(ascent + descent) + 2d * pad;
        if (layerWidth <= 0 || layerHeight <= 0 || layerWidth * layerHeight > MaxLayerPixels
            || !Intersects(TransformedAabb(new LayoutRect(originX - pad, originY - ascent - pad, layerWidth, layerHeight), current), target))
        {
            return;
        }

        // A wide blur low-passes the glyphs so far that drawing them at a
        // reduced size and scaling the blurred layer back up loses nothing
        // visible, and both the glyph fill and the blur cost shrink with the
        // square of the reduction.
        var reduction = Math.Clamp((int)MathF.Floor((float)s.Blur / ShadowSigmaPerReducedPixel), 1, MaxShadowReduction);
        var width = ((int)layerWidth + reduction - 1) / reduction;
        var height = ((int)layerHeight + reduction - 1) / reduction;

        using var glyphLayer = new RasterSurface(width, height);

        // The layer's top is the ascent above the baseline, plus the padding.
        glyphLayer.Paint(c =>
        {
            var toLayer = Matrix4x4.CreateScale(1f / reduction);
            c.Save(new DrawingOptions { Transform = toLayer });
            DrawTextRun(c, s.Text, s.Shaped, s.Font, size, pad, pad + ascent, toLayer, color,
                GlyphFitX.ForTranslation(current, scale, cssOffset: s.X - pad));
            c.Restore();
        });
        LayerBlur.Blur(glyphLayer, (float)s.Blur / reduction, BlurEdge.Transparent);

        // Composite at the offset origin minus the padding we added. A reduced
        // layer holds no detail a bilinear upscale could lose.
        var destRect = new RectangleF(originX - pad, originY - ascent - pad, width * reduction, height * reduction);
        canvas.DrawImage(glyphLayer, new Rectangle(0, 0, width, height), destRect);
    }

    private void DrawImage(DrawingCanvas canvas, DrawImage item, Matrix2D current, LayoutRect target)
    {
        if (item.Bounds.Width <= 0 || item.Bounds.Height <= 0)
        {
            return;
        }

        var decoded = item.Source;
        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
        {
            return;
        }

        var deviceBounds = TransformedAabb(item.Bounds, current);
        if (!Intersects(deviceBounds, target))
        {
            return;
        }

        using var pixels = decoded.BorrowPixels();
        using var src = new RasterSurface(MemoryMarshal.AsMemory(pixels.Pixels), decoded.Width, decoded.Height);
        Rectangle sourceRect;
        if (item.SourceRect is { } sr)
        {
            // Clamp to the source dimensions so a slice that overruns the
            // image (e.g. a sprite-sheet edge with sub-pixel rounding) still
            // produces a valid integer rect.
            var x = Math.Clamp((int)Math.Round(sr.X), 0, decoded.Width);
            var y = Math.Clamp((int)Math.Round(sr.Y), 0, decoded.Height);
            var w = Math.Clamp((int)Math.Round(sr.Width), 0, decoded.Width - x);
            var h = Math.Clamp((int)Math.Round(sr.Height), 0, decoded.Height - y);
            if (w <= 0 || h <= 0)
            {
                return;
            }

            sourceRect = new Rectangle(x, y, w, h);
        }
        else
        {
            sourceRect = new Rectangle(0, 0, decoded.Width, decoded.Height);
        }
        var destRect = ToRectF(item.Bounds);

        canvas.DrawImage(src, sourceRect, destRect);
    }

    /// <summary>
    /// Rasterizes the image at the device size its rectangle covers under the
    /// current transform, then draws the visible part from that raster.
    /// </summary>
    private void DrawVectorImage(DrawingCanvas canvas, DrawVectorImage item, float scale, Matrix2D current, LayoutRect target)
    {
        if (item.Bounds.Width <= 0 || item.Bounds.Height <= 0 || item.ImageRect.Width <= 0 || item.ImageRect.Height <= 0
            || !Intersects(TransformedAabb(item.Bounds, current), target))
        {
            return;
        }

        var deviceScale = scale * DeviceScaleOf(current);
        using var borrowed = item.Image.Borrow(
            Math.Max(1, (int)Math.Ceiling(item.ImageRect.Width * deviceScale)),
            Math.Max(1, (int)Math.Ceiling(item.ImageRect.Height * deviceScale)),
            (float)deviceScale);
        var raster = borrowed.Image;
        var unitX = raster.Width / item.ImageRect.Width;
        var unitY = raster.Height / item.ImageRect.Height;
        var x = Math.Clamp((int)Math.Round((item.Bounds.X - item.ImageRect.X) * unitX), 0, raster.Width);
        var y = Math.Clamp((int)Math.Round((item.Bounds.Y - item.ImageRect.Y) * unitY), 0, raster.Height);
        var w = Math.Clamp((int)Math.Round(item.Bounds.Width * unitX), 0, raster.Width - x);
        var h = Math.Clamp((int)Math.Round(item.Bounds.Height * unitY), 0, raster.Height - y);
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var dest = ToRectF(item.Bounds);
        using var src = new RasterSurface(MemoryMarshal.AsMemory(raster.Pixels), raster.Width, raster.Height);
        canvas.DrawImage(src, new Rectangle(x, y, w, h), dest);
    }

    /// <summary>The larger axis scale of a transform, so a raster drawn
    /// under it is never upsampled.</summary>
    private static double DeviceScaleOf(Matrix2D m)
    {
        var sx = Math.Sqrt((m.A * m.A) + (m.B * m.B));
        var sy = Math.Sqrt((m.C * m.C) + (m.D * m.D));
        var s = Math.Max(sx, sy);
        return double.IsFinite(s) && s > 0 ? s : 1;
    }

    private static Rectangle ToDeviceTarget(LayoutRect target, float scale)
    {
        var left = (int)Math.Floor(target.X * scale);
        var top = (int)Math.Floor(target.Y * scale);
        return Rectangle.FromLTRB(left, top, (int)Math.Ceiling(target.Right * scale), (int)Math.Ceiling(target.Bottom * scale));
    }

    /// <summary>
    /// Finds the part of an offscreen layer that must be rasterized. The layer
    /// renders <paramref name="bounds"/> at <paramref name="px"/> x
    /// <paramref name="py"/> device pixels; <paramref name="window"/> is the
    /// box-local device rectangle that lands in <paramref name="target"/>,
    /// grown by <paramref name="marginPx"/> for filters that read neighbours
    /// and by the blit's resampling reach.
    /// Under a transform other than a translation the window is the whole
    /// layer. Returns false when no part of the layer reaches the target, so
    /// the caller allocates and paints nothing.
    /// </summary>
    private static bool TryGetLayerWindow(LayoutRect bounds, float scale, Matrix2D current, LayoutRect target,
        double marginPx, out int px, out int py, out Rectangle window)
    {
        px = 0;
        py = 0;
        window = default;
        var aabb = TransformedAabb(bounds, current);
        var fullW = Math.Max(1, Math.Ceiling(bounds.Width * scale));
        var fullH = Math.Max(1, Math.Ceiling(bounds.Height * scale));
        if (bounds.Width <= 0 || bounds.Height <= 0 || !Intersects(aabb, target)
            || fullW > MaxLayerAxisPixels || fullH > MaxLayerAxisPixels)
        {
            return false;
        }

        px = (int)fullW;
        py = (int)fullH;
        if (!IsTranslationOnly(current))
        {
            window = new Rectangle(0, 0, px, py);
            return true;
        }

        // Include neighbouring pixels needed by the image sampler.
        marginPx += Math.Ceiling(4 * scale) + 2;
        var sx = px / bounds.Width;
        var sy = py / bounds.Height;
        var left = Math.Floor((Math.Max(aabb.X, target.X) - aabb.X) * sx - marginPx);
        var top = Math.Floor((Math.Max(aabb.Y, target.Y) - aabb.Y) * sy - marginPx);
        var right = Math.Ceiling((Math.Min(aabb.Right, target.Right) - aabb.X) * sx + marginPx);
        var bottom = Math.Ceiling((Math.Min(aabb.Bottom, target.Bottom) - aabb.Y) * sy + marginPx);
        window = Rectangle.FromLTRB(
            (int)Math.Clamp(left, 0, px), (int)Math.Clamp(top, 0, py),
            (int)Math.Clamp(right, 0, px), (int)Math.Clamp(bottom, 0, py));
        return window.Width > 0 && window.Height > 0;
    }

    private static bool IsOversizedLayer(Rectangle window)
        => (long)window.Width * window.Height > MaxLayerPixels;

    /// <summary>
    /// Blits the <paramref name="window"/> of a layer that renders
    /// <paramref name="bounds"/> at <paramref name="px"/> x <paramref name="py"/>
    /// device pixels, mapping each layer pixel where the whole layer would put it.
    /// </summary>
    private void BlitLayerWindow(DrawingCanvas canvas, RasterSurface layer, LayoutRect bounds, int px, int py,
        Rectangle window)
    {
        var ux = bounds.Width / px;
        var uy = bounds.Height / py;
        var dest = new RectangleF(
            (float)(bounds.X + window.X * ux), (float)(bounds.Y + window.Y * uy),
            (float)(window.Width * ux), (float)(window.Height * uy));
        canvas.DrawImage(layer, layer.Bounds, dest);
    }

    private Font ResolveFont(FontSpec spec, float size) => _fontSelector.Resolve(spec, size);

    private static Matrix4x4 ToCanvasMatrix(Matrix2D m, float scale)
    {
        var s = scale > 0 ? scale : 1f;
        // Display-list commands stay in CSS pixels. The canvas transform maps
        // the composed CSS transform into device pixels for the output surface.
        return new Matrix4x4(
            (float)(m.A * s), (float)(m.B * s), 0f, 0f,
            (float)(m.C * s), (float)(m.D * s), 0f, 0f,
            0f, 0f, 1f, 0f,
            (float)(m.E * s), (float)(m.F * s), 0f, 1f);
    }

    private static RectangleF ToRectF(LayoutRect r)
        => new((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);

    private static RectanglePolygon ToRectPath(LayoutRect r)
        => new(ToRectF(r));

    private static RectanglePolygon ToSnappedLayoutRectPath(LayoutRect rect, float scale, Matrix2D transform)
    {
        if (transform.B != 0 || transform.C != 0 || transform.A == 0 || transform.D == 0)
        {
            return ToRectPath(rect);
        }

        // Snap in device space, then map the edges back to the canvas's local space.
        var ratio = scale > 0 ? scale : 1f;
        double Snap(double edge, double stretch, double offset)
            => (Math.Round((edge * stretch + offset) * ratio) / ratio - offset) / stretch;

        var x = Snap(rect.X, transform.A, transform.E);
        var y = Snap(rect.Y, transform.D, transform.F);
        var right = Snap(rect.Right, transform.A, transform.E);
        var bottom = Snap(rect.Bottom, transform.D, transform.F);
        return new RectanglePolygon((float)x, (float)y, (float)(right - x), (float)(bottom - y));
    }

    private static Color ToColor(CssColor c)
        => Color.FromPixel(new Rgba32(c.R, c.G, c.B, c.A));

    // --- wp:M5-css-14 — rounded rects + box-shadow ---------------------------

    // Magic constant for approximating a 90° elliptical arc with a cubic Bézier.
    private const float ArcBezierK = 0.5522847498f;

    /// <summary>
    /// Builds the clip path for a CSS overflow clip. When <paramref name="radii"/>
    /// is non-zero, returns a rounded-rectangle path (CSS Overflow 3 §2.4 —
    /// border-radius clips descendants). When the radii are all zero, returns a
    /// plain axis-aligned rectangle. This helper is the shared entry point for
    /// masking, gradient, and clipping agents — use it instead of calling
    /// <see cref="BuildRoundedRectPath"/> directly when the caller wants the
    /// correct plain-rect shortcut for the zero-radius case.
    /// </summary>
    /// <param name="bounds">The clip region in CSS px (page coordinates).</param>
    /// <param name="radii">The corner radii; pass <see cref="CornerRadii.None"/> for a plain rect.</param>
    internal static VectorPath BuildClipPath(LayoutRect bounds, CornerRadii radii)
        => radii.IsZero ? ToRectPath(bounds) : BuildRoundedRectPath(bounds, radii);

    /// <summary>
    /// Builds a closed rounded-rectangle path for <paramref name="bounds"/> with
    /// independent per-corner elliptical radii. Each corner's radii are clamped
    /// to half the box extent so they never cross. A zero-radius corner degrades
    /// to a sharp right angle. Traced clockwise from the top edge.
    /// </summary>
    private static VectorPath BuildRoundedRectPath(LayoutRect bounds, CornerRadii r)
    {
        var x = (float)bounds.X;
        var y = (float)bounds.Y;
        var w = (float)bounds.Width;
        var h = (float)bounds.Height;
        var right = x + w;
        var bottom = y + h;

        // Clamp each radius to the half-extents of the box.
        var maxX = w / 2f;
        var maxY = h / 2f;
        float Clamp(double v, float max) => Math.Clamp((float)v, 0f, max);
        var tlx = Clamp(r.TopLeftX, maxX); var tly = Clamp(r.TopLeftY, maxY);
        var trx = Clamp(r.TopRightX, maxX); var tryy = Clamp(r.TopRightY, maxY);
        var brx = Clamp(r.BottomRightX, maxX); var bry = Clamp(r.BottomRightY, maxY);
        var blx = Clamp(r.BottomLeftX, maxX); var bly = Clamp(r.BottomLeftY, maxY);

        var pb = new PathBuilder();
        // Top edge, left→right, starting just after the top-left corner.
        pb.MoveTo(new PointF(x + tlx, y));
        pb.LineTo(new PointF(right - trx, y));
        // Top-right corner.
        if (trx > 0 || tryy > 0)
        {
            pb.AddCubicBezier(
                new PointF(right - trx, y),
                new PointF(right - trx + trx * ArcBezierK, y),
                new PointF(right, y + tryy - tryy * ArcBezierK),
                new PointF(right, y + tryy));
        }
        // Right edge.
        pb.LineTo(new PointF(right, bottom - bry));
        // Bottom-right corner.
        if (brx > 0 || bry > 0)
        {
            pb.AddCubicBezier(
                new PointF(right, bottom - bry),
                new PointF(right, bottom - bry + bry * ArcBezierK),
                new PointF(right - brx + brx * ArcBezierK, bottom),
                new PointF(right - brx, bottom));
        }
        // Bottom edge.
        pb.LineTo(new PointF(x + blx, bottom));
        // Bottom-left corner.
        if (blx > 0 || bly > 0)
        {
            pb.AddCubicBezier(
                new PointF(x + blx, bottom),
                new PointF(x + blx - blx * ArcBezierK, bottom),
                new PointF(x, bottom - bly + bly * ArcBezierK),
                new PointF(x, bottom - bly));
        }
        // Left edge.
        pb.LineTo(new PointF(x, y + tly));
        // Top-left corner.
        if (tlx > 0 || tly > 0)
        {
            pb.AddCubicBezier(
                new PointF(x, y + tly),
                new PointF(x, y + tly - tly * ArcBezierK),
                new PointF(x + tlx - tlx * ArcBezierK, y),
                new PointF(x + tlx, y));
        }

        pb.CloseFigure();
        return pb.Build();
    }

    /// <summary>
    /// Paints a single outer drop shadow (CSS Backgrounds 3 §6). The shadow
    /// silhouette — the box grown by <c>Spread</c>, with its corner radii grown
    /// to match — is rasterized into a transparent offscreen image at CSS-pixel
    /// resolution, blurred by a Gaussian of σ = blur/2, then blitted at the
    /// shadow offset through the same canvas transform every other primitive
    /// uses (so the device <paramref name="scale"/> composes correctly). Inset
    /// layers branch to <see cref="DrawInsetBoxShadow"/>.
    /// </summary>
    private void DrawBoxShadow(DrawingCanvas canvas, DrawBoxShadow shadow, float scale, Matrix2D current)
    {
        if (shadow.Inset)
        {
            DrawInsetBoxShadow(canvas, shadow, scale, current);
            return;
        }

        // Translations let cached device-resolution shadows draw without resampling.
        var fast = IsTranslationOnly(current);
        var rasterScale = fast && scale > 0 ? scale : 1f;
        var scaled = rasterScale == 1f ? shadow : ScaleShadow(shadow, rasterScale);
        if (!TryGetBoxShadowRasterGeometry(scaled, out var geometry))
        {
            return;
        }

        var key = BoxShadowCacheKey.From(scaled, geometry, rasterScale) with { Partition = Caches.Partition };
        if (!Caches.BoxShadows.TryGet(key, out var raster))
        {
            using var drawn = RasterizeBoxShadow(scaled, geometry);
            raster = BoxShadowRaster.CopyOf(drawn);
            Interlocked.Increment(ref _boxShadowRasterizations);
            Caches.BoxShadows.Put(key, raster);
        }

        using var shadowImage = raster.Wrap();

        var sourceRect = new Rectangle(0, 0, geometry.ImageWidth, geometry.ImageHeight);
        if (fast)
        {
            DrawDeviceScaledShadow(canvas, shadowImage, sourceRect, new RectangleF(
                (float)(geometry.Destination.X + current.E * rasterScale),
                (float)(geometry.Destination.Y + current.F * rasterScale),
                geometry.ImageWidth,
                geometry.ImageHeight));
            return;
        }

        canvas.DrawImage(shadowImage, sourceRect, ToRectF(geometry.Destination));
    }

    /// <summary>True when <paramref name="m"/> moves content without scaling,
    /// rotating, or shearing it — the only transforms under which a
    /// device-resolution shadow raster can be blitted 1:1.</summary>
    private static bool IsTranslationOnly(Matrix2D m)
        => m.A == 1 && m.B == 0 && m.C == 0 && m.D == 1;

    /// <summary>Returns a copy of <paramref name="shadow"/> with every CSS
    /// length scaled into device pixels, so the raster helpers produce a
    /// device-resolution image without learning about scale themselves.</summary>
    private static DrawBoxShadow ScaleShadow(DrawBoxShadow shadow, float scale) => shadow with
    {
        Bounds = new LayoutRect(
            shadow.Bounds.X * scale, shadow.Bounds.Y * scale,
            shadow.Bounds.Width * scale, shadow.Bounds.Height * scale),
        Radii = ScaleRadii(shadow.Radii, scale),
        OffsetX = shadow.OffsetX * scale,
        OffsetY = shadow.OffsetY * scale,
        Blur = shadow.Blur * scale,
        Spread = shadow.Spread * scale,
    };

    /// <summary>Blits a device-resolution shadow raster at a device-pixel
    /// destination under an identity transform. Source and destination are the
    /// same size, so the draw is a plain blit — no resampling pass runs.</summary>
    private static void DrawDeviceScaledShadow(DrawingCanvas canvas, RasterSurface shadowImage, Rectangle sourceRect, RectangleF deviceDest)
    {
        canvas.Save(new DrawingOptions());
        try
        {
            canvas.DrawImage(shadowImage, sourceRect, deviceDest);
        }
        finally
        {
            canvas.Restore();
        }
    }

    // Cache-miss rasterizations since backend construction (outer + inset).
    // Read by tests to prove a steady-state frame serves shadows from cache.
    private int _boxShadowRasterizations;
    internal int BoxShadowRasterizationsForTest => _boxShadowRasterizations;

    // Above this sigma the shadow rasters at reduced resolution and upscales
    // once at the end — the Gaussian's cost is O(pixels x kernel), so both
    // shrink with the factor. A big card shadow (blur 40 px at a 2x display)
    // cost ~200 ms at full resolution and single-digit ms downsampled; the
    // upscale of an inherently low-passed image is visually exact.
    private const float MaxShadowSigmaPerRaster = 4f;

    // A blurred text shadow draws its glyphs with at least this deviation, in
    // layer pixels, left after the reduction.
    private const float ShadowSigmaPerReducedPixel = 4f;

    private const int MaxShadowReduction = 16;

    private RasterSurface RasterizeBoxShadow(DrawBoxShadow shadow, BoxShadowRasterGeometry geometry)
    {
        // Grow each corner radius by the spread so the silhouette stays a
        // rounded rect that hugs the box. A negative spread shrinks it.
        var grown = GrowRadii(shadow.Radii, shadow.Spread);
        var sigma = (float)(Math.Max(0, shadow.Blur) / 2d);
        var down = (int)Math.Clamp(MathF.Floor(sigma / MaxShadowSigmaPerRaster), 1, 8);

        if (down > 1)
        {
            // Proportional small raster: every coordinate divides by the
            // factor exactly (no per-scale rounding constants), so the single
            // upscale lands the silhouette where the full-resolution raster
            // would have.
            var w = Math.Max(1, (geometry.ImageWidth + down - 1) / down);
            var h = Math.Max(1, (geometry.ImageHeight + down - 1) / down);
            var silhouetteSmall = new LayoutRect(
                geometry.Margin / (double)down, geometry.Margin / (double)down,
                geometry.SilhouetteWidth / (double)down, geometry.SilhouetteHeight / (double)down);
            var shapeSmall = BuildRoundedRectPath(silhouetteSmall, ScaleRadii(grown, 1f / down));
            var small = new RasterSurface(w, h);
            small.Paint(c => c.Fill(Brushes.Solid(ToColor(shadow.Color)), shapeSmall));
            small.GaussianBlur(sigma / down);
            small.Resize(geometry.ImageWidth, geometry.ImageHeight);
            return small;
        }

        var silhouette = new LayoutRect(geometry.Margin, geometry.Margin, geometry.SilhouetteWidth, geometry.SilhouetteHeight);
        var shape = BuildRoundedRectPath(silhouette, grown);

        var shadowImage = new RasterSurface(geometry.ImageWidth, geometry.ImageHeight);
        shadowImage.Paint(c => c.Fill(Brushes.Solid(ToColor(shadow.Color)), shape));
        if (shadow.Blur > 0)
        {
            shadowImage.GaussianBlur(sigma);
        }

        return shadowImage;
    }

    /// <summary>
    /// Paints a single inset box-shadow layer (CSS Backgrounds 3 §7.1.1). The
    /// display item's <c>Bounds</c> is the element's PADDING box and its
    /// <c>Radii</c> the padding-box inner radii — the builder resolves both.
    /// The shadow is the region between the padding edge and the inner
    /// silhouette (the padding box translated by (OffsetX, OffsetY) and shrunk
    /// by Spread on every side), rasterized offscreen as an opaque plane with
    /// the silhouette knocked out, blurred by a Gaussian of σ = Blur/2, then
    /// clipped to the rounded padding box and blitted through the canvas
    /// transform. A positive OffsetX shifts the silhouette right and thickens
    /// the LEFT band, matching the spec's offset direction for inner shadows
    /// (verified against Chromium).
    /// </summary>
    private void DrawInsetBoxShadow(DrawingCanvas canvas, DrawBoxShadow shadow, float scale, Matrix2D current)
    {
        if (shadow.Color.A == 0)
        {
            return;
        }

        // Same device-scale fast path as the outer shadow: under a pure
        // translation the ring is rasterized at device resolution and blitted
        // 1:1, so no per-draw resample runs.
        var fast = IsTranslationOnly(current);
        var rasterScale = fast && scale > 0 ? scale : 1f;
        var scaled = rasterScale == 1f ? shadow : ScaleShadow(shadow, rasterScale);

        var padW = scaled.Bounds.Width;
        var padH = scaled.Bounds.Height;
        if (padW <= 0 || padH <= 0)
        {
            return;
        }

        var blur = Math.Max(0, scaled.Blur);
        var margin = (int)Math.Ceiling(blur * 1.5) + 2;
        var imgW = (int)Math.Ceiling(padW) + 2 * margin;
        var imgH = (int)Math.Ceiling(padH) + 2 * margin;
        if ((long)imgW * imgH > 64_000_000L)
        {
            return;
        }

        var key = BoxShadowCacheKey.FromInset(scaled, imgW, imgH, margin, rasterScale) with { Partition = Caches.Partition };
        if (!Caches.BoxShadows.TryGet(key, out var raster))
        {
            using var drawn = RasterizeInsetBoxShadow(scaled, imgW, imgH, margin);
            raster = BoxShadowRaster.CopyOf(drawn);
            Interlocked.Increment(ref _boxShadowRasterizations);
            Caches.BoxShadows.Put(key, raster);
        }

        using var shadowImage = raster.Wrap();

        var sourceRect = new Rectangle(0, 0, imgW, imgH);
        if (fast)
        {
            DrawDeviceScaledShadow(canvas, shadowImage, sourceRect, new RectangleF(
                (float)(scaled.Bounds.X + current.E * rasterScale - margin),
                (float)(scaled.Bounds.Y + current.F * rasterScale - margin),
                imgW,
                imgH));
            return;
        }

        var dest = new LayoutRect(shadow.Bounds.X - margin, shadow.Bounds.Y - margin, imgW, imgH);
        canvas.DrawImage(shadowImage, sourceRect, ToRectF(dest));
    }

    private static RasterSurface RasterizeInsetBoxShadow(DrawBoxShadow shadow, int imgW, int imgH, int margin)
    {
        // "As if everything outside the padding edge were opaque": start from
        // a fully filled plane (margins included, so the blur at the padding
        // edge samples opaque neighbours), then knock the silhouette out.
        var shadowImage = new RasterSurface(imgW, imgH, new Rgba32(shadow.Color.R, shadow.Color.G, shadow.Color.B, shadow.Color.A));

        // Inner silhouette: the padding box translated by the offset, shrunk
        // by the spread (positive spread thickens the shadow ring; negative
        // grows the silhouette and thins it). Its radii shrink/grow with it.
        var holeW = shadow.Bounds.Width - 2 * shadow.Spread;
        var holeH = shadow.Bounds.Height - 2 * shadow.Spread;
        if (holeW > 0 && holeH > 0)
        {
            var hole = new LayoutRect(
                margin + shadow.OffsetX + shadow.Spread,
                margin + shadow.OffsetY + shadow.Spread,
                holeW,
                holeH);
            KnockOutAlphaByPath(shadowImage, BuildClipPath(hole, GrowRadii(shadow.Radii, -shadow.Spread)));
        }

        if (shadow.Blur > 0)
        {
            LayerBlur.Blur(shadowImage, (float)(Math.Max(0, shadow.Blur) / 2d), BlurEdge.Clamp);
        }

        // Clip to the (rounded) padding box — this also clears the bleed
        // margins, so the blit never paints outside the padding edge.
        ApplyClipMask(shadowImage, BuildClipPath(new LayoutRect(margin, margin, shadow.Bounds.Width, shadow.Bounds.Height), shadow.Radii));
        return shadowImage;
    }

    /// <summary>
    /// Zero the alpha of <paramref name="layer"/> inside
    /// <paramref name="holePath"/> (anti-aliased: partially covered edge
    /// pixels keep partial alpha). The inverse of <see cref="ApplyClipMask"/>
    /// — used by the inset box-shadow rasterizer to cut the inner silhouette
    /// out of the opaque shadow plane before blurring.
    /// </summary>
    private static void KnockOutAlphaByPath(RasterSurface layer, VectorPath holePath)
    {
        using var holeMask = new RasterSurface(layer.Width, layer.Height);
        holeMask.Paint(c => c.Fill(Brushes.Solid(Color.White), holePath));

        var height = Math.Min(layer.Height, holeMask.Height);
        for (var y = 0; y < height; y++)
        {
            var targetRow = layer.Row(y);
            var maskRow = holeMask.Row(y);
            var width = Math.Min(targetRow.Length, maskRow.Length);
            for (var x = 0; x < width; x++)
            {
                // Multiply by the inverse mask coverage: full coverage
                // erases, edge coverage feathers, none keeps the fill.
                var a = (targetRow[x].A * (255 - maskRow[x].A) + 127) / 255;
                targetRow[x].A = (byte)a;
            }
        }
    }

    private static bool BoxShadowIntersectsTarget(DrawBoxShadow shadow, Matrix2D current, LayoutRect target)
        => shadow.Inset
            // Inner shadows are clipped to the padding box the item carries.
            ? Intersects(TransformedAabb(shadow.Bounds, current), target)
            : TryGetBoxShadowRasterGeometry(shadow, out var geometry)
              && Intersects(TransformedAabb(geometry.Destination, current), target);

    private static bool TryGetBoxShadowRasterGeometry(DrawBoxShadow shadow, out BoxShadowRasterGeometry geometry)
    {
        geometry = default;
        if (shadow.Inset)
        {
            return false; // inner shadows deferred
        }

        if (shadow.Color.A == 0)
        {
            return false;
        }

        var spread = shadow.Spread;
        var silhouetteW = shadow.Bounds.Width + 2 * spread;
        var silhouetteH = shadow.Bounds.Height + 2 * spread;
        if (silhouetteW <= 0 || silhouetteH <= 0)
        {
            return false;
        }

        var blur = Math.Max(0, shadow.Blur);
        var margin = (int)Math.Ceiling(blur * 1.5) + 2;
        var imgW = (int)Math.Ceiling(silhouetteW) + 2 * margin;
        var imgH = (int)Math.Ceiling(silhouetteH) + 2 * margin;
        if (imgW <= 0 || imgH <= 0 || (long)imgW * imgH > 64_000_000L)
        {
            return false;
        }

        var destX = shadow.Bounds.X - spread + shadow.OffsetX - margin;
        var destY = shadow.Bounds.Y - spread + shadow.OffsetY - margin;
        geometry = new BoxShadowRasterGeometry(
            silhouetteW,
            silhouetteH,
            margin,
            imgW,
            imgH,
            new LayoutRect(destX, destY, imgW, imgH));
        return true;
    }

    internal readonly record struct BoxShadowRasterGeometry(
        double SilhouetteWidth,
        double SilhouetteHeight,
        int Margin,
        int ImageWidth,
        int ImageHeight,
        LayoutRect Destination);

    private static LayoutRect TransformedAabb(LayoutRect r, Matrix2D m)
    {
        if (m.IsIdentity)
        {
            return r;
        }

        var (x0, y0) = m.Transform(r.X, r.Y);
        var (x1, y1) = m.Transform(r.X + r.Width, r.Y);
        var (x2, y2) = m.Transform(r.X + r.Width, r.Y + r.Height);
        var (x3, y3) = m.Transform(r.X, r.Y + r.Height);
        var minX = Math.Min(Math.Min(x0, x1), Math.Min(x2, x3));
        var minY = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3));
        var maxX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3));
        var maxY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));
        return new LayoutRect(minX, minY, maxX - minX, maxY - minY);
    }

    private static LayoutRect Intersection(LayoutRect a, LayoutRect b)
    {
        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        return new LayoutRect(left, top, Math.Max(0, Math.Min(a.Right, b.Right) - left), Math.Max(0, Math.Min(a.Bottom, b.Bottom) - top));
    }

    private static bool Intersects(LayoutRect a, LayoutRect b)
        => a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

    private static CornerRadii GrowRadii(CornerRadii r, double by)
    {
        static double G(double v, double by) => v <= 0 ? 0 : Math.Max(0, v + by);
        return new CornerRadii(
            G(r.TopLeftX, by), G(r.TopLeftY, by),
            G(r.TopRightX, by), G(r.TopRightY, by),
            G(r.BottomRightX, by), G(r.BottomRightY, by),
            G(r.BottomLeftX, by), G(r.BottomLeftY, by));
    }

    // --- Tier 4 items 11+12 — outline + dashed/dotted/double border sides ----

    /// <summary>
    /// Rasterizes a <see cref="DisplayList.DrawBorderSides"/>: each border side
    /// is drawn separately between its corner boundaries. For a square corner
    /// the horizontal sides own the corner pixels and the vertical sides start
    /// inside the adjacent band; for a rounded corner every side’s straight
    /// run stops at the radius tangent and the corner arc is stroked SOLID in
    /// the adjacent side’s color (v1 simplification — dashes do not follow
    /// the curve). One path is built per side, so a dashed side costs a single
    /// fill regardless of dash count.
    /// </summary>
    private static void DrawBorderSides(DrawingCanvas canvas, DrawBorderSides b)
    {
        var x = (float)b.Bounds.X;
        var y = (float)b.Bounds.Y;
        var w = (float)b.Bounds.Width;
        var h = (float)b.Bounds.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var right = x + w;
        var bottom = y + h;

        // Corner radii clamped to the half extents, like BuildRoundedRectPath.
        var maxX = w / 2f;
        var maxY = h / 2f;
        float Clamp(double v, float max) => Math.Clamp((float)v, 0f, max);
        var tlx = Clamp(b.Radii.TopLeftX, maxX); var tly = Clamp(b.Radii.TopLeftY, maxY);
        var trx = Clamp(b.Radii.TopRightX, maxX); var tryy = Clamp(b.Radii.TopRightY, maxY);
        var brx = Clamp(b.Radii.BottomRightX, maxX); var bry = Clamp(b.Radii.BottomRightY, maxY);
        var blx = Clamp(b.Radii.BottomLeftX, maxX); var bly = Clamp(b.Radii.BottomLeftY, maxY);

        var topW = (float)b.TopWidth;
        var rightW = (float)b.RightWidth;
        var bottomW = (float)b.BottomWidth;
        var leftW = (float)b.LeftWidth;

        var paintTop = topW > 0 && b.TopStyle != BorderSideStyle.None && b.TopColor.A > 0;
        var paintRight = rightW > 0 && b.RightStyle != BorderSideStyle.None && b.RightColor.A > 0;
        var paintBottom = bottomW > 0 && b.BottomStyle != BorderSideStyle.None && b.BottomColor.A > 0;
        var paintLeft = leftW > 0 && b.LeftStyle != BorderSideStyle.None && b.LeftColor.A > 0;

        if (paintTop)
        {
            var x0 = tlx > 0 ? x + tlx : x;
            var x1 = trx > 0 ? right - trx : right;
            DrawBorderSideRun(canvas, horizontal: true, x0, x1, edge: y, inward: 1f, topW, ToColor(b.TopColor), b.TopStyle);
        }
        if (paintBottom)
        {
            var x0 = blx > 0 ? x + blx : x;
            var x1 = brx > 0 ? right - brx : right;
            DrawBorderSideRun(canvas, horizontal: true, x0, x1, edge: bottom, inward: -1f, bottomW, ToColor(b.BottomColor), b.BottomStyle);
        }
        if (paintLeft)
        {
            var y0 = tly > 0 ? y + tly : y + (paintTop ? topW : 0f);
            var y1 = bly > 0 ? bottom - bly : bottom - (paintBottom ? bottomW : 0f);
            DrawBorderSideRun(canvas, horizontal: false, y0, y1, edge: x, inward: 1f, leftW, ToColor(b.LeftColor), b.LeftStyle);
        }
        if (paintRight)
        {
            var y0 = tryy > 0 ? y + tryy : y + (paintTop ? topW : 0f);
            var y1 = bry > 0 ? bottom - bry : bottom - (paintBottom ? bottomW : 0f);
            DrawBorderSideRun(canvas, horizontal: false, y0, y1, edge: right, inward: -1f, rightW, ToColor(b.RightColor), b.RightStyle);
        }

        // Rounded corners: stroke each quarter arc solid along the band’s
        // centre line (v1 — the dash pattern does not continue around the
        // curve). The arc takes the adjacent horizontal side’s color when
        // that side paints, else the vertical side’s.
        if (tlx > 0 || tly > 0)
        {
            DrawSolidCornerArc(canvas, x + tlx, y + tly, tlx, tly, sx: -1f, sy: -1f, paintTop, paintLeft, topW, leftW, b.TopColor, b.LeftColor);
        }

        if (trx > 0 || tryy > 0)
        {
            DrawSolidCornerArc(canvas, right - trx, y + tryy, trx, tryy, sx: 1f, sy: -1f, paintTop, paintRight, topW, rightW, b.TopColor, b.RightColor);
        }

        if (brx > 0 || bry > 0)
        {
            DrawSolidCornerArc(canvas, right - brx, bottom - bry, brx, bry, sx: 1f, sy: 1f, paintBottom, paintRight, bottomW, rightW, b.BottomColor, b.RightColor);
        }

        if (blx > 0 || bly > 0)
        {
            DrawSolidCornerArc(canvas, x + blx, bottom - bly, blx, bly, sx: -1f, sy: 1f, paintBottom, paintLeft, bottomW, leftW, b.BottomColor, b.LeftColor);
        }
    }

    /// <summary>
    /// Draws one border side’s straight run. <paramref name="a0"/> /
    /// <paramref name="a1"/> bound the run along the side’s axis
    /// (<paramref name="horizontal"/> picks the axis), <paramref name="edge"/>
    /// is the box edge coordinate on the cross axis, and
    /// <paramref name="inward"/> is +1 when the band grows toward larger
    /// cross-axis values (top / left) or −1 (bottom / right). Dash geometry:
    /// dashed → rectangular dashes, 2:1 dash:gap, a dash anchored at each end;
    /// dotted → round dots of diameter <paramref name="thickness"/> spaced
    /// about twice the width, inset one radius from the run ends; double →
    /// two strokes each one third of the width with the middle third empty.
    /// All segments of a side land in one path, so the side costs one fill.
    /// </summary>
    private static void DrawBorderSideRun(DrawingCanvas canvas, bool horizontal, float a0, float a1, float edge, float inward, float thickness, Color color, BorderSideStyle style)
    {
        var run = a1 - a0;
        if (run <= 0 || thickness <= 0)
        {
            return;
        }

        var near = inward > 0 ? edge : edge - thickness;
        var pb = new PathBuilder();
        switch (style)
        {
            case BorderSideStyle.Dashed:
                {
                    // run = n·dash + (n−1)·gap with dash = 2·gap, n picked so the
                    // gap stays close to one border width.
                    var n = Math.Max(1, (int)Math.Round((run / thickness + 1d) / 3d));
                    var gap = run / (3f * n - 1f);
                    var dash = 2f * gap;
                    for (var i = 0; i < n; i++)
                    {
                        var s = a0 + i * (dash + gap);
                        AddBandRect(pb, horizontal, s, s + dash, near, thickness);
                    }
                    break;
                }
            case BorderSideStyle.Dotted:
                {
                    var r = thickness / 2f;
                    var cross = edge + inward * r;
                    var c0 = a0 + r;
                    var c1 = a1 - r;
                    var span = c1 - c0;
                    if (span <= 0)
                    {
                        var mid = (a0 + a1) / 2f;
                        AddDotFigure(pb, horizontal ? mid : cross, horizontal ? cross : mid, r);
                    }
                    else
                    {
                        var intervals = Math.Max(1, (int)Math.Round(span / (2f * thickness)));
                        var step = span / intervals;
                        for (var i = 0; i <= intervals; i++)
                        {
                            var c = c0 + i * step;
                            AddDotFigure(pb, horizontal ? c : cross, horizontal ? cross : c, r);
                        }
                    }
                    break;
                }
            case BorderSideStyle.Double:
                {
                    var third = thickness / 3f;
                    var nearOuter = inward > 0 ? edge : edge - third;
                    var nearInner = inward > 0 ? edge + 2f * third : edge - thickness;
                    AddBandRect(pb, horizontal, a0, a1, nearOuter, third);
                    AddBandRect(pb, horizontal, a0, a1, nearInner, third);
                    break;
                }
            default:
                AddBandRect(pb, horizontal, a0, a1, near, thickness);
                break;
        }
        canvas.Fill(Brushes.Solid(color), pb.Build());
    }

    /// <summary>Adds one axis-aligned band rectangle figure to <paramref name="pb"/>.</summary>
    private static void AddBandRect(PathBuilder pb, bool horizontal, float s0, float s1, float near, float t)
    {
        pb.StartFigure();
        if (horizontal)
        {
            pb.MoveTo(new PointF(s0, near));
            pb.LineTo(new PointF(s1, near));
            pb.LineTo(new PointF(s1, near + t));
            pb.LineTo(new PointF(s0, near + t));
        }
        else
        {
            pb.MoveTo(new PointF(near, s0));
            pb.LineTo(new PointF(near + t, s0));
            pb.LineTo(new PointF(near + t, s1));
            pb.LineTo(new PointF(near, s1));
        }
        pb.CloseFigure();
    }

    /// <summary>
    /// Adds a circular dot figure (four cubic Bézier quadrants) to
    /// <paramref name="pb"/> so a whole dotted side stays one path.
    /// </summary>
    private static void AddDotFigure(PathBuilder pb, float cx, float cy, float r)
    {
        var k = ArcBezierK * r;
        pb.StartFigure();
        pb.MoveTo(new PointF(cx + r, cy));
        pb.AddCubicBezier(new PointF(cx + r, cy), new PointF(cx + r, cy + k), new PointF(cx + k, cy + r), new PointF(cx, cy + r));
        pb.AddCubicBezier(new PointF(cx, cy + r), new PointF(cx - k, cy + r), new PointF(cx - r, cy + k), new PointF(cx - r, cy));
        pb.AddCubicBezier(new PointF(cx - r, cy), new PointF(cx - r, cy - k), new PointF(cx - k, cy - r), new PointF(cx, cy - r));
        pb.AddCubicBezier(new PointF(cx, cy - r), new PointF(cx + k, cy - r), new PointF(cx + r, cy - k), new PointF(cx + r, cy));
        pb.CloseFigure();
    }

    /// <summary>
    /// Strokes one rounded-border quarter arc solid along the band centre
    /// line. (<paramref name="cx"/>, <paramref name="cy"/>) is the corner
    /// ellipse centre, <paramref name="rx"/>/<paramref name="ry"/> the outer
    /// corner radii, and <paramref name="sx"/>/<paramref name="sy"/> point
    /// from the centre toward the box corner (−1,−1 = top-left). The pen is
    /// as wide as the wider adjacent painted side.
    /// </summary>
    private static void DrawSolidCornerArc(DrawingCanvas canvas, float cx, float cy, float rx, float ry, float sx, float sy, bool hPainted, bool vPainted, float hW, float vW, CssColor hColor, CssColor vColor)
    {
        if (!hPainted && !vPainted)
        {
            return;
        }

        var penW = Math.Max(hPainted ? hW : 0f, vPainted ? vW : 0f);
        if (penW <= 0)
        {
            return;
        }

        var color = hPainted ? hColor : vColor;

        // Centre-line radii: the outer radius pulled in by half the adjacent
        // side’s width on each axis.
        var rcx = Math.Max(0f, rx - (vPainted ? vW : penW) / 2f);
        var rcy = Math.Max(0f, ry - (hPainted ? hW : penW) / 2f);
        if (rcx <= 0 && rcy <= 0)
        {
            return;
        }

        // S sits on the horizontal side’s centre line, E on the vertical’s.
        var s = new PointF(cx, cy + sy * rcy);
        var e = new PointF(cx + sx * rcx, cy);
        var c1 = new PointF(cx + sx * ArcBezierK * rcx, s.Y);
        var c2 = new PointF(e.X, cy + sy * ArcBezierK * rcy);
        var pb = new PathBuilder();
        pb.MoveTo(s);
        pb.AddCubicBezier(s, c1, c2, e);
        canvas.Draw(Pens.Solid(ToColor(color), penW), pb.Build());
    }

    // --- Tier 4 item 18 — Filter Effects 1 `filter` + `backdrop-filter` ------

    /// <summary>
    /// Renders display-list items from <paramref name="start"/> to
    /// <paramref name="end"/> (exclusive) into a transparent offscreen layer
    /// (Filter Effects 1 §10 group rendering), runs the filter chain over it IN
    /// ORDER, and blits the result through the current canvas transform. The
    /// offscreen covers the union of the border box and the bracketed items'
    /// painted bounds, padded by the chain's blur/offset halo
    /// (<see cref="FilterFunction.HaloPadding"/>) so the Gaussian never samples
    /// the layer edge — without the padding edges go dark and the blur is
    /// cropped.
    /// </summary>
    private void ApplyFilterGroup(DrawingCanvas canvas, IReadOnlyList<DisplayItem> items, int start, int end,
        PushFilter pushFilter, float scale, FrameResources frame, Stack<Matrix2D> transforms, LayoutRect target)
    {
        var filters = pushFilter.Filters;
        var degenerate = filters.Count == 0;

        LayoutRect bounds = default;
        int px = 0, py = 0;
        Rectangle window = default;
        var current = transforms.Peek();
        if (!degenerate)
        {
            // Union the bracket's painted extents with the border box
            // (descendants may overflow it, even an empty one), then add the
            // halo padding.
            bounds = DisplayItemBounds.UnionGroupBounds(items, start, end, pushFilter.Bounds);
            var pad = FilterFunction.HaloPadding(filters);
            bounds = new LayoutRect(bounds.X - pad, bounds.Y - pad, bounds.Width + 2 * pad, bounds.Height + 2 * pad);

            // The layer already crops the group to these bounds, so a group
            // that misses the target paints nothing: skip it with its children.
            // The caller resumes past the matching PopFilter. The window keeps
            // the halo around the visible part, since blur and drop-shadow
            // read pixels up to that far away.
            if (!TryGetLayerWindow(bounds, scale, current, target, pad * scale, out px, out py, out window))
            {
                return;
            }

            // Same offscreen size guard as the mask group path.
            degenerate = IsOversizedLayer(window);
        }

        if (degenerate)
        {
            // Nothing filterable (or an absurdly large surface) — replay the
            // bracketed items inline so the content still paints.
            using (EnterSurface(frame, pushFilter, null, Matrix3x2.Identity))
            {
                var j = start;
                while (j < end)
                {
                    j = ApplyAt(canvas, items, j, scale, frame, transforms, target);
                }
            }

            return;
        }

        // Render the bracketed items into a transparent offscreen layer whose
        // local origin is the padded bounds' top-left. The current canvas
        // transform (viewport translate + any enclosing CSS transform) is
        // deliberately NOT composed in: canvas.DrawImage maps the blit's
        // destRect through that transform already, so baking it into the layer
        // would apply it twice — visible as a shifted/cropped group whenever
        // the viewport origin is non-zero.
        // (Rendering the group upright also matches the spec's order: filter
        // in local space, then the ancestor transform maps the result.)
        var layerViewportTransform = Matrix2D.Translate(-bounds.X - window.X / (double)scale, -bounds.Y - window.Y / (double)scale);
        using var contentLayer = new RasterSurface(window.Width, window.Height);
        var layerTarget = new LayoutRect(0, 0, window.Width / (double)scale, window.Height / (double)scale);
        using (EnterSurface(frame, pushFilter, contentLayer, LayerToParent(bounds, px, py, window, current, scale)))
        {
            PaintSurface(contentLayer, items, start, end, layerViewportTransform, layerTarget, scale, frame);
        }

        using var filtered = ApplyFilterChain(contentLayer, filters, scale, BlurEdge.Transparent);
        BlitLayerWindow(canvas, filtered, bounds, px, py, window);
    }

    /// <summary>
    /// Runs a resolved filter chain over <paramref name="layer"/> IN ORDER
    /// (Filter Effects 1 §10.1 — order is observable: brightness→invert differs
    /// from invert→brightness). A drop shadow can replace the input surface.
    /// The caller owns both the input and the returned surface.
    /// </summary>
    private static RasterSurface ApplyFilterChain(RasterSurface layer, IReadOnlyList<FilterFunction> filters, float scale, BlurEdge edge)
    {
        var original = layer;
        for (var i = 0; i < filters.Count; i++)
        {
            var f = filters[i];
            switch (f.Kind)
            {
                case FilterFunctionKind.Blur:
                    {
                        LayerBlur.Blur(layer, (float)(FilterFunction.BlurSigma(f.Amount) * scale), edge);

                        break;
                    }
                case FilterFunctionKind.Brightness:
                    {
                        var amount = (float)Math.Max(0, f.Amount);
                        layer.Brightness(amount);
                        break;
                    }
                case FilterFunctionKind.Contrast:
                    {
                        var amount = (float)Math.Max(0, f.Amount);
                        layer.Contrast(amount);
                        break;
                    }
                case FilterFunctionKind.Saturate:
                    {
                        var amount = (float)Math.Max(0, f.Amount);
                        layer.Saturate(amount);
                        break;
                    }
                case FilterFunctionKind.Grayscale:
                    {
                        var amount = (float)Math.Clamp(f.Amount, 0, 1);
                        if (amount > 0)
                        {
                            layer.Grayscale(amount);
                        }

                        break;
                    }
                case FilterFunctionKind.Sepia:
                    {
                        var amount = (float)Math.Clamp(f.Amount, 0, 1);
                        if (amount > 0)
                        {
                            layer.Sepia(amount);
                        }

                        break;
                    }
                case FilterFunctionKind.HueRotate:
                    {
                        var degrees = (float)f.Amount;
                        if (degrees != 0)
                        {
                            layer.Hue(degrees);
                        }

                        break;
                    }
                case FilterFunctionKind.Invert:
                    {
                        // §10.1: c' = a·(1−c) + (1−a)·c = (1−2a)·c + a — an affine
                        // color matrix (full channel flip at a = 1).
                        var a = (float)Math.Clamp(f.Amount, 0, 1);
                        if (a > 0)
                        {
                            layer.Invert(a);
                        }
                        break;
                    }
                case FilterFunctionKind.Opacity:
                    {
                        var a = (float)Math.Clamp(f.Amount, 0, 1);
                        if (a < 1)
                        {
                            layer.Opacity(a);
                        }

                        break;
                    }
                case FilterFunctionKind.DropShadow:
                    {
                        var next = ApplyDropShadowFilter(layer, f, scale);
                        if (!ReferenceEquals(layer, original))
                        {
                            layer.Dispose(); // intermediate from a previous drop-shadow
                        }

                        layer = next;
                        break;
                    }
            }
        }
        return layer;
    }

    /// <summary>
    /// drop-shadow(ox oy blur color) — Filter Effects 1 §10.1: a blurred,
    /// offset, tinted copy of the layer's alpha silhouette composited UNDER the
    /// layer (like the text-shadow / box-shadow rasterizers: silhouette → blur
    /// → offset → source over).
    /// </summary>
    private static RasterSurface ApplyDropShadowFilter(RasterSurface source, FilterFunction f, float scale)
    {
        var color = f.Color ?? CssColor.Black;

        // Tint the source's alpha with the shadow color.
        var shadow = new RasterSurface(source.Width, source.Height);
        var height = Math.Min(shadow.Height, source.Height);
        for (var y = 0; y < height; y++)
        {
            var shadowRow = shadow.Row(y);
            var sourceRow = source.Row(y);
            var width = Math.Min(shadowRow.Length, sourceRow.Length);
            for (var x = 0; x < width; x++)
            {
                var a = (sourceRow[x].A * color.A + 127) / 255;
                shadowRow[x] = new Rgba32(color.R, color.G, color.B, (byte)a);
            }
        }

        LayerBlur.Blur(shadow, (float)(FilterFunction.ShadowSigma(f.Amount) * scale), BlurEdge.Transparent);

        var dx = (int)Math.Round(f.OffsetX * scale);
        var dy = (int)Math.Round(f.OffsetY * scale);
        var result = new RasterSurface(source.Width, source.Height);
        result.DrawImage(shadow, new Point(dx, dy), 1f);
        result.DrawImage(source, new Point(0, 0), 1f);
        shadow.Dispose();
        return result;
    }

    /// <summary>Maps device pixels of a layer that renders <paramref name="bounds"/>
    /// upright, as <see cref="BlitLayerWindow"/> draws it, to the device pixels of the surface below.</summary>
    private static Matrix3x2 LayerToParent(LayoutRect bounds, int px, int py, Rectangle window, Matrix2D current, float scale)
    {
        var ux = (float)(bounds.Width / px);
        var uy = (float)(bounds.Height / py);
        var toPage = Matrix3x2.CreateScale(ux, uy)
            * Matrix3x2.CreateTranslation((float)(bounds.X + window.X * ux), (float)(bounds.Y + window.Y * uy));
        var m = ToCanvasMatrix(current, scale);
        return toPage * new Matrix3x2(m.M11, m.M12, m.M21, m.M22, m.M41, m.M42);
    }

    public void Dispose()
    {
    }

}
