// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Common.Canvas;
using Starling.Paint.Canvas;

namespace Starling.Paint.Vello;

// OpenType COLR CompositeMode values cross the native boundary unchanged.
internal enum CompositeMode
{
    Clear = 0, Src, Dest, SrcOver, DestOver, SrcIn, DestIn, SrcOut, DestOut, SrcAtop, DestAtop,
    Xor, Plus, Screen, Overlay, Darken, Lighten, ColorDodge, ColorBurn, HardLight, SoftLight,
    Difference, Exclusion, Multiply, Hue, Saturation, Color, Luminosity,
}

/// <summary>Isolates color font operations so a layer can erase earlier ink but not the page.</summary>
internal sealed class TextGlyphGroup(Rectangle area, Matrix4x4 transform)
{
    private readonly Stack<(byte[] Parent, CompositeMode Mode)> _groups = new();
    private byte[] _pixels = new byte[checked(area.Width * area.Height * 4)];

    public void Fill(VectorPath path, Brush foreground, GlyphOp op, ReadOnlySpan<double> paint, Matrix3x2 toGlyph)
    {
        if (area.IsEmpty)
        {
            return;
        }

        using var image = new RasterSurface(_pixels, area.Width, area.Height);
        var canvas = new DrawingCanvas(image);
        canvas.Save(new DrawingOptions { Transform = transform });
        var toDevice = new Matrix3x2(transform.M11, transform.M12, transform.M21, transform.M22, transform.M41, transform.M42);
        canvas.Fill(TextGradientBrush.Create(op, paint, toGlyph * toDevice, foreground), path);
    }

    public void Push(CompositeMode mode)
    {
        _groups.Push((_pixels, mode));
        _pixels = new byte[_pixels.Length];
    }

    public void Pop()
    {
        var source = _pixels;
        var (parent, mode) = _groups.Pop();
        _pixels = parent;
        if (mode == CompositeMode.Clear)
        {
            Array.Clear(parent);
        }
        else if (mode != CompositeMode.Dest)
        {
            var layer = new Layer(new Rectangle(Point.Empty, area.Size), source);
            CanvasCompositor.Composite(parent, area.Width, area.Height, layer, Operation(mode), 1, null);
        }
    }

    public void DrawTo(DrawingCanvas canvas)
    {
        if (area.IsEmpty)
        {
            return;
        }

        using var image = new RasterSurface(_pixels, area.Width, area.Height);
        canvas.Save(new DrawingOptions());
        canvas.DrawImage(image, image.Bounds, area);
        canvas.Restore();
    }

    private static CanvasCompositeOperation Operation(CompositeMode mode) => mode switch
    {
        CompositeMode.Src => CanvasCompositeOperation.Copy,
        CompositeMode.SrcOver => CanvasCompositeOperation.SourceOver,
        CompositeMode.DestOver => CanvasCompositeOperation.DestinationOver,
        CompositeMode.SrcIn => CanvasCompositeOperation.SourceIn,
        CompositeMode.DestIn => CanvasCompositeOperation.DestinationIn,
        CompositeMode.SrcOut => CanvasCompositeOperation.SourceOut,
        CompositeMode.DestOut => CanvasCompositeOperation.DestinationOut,
        CompositeMode.SrcAtop => CanvasCompositeOperation.SourceAtop,
        CompositeMode.DestAtop => CanvasCompositeOperation.DestinationAtop,
        CompositeMode.Xor => CanvasCompositeOperation.Xor,
        CompositeMode.Plus => CanvasCompositeOperation.Lighter,
        CompositeMode.Screen => CanvasCompositeOperation.Screen,
        CompositeMode.Overlay => CanvasCompositeOperation.Overlay,
        CompositeMode.Darken => CanvasCompositeOperation.Darken,
        CompositeMode.Lighten => CanvasCompositeOperation.Lighten,
        CompositeMode.ColorDodge => CanvasCompositeOperation.ColorDodge,
        CompositeMode.ColorBurn => CanvasCompositeOperation.ColorBurn,
        CompositeMode.HardLight => CanvasCompositeOperation.HardLight,
        CompositeMode.SoftLight => CanvasCompositeOperation.SoftLight,
        CompositeMode.Difference => CanvasCompositeOperation.Difference,
        CompositeMode.Exclusion => CanvasCompositeOperation.Exclusion,
        CompositeMode.Multiply => CanvasCompositeOperation.Multiply,
        CompositeMode.Hue => CanvasCompositeOperation.Hue,
        CompositeMode.Saturation => CanvasCompositeOperation.Saturation,
        CompositeMode.Color => CanvasCompositeOperation.Color,
        CompositeMode.Luminosity => CanvasCompositeOperation.Luminosity,
        _ => CanvasCompositeOperation.SourceOver,
    };

    private sealed class Layer(Rectangle bounds, byte[] pixels) : CanvasLayer(bounds)
    {
        public override void Sample(int x, int y, out float r, out float g, out float b, out float a)
        {
            var offset = ((y * Area.Width) + x) * 4;
            a = pixels[offset + 3] / 255f;
            r = pixels[offset] / 255f * a;
            g = pixels[offset + 1] / 255f * a;
            b = pixels[offset + 2] / 255f * a;
        }
    }
}
