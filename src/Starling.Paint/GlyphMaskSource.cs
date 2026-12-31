// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Starling.Css.Values;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;

namespace Starling.Paint;

/// <summary>Device pixel position and row-major coverage in [0, 1]. Equal memory identifies a reused mask.</summary>
public readonly record struct PositionedMask(int X, int Y, int Width, int Height, ReadOnlyMemory<float> Coverage);

/// <summary>One glyph positioned in device pixels.</summary>
public sealed class GlyphImage
{
    private readonly ColorGlyphs.Layer[] _layers;
    private readonly Matrix4x4 _transform;

    internal GlyphImage(ColorGlyphs.Layer[] layers, Matrix4x4 transform)
    {
        _layers = layers;
        var bounds = RectangleF.Empty;
        foreach (var layer in layers)
        {
            if (!layer.Paths.Bounds.IsEmpty)
            {
                var ink = RectangleF.Transform(layer.Paths.Bounds, transform);
                bounds = bounds.IsEmpty ? ink : RectangleF.Union(bounds, ink);
            }
        }

        X = checked((int)MathF.Floor(bounds.Left));
        Y = checked((int)MathF.Floor(bounds.Top));
        Width = checked((int)MathF.Ceiling(bounds.Right) - X);
        Height = checked((int)MathF.Ceiling(bounds.Bottom) - Y);
        _transform = transform * Matrix4x4.CreateTranslation(-X, -Y, 0);
    }

    public int X { get; }
    public int Y { get; }
    public int Width { get; }
    public int Height { get; }

    /// <summary>Returns tightly packed straight RGBA8 pixels.</summary>
    public byte[] Rasterize()
    {
        if (Width <= 0 || Height <= 0)
        {
            return [];
        }

        var pixels = new byte[checked(Width * Height * 4)];
        using var image = Image.WrapMemory<Rgba32>(pixels.AsMemory(), Width, Height);
        image.Mutate(ctx => ctx.Paint(canvas =>
        {
            canvas.Save(new DrawingOptions { Transform = _transform, IntersectionRule = IntersectionRule.NonZero });
            foreach (var layer in _layers)
            {
                canvas.Fill(layer.Fill, layer.Paths);
            }

            canvas.Restore();
        }));
        return pixels;
    }
}

/// <summary>One cache per output. Rasterizes individual glyphs without a page surface.</summary>
public sealed class GlyphMaskSource
{
    private readonly GlyphRasterCache _cache = new(GlyphRasterCache.DefaultBudgetBytes);

    public ReadOnlySpan<PositionedMask> GetMasks(DrawText text, FontFaceRegistry? webFonts, double x, double baselineY, float scale)
        => GetGlyphs(text with { X = x, BaselineY = baselineY }, webFonts, Matrix2D.Identity, Matrix2D.Identity, scale, 0) is Masks masks
            ? masks.Items
            : throw new NotSupportedException("This output requires monochrome outline fonts.");

    public abstract record Glyphs
    {
        private protected Glyphs() { }
    }

    public sealed record Masks(PositionedMask[] Items) : Glyphs;
    public sealed record Images(GlyphImage[] Items) : Glyphs;

    /// <summary>The foreground transform controls grid fitting even when drawing into a local mask.</summary>
    public Glyphs GetGlyphs(DrawText text, FontFaceRegistry? webFonts, Matrix2D transform, Matrix2D foreground, float scale, double offsetX)
    {
        var size = (float)text.FontSize;
        var run = text.Shaped is ImageSharpShapedRun prepared && prepared.CanReuseAtSize(size)
            ? prepared
            : ImageSharpTextMeasurer.ShapeRun(text.Text, FontSelector.For(webFonts).Resolve(text.Font, size),
                text.Font.DisableKerning, text.Shaped?.LetterSpacing ?? 0, text.Font.RightToLeft);
        var batch = new GlyphMaskBatch(_cache);
        var placed = ImageSharpBackend.PlaceText(run, text.X, text.BaselineY, transform, foreground, scale, offsetX, _cache, batch, out var toDevice);
        if (placed is null)
        {
            var color = text.Color;
            var brush = Brushes.Solid(Color.FromPixel(new Rgba32(color.R, color.G, color.B, color.A)));
            var images = new GlyphImage[run.PaintGlyphs.Length];
            for (var i = 0; i < images.Length; i++)
            {
                var glyph = run.PaintGlyphs[i];
                var origin = new Vector2((float)(text.X + offsetX) + glyph.X, (float)text.BaselineY + glyph.Y);
                images[i] = new GlyphImage(ColorGlyphs.PaintLayers(run.Faces[glyph.Face], glyph.GlyphId, origin, brush), toDevice);
            }

            return new Images(images);
        }

        batch.Rasterize();
        var result = new PositionedMask[placed.Length];
        for (var i = 0; i < placed.Length; i++)
        {
            var glyph = placed[i];
            result[i] = new(glyph.X, glyph.Y, glyph.Mask.Width, glyph.Mask.Height, glyph.Mask.Coverage);
        }

        return new Masks(result);
    }
}
