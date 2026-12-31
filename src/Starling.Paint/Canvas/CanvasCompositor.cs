// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.InteropServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Common.Canvas;
using Starling.Paint.Compositing;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Canvas;

/// <summary>Premultiplied RGBA source pixels over a device-pixel rectangle,
/// in 0..1. A layer computes each pixel when the compositor reads it, so a
/// draw holds no full-size color buffer.</summary>
internal abstract class CanvasLayer(Rectangle area)
{
    public Rectangle Area { get; } = area;

    public static CanvasLayer Empty { get; } = new EmptyLayer();

    /// <summary>The pixel at device <paramref name="x"/>, <paramref name="y"/>
    /// inside <see cref="Area"/>.</summary>
    public abstract void Sample(int x, int y, out float r, out float g, out float b, out float a);

    // The clear operator uses the extent of the shape independently of
    // the source color. A filtered layer has only the resulting alpha.
    public virtual float ClearCoverage(int x, int y)
    {
        Sample(x, y, out _, out _, out _, out var alpha);
        return alpha;
    }

    public virtual void CopyAlpha(int x, int y, Span<byte> output)
    {
        for (var i = 0; i < output.Length; i++)
        {
            Sample(x + i, y, out _, out _, out _, out var alpha);
            output[i] = (byte)MathF.Round(alpha * 255f);
        }
    }

    private sealed class EmptyLayer() : CanvasLayer(Rectangle.Empty)
    {
        public override void Sample(int x, int y, out float r, out float g, out float b, out float a) => r = g = b = a = 0;
    }
}

/// <summary>A paint sampled where a shape covers the pixels.</summary>
internal sealed class CoverageLayer(CanvasCoverage coverage, CanvasSampler sampler) : CanvasLayer(coverage.Area)
{
    public bool IsPaintConstantAcrossRow => sampler.IsConstantAcrossRow;

    public override float ClearCoverage(int x, int y) => coverage.Alpha[(y - Area.Y) * Area.Width + x - Area.X] / 255f;

    public ReadOnlySpan<byte> RowCoverage(int x, int y, int width) =>
        coverage.Alpha.AsSpan((y - Area.Y) * Area.Width + x - Area.X, width);

    /// <summary>Writes one row of the source alpha for the layer's shadow.</summary>
    public override void CopyAlpha(int x, int y, Span<byte> output)
    {
        var coverage = RowCoverage(x, y, output.Length);
        var constant = sampler.IsConstantAcrossRow;
        var alpha = 0f;
        if (constant)
        {
            sampler.Sample(x + 0.5, y + 0.5, out _, out _, out _, out alpha);
            if (alpha == 1f)
            {
                coverage.CopyTo(output);
                return;
            }
        }

        for (var i = 0; i < output.Length; i++)
        {
            if (coverage[i] == 0)
            {
                output[i] = 0;
                continue;
            }
            if (!constant)
            {
                sampler.Sample(x + i + 0.5, y + 0.5, out _, out _, out _, out alpha);
            }
            output[i] = (byte)MathF.Round(Math.Clamp(alpha * coverage[i] / 255f, 0f, 1f) * 255f);
        }
    }

    public override void Sample(int x, int y, out float r, out float g, out float b, out float a)
    {
        var cover = coverage.Alpha[(y - Area.Y) * Area.Width + x - Area.X];
        if (cover == 0)
        {
            r = g = b = a = 0;
            return;
        }

        sampler.Sample(x + 0.5, y + 0.5, out r, out g, out b, out a);
        var k = cover / 255f;
        r *= k;
        g *= k;
        b *= k;
        a *= k;
    }
}

internal sealed class FilteredLayer(Rectangle area, Image<Rgba32> image) : CanvasLayer(area), IDisposable
{
    public static FilteredLayer Create(CoverageLayer source, CanvasFilterChain filter, double globalAlpha, RectangleF bounds)
    {
        var area = source.Area;
        var input = new Image<Rgba32>(area.Width, area.Height);
        Image<Rgba32>? output = null;
        try
        {
            input.ProcessPixelRows(rows =>
            {
                for (var y = 0; y < area.Height; y++)
                {
                    var row = MemoryMarshal.AsBytes(rows.GetRowSpan(y));
                    for (var x = 0; x < area.Width; x++)
                    {
                        source.Sample(area.X + x, area.Y + y, out var r, out var g, out var b, out var a);
                        var k = (float)globalAlpha;
                        CanvasCompositor.Store(row, x * 4, r * k, g * k, b * k, a * k);
                    }
                }
            });
            bounds.Offset(-area.X, -area.Y);
            output = filter.Apply(input, bounds);
            return new FilteredLayer(area, output);
        }
        finally
        {
            if (!ReferenceEquals(input, output))
            {
                input.Dispose();
            }
        }
    }

