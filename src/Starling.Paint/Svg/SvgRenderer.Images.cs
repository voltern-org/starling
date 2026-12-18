// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.InteropServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Dom.Svg;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Svg;

internal static partial class SvgRenderer
{
    private static (SvgDrawing.Image Drawing, RectanglePolygon? Clip)? PlaceImage(
        SvgNode.Image image, Vector2 viewport, Matrix3x2 transform)
    {
        if (image.Source is not { } source)
        {
            return null;
        }

        var area = ImageArea(image, viewport);
        var bounds = area.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return null;
        }

        // SVG 2 §12.3: fit the object first, then apply preserveAspectRatio.
        var box = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        var natural = source.Natural;
        if (natural.Ratio is { } ratio)
        {
            var (width, height) = natural.Concrete(box.Width, box.Height);
            var dimensions = natural.Width is null && natural.Height is null ? NaturalDimensions.RatioOnly : NaturalDimensions.Size;
            box = DisplayListBuilder.FitObject(box, width, height, dimensions, image.ObjectFit, image.ObjectPosition);
            var (sx, sy, tx, ty) = SvgViewport.ViewBoxTransform((0, 0, ratio, 1), image.PreserveAspectRatio, box.Width, box.Height);
            box = new Rect(box.X + tx, box.Y + ty, sx * ratio, sy);
        }

        var map = new Matrix2D(transform.M11, transform.M12, transform.M21, transform.M22, transform.M31, transform.M32);
        return (new SvgDrawing.Image(source, box, map), image.ClipOverflow ? area : null);
    }

    private static void RenderImage(DrawingCanvas canvas, (SvgDrawing.Image Drawing, RectanglePolygon? Clip) placed,
        float opacity, SvgRenderContext ctx)
    {
        var (source, box, map) = placed.Drawing;
        DecodedImage.BorrowedPixels pixels;
        if (source is VectorImage vector)
        {
            var (width, height, scale) = new DrawVectorImage(box, vector, box).RasterSize(map, 1);
            using var raster = vector.Borrow(width, height, scale);
            pixels = raster.Image.BorrowPixels();
        }
        else
        {
            pixels = ((DecodedImage)source).BorrowPixels();
        }

        ctx.Pending.Add(pixels);
        var src = Image.WrapMemory<Rgba32>(MemoryMarshal.AsMemory(pixels.Pixels), pixels.Width, pixels.Height);
        ctx.Pending.Add(src);
        var matrix = ImageSharpBackend.ToCanvasMatrix(map, 1);
        if (opacity < 1)
        {
            canvas.SaveLayer(new GraphicsOptions { BlendPercentage = Math.Clamp(opacity, 0, 1) });
        }

        SaveClipped(canvas, new DrawingOptions { Transform = matrix }, ctx);
        if (placed.Clip is { } clip)
        {
            canvas.Clip(ClipOperation.Intersection, clip);
        }

        var destination = new RectangleF((float)box.X, (float)box.Y, (float)box.Width, (float)box.Height);
        ImageSharpBackend.DrawImageWithinTarget(canvas, src, src.Bounds, destination, matrix,
            new Rectangle(0, 0, ctx.DeviceWidth, ctx.DeviceHeight), ctx.Pending);
        canvas.Restore();
        if (opacity < 1)
        {
            canvas.Restore();
        }
    }
}
