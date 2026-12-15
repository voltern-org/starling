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
/// blend mode, backdrop filter or 3D plane. An isolation group that blends
/// normally, and the groups the element opens for itself, are not backdrop
/// roots, so the backdrop is read through them.
/// </summary>
internal sealed partial class ImageSharpBackend
{
    /// <summary>
    /// One surface the replay paints into. <paramref name="Image"/> is null for
    /// a group that replays straight into its parent's surface, and for the
    /// WebGPU page surface, which cannot be read mid-replay; <paramref name="Inline"/>
    /// tells the two apart. <paramref name="ToParent"/> maps this surface's
    /// device pixels to its parent's.
    /// </summary>
    private readonly record struct SurfaceFrame(DisplayItem? Group, Image<Rgba32>? Image, bool Inline, Matrix3x2 ToParent);

    /// <summary>The surfaces open during one render, and the group items
    /// before which the enclosing surface must rasterize what it recorded so
    /// far, because a backdrop inside reads it.</summary>
    private sealed class BackdropSurfaces(HashSet<int> flushBefore)
    {
        public HashSet<int> FlushBefore { get; } = flushBefore;

        public List<SurfaceFrame> Frames { get; } = [];
    }

    /// <summary>
    /// The items before which a surface rasterizes what it recorded, or null
    /// when no backdrop reads past the surface it paints on. A backdrop that
    /// reads through groups needs each of those surfaces up to the point the
    /// next inner group began, and its own surface up to the backdrop item.
    /// </summary>
    private static BackdropSurfaces? PlanBackdrops(IReadOnlyList<DisplayItem> items)
    {
        HashSet<int>? flushBefore = null;
        List<(int Index, DisplayItem Group)>? open = null;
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
                case DrawBackdropFilter backdrop when open is { Count: > 0 }:
                    var skip = backdrop.EnclosingOwnGroups;
                    for (var k = open.Count - 1; k >= 0 && ReadsThrough(open[k].Group, ref skip); k--)
                    {
                        flushBefore ??= [];
                        flushBefore.Add(open[k].Index);
                        flushBefore.Add(i);
                    }

                    break;
            }
        }

        return flushBefore is null ? null : new BackdropSurfaces(flushBefore);
    }

    /// <summary>
    /// True when a backdrop inside <paramref name="group"/> is read from the
    /// surface outside it: the group is one of the element's own
    /// (<paramref name="ownGroups"/> counts those left) or a normal isolation
    /// group. A 3D plane is always a backdrop root, because its surface maps to
    /// its parent through a perspective projection.
    /// </summary>
    private static bool ReadsThrough(DisplayItem? group, ref int ownGroups)
    {
        if (group is null or PushPlane)
        {
            return false;
        }

        if (ownGroups > 0)
        {
            ownGroups--;
            return true;
        }

        return group is PushBlendGroup { Mode: BlendMode.Normal, BackdropRoot: false };
    }

    /// <summary>Opens a surface frame for a group; dispose the result to close it.</summary>
    private static FrameScope EnterSurface(DisposableBag bag, DisplayItem group, Image<Rgba32>? image, Matrix3x2 toParent)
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
            image.Mutate(x => x.Paint(x.GetDrawingOptions(), _textCache, canvas =>
            {
                canvas.Save(new DrawingOptions { Transform = ToCanvasMatrix(origin, scale) });
                foreach (var (item, matrix) in openBrackets)
                {
                    ReopenBracket(canvas, item, matrix, scale);
                }

                while (i < end && (i == segmentStart || flushBefore is null || !flushBefore.Contains(i)))
                {
                    var item = items[i];
                    var next = ApplyAt(canvas, items, i, scale, pendingImageSources, transforms, target);
                    if (flushBefore is not null)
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

        canvas.Save(new DrawingOptions { Transform = Matrix4x4.Identity });
        try
        {
            if (layers is null)
            {
                canvas.Apply(path, ctx => ctx.ApplyProcessor(new BackdropFilterProcessor(backdrop.Filters, scale)));
                return;
            }

            var patch = SampleSurface(layers[0].Image, layers[0].ToLayer, region, clampEdges: true);
            for (var i = 1; i < layers.Count; i++)
            {
                using var above = SampleSurface(layers[i].Image, layers[i].ToLayer, region, clampEdges: false);
                patch.Mutate(x => x.DrawImage(above, Point.Empty, 1f));
            }

            var filtered = ApplyFilterChain(patch, backdrop.Filters, scale, BlurEdge.Mirror);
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
    private static bool TryCollectBackdropLayers(BackdropSurfaces? surfaces, int ownGroups, out List<(Image<Rgba32> Image, Matrix3x2 ToLayer)>? layers)
    {
        layers = null;
        if (surfaces is null || surfaces.Frames.Count == 0)
        {
            return true;
        }

        var frames = surfaces.Frames;
        var k = frames.Count - 1;
        var skip = ownGroups;
        var toLayer = Matrix3x2.Identity;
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
    /// pixels when <paramref name="clampEdges"/> is set and is transparent otherwise.
    /// </summary>
    private static Image<Rgba32> SampleSurface(Image<Rgba32> source, Matrix3x2 toSource, Rectangle region, bool clampEdges)
    {
        var patch = new Image<Rgba32>(region.Width, region.Height);
        var width = source.Width;
        var height = source.Height;
        if (toSource.M11 == 1 && toSource.M22 == 1 && toSource.M12 == 0 && toSource.M21 == 0
            && float.IsInteger(toSource.M31) && float.IsInteger(toSource.M32))
        {
            var dx = (int)toSource.M31 + region.X;
            var dy = (int)toSource.M32 + region.Y;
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
                    var p = Vector2.Transform(new Vector2(region.X + x + 0.5f, region.Y + y + 0.5f), toSource);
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
    /// Effects 2 §2.1 step 7).</summary>
    private sealed class BackdropFilterProcessor(IReadOnlyList<FilterFunction> filters, float scale) : IImageProcessor
    {
        public IImageProcessor<TPixel> CreatePixelSpecificProcessor<TPixel>(Configuration configuration, Image<TPixel> source, Rectangle sourceRectangle)
            where TPixel : unmanaged, IPixel<TPixel>
            => new Processor<TPixel>(source, sourceRectangle, filters, scale);

        private sealed class Processor<TPixel>(Image<TPixel> source, Rectangle bounds, IReadOnlyList<FilterFunction> filters, float scale)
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
                var filtered = ApplyFilterChain(patch, filters, scale, BlurEdge.Mirror);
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
