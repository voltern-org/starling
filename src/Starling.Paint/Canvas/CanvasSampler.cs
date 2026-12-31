// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Runtime.InteropServices;
using Starling.Common.Canvas;
using Starling.Html.Canvas;
using Starling.Common.Image;

namespace Starling.Paint.Canvas;

/// <summary>Computes the premultiplied color a paint has at a device point.</summary>
internal abstract class CanvasSampler
{
    /// <summary>The sampler for <paramref name="paint"/> under
    /// <paramref name="transform"/>, or null when the paint draws nothing.</summary>
    public static CanvasSampler? Create(CanvasPaint paint, CanvasMatrix transform, CanvasImageFilter filter, RgbPixelFormat format = default)
    {
        if (paint is CanvasSolidPaint solid)
        {
            return new SolidSampler(solid.Color);
        }

        if (transform.Invert() is not { } inverse)
        {
            return null;
        }

        return paint switch
        {
            CanvasLinearGradientPaint linear => linear.X0 == linear.X1 && linear.Y0 == linear.Y1 ? null : new LinearSampler(linear, inverse),
            CanvasRadialGradientPaint radial => radial.X0 == radial.X1 && radial.Y0 == radial.Y1 && radial.R0 == radial.R1 ? null : new RadialSampler(radial, inverse),
            CanvasConicGradientPaint conic => new ConicSampler(conic, inverse),
            CanvasPatternPaint pattern => transform.Multiply(pattern.Transform).Invert() is { } toTile
                ? new ImageSampler(pattern.Image.BorrowPixels(), toTile, 0, 0, pattern.Image.Width, pattern.Image.Height, pattern.RepeatX, pattern.RepeatY, filter, transparentOutside: true, format)
                : null,
            _ => null,
        };
    }

    public abstract void Sample(double x, double y, out float r, out float g, out float b, out float a);

    public virtual bool IsConstantAcrossRow => false;

    private static void Premultiply(CanvasColor c, out float r, out float g, out float b, out float a)
    {
        a = (float)Math.Clamp(c.Alpha, 0, 1);
        r = c.Red * a;
        g = c.Green * a;
        b = c.Blue * a;
    }

    private sealed class SolidSampler : CanvasSampler
    {
        private readonly float _r, _g, _b, _a;

        public SolidSampler(CanvasColor color) => Premultiply(color, out _r, out _g, out _b, out _a);

        public override bool IsConstantAcrossRow => true;

        public override void Sample(double x, double y, out float r, out float g, out float b, out float a)
        {
            r = _r;
            g = _g;
            b = _b;
            a = _a;
        }
    }

    private abstract class GradientSampler(IReadOnlyList<CanvasColorStop> stops, CanvasMatrix toUser) : CanvasSampler
    {
        protected CanvasMatrix ToUser { get; } = toUser;

        /// <summary>The color at gradient position <paramref name="t"/>. Colors
        /// interpolate without premultiplication, then the result is premultiplied.</summary>
        protected void ColorAt(double t, out float r, out float g, out float b, out float a)
        {
            if (stops.Count == 0 || double.IsNaN(t))
            {
                r = g = b = a = 0;
                return;
            }

            var last = -1;
            for (var i = 0; i < stops.Count && stops[i].Offset <= t; i++)
            {
                last = i;
            }

            if (last < 0)
            {
                Premultiply(stops[0].Color, out r, out g, out b, out a);
                return;
            }

            if (last == stops.Count - 1)
            {
                Premultiply(stops[last].Color, out r, out g, out b, out a);
                return;
            }

            var from = stops[last];
            var to = stops[last + 1];
            var f = (t - from.Offset) / (to.Offset - from.Offset);
            a = (float)(from.Color.Alpha + (to.Color.Alpha - from.Color.Alpha) * f);
            r = Mix(from.Color.Red, to.Color.Red, f) * a;
            g = Mix(from.Color.Green, to.Color.Green, f) * a;
            b = Mix(from.Color.Blue, to.Color.Blue, f) * a;
        }

        private static float Mix(float a, float b, double f) => (float)(a + (b - a) * f);
    }

