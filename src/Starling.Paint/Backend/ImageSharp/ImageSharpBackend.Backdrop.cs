// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.Processing.Processors;
using Starling.Css.Values;
using Starling.Paint.Compositing;
using Starling.Paint.DisplayList;
using LayoutRect = Starling.Layout.Rect;

namespace Starling.Paint.Backend;

/// <summary>
/// <c>backdrop-filter</c> (Filter Effects 2 §6). The backdrop is what the
/// element's backdrop root painted so far: the nearest enclosing surface that
/// is the page or an offscreen group for an ancestor's opacity, filter, mask,
/// blend mode or backdrop filter. An isolation group that blends normally, a
/// 3D plane, and the groups the element opens for itself are not backdrop
/// roots, so the backdrop is read through them.
/// </summary>
internal sealed partial class ImageSharpBackend
{
    /// <summary>
    /// One surface the replay paints into. <paramref name="Image"/> is null for
    /// a group that replays straight into its parent's surface, and for the
    /// WebGPU page surface, which cannot be read mid-replay; <paramref name="Inline"/>
    /// tells the two apart. <paramref name="ToParent"/> maps the point
    /// (x, y, 0, 1) of this surface's device pixels to its parent's in
    /// homogeneous coordinates; a 3D plane's map divides by W.
    /// </summary>
    private readonly record struct SurfaceFrame(DisplayItem? Group, Image<Rgba32>? Image, bool Inline, Matrix4x4 ToParent);

    /// <summary>The surfaces open during one render, the group items
    /// before which the enclosing surface must rasterize what it recorded so
    /// far, because a backdrop inside reads it, and the rounded clips that
    /// paint as groups.</summary>
    private sealed class BackdropSurfaces(HashSet<int> flushBefore, HashSet<int> clipGroups)
    {
        public HashSet<int> FlushBefore { get; } = flushBefore;

        public HashSet<int> ClipGroups { get; } = clipGroups;

        public List<SurfaceFrame> Frames { get; } = [];
    }

    /// <summary>
    /// The items before which a surface rasterizes what it recorded, or null
    /// when no backdrop reads past the surface it paints on. A backdrop that
    /// reads through groups needs each of those surfaces up to the point the
    /// next inner group began, and its own surface up to the backdrop item.
    /// With <paramref name="clipGroups"/>, a rounded clip between a backdrop
    /// and its backdrop root paints as a group that the backdrop reads
    /// through. Its content then reaches the backdrop unclipped, and the
    /// clip antialiases the source and the filtered backdrop once, together.
    /// </summary>
    private static BackdropSurfaces? PlanBackdrops(IReadOnlyList<DisplayItem> items, bool clipGroups)
    {
        HashSet<int>? flushBefore = null;
        HashSet<int>? groupedClips = null;
        List<(int Index, DisplayItem Group)>? open = null;
        var roundedClips = new Stack<bool>();
        for (var i = 0; i < items.Count; i++)
        {
            switch (items[i])
            {
                case PushMask or PushFilter or PushBlendGroup or PushPlane:
                    (open ??= []).Add((i, items[i]));
                    break;
                case PopMask or PopFilter or PopBlendGroup or PopPlane:
                    if (open is { Count: > 0 })
                    {
                        open.RemoveAt(open.Count - 1);
                    }

                    break;
                case PushClip pushClip:
                    var rounded = clipGroups && !pushClip.Radii.IsZero;
                    roundedClips.Push(rounded);
                    if (rounded)
                    {
                        (open ??= []).Add((i, pushClip));
                    }

                    break;
                case DisplayList.PopClip:
                    if (roundedClips.TryPop(out var wasRounded) && wasRounded && open is { Count: > 0 })
                    {
                        open.RemoveAt(open.Count - 1);
                    }

                    break;
                case DrawBackdropFilter backdrop when open is { Count: > 0 }:
                    var skip = backdrop.EnclosingOwnGroups;
                    for (var k = open.Count - 1; k >= 0 && ReadsThrough(open[k].Group, ref skip); k--)
                    {
                        flushBefore ??= [];
                        flushBefore.Add(open[k].Index);
                        flushBefore.Add(i);
                        if (open[k].Group is PushClip)
                        {
                            (groupedClips ??= []).Add(open[k].Index);
                        }
                    }

                    break;
            }
        }

        return flushBefore is null ? null : new BackdropSurfaces(flushBefore, groupedClips ?? []);
    }

