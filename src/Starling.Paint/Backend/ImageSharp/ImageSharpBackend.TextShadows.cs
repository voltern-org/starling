// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Starling.Css.Values;
using Starling.Paint.Compositing;
using Starling.Paint.DisplayList;
using LayoutRect = Starling.Layout.Rect;

namespace Starling.Paint.Backend;

internal sealed partial class ImageSharpBackend
{
    private void DrawTextShadow(DrawingCanvas canvas, DrawTextShadow item, Matrix2D current, float scale,
        LayoutRect target, DisposableBag pendingImageSources)
    {
        if (string.IsNullOrEmpty(item.Text))
        {
            return;
        }
        var size = (float)item.FontSize;
        // An opaque, sharp outer shadow can draw directly onto the canvas.
        if (!item.Inset && item.Blur <= 0 && item.Spread <= 0 && (item.Decorations.Count == 0 || item.Color.A == 255))
        {
            DrawShadowLines(canvas, item, item.OffsetX, item.OffsetY, item.Color, scale);
            DrawTextRun(canvas, item.Text, item.Shaped, item.Font, size, item.X, item.BaselineY + item.OffsetY,
                ToCanvasMatrix(current, scale), ToColor(item.Color), GlyphFitX.ForTranslation(current, scale), offsetX: item.OffsetX);
            return;
        }

        // CSS Text Decoration 4 §5.1. Text and lines cast a single shadow.
        // Keep the mask on the pixel grid so the inner edge clips to the
        // exact pixels of the unshifted text at normal scale.
        var font = ResolveFont(item.Font, size);
        var (ascent, descent, _) = ImageSharpTextMeasurer.ScaledMetrics(font);
        double advance = item.Shaped is ImageSharpShapedRun prepared && prepared.CanReuseAtSize(size)
            ? prepared.Advance
            : ImageSharpTextMeasurer.ShapeRun(item.Text, font, item.Font.DisableKerning, item.Shaped?.LetterSpacing ?? 0, item.Font.RightToLeft).Advance;
        double left = item.X, top = item.BaselineY - ascent;
        double right = item.X + advance, bottom = item.BaselineY + descent;
        foreach (var line in item.Decorations)
        {
            var ink = line.InkBounds;
            left = Math.Min(left, ink.X);
            top = Math.Min(top, ink.Y);
            right = Math.Max(right, ink.Right);
            bottom = Math.Max(bottom, ink.Bottom);
        }

        var sigma = FilterFunction.ShadowSigma(item.Blur);
        var pad = Math.Ceiling(3 * sigma + item.Spread) + 2;
        left = Math.Floor(left) - pad;
        top = Math.Floor(top) - pad;
        var layerWidth = Math.Ceiling(right) + pad - left;
        var layerHeight = Math.Ceiling(bottom) + pad - top;
        var destination = new LayoutRect(left + (item.Inset ? 0 : item.OffsetX), top + (item.Inset ? 0 : item.OffsetY),
            layerWidth, layerHeight);
        if (!(layerWidth > 0 && layerHeight > 0 && layerWidth * layerHeight <= MaxLayerPixels)
            || !Intersects(TransformedAabb(destination, current), target))
        {
            return;
        }

        // Large outer blurs can render at reduced resolution. Inner
        // shadows need the full-resolution mask to clip the result.
        var reduction = item.Inset ? 1 : Math.Clamp((int)(sigma / ShadowSigmaPerReducedPixel), 1, MaxShadowReduction);
        var width = ((int)layerWidth + reduction - 1) / reduction;
        var height = ((int)layerHeight + reduction - 1) / reduction;
        var mask = new Image<Rgba32>(width, height, default(Rgba32));
        pendingImageSources.Add(mask);
        mask.Mutate(ctx => ctx.Paint(c =>
        {
            var toLayer = Matrix4x4.CreateScale(1f / reduction);
            c.Save(new DrawingOptions { Transform = toLayer });
            DrawShadowLines(c, item, -left, -top, CssColor.Black, 1f / reduction);
            DrawTextRun(c, item.Text, item.Shaped, item.Font, size, item.X - left, item.BaselineY - top, toLayer, Color.Black,
                GlyphFitX.ForTranslation(current, scale, cssOffset: left));
            c.Restore();
        }));

        ApplyTextShadow(mask, item, (float)sigma / reduction, (int)Math.Floor(item.Spread / reduction + .5));
        var rect = new RectangleF((float)destination.X, (float)destination.Y, width * reduction, height * reduction);
        canvas.DrawImage(mask, new Rectangle(0, 0, width, height), rect, reduction > 1 ? KnownResamplers.Triangle : _resampler);
    }