    public override void Sample(int x, int y, out float r, out float g, out float b, out float a)
    {
        var pixel = image[x - Area.X, y - Area.Y];
        a = pixel.A / 255f;
        r = pixel.R / 255f * a;
        g = pixel.G / 255f * a;
        b = pixel.B / 255f * a;
    }

    public void Dispose() => image.Dispose();
}

/// <summary>One color shown through a byte alpha mask.</summary>
internal sealed class MaskLayer(Rectangle area, ReadOnlyMemory<byte> alpha, CanvasColor color) : CanvasLayer(area)
{
    private readonly float _a = (float)color.Alpha;

    public override float ClearCoverage(int x, int y) => alpha.Span[(y - Area.Y) * Area.Width + x - Area.X] / 255f;

    public override void Sample(int x, int y, out float r, out float g, out float b, out float a)
    {
        var k = alpha.Span[(y - Area.Y) * Area.Width + x - Area.X] / 255f * _a;
        r = color.Red * k;
        g = color.Green * k;
        b = color.Blue * k;
        a = k;
    }
}

/// <summary>
/// Composites a source layer onto a straight-alpha RGBA bitmap with the
/// Porter-Duff operators and blend modes of the Compositing standard, then
/// applies global alpha and the clip.
/// </summary>
internal static class CanvasCompositor
{
    /// <summary>Operators that change destination pixels where the source is
    /// transparent, so they apply to the whole bitmap.</summary>
    public static bool IsUnbounded(CanvasCompositeOperation op) =>
        op is CanvasCompositeOperation.Copy or CanvasCompositeOperation.SourceIn or CanvasCompositeOperation.SourceOut
            or CanvasCompositeOperation.DestinationIn or CanvasCompositeOperation.DestinationAtop;

