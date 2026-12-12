// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Css.Values;
using Starling.Paint.Compositing;
using Starling.Paint.DisplayList;
using Starling.Paint.Vello;
using LayoutRect = Starling.Layout.Rect;

namespace Starling.Paint.Backend;

/// <summary>
/// Filter Effects 2 §6: the element's own groups and normal isolation groups
/// do not establish backdrop roots. Read through them to the nearest root.
/// </summary>
internal sealed partial class VelloBackend
{
    private readonly record struct SurfaceFrame(DisplayItem? Group, RasterSurface? Image, Matrix3x2 ToParent);

    private sealed class BackdropSurfaces
    {
        public List<SurfaceFrame> Frames { get; } = [];
    }

    private static BackdropSurfaces? PlanBackdrops(IReadOnlyList<DisplayItem> items)
    {
        Stack<DisplayItem>? open = null;
        for (var i = 0; i < items.Count; i++)
        {
            switch (items[i])
            {
                case PushMask or PushFilter or PushBlendGroup or PushPlane:
                    (open ??= new Stack<DisplayItem>()).Push(items[i]);
                    break;
                case PopMask or PopFilter or PopBlendGroup or PopPlane:
                    open?.TryPop(out _);
                    break;
                case DrawBackdropFilter backdrop when open is { Count: > 0 }:
                    var skip = backdrop.EnclosingOwnGroups;
                    if (ReadsThrough(open.Peek(), ref skip))
                    {
                        return new BackdropSurfaces();
                    }

                    break;
            }
        }

        return null;
    }

    // A plane maps to its parent through a perspective projection and always
    // establishes a backdrop root.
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