    private sealed class LinearSampler(CanvasLinearGradientPaint paint, CanvasMatrix toUser) : GradientSampler(paint.Stops, toUser)
    {
        private readonly double _dx = paint.X1 - paint.X0;
        private readonly double _dy = paint.Y1 - paint.Y0;
        private readonly double _lengthSquared = (paint.X1 - paint.X0) * (paint.X1 - paint.X0) + (paint.Y1 - paint.Y0) * (paint.Y1 - paint.Y0);

        public override bool IsConstantAcrossRow => _dx == 0 && ToUser == CanvasMatrix.Identity;

        public override void Sample(double x, double y, out float r, out float g, out float b, out float a)
        {
            var (ux, uy) = ToUser.Apply(x, y);
            var t = ((ux - paint.X0) * _dx + (uy - paint.Y0) * _dy) / _lengthSquared;
            ColorAt(t, out r, out g, out b, out a);
        }
    }

    // HTML §4.12.5.1.8: the color at a point is that of the largest ω for which
    // the point lies on the circle at ω and the circle's radius is non-negative.
    private sealed class RadialSampler(CanvasRadialGradientPaint paint, CanvasMatrix toUser) : GradientSampler(paint.Stops, toUser)
    {
        public override void Sample(double x, double y, out float r, out float g, out float b, out float a)
        {
            var (ux, uy) = ToUser.Apply(x, y);
            double cdx = paint.X1 - paint.X0, cdy = paint.Y1 - paint.Y0, dr = paint.R1 - paint.R0;
            double pdx = ux - paint.X0, pdy = uy - paint.Y0;
            var qa = cdx * cdx + cdy * cdy - dr * dr;
            var qb = pdx * cdx + pdy * cdy + paint.R0 * dr;
            var qc = pdx * pdx + pdy * pdy - paint.R0 * paint.R0;
            double omega;
            if (Math.Abs(qa) < 1e-12)
            {
                if (qb == 0)
                {
                    r = g = b = a = 0;
                    return;
                }

                omega = qc / (2 * qb);
                if (paint.R0 + dr * omega < 0)
                {
                    r = g = b = a = 0;
                    return;
                }
            }
            else
            {
                var disc = qb * qb - qa * qc;
                if (disc < 0)
                {
                    r = g = b = a = 0;
                    return;
                }

                var root = Math.Sqrt(disc);
                var w1 = (qb + root) / qa;
                var w2 = (qb - root) / qa;
                var high = Math.Max(w1, w2);
                var low = Math.Min(w1, w2);
                if (paint.R0 + dr * high >= 0)
                {
                    omega = high;
                }
                else if (paint.R0 + dr * low >= 0)
                {
                    omega = low;
                }
                else
                {
                    r = g = b = a = 0;
                    return;
                }
            }

            ColorAt(omega, out r, out g, out b, out a);
        }
    }

    private sealed class ConicSampler(CanvasConicGradientPaint paint, CanvasMatrix toUser) : GradientSampler(paint.Stops, toUser)
    {
        public override void Sample(double x, double y, out float r, out float g, out float b, out float a)
        {
            var (ux, uy) = ToUser.Apply(x, y);
            var angle = Math.Atan2(uy - paint.Y, ux - paint.X) - paint.StartAngle;
            var turn = angle / (2 * Math.PI);
            turn -= Math.Floor(turn);
            ColorAt(turn, out r, out g, out b, out a);
        }
    }