    public static void Composite(byte[] target, int width, int height, CanvasLayer layer, CanvasCompositeOperation op, double globalAlpha, CanvasClip? clip)
    {
        var area = IsUnbounded(op) ? new Rectangle(0, 0, width, height) : Rectangle.Intersect(layer.Area, new Rectangle(0, 0, width, height));
        if (area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        var ga = (float)globalAlpha;
        var clipCoverage = clip is null ? default : clip.Coverage.Span;
        var la = layer.Area;
        var rows = op == CanvasCompositeOperation.SourceOver && ga == 1 && clip is null
            && layer is CoverageLayer { IsPaintConstantAcrossRow: true } coverage ? coverage : null;
        for (var y = area.Top; y < area.Bottom; y++)
        {
            var row = rows is null ? default : rows.RowCoverage(area.Left, y, area.Width);
            for (var x = area.Left; x < area.Right; x++)
            {
                var d = (y * width + x) * 4;
                // Store still clears hidden RGB on transparent destinations written by putImageData.
                if (!row.IsEmpty && row[x - area.Left] == 0 && target[d + 3] != 0)
                {
                    continue;
                }

                var keep = clip is null ? 1f : clipCoverage[y * width + x] / 255f;
                if (keep <= 0)
                {
                    continue;
                }

                float sr = 0, sg = 0, sb = 0, sa = 0;
                if (op == CanvasCompositeOperation.Clear)
                {
                    keep *= layer.ClearCoverage(x, y);
                    if (keep == 0)
                    {
                        continue;
                    }
                }
                else if (la.Contains(x, y))
                {
                    layer.Sample(x, y, out sr, out sg, out sb, out sa);
                    sr *= ga;
                    sg *= ga;
                    sb *= ga;
                    sa *= ga;
                }

                // Only full coverage can replace the destination. Blend antialiased edges normally.
                if (!row.IsEmpty && sa == 1 && row[x - area.Left] == byte.MaxValue)
                {
                    var remaining = row[(x - area.Left)..];
                    var end = remaining.IndexOfAnyExcept(byte.MaxValue);
                    var count = end < 0 ? remaining.Length : end;
                    var color = new Rgba32(ToByte(sr), ToByte(sg), ToByte(sb), byte.MaxValue);
                    MemoryMarshal.Cast<byte, Rgba32>(target.AsSpan(d, count * 4)).Fill(color);
                    x += count - 1;
                    continue;
                }

                var da = target[d + 3] / 255f;
                var dr = target[d] / 255f * da;
                var dg = target[d + 1] / 255f * da;
                var db = target[d + 2] / 255f * da;

                Blend(op, sr, sg, sb, sa, dr, dg, db, da, out var rr, out var rg, out var rb, out var ra);
                if (keep < 1)
                {
                    rr = dr + (rr - dr) * keep;
                    rg = dg + (rg - dg) * keep;
                    rb = db + (rb - db) * keep;
                    ra = da + (ra - da) * keep;
                }

                Store(target, d, rr, rg, rb, ra);
            }
        }
    }

    // Keep the extended range through blending. A batch carries a source
    // and a backdrop tuple in premultiplied form, followed by clip coverage.
    public static void CompositeHalf(Span<Half> target, int width, int height, CanvasLayer layer, CanvasCompositeOperation op,
        double globalAlpha, CanvasClip? clip)
    {
        var bounds = new Rectangle(0, 0, width, height);
        var area = IsUnbounded(op) ? bounds : Rectangle.Intersect(layer.Area, bounds);
        if (area.IsEmpty)
        {
            return;
        }

        const int batchSize = 32;
        Span<double> batch = stackalloc double[batchSize * 9];
        var coverage = clip is null ? default : clip.Coverage.Span;
        for (int y = area.Top; y < area.Bottom; y++)
        {
            for (int x = area.Left; x < area.Right; x += batchSize)
            {
                int count = Math.Min(batchSize, area.Right - x);
                int start = y * width + x;
                for (int i = 0; i < count; i++)
                {
                    int d = (start + i) * 4;
                    int n = i * 9;
                    float r = 0, g = 0, b = 0, a = 0;
                    var keep = clip is null ? 1 : coverage[start + i] / 255d;
                    if (op == CanvasCompositeOperation.Clear)
                    {
                        keep *= layer.ClearCoverage(x + i, y);
                    }
                    else if (layer.Area.Contains(x + i, y))
                    {
                        layer.Sample(x + i, y, out r, out g, out b, out a);
                    }

                    double alpha = Math.Clamp((double)target[d + 3], 0, 1);
                    batch[n] = r * globalAlpha;
                    batch[n + 1] = g * globalAlpha;
                    batch[n + 2] = b * globalAlpha;
                    batch[n + 3] = Math.Clamp(a * globalAlpha, 0, 1);
                    batch[n + 4] = (double)target[d] * alpha;
                    batch[n + 5] = (double)target[d + 1] * alpha;
                    batch[n + 6] = (double)target[d + 2] * alpha;
                    batch[n + 7] = alpha;
                    batch[n + 8] = keep;
                }

                CompositeBatch(batch[..(count * 9)], op);
                for (int i = 0; i < count; i++)
                {
                    int d = (start + i) * 4;
                    int n = i * 9;
                    if (batch[n + 8] == 0)
                    {
                        continue;
                    }

                    double alpha = Math.Clamp(batch[n + 3], 0, 1);
                    if (!(alpha > 0) || (Half)alpha == (Half)0)
                    {
                        target.Slice(d, 4).Clear();
                        continue;
                    }

                    target[d] = (Half)(batch[n] / alpha);
                    target[d + 1] = (Half)(batch[n + 1] / alpha);
                    target[d + 2] = (Half)(batch[n + 2] / alpha);
                    target[d + 3] = (Half)alpha;
                }
            }
        }
    }

    private static void CompositeBatch(Span<double> batch, CanvasCompositeOperation op)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryCanvasComposite(batch, (int)op))
        {
            return;
        }
#endif
        for (int n = 0; n < batch.Length; n += 9)
        {
            Blend(op, (float)batch[n], (float)batch[n + 1], (float)batch[n + 2], (float)batch[n + 3],
                (float)batch[n + 4], (float)batch[n + 5], (float)batch[n + 6], (float)batch[n + 7],
                out float r, out float g, out float b, out float a);
            double keep = batch[n + 8];
            batch[n] = Clip(r, batch[n + 4], keep);
            batch[n + 1] = Clip(g, batch[n + 5], keep);
            batch[n + 2] = Clip(b, batch[n + 6], keep);
            batch[n + 3] = Clip(a, batch[n + 7], keep);
        }