    /// <summary>
    /// True when a backdrop inside <paramref name="group"/> is read from the
    /// surface outside it: the group is one of the element's own
    /// (<paramref name="ownGroups"/> counts those left) or a normal isolation
    /// group, or a 3D plane, which a transform alone opens (Filter Effects 2 §6).
    /// </summary>
    private static bool ReadsThrough(DisplayItem? group, ref int ownGroups)
    {
        if (group is null)
        {
            return false;
        }

        if (group is PushPlane or PushClip)
        {
            return true;
        }

        if (ownGroups > 0)
        {
            ownGroups--;
            return true;
        }

        return group is PushBlendGroup { Mode: BlendMode.Normal, BackdropRoot: false };
    }

    /// <summary>Opens a surface frame for a group; dispose the result to close it.</summary>
    private static FrameScope EnterSurface(DisposableBag bag, DisplayItem group, Image<Rgba32>? image, Matrix4x4 toParent)
    {
        if (bag.Backdrops is not { } surfaces)
        {
            return default;
        }

        surfaces.Frames.Add(new SurfaceFrame(group, image, Inline: image is null, toParent));
        return new FrameScope(surfaces);
    }

    private readonly struct FrameScope(BackdropSurfaces? surfaces) : IDisposable
    {
        public void Dispose()
        {
            if (surfaces is { Frames.Count: > 0 } open)
            {
                open.Frames.RemoveAt(open.Frames.Count - 1);
            }
        }
    }

    /// <summary>
    /// Replays items [<paramref name="start"/>, <paramref name="end"/>) into
    /// <paramref name="image"/> under <paramref name="origin"/>. Before a group
    /// whose backdrop reads this surface, the replay rasterizes what it has
    /// recorded so far, then reopens the transform and clip brackets still open
    /// in a fresh paint scope.
    /// </summary>
    private void PaintSurface(Image<Rgba32> image, IReadOnlyList<DisplayItem> items, int start, int end, Matrix2D origin,
        LayoutRect target, float scale, DisposableBag pendingImageSources)
    {
        if (start < end && origin.IsIdentity && scale == 1 && TryCopyBackground(image, items[start]))
        {
            start++;
        }

        var transforms = new Stack<Matrix2D>();
        transforms.Push(origin);
        var flushBefore = pendingImageSources.Backdrops?.FlushBefore;
        var openBrackets = new List<(DisplayItem Item, Matrix2D Matrix)>();
        var i = start;
        while (i < end)
        {
            var segmentStart = i;
            image.Mutate(x => x.Paint(canvas =>
            {
                canvas.Save(new DrawingOptions { Transform = ToCanvasMatrix(origin, scale) });
                foreach (var (item, matrix) in openBrackets)
                {
                    ReopenBracket(canvas, item, matrix, scale);
                }

                while (i < end && (i == segmentStart || flushBefore is null || !flushBefore.Contains(i)))
                {
                    var item = items[i];
                    if (item is DrawText text && flushBefore is null && !_useWebGpu)
                    {
                        var nextWord = DrawLineMasks(canvas, text, items, i, end, transforms.Peek(), scale);
                        if (nextWord > i)
                        {
                            i = nextWord;
                            continue;
                        }
                    }

                    var next = ApplyAt(canvas, items, i, scale, pendingImageSources, transforms, target);

                    // A bracket ApplyAt replayed whole, such as a clip group, is closed again.
                    if (flushBefore is not null && next == i + 1)
                    {
                        TrackBracket(openBrackets, item, transforms);
                    }

                    i = next;
                }

                for (var b = 0; b < openBrackets.Count; b++)
                {
                    canvas.Restore();
                }

                canvas.Restore();
            }));
        }
    }

    // Records the composed matrix after the item applied, so a reopened
    // transform bracket carries everything it was opened under.
    private static void TrackBracket(List<(DisplayItem Item, Matrix2D Matrix)> openBrackets, DisplayItem item, Stack<Matrix2D> transforms)
    {
        switch (item)
        {
            case PushTransform or PushClip or PushClipPath:
                openBrackets.Add((item, transforms.Peek()));
                break;
            case DisplayList.PopTransform or DisplayList.PopClip or DisplayList.PopClipPath:
                if (openBrackets.Count > 0)
                {
                    openBrackets.RemoveAt(openBrackets.Count - 1);
                }

                break;
        }
    }

    /// <summary>Re-opens a bracket recorded by <see cref="PaintSurface"/> in a
    /// fresh paint scope, using the composed matrix it was recorded with.</summary>
    private static void ReopenBracket(DrawingCanvas canvas, DisplayItem item, Matrix2D matrix, float scale)
    {
        switch (item)
        {
            case PushTransform:
                canvas.Save(new DrawingOptions { Transform = ToCanvasMatrix(matrix, scale) });
                break;
            case PushClip pushClip:
                ApplyPushClip(canvas, pushClip, matrix, scale);
                break;
            case PushClipPath pushClipPath:
                ApplyPushClipPath(canvas, pushClipPath, matrix, scale);
                break;
        }
    }

