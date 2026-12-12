// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.InteropServices;
using Starling.Codecs;

namespace Starling.Paint.Vello;

internal sealed partial class DrawingCanvas
{
    // Glyph masks already use device pixels. Their only remaining coverage factor is the clip.
    internal void DrawGlyphMask(Rectangle area, ReadOnlySpan<byte> coverage, Color color)
    {
        var clip = _state.Clip;
        var limit = clip?.Area ?? target.Bounds;
        var left = Math.Max(area.Left, limit.Left);
        var top = Math.Max(area.Top, limit.Top);
        var right = Math.Min(area.Right, limit.Right);
        var bottom = Math.Min(area.Bottom, limit.Bottom);
        if (left >= right || top >= bottom)
        {
            return;
        }

        var width = right - left;
        for (var y = top; y < bottom; y++)
        {
            var row = _state.Surface.Row(y).Slice(left, width);
            var source = coverage.Slice(((y - area.Top) * area.Width) + (left - area.Left), width);
            var clipRow = clip is null ? default : clip.Coverage.AsSpan(((y - limit.Top) * limit.Width) + (left - limit.Left), width);
            GlyphRunBrush.Apply(row, source, clipRow, color.Pixel);
        }
    }

    public void DrawText(VelloShapedRun run, PointF origin, Brush? brush, Pen? pen)
    {
        Save(_state.Options with { IntersectionRule = IntersectionRule.NonZero });
        try
        {
            foreach (var glyph in run.PaintGlyphs)
            {
                var point = new PointF(origin.X + glyph.X, origin.Y + glyph.Y);
                var path = TextPathRenderer.Render(run.Faces[glyph.Face], glyph.GlyphId, point, this, brush);
                if (pen is not null)
                {
                    Draw(pen, path);
                }
            }
        }
        finally
        {
            Restore();
        }
    }

    internal TextGlyphGroup StartColorGlyph(RectangleF bounds)
    {
        var transform = _state.Options.Transform;
        var device = new RectanglePolygon(bounds).Transform(transform).Bounds;
        var area = Canvas.CanvasCoverage.PixelArea(device, _state.Clip?.Area ?? target.Bounds);
        return new TextGlyphGroup(area, transform * Matrix4x4.CreateTranslation(-area.X, -area.Y, 0));
    }

    internal void DrawBitmapGlyph(Font font, Matrix3x2 transform, ReadOnlySpan<double> bitmap)
    {
        var png = font.Data.AsMemory((int)bitmap[0], (int)bitmap[1]);
        try
        {
            using var decoded = RasterImageDecoder.Decode(png);
            using var image = new RasterSurface(MemoryMarshal.AsMemory(decoded.Pixels), decoded.Width, decoded.Height);
            var scaleX = font.UnitsPerEm / (float)bitmap[6];
            var scaleY = font.UnitsPerEm / (float)bitmap[7];
            var left = (float)bitmap[2] + ((float)bitmap[4] * scaleX);
            var top = (float)bitmap[3] + ((float)bitmap[5] * scaleY);
            var placement = new Matrix3x2(scaleX, 0, 0, -scaleY, left, top) * transform;
            Save(_state.Options with { Transform = new Matrix4x4(placement) * _state.Options.Transform });
            try
            {
                DrawImage(image, image.Bounds, new RectangleF(0, 0, decoded.IntrinsicWidth, decoded.IntrinsicHeight));
            }
            finally
            {
                Restore();
            }
        }
        catch (ImageDecodeException)
        {
            // A corrupt embedded strike must not discard the rest of the run.
        }
    }
}

internal static class TextPathRenderer
{
    private static readonly StrokeOptions BoldStroke = new() { LineJoin = LineJoin.Round };

    public static VectorPath Outline(VelloShapedRun run, PointF origin)
    {
        var paths = new List<VectorPath>(run.PaintGlyphs.Length);
        foreach (var glyph in run.PaintGlyphs)
        {
            var point = new PointF(origin.X + glyph.X, origin.Y + glyph.Y);
            paths.Add(Render(run.Faces[glyph.Face], glyph.GlyphId, point, null, null));
        }

        return new ComplexPolygon(paths);
    }

    public static VectorPath Outline(Font font, ushort glyphId) => Render(font, glyphId, default, null, null);

