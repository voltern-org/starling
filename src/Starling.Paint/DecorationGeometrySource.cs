// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Css.Values;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

namespace Starling.Paint;

public readonly record struct DecorationFill(ClipShape Shape, CssColor Color);

public static class DecorationGeometrySource
{
    public static IReadOnlyList<DecorationFill> GetFills(DrawBorderSides border)
    {
        var fills = new List<DecorationFill>();
        ImageSharpBackend.DrawBorderSides(new PathTarget(fills), border);
        return fills;
    }

    public static IReadOnlyList<DecorationFill> GetFills(DrawTextDecoration decoration, FontFaceRegistry? webFonts)
    {
        var fills = new List<DecorationFill>();
        ImageSharpBackend.DrawTextDecoration(new PathTarget(fills), decoration, FontSelector.For(webFonts));
        return fills;
    }
}

// Preserve native pen rasterization for bitmap targets. Only outline strokes for geometry consumers.
internal readonly struct PathTarget
{
    private readonly DrawingCanvas? _canvas;
    private readonly List<DecorationFill>? _fills;

    public PathTarget(DrawingCanvas canvas) => _canvas = canvas;
    public PathTarget(List<DecorationFill> fills) => _fills = fills;

    public void Draw(Pen pen, IPath path)
    {
        if (_canvas is not null)
        {
            _canvas.Draw(pen, path);
            return;
        }

        Fill(pen.StrokeFill, pen.GeneratePath(path));
    }

    public void Fill(Brush brush, IPath path)
    {
        if (_canvas is not null)
        {
            _canvas.Fill(brush, path);
            return;
        }

        var shape = SvgRenderer.Region(path, false, Matrix3x2.Identity);
        if (shape is not ClipShape.Empty)
        {
            var color = ((SolidBrush)brush).Color.ToPixel<Rgba32>();
            _fills!.Add(new DecorationFill(shape, new CssColor(color.R, color.G, color.B, color.A)));
        }
    }
}