    /// <summary>
    /// Filters the backdrop under the element and draws it clipped to the
    /// rounded border box. A backdrop on the current surface is read by an
    /// apply barrier at this point of the canvas timeline. One read through
    /// enclosing groups comes from the backdrop root's surface, which the
    /// replay rasterized before the outermost of those groups began.
    /// </summary>
    private static void ApplyBackdropFilter(DrawingCanvas canvas, DrawBackdropFilter backdrop, Matrix2D current, float scale,
        LayoutRect target, DisposableBag pendingImageSources)
    {
        if (backdrop.Filters.Count == 0 || backdrop.Bounds.Width <= 0 || backdrop.Bounds.Height <= 0)
        {
            return;
        }

        var toDevice = ToCanvasMatrix(current, scale);
        var path = BuildClipPath(backdrop.Bounds, backdrop.Radii).Transform(toDevice);
        var region = Rectangle.Intersect(DeviceBounds(path.Bounds), ToDeviceTarget(target, scale));
        if (region.Width <= 0 || region.Height <= 0)
        {
            return;
        }

        if (!TryCollectBackdropLayers(pendingImageSources.Backdrops, backdrop.EnclosingOwnGroups, out var layers))
        {
            return;
        }

        // Only a blur or drop shadow has lengths, so only they need local pixels;
        // resampling would soften the result of the others.
        var local = FilterFunction.HaloPadding(backdrop.Filters) > 0 ? LocalBackdropPixels.Create(backdrop.Bounds, toDevice, scale) : null;
        canvas.Save(new DrawingOptions { Transform = Matrix4x4.Identity });
        try
        {
            if (layers is null)
            {
                canvas.Apply(path, ctx => ctx.ApplyProcessor(new BackdropFilterProcessor(backdrop.Filters, scale, local, region)));
                return;
            }

            var patch = SampleSurface(layers[0].Image, layers[0].ToLayer, region, clampEdges: true);
            for (var i = 1; i < layers.Count; i++)
            {
                using var above = SampleSurface(layers[i].Image, layers[i].ToLayer, region, clampEdges: false);
                patch.Mutate(x => x.DrawImage(above, Point.Empty, 1f));
            }

            var filtered = FilterBackdropPatch(patch, region, local, backdrop.Filters, scale);
            if (!ReferenceEquals(filtered, patch))
            {
                patch.Dispose();
            }

            ApplyClipMask(filtered, path.Translate(-region.X, -region.Y));
            pendingImageSources.Add(filtered);
            canvas.DrawImage(filtered, filtered.Bounds, new RectangleF(region.X, region.Y, region.Width, region.Height),
                KnownResamplers.NearestNeighbor);
        }
        finally
        {
            canvas.Restore();
        }
    }

    /// <summary>
    /// Runs the filter chain over a backdrop <paramref name="patch"/> that
    /// covers <paramref name="region"/> of the current surface. With
    /// <paramref name="local"/>, the chain runs on the backdrop resampled into
    /// the element's local pixels and the result is mapped back, so filter
    /// lengths follow the element's transform (Filter Effects 1 §5). Returns
    /// <paramref name="patch"/> or a new image; the caller owns both.
    /// </summary>
    private static Image<Rgba32> FilterBackdropPatch(Image<Rgba32> patch, Rectangle region, LocalBackdropPixels? local,
        IReadOnlyList<FilterFunction> filters, float scale)
    {
        if (local is not { } space)
        {
            return ApplyFilterChain(patch, filters, scale, BlurEdge.Mirror);
        }

        var toPatch = space.ToDevice * Matrix3x2.CreateTranslation(-region.X, -region.Y);
        if (!Matrix3x2.Invert(toPatch, out var fromPatch))
        {
            return ApplyFilterChain(patch, filters, scale, BlurEdge.Mirror);
        }

        using var upright = SampleSurface(patch, new Matrix4x4(toPatch), new Rectangle(0, 0, space.Width, space.Height), clampEdges: true);
        var filtered = ApplyFilterChain(upright, filters, scale, BlurEdge.Mirror);
        try
        {
            return SampleSurface(filtered, new Matrix4x4(fromPatch), new Rectangle(0, 0, region.Width, region.Height), clampEdges: true);
        }
        finally
        {
            if (!ReferenceEquals(filtered, upright))
            {
                filtered.Dispose();
            }
        }
    }