        return group is PushBlendGroup { Mode: BlendMode.Normal };
    }

    private static FrameScope EnterSurface(FrameResources bag, DisplayItem group, RasterSurface? image, Matrix3x2 toParent)
    {
        if (bag.Backdrops is not { } surfaces)
        {
            return default;
        }

        surfaces.Frames.Add(new SurfaceFrame(group, image, toParent));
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

    private void PaintSurface(RasterSurface image, IReadOnlyList<DisplayItem> items, int start, int end, Matrix2D origin,
        LayoutRect target, float scale, FrameResources frame)
    {
        var transforms = new Stack<Matrix2D>();
        transforms.Push(origin);
        image.Paint(canvas =>
        {
            canvas.Save(new DrawingOptions { Transform = ToCanvasMatrix(origin, scale) });
            var i = start;
            while (i < end)
            {
                i = ApplyAt(canvas, items, i, scale, frame, transforms, target);
            }

            canvas.Restore();
        });
    }

    private static void ApplyBackdropFilter(DrawingCanvas canvas, DrawBackdropFilter backdrop, Matrix2D current, float scale,
        LayoutRect target, FrameResources frame)
    {
        if (backdrop.Filters.Count == 0 || backdrop.Bounds.Width <= 0 || backdrop.Bounds.Height <= 0)
        {
            return;
        }

        var path = BuildClipPath(backdrop.Bounds, backdrop.Radii).Transform(ToCanvasMatrix(current, scale));
        var bounds = path.Bounds;
        var region = Rectangle.Intersect(Rectangle.FromLTRB(
            (int)MathF.Floor(bounds.Left), (int)MathF.Floor(bounds.Top),
            (int)MathF.Ceiling(bounds.Right), (int)MathF.Ceiling(bounds.Bottom)), ToDeviceTarget(target, scale));
        if (region.Width <= 0 || region.Height <= 0)
        {
            return;
        }

        var layers = CollectBackdropLayers(frame.Backdrops, backdrop.EnclosingOwnGroups);
        canvas.Save(new DrawingOptions { Transform = Matrix4x4.Identity });
        try
        {
            canvas.Apply(path, patch =>
            {
                if (layers is null)
                {
                    FilterPatch(patch, backdrop.Filters, scale);
                    return;
                }

                using var nested = new RasterSurface(patch.Width, patch.Height);
                for (var i = layers.Count - 1; i >= 0; i--)
                {
                    var (source, toSource) = layers[i];
                    SampleSurface(source, toSource, region.Location, nested, clampEdges: i == layers.Count - 1);
                }

                FilterPatch(nested, backdrop.Filters, scale);
                patch.DrawImage(nested, Point.Empty, 1f);
            });
        }
        finally
        {
            canvas.Restore();
        }
    }

    private static void FilterPatch(RasterSurface patch, IReadOnlyList<FilterFunction> filters, float scale)
    {
        var filtered = ApplyFilterChain(patch, filters, scale, BlurEdge.Clamp);
        if (ReferenceEquals(filtered, patch))
        {
            return;
        }

        // A drop shadow can replace the surface. Apply writes back only its original patch.
        using (filtered)
        {
            for (var y = 0; y < patch.Height; y++)
            {
                filtered.Row(y).CopyTo(patch.Row(y));
            }
        }
    }

    // Map current device pixels to each enclosing surface, innermost first.
    // An inline group shares its parent's pixels and must not contribute twice.
    private static List<(RasterSurface Image, Matrix3x2 ToLayer)>? CollectBackdropLayers(BackdropSurfaces? surfaces, int ownGroups)
    {
        if (surfaces is not { Frames.Count: > 1 })
        {
            return null;
        }

        var frames = surfaces.Frames;
        var k = frames.Count - 1;
        var toLayer = Matrix3x2.Identity;
        List<(RasterSurface, Matrix3x2)>? layers = null;
        while (k > 0 && ReadsThrough(frames[k].Group, ref ownGroups))
        {
            if (frames[k].Image is { } image)
            {
                (layers ??= []).Add((image, toLayer));
            }

            toLayer *= frames[k].ToParent;
            k--;
        }

        if (layers is null)
        {
            return null;
        }

        while (k > 0 && frames[k].Image is null)
        {
            toLayer *= frames[k].ToParent;
            k--;
        }

        if (frames[k].Image is { } root)
        {
            layers.Add((root, toLayer));
        }

        return layers;
    }

    // Only the root extends its edge pixels. Intermediate layers are transparent outside their bounds.
    private static void SampleSurface(RasterSurface source, Matrix3x2 toSource, Point origin, RasterSurface patch, bool clampEdges)
    {
        var width = source.Width;
        var height = source.Height;
        if (toSource.M11 == 1 && toSource.M22 == 1 && toSource.M12 == 0 && toSource.M21 == 0
            && float.IsInteger(toSource.M31) && float.IsInteger(toSource.M32))
        {
            var dx = (int)toSource.M31 + origin.X;
            var dy = (int)toSource.M32 + origin.Y;
            if (!clampEdges)
            {
                patch.DrawImage(source, new Point(-dx, -dy), 1f);
                return;
            }

            for (var y = 0; y < patch.Height; y++)
            {
                var row = source.Row(Math.Clamp(y + dy, 0, height - 1));
                var target = patch.Row(y);
                for (var x = 0; x < target.Length; x++)
                {
                    target[x] = row[Math.Clamp(x + dx, 0, width - 1)];
                }
            }

            return;
        }

        for (var y = 0; y < patch.Height; y++)
        {
            var target = patch.Row(y);
            for (var x = 0; x < target.Length; x++)
            {
                var p = Vector2.Transform(new Vector2(origin.X + x + 0.5f, origin.Y + y + 0.5f), toSource);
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
                var top = Vector4.Lerp(LayerComposite.Premultiply(source[x0, y0]), LayerComposite.Premultiply(source[x1, y0]), u - x0);
                var bottom = Vector4.Lerp(LayerComposite.Premultiply(source[x0, y1]), LayerComposite.Premultiply(source[x1, y1]), u - x0);
                var color = LayerComposite.Unpremultiply(Vector4.Lerp(top, bottom, v - y0));
                PixelBlend.Over(ref target[x], color, 1f);
            }
        }
    }
}