        static double Clip(double source, double dest, double keep) => keep == 1 ? source : dest + (source - dest) * keep;
    }

    /// <summary>Writes premultiplied floats as straight-alpha bytes.</summary>
    public static void Store(Span<byte> target, int offset, float r, float g, float b, float a)
    {
        a = Math.Clamp(a, 0f, 1f);
        var alpha = (byte)MathF.Round(a * 255f);
        if (alpha == 0)
        {
            target[offset] = target[offset + 1] = target[offset + 2] = target[offset + 3] = 0;
            return;
        }

        target[offset] = ToByte(r / a);
        target[offset + 1] = ToByte(g / a);
        target[offset + 2] = ToByte(b / a);
        target[offset + 3] = alpha;
    }

    private static byte ToByte(float v) => (byte)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f);

    private static void Blend(CanvasCompositeOperation op, float sr, float sg, float sb, float sa, float dr, float dg, float db, float da,
        out float r, out float g, out float b, out float a)
    {
        float fa, fb;
        switch (op)
        {
            case CanvasCompositeOperation.SourceOver: fa = 1; fb = 1 - sa; break;
            case CanvasCompositeOperation.SourceIn: fa = da; fb = 0; break;
            case CanvasCompositeOperation.SourceOut: fa = 1 - da; fb = 0; break;
            case CanvasCompositeOperation.SourceAtop: fa = da; fb = 1 - sa; break;
            case CanvasCompositeOperation.DestinationOver: fa = 1 - da; fb = 1; break;
            case CanvasCompositeOperation.DestinationIn: fa = 0; fb = sa; break;
            case CanvasCompositeOperation.DestinationOut: fa = 0; fb = 1 - sa; break;
            case CanvasCompositeOperation.DestinationAtop: fa = 1 - da; fb = sa; break;
            case CanvasCompositeOperation.Clear: fa = 0; fb = 0; break;
            case CanvasCompositeOperation.Copy: fa = 1; fb = 0; break;
            case CanvasCompositeOperation.Xor: fa = 1 - da; fb = 1 - sa; break;
            default:
                var blended = BlendMath.Composite(ToBlendMode(op), new Vector4(sr, sg, sb, sa), new Vector4(dr, dg, db, da));
                r = blended.X;
                g = blended.Y;
                b = blended.Z;
                a = blended.W;
                return;
        }

        r = sr * fa + dr * fb;
        g = sg * fa + dg * fb;
        b = sb * fa + db * fb;
        a = sa * fa + da * fb;
    }

    private static BlendMode ToBlendMode(CanvasCompositeOperation op) => op switch
    {
        CanvasCompositeOperation.Lighter => BlendMode.PlusLighter,
        CanvasCompositeOperation.Multiply => BlendMode.Multiply,
        CanvasCompositeOperation.Screen => BlendMode.Screen,
        CanvasCompositeOperation.Overlay => BlendMode.Overlay,
        CanvasCompositeOperation.Darken => BlendMode.Darken,
        CanvasCompositeOperation.Lighten => BlendMode.Lighten,
        CanvasCompositeOperation.ColorDodge => BlendMode.ColorDodge,
        CanvasCompositeOperation.ColorBurn => BlendMode.ColorBurn,
        CanvasCompositeOperation.HardLight => BlendMode.HardLight,
        CanvasCompositeOperation.SoftLight => BlendMode.SoftLight,
        CanvasCompositeOperation.Difference => BlendMode.Difference,
        CanvasCompositeOperation.Exclusion => BlendMode.Exclusion,
        CanvasCompositeOperation.Hue => BlendMode.Hue,
        CanvasCompositeOperation.Saturation => BlendMode.Saturation,
        CanvasCompositeOperation.Color => BlendMode.Color,
        CanvasCompositeOperation.Luminosity => BlendMode.Luminosity,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };
}