    private void DrawShadowLines(DrawingCanvas canvas, DrawTextShadow item, double dx, double dy, CssColor color, float scale)
    {
        foreach (var line in item.Decorations)
        {
            DrawTextDecoration(new PathTarget(canvas), line with
            {
                X = line.X + dx,
                BaselineY = line.BaselineY + dy,
                Ink = line.Ink is { } ink ? ink with { X = ink.X + dx, BaselineY = ink.BaselineY + dy } : null,
                Color = color,
            }, _fontSelector, scale);
        }
    }

    private static void ApplyTextShadow(Image<Rgba32> mask, DrawTextShadow item, float sigma, int radius)
    {
        int width = mask.Width;
        int length = width * mask.Height;
        var buffer = item.Inset || radius > 0 ? ArrayPool<byte>.Shared.Rent(length * (item.Inset ? 2 : 1)) : [];
        try
        {
            if (buffer.Length != 0)
            {
                ReadAlpha(mask, buffer);
                if (item.Inset)
                {
                    buffer.AsSpan(0, length).CopyTo(buffer.AsSpan(length));
                }
            }
            if (radius > 0)
            {
                TextShadowSpread.Apply(buffer.AsSpan(0, length), width, item.Inset ? -radius : radius);
                mask.ProcessPixelRows(accessor =>
                {
                    for (var y = 0; y < accessor.Height; y++)
                    {
                        var row = accessor.GetRowSpan(y);
                        for (var x = 0; x < row.Length; x++)
                        {
                            row[x].A = buffer[y * width + x];
                        }
                    }
                });
            }

            if (sigma > 0)
            {
                LayerBlur.Blur(mask, sigma, BlurEdge.Transparent);
                if (item.Inset)
                {
                    ReadAlpha(mask, buffer);
                }
            }

            var color = item.Color;
            mask.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < accessor.Height; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (var x = 0; x < row.Length; x++)
                    {
                        double alpha = row[x].A;
                        if (item.Inset)
                        {
                            var cover = SampleAlpha(buffer, width, accessor.Height, x - item.OffsetX, y - item.OffsetY);
                            alpha = buffer[length + y * width + x] * (1 - cover / 255d);
                        }
                        row[x] = new Rgba32(color.R, color.G, color.B, (byte)Math.Round(alpha * color.A / 255d));
                    }
                }
            });
        }
        finally
        {
            if (buffer.Length != 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static void ReadAlpha(Image<Rgba32> source, byte[] target)
    {
        source.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    target[y * row.Length + x] = row[x].A;
                }
            }
        });
    }

    private static double SampleAlpha(byte[] alpha, int width, int height, double x, double y)
    {
        if (!(x > -1 && x < width && y > -1 && y < height))
        {
            return 0;
        }
        int left = (int)Math.Floor(x), top = (int)Math.Floor(y);
        double dx = x - left, dy = y - top;
        return Row(top) * (1 - dy) + Row(top + 1) * dy;

        double Row(int row)
        {
            if ((uint)row >= (uint)height)
            {
                return 0;
            }
            int index = row * width + left;
            return (left < 0 ? 0 : alpha[index] * (1 - dx)) + (left + 1 >= width ? 0 : alpha[index + 1] * dx);
        }
    }
}