    /// <summary>
    /// The element's border box in local pixels at the device scale, and the
    /// map from those pixels to the current surface's device pixels.
    /// </summary>
    private readonly record struct LocalBackdropPixels(int Width, int Height, Matrix3x2 ToDevice)
    {
        /// <summary>Null when the transform only translates, so local and
        /// device pixels have the same size and axes.</summary>
        public static LocalBackdropPixels? Create(LayoutRect bounds, Matrix4x4 toDevice, float scale)
        {
            var s = scale > 0 ? scale : 1f;
            if (toDevice.M11 == s && toDevice.M12 == 0 && toDevice.M21 == 0 && toDevice.M22 == s)
            {
                return null;
            }

            var width = (int)Math.Ceiling(bounds.Width * s);
            var height = (int)Math.Ceiling(bounds.Height * s);
            if (width <= 0 || height <= 0 || IsOversizedLayer(new Rectangle(0, 0, width, height)))
            {
                return null;
            }

            var toCss = Matrix3x2.CreateScale(1 / s) * Matrix3x2.CreateTranslation((float)bounds.X, (float)bounds.Y);
            var cssToDevice = new Matrix3x2(toDevice.M11, toDevice.M12, toDevice.M21, toDevice.M22, toDevice.M41, toDevice.M42);
            return new LocalBackdropPixels(width, height, toCss * cssToDevice);
        }
    }

    private static Rectangle DeviceBounds(RectangleF bounds)
        => Rectangle.FromLTRB(
            (int)MathF.Floor(bounds.Left), (int)MathF.Floor(bounds.Top),
            (int)MathF.Ceiling(bounds.Right), (int)MathF.Ceiling(bounds.Bottom));

    /// <summary>
    /// Collects the surfaces a backdrop reads, from its backdrop root to the
    /// surface being painted, each with the map from the current surface's
    /// device pixels to its own. <paramref name="layers"/> is null when the
    /// backdrop root is the surface being painted, which the canvas reads in
    /// timeline order. Returns false when the backdrop root cannot be read.
    /// </summary>
    private static bool TryCollectBackdropLayers(BackdropSurfaces? surfaces, int ownGroups, out List<(Image<Rgba32> Image, Matrix4x4 ToLayer)>? layers)
    {
        layers = null;
        if (surfaces is null || surfaces.Frames.Count == 0)
        {
            return true;
        }

        var frames = surfaces.Frames;
        var k = frames.Count - 1;
        var skip = ownGroups;
        var toLayer = Matrix4x4.Identity;
        while (k > 0 && ReadsThrough(frames[k].Group, ref skip))
        {
            layers ??= [];
            if (frames[k].Image is { } image)
            {
                layers.Add((image, toLayer));
            }

            toLayer *= frames[k].ToParent;
            k--;
        }

        if (layers is null)
        {
            return true;
        }

        while (k > 0 && frames[k].Inline)
        {
            toLayer *= frames[k].ToParent;
            k--;
        }

        if (frames[k].Image is not { } root)
        {
            return false;
        }

        layers.Add((root, toLayer));
        layers.Reverse();
        return true;
    }

