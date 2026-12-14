// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;

namespace Starling.Engine;

internal sealed partial class BrowserGpuCompiler
{
    private sealed partial class Builder
    {
        private static Vector4 ImageCrop(Rect requested, double width, double height)
        {
            double left = Math.Clamp(Math.Round(requested.X), 0, width);
            double top = Math.Clamp(Math.Round(requested.Y), 0, height);
            return new Vector4((float)left, (float)top,
                (float)Math.Clamp(Math.Round(requested.Width), 0, width - left),
                (float)Math.Clamp(Math.Round(requested.Height), 0, height - top));
        }

        private void ImageDraw(Surface target, DrawImage image, Matrix2D transform)
        {
            var size = new Vector2(image.Source.Width, image.Source.Height);
            var crop = image.SourceRect is { } requested
                ? ImageCrop(requested, size.X, size.Y)
                : new Vector4(0, 0, size.X, size.Y);
            var dest = image.Bounds;
            if (crop.Z <= 0 || crop.W <= 0 || dest.Width <= 0 || dest.Height <= 0)
            {
                return;
            }

            var dimensions = new Vector4(size, size.X, size.Y);
            SampleRaster(target, dest, transform, Image(image.Source), dimensions, crop);
        }

        private void SampleRaster(Surface target, Rect dest, Matrix2D transform, int slot, Vector4 dimensions, Vector4 crop)
        {
            // The translation path repeats whole raster pixels at fractional edges.
            // Device scaling needs the affine sampler even without a CSS transform.
            if (_scale == 1 && transform is { A: 1, B: 0, C: 0, D: 1 })
            {
                Draw(target, Move(dest, transform.E, transform.F), Effect.SampleImage, dimensions,
                    first: slot, extra: crop);
                return;
            }

            // Resolve the transformed edge once, not on a local layer and again on projection.
            double det = transform.A * transform.D - transform.B * transform.C;
            if (det == 0 || !DisplayItemBounds.TryProjectBounds(dest, TransformMatrix.FromAffine(transform), out var bounds))
            {
                return;
            }

            var inverse = new Vector4((float)(transform.D / det), (float)(-transform.C / det),
                (float)(-transform.B / det), (float)(transform.A / det));
            var origin = transform.Transform(dest.X, dest.Y);
            // DrawImageWithinTarget resizes in local space unless it would discard
            // source detail or exceed the device target. Its edge spans one local pixel.
            bool losesDetail = (crop.Z > dest.Width + .5 && bounds.Width * _scale > dest.Width + .5)
                || (crop.W > dest.Height + .5 && bounds.Height * _scale > dest.Height + .5);
            double area = target.Area.Width * target.Area.Height;
            bool local = !losesDetail && dest.Width * dest.Height <= area * _scale * _scale && bounds.Width * bounds.Height <= area;
            Draw(target, bounds, Effect.SampleImage, dimensions, first: slot, end: inverse,
                shape: new Rect(origin.X, origin.Y, dest.Width, dest.Height), extra: crop, localPixel: local ? _scale : 0);
        }
    }
}