    internal static VectorPath Render(Font font, ushort glyphId, PointF origin, DrawingCanvas? canvas, Brush? brush)
    {
        var commands = VelloNative.GlyphCommands(font, glyphId);
        if (commands.Length == 0)
        {
            return EmptyPath.ClosedPath;
        }

        // Skrifa emits design coordinates with positive y above the baseline.
        var scale = font.Size / font.UnitsPerEm;
        var shear = font.SyntheticOblique ? MathF.Tan(14 * MathF.PI / 180) : 0;
        var transform = new Matrix3x2(scale, 0, scale * shear, -scale, origin.X, origin.Y);
        if (commands[0] == 0)
        {
            var path = StyledPath(font, new VectorPath(commands), transform);
            if (brush is not null)
            {
                canvas!.Fill(brush, path);
            }

            return path;
        }

        if ((GlyphOp)commands[0] == GlyphOp.Png)
        {
            if (brush is not null)
            {
                canvas!.DrawBitmapGlyph(font, transform, commands.AsSpan(2));
            }

            return EmptyPath.ClosedPath;
        }

        return ColorGlyph(font, commands, transform, canvas, brush);
    }

    private static VectorPath StyledPath(Font font, VectorPath outline, Matrix3x2 transform)
    {
        var path = outline.Transform(new Matrix4x4(transform));
        if (!font.SyntheticBold || path.Commands.IsEmpty)
        {
            return path;
        }

        // Match the extra advance that shaping reserves for the stroke.
        var width = font.Size / 31;
        return path.Clip(BooleanOperation.Union, path.GenerateOutline(width, BoldStroke));
    }

    private abstract record PaintStep;
    private sealed record Push(CompositeMode Mode) : PaintStep;
    private sealed record Pop : PaintStep;
    private sealed record Fill(VectorPath Path, GlyphOp Op, ReadOnlyMemory<double> Paint, Matrix3x2 Transform) : PaintStep;

    private static ComplexPolygon ColorGlyph(Font font, ReadOnlyMemory<double> commands, Matrix3x2 transform,
        DrawingCanvas? canvas, Brush? brush)
    {
        var transforms = new Stack<Matrix3x2>();
        var clips = new Stack<VectorPath>();
        var paths = new List<VectorPath>();
        var steps = new List<PaintStep>();
        while (!commands.IsEmpty)
        {
            var op = (GlyphOp)commands.Span[0];
            var args = commands.Slice(2, (int)commands.Span[1]);
            var values = args.Span;
            commands = commands[(values.Length + 2)..];
            switch (op)
            {
                case GlyphOp.Transform:
                    transforms.Push(transform);
                    transform = new Matrix3x2((float)values[0], (float)values[1], (float)values[2],
                        (float)values[3], (float)values[4], (float)values[5]) * transform;
                    break;
                case GlyphOp.Restore:
                    transform = transforms.Pop();
                    break;
                case GlyphOp.ClipGlyph:
                case GlyphOp.ClipBox:
                    var path = op == GlyphOp.ClipGlyph
                        ? StyledPath(font, new VectorPath(values.ToArray()), transform)
                        : new RectanglePolygon(RectangleF.FromLTRB((float)values[0], (float)values[1],
                            (float)values[2], (float)values[3])).Transform(new Matrix4x4(transform));
                    clips.Push(clips.TryPeek(out var outer) ? outer.Clip(BooleanOperation.Intersection, path) : path);
                    break;
                case GlyphOp.PopClip:
                    clips.Pop();
                    break;
                case GlyphOp.PushLayer:
                    steps.Add(new Push((CompositeMode)values[0]));
                    break;
                case GlyphOp.PopLayer:
                    steps.Add(new Pop());
                    break;
                case GlyphOp.Solid or GlyphOp.Linear or GlyphOp.Radial or GlyphOp.Sweep:
                    if (clips.TryPeek(out var clip))
                    {
                        paths.Add(clip);
                        steps.Add(new Fill(clip, op, args, transform));
                    }

                    break;
            }
        }

        var outline = new ComplexPolygon(paths);
        if (brush is not null && !outline.Commands.IsEmpty)
        {
            var group = canvas!.StartColorGlyph(outline.Bounds);
            foreach (var step in steps)
            {
                switch (step)
                {
                    case Push push:
                        group.Push(push.Mode);
                        break;
                    case Pop:
                        group.Pop();
                        break;
                    case Fill fill:
                        group.Fill(fill.Path, brush, fill.Op, fill.Paint.Span, fill.Transform);
                        break;
                }
            }

            group.DrawTo(canvas);
        }

        return outline;
    }
}