    /// <summary>
    /// The pixels of <paramref name="source"/> under <paramref name="region"/>
    /// of the current surface, mapped through <paramref name="toSource"/> and
    /// sampled bilinearly. Past the source's edge the sample repeats the edge
    /// pixels when <paramref name="clampEdges"/> is set and is transparent
    /// otherwise. A point the map sends behind the viewer stays transparent.
    /// </summary>
    private static Image<Rgba32> SampleSurface(Image<Rgba32> source, Matrix4x4 toSource, Rectangle region, bool clampEdges)
    {
        var patch = new Image<Rgba32>(region.Width, region.Height);
        var width = source.Width;
        var height = source.Height;
        if (toSource.M11 == 1 && toSource.M22 == 1 && toSource.M12 == 0 && toSource.M21 == 0
            && toSource.M14 == 0 && toSource.M24 == 0 && toSource.M44 == 1
            && float.IsInteger(toSource.M41) && float.IsInteger(toSource.M42))
        {
            var dx = (int)toSource.M41 + region.X;
            var dy = (int)toSource.M42 + region.Y;
            source.ProcessPixelRows(patch, (from, to) =>
            {
                for (var y = 0; y < to.Height; y++)
                {
                    var sy = y + dy;
                    if (!clampEdges && (uint)sy >= (uint)height)
                    {
                        continue;
                    }

                    var row = from.GetRowSpan(Math.Clamp(sy, 0, height - 1));
                    var target = to.GetRowSpan(y);
                    for (var x = 0; x < target.Length; x++)
                    {
                        var sx = x + dx;
                        if (clampEdges || (uint)sx < (uint)width)
                        {
                            target[x] = row[Math.Clamp(sx, 0, width - 1)];
                        }
                    }
                }
            });
            return patch;
        }

        source.ProcessPixelRows(patch, (from, to) =>
        {
            for (var y = 0; y < to.Height; y++)
            {
                var target = to.GetRowSpan(y);
                for (var x = 0; x < target.Length; x++)
                {
                    var h = Vector4.Transform(new Vector4(region.X + x + 0.5f, region.Y + y + 0.5f, 0, 1), toSource);
                    if (h.W <= 0)
                    {
                        continue;
                    }

                    var p = new Vector2(h.X / h.W, h.Y / h.W);
                    if (!clampEdges && (p.X < 0 || p.Y < 0 || p.X >= width || p.Y >= height))
                    {
                        continue;
                    }

                    var u = Math.Clamp(p.X - 0.5f, 0, width - 1);
                    var v = Math.Clamp(p.Y - 0.5f, 0, height - 1);
                    var x0 = (int)u;
                    var y0 = (int)v;
                    var x1 = Math.Min(x0 + 1, width - 1);
                    var y1 = Math.Min(y0 + 1, height - 1);
                    var fx = u - x0;
                    var fy = v - y0;
                    var top = Vector4.Lerp(Premultiplied(from.GetRowSpan(y0)[x0]), Premultiplied(from.GetRowSpan(y0)[x1]), fx);
                    var bottom = Vector4.Lerp(Premultiplied(from.GetRowSpan(y1)[x0]), Premultiplied(from.GetRowSpan(y1)[x1]), fx);
                    var c = Vector4.Lerp(top, bottom, fy);
                    target[x] = c.W > 0 ? new Rgba32(new Vector4(c.X / c.W, c.Y / c.W, c.Z / c.W, c.W)) : default;
                }
            }
        });
        return patch;

        static Vector4 Premultiplied(Rgba32 p)
        {
            var v = p.ToVector4();
            return new Vector4(v.X * v.W, v.Y * v.W, v.Z * v.W, v.W);
        }
    }

    /// <summary>Runs a backdrop filter chain over the region an apply barrier
    /// reads and composites the result source-over that region (Filter
    /// Effects 2 §2.1 step 7). The barrier hands over only the crop of the
    /// surface under the path, which covers <paramref name="region"/> of the
    /// surface's device pixels.</summary>
    private sealed class BackdropFilterProcessor(IReadOnlyList<FilterFunction> filters, float scale, LocalBackdropPixels? local,
        Rectangle region) : IImageProcessor
    {
        public IImageProcessor<TPixel> CreatePixelSpecificProcessor<TPixel>(Configuration configuration, Image<TPixel> source, Rectangle sourceRectangle)
            where TPixel : unmanaged, IPixel<TPixel>
            => new Processor<TPixel>(source, sourceRectangle, filters, scale, local, region);

        private sealed class Processor<TPixel>(Image<TPixel> source, Rectangle bounds, IReadOnlyList<FilterFunction> filters, float scale,
            LocalBackdropPixels? local, Rectangle region)
            : IImageProcessor<TPixel>
            where TPixel : unmanaged, IPixel<TPixel>
        {
            public void Execute()
            {
                var area = Rectangle.Intersect(bounds, source.Bounds);
                if (area.Width <= 0 || area.Height <= 0)
                {
                    return;
                }

                using var patch = source.Clone(x => x.Crop(area)).CloneAs<Rgba32>();
                // Without a crop that matches region, where the crop lies on the surface is unknown.
                var inLocal = source.Width == region.Width && source.Height == region.Height ? local : null;
                var onSurface = new Rectangle(region.X + area.X, region.Y + area.Y, area.Width, area.Height);
                var filtered = FilterBackdropPatch(patch, onSurface, inLocal, filters, scale);
                try
                {
                    using var result = filtered.CloneAs<TPixel>();
                    source.Mutate(x => x.DrawImage(result, area.Location, PixelColorBlendingMode.Normal, PixelAlphaCompositionMode.SrcOver, 1f));
                }
                finally
                {
                    if (!ReferenceEquals(filtered, patch))
                    {
                        filtered.Dispose();
                    }
                }
            }

            public void Dispose()
            {
            }
        }
    }
}