    /// <summary>Samples a rectangle of an image through a device-to-image
    /// transform. Outside the rectangle it repeats on the axes that repeat. On
    /// the others it is transparent when <paramref name="transparentOutside"/>
    /// is set and extends the edge texels otherwise.</summary>
    internal sealed class ImageSampler(DecodedImage.BorrowedPixels image, CanvasMatrix toImage, double sx, double sy, double sw, double sh, bool repeatX, bool repeatY,
        CanvasImageFilter filter, bool transparentOutside, RgbPixelFormat format = default)
        : CanvasSampler, IDisposable
    {
        private readonly ReadOnlyMemory<byte> _pixels = format == default ? image.Pixels : image.SourcePixels;
        private readonly RgbPixelFormat _source = format == default ? default : image.SourceFormat;
        private byte[]? _converted;
        private int _evenRow = -1;
        private int _oddRow = -1;
        private readonly int _width = image.Width;
        private readonly int _left = (int)Math.Floor(sx);
        private readonly int _top = (int)Math.Floor(sy);
        private readonly int _right = Math.Min(image.Width, (int)Math.Ceiling(sx + sw)) - 1;
        private readonly int _bottom = Math.Min(image.Height, (int)Math.Ceiling(sy + sh)) - 1;

        public void Dispose()
        {
            if (_converted is { } rows)
            {
                _converted = null;
                ArrayPool<byte>.Shared.Return(rows);
            }

            image.Dispose();
        }

        // Bilinear sampling revisits the same two rows for adjacent pixels.
        // Keep the temporary conversion bounded even for very large images.
        private ReadOnlySpan<byte> ConvertedRow(int y)
        {
            int stride = _width * format.BytesPerPixel;
            _converted ??= ArrayPool<byte>.Shared.Rent(2 * stride);
            bool even = (y & 1) == 0;
            ref int current = ref (even ? ref _evenRow : ref _oddRow);
            var row = _converted.AsSpan(even ? 0 : stride, stride);
            if (y != current)
            {
                int input = _width * _source.BytesPerPixel;
                CanvasColors.ConvertPixels(_pixels.Span.Slice(y * input, input), _source, row, format);
                current = y;
            }

            return row;
        }

        public override void Sample(double x, double y, out float r, out float g, out float b, out float a)
        {
            var (ix, iy) = toImage.Apply(x, y);
            if (transparentOutside && ((!repeatX && (ix < sx || ix >= sx + sw)) || (!repeatY && (iy < sy || iy >= sy + sh))))
            {
                r = g = b = a = 0;
                return;
            }

            if (filter == CanvasImageFilter.Nearest)
            {
                // Centers are at n + 0.5. At an exact source boundary,
                // choose the earlier texel even under a reflected transform.
                Texel((int)(Math.Ceiling(ix) - 1), (int)(Math.Ceiling(iy) - 1), out r, out g, out b, out a);
                return;
            }

            var fx = ix - 0.5;
            var fy = iy - 0.5;
            var x0 = (int)Math.Floor(fx);
            var y0 = (int)Math.Floor(fy);
            var tx = (float)(fx - x0);
            var ty = (float)(fy - y0);
            Texel(x0, y0, out var r00, out var g00, out var b00, out var a00);
            Texel(x0 + 1, y0, out var r10, out var g10, out var b10, out var a10);
            Texel(x0, y0 + 1, out var r01, out var g01, out var b01, out var a01);
            Texel(x0 + 1, y0 + 1, out var r11, out var g11, out var b11, out var a11);
            r = Lerp(Lerp(r00, r10, tx), Lerp(r01, r11, tx), ty);
            g = Lerp(Lerp(g00, g10, tx), Lerp(g01, g11, tx), ty);
            b = Lerp(Lerp(b00, b10, tx), Lerp(b01, b11, tx), ty);
            a = Lerp(Lerp(a00, a10, tx), Lerp(a01, a11, tx), ty);
        }

        private static float Lerp(float a, float b, float t) => a + (b - a) * t;

        private void Texel(int x, int y, out float r, out float g, out float b, out float a)
        {
            x = Wrap(x, _left, _right, repeatX);
            y = Wrap(y, _top, _bottom, repeatY);
            bool convert = _source != format;
            var o = (convert ? x : y * _width + x) * 4;
            var px = convert ? ConvertedRow(y) : _pixels.Span;
            if (format.Float16)
            {
                var half = MemoryMarshal.Cast<byte, Half>(px);
                a = Math.Clamp((float)half[o + 3], 0, 1);
                r = (float)half[o] * a;
                g = (float)half[o + 1] * a;
                b = (float)half[o + 2] * a;
                return;
            }

            a = px[o + 3] / 255f;
            r = px[o] / 255f * a;
            g = px[o + 1] / 255f * a;
            b = px[o + 2] / 255f * a;
        }

        // Filtering never reads outside the source rectangle: a repeating axis
        // wraps and the others clamp to the edge texel.
        private static int Wrap(int v, int low, int high, bool repeat)
        {
            if (repeat)
            {
                var span = high - low + 1;
                var m = (v - low) % span;
                return low + (m < 0 ? m + span : m);
            }

            return Math.Clamp(v, low, high);
        }
    }
}
