// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using Starling.Css.Values;
using Starling.Paint.Compositing;
using Starling.Paint.DisplayList;
using Starling.Paint.Vello;
using LayoutRect = Starling.Layout.Rect;

namespace Starling.Paint.Backend;

/// <summary>
/// Isolated groups and blend modes (Compositing and Blending 1). A group
/// renders into a device-space surface over its visible bounds. The enclosing
/// canvas clips the blended result, not the group's individual draws.
/// </summary>
internal sealed partial class VelloBackend
{
    private void ApplyBlendGroup(DrawingCanvas canvas, IReadOnlyList<DisplayItem> items, int start, int end,
        PushBlendGroup group, float scale, FrameResources frame, Stack<Matrix2D> transforms, LayoutRect target)
    {
        var current = transforms.Peek();
        var aabb = TransformedAabb(DisplayItemBounds.UnionGroupBounds(items, start, end, group.Bounds), current);
        var window = Rectangle.Intersect(
            Rectangle.FromLTRB(
                (int)Math.Floor(aabb.X * scale), (int)Math.Floor(aabb.Y * scale),
                (int)Math.Ceiling(aabb.Right * scale), (int)Math.Ceiling(aabb.Bottom * scale)),
            ToDeviceTarget(target, scale));
        if (window.Width <= 0 || window.Height <= 0)
        {
            return;
        }

        if (IsOversizedLayer(window))
        {
            using (EnterSurface(frame, group, null, Matrix3x2.Identity))
            {
                var j = start;
                while (j < end)
                {
                    j = ApplyAt(canvas, items, j, scale, frame, transforms, target);
                }
            }

            return;
        }

        var length = checked(window.Width * window.Height * 4);
        var pixels = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Array.Clear(pixels, 0, length);
            using var layer = new RasterSurface(pixels.AsMemory(0, length), window.Width, window.Height);

            // The layer and the patch share device pixels under any transform.
            var layerTransform = Matrix2D.Translate(-window.X / (double)scale, -window.Y / (double)scale).Multiply(current);
            var layerTarget = new LayoutRect(0, 0, window.Width / (double)scale, window.Height / (double)scale);
            using (EnterSurface(frame, group, layer, Matrix3x2.CreateTranslation(window.X, window.Y)))
            {
                PaintSurface(layer, items, start, end, layerTransform, layerTarget, scale, frame);
            }

            canvas.Save(new DrawingOptions { Transform = Matrix4x4.Identity });
            try
            {
                canvas.Apply(new RectanglePolygon(window), patch => LayerComposite.CompositeOnto(patch, layer, group.Mode));
            }
            finally
            {
                canvas.Restore();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }
}
