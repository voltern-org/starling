// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.Fonts;
using SixLabors.Fonts.Rendering;
using Starling.Paint.Svg;
using GlyphPaint = SixLabors.Fonts.Rendering.Paint;

namespace Starling.Paint.Vello;

internal sealed partial class DrawingCanvas
{
    public void DrawText(TextOptions options, string text, Brush? brush, Pen? pen)
        => TextRenderer.RenderTo(new TextPathRenderer(this, default, brush, pen), text, options);

    public void DrawText(TextBlock block, PointF origin, float wrappingLength, Brush? brush, Pen? pen)
        => block.RenderTo(new TextPathRenderer(this, origin, brush, pen), wrappingLength);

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

    internal void FillTextPath(VectorPath path, Brush foreground, PointF origin, GlyphPaint? paint, FillRule fillRule)
    {
        var rule = fillRule == FillRule.EvenOdd ? IntersectionRule.EvenOdd : IntersectionRule.NonZero;
        var options = _state.Options;
        var brush = paint is null ? foreground : TextGradientBrush.Create(paint, origin, options.Transform);
        if (rule == options.IntersectionRule)
        {
            Fill(brush, path);
            return;
        }

        Save(options with { IntersectionRule = rule });
        Fill(brush, path);
        Restore();
    }

    internal void SaveGlyphClip(ClipBounds clip, PointF origin)
    {
        var bounds = clip.Bounds;
        var transform = clip.Transform * Matrix3x2.CreateTranslation(origin.X, origin.Y);
        Save(_state.Options);
        Clip(new RectanglePolygon(bounds.X, bounds.Y, bounds.Width, bounds.Height).Transform(new Matrix4x4(transform)));
    }

    internal TextGlyphGroup StartColorGlyph(RectangleF bounds)
    {
        var transform = _state.Options.Transform;
        var device = new RectanglePolygon(bounds).Transform(transform).Bounds;
        var area = Canvas.CanvasCoverage.PixelArea(device, _state.Clip?.Area ?? target.Bounds);
        return new TextGlyphGroup(area, transform * Matrix4x4.CreateTranslation(-area.X, -area.Y, 0));
    }
}

/// <summary>Collects all contours of a glyph or color layer before applying its fill rule.</summary>
internal sealed class TextPathRenderer(DrawingCanvas? canvas, PointF origin, Brush? brush, Pen? pen) : IGlyphRenderer
{
    private PathBuilder? _builder;
    private PointF _current;
    private GlyphPaint? _paint;
    private FillRule _fillRule = FillRule.NonZero;
    private bool _clipped;
    private RectangleF _bounds;
    private TextGlyphGroup? _group;

    public static VectorPath Outline(TextBlock block, PointF origin)
    {
        var renderer = new TextPathRenderer(null, origin, null, null);
        block.RenderTo(renderer, -1);
        return renderer._builder?.Build() ?? EmptyPath.ClosedPath;
    }

    public static VectorPath Outline(Font font, ushort glyphId)
    {
        var renderer = new TextPathRenderer(null, default, null, null);
        var options = new GlyphOptions { Font = font, TextBaseline = TextBaseline.Alphabetic };
        TextRenderer.RenderTo(renderer, [glyphId], [Vector2.Zero], options);
        return renderer._builder?.Build() ?? EmptyPath.ClosedPath;
    }

    public void BeginText(in FontRectangle bounds) { }

    public void EndText() { }

    public bool BeginGlyph(in FontRectangle bounds, in GlyphRendererParameters parameters)
    {
        _bounds = new RectangleF(bounds.X + origin.X, bounds.Y + origin.Y, bounds.Width, bounds.Height);
        if (canvas is not null && parameters.ClipBounds is { } clip)
        {
            canvas.SaveGlyphClip(clip, origin);
            _clipped = true;
        }

        return true;
    }

    public void EndGlyph()
    {
        Flush();
        if (_group is not null)
        {
            _group.DrawTo(canvas!);
            _group = null;
        }

        if (_clipped)
        {
            canvas!.Restore();
            _clipped = false;
        }
    }

    public void BeginLayer(GlyphPaint? paint, FillRule fillRule)
    {
        _paint = paint;
        _fillRule = fillRule;
        if (brush is not null)
        {
            _group ??= canvas!.StartColorGlyph(_bounds);
        }
    }

    public void EndLayer()
    {
        Flush();
        _paint = null;
        _fillRule = FillRule.NonZero;
    }

    public void BeginGroup(CompositeMode mode)
    {
        if (brush is not null)
        {
            _group ??= canvas!.StartColorGlyph(_bounds);
            _group.Push(mode);
        }
    }

    public void EndGroup() => _group?.Pop();

    public void BeginFigure() => (_builder ??= new PathBuilder()).StartFigure();

    public void MoveTo(Vector2 point)
    {
        _current = At(point);
        _builder!.MoveTo(_current);
    }

    public void LineTo(Vector2 point)
    {
        _current = At(point);
        _builder!.LineTo(_current);
    }

    public void QuadraticBezierTo(Vector2 secondControlPoint, Vector2 point)
    {
        var end = At(point);
        _builder!.AddQuadraticBezier(_current, At(secondControlPoint), end);
        _current = end;
    }

    public void CubicBezierTo(Vector2 secondControlPoint, Vector2 thirdControlPoint, Vector2 point)
    {
        var end = At(point);
        _builder!.AddCubicBezier(_current, At(secondControlPoint), At(thirdControlPoint), end);
        _current = end;
    }

    public void ArcTo(float radiusX, float radiusY, float rotation, bool largeArc, bool sweep, Vector2 point)
    {
        var end = At(point);
        SvgPathParser.AppendArc(_builder!, new Vector2(_current.X, _current.Y), new Vector2(end.X, end.Y),
            radiusX, radiusY, rotation, largeArc, sweep);
        _current = end;
    }

    public void EndFigure() => _builder!.CloseFigure();

    public TextDecorations EnabledDecorations() => TextDecorations.None;

    public void SetDecoration(TextDecorations textDecorations, Vector2 start, Vector2 end, float thickness,
        ReadOnlyMemory<float> intersections)
    { }

    private PointF At(Vector2 point) => new(point.X + origin.X, point.Y + origin.Y);

    private void Flush()
    {
        if (canvas is null || _builder is null)
        {
            return;
        }

        var path = _builder.Build();
        _builder = null;
        if (_group is not null)
        {
            _group.Fill(path, brush!, origin, _paint, _fillRule);
        }
        else if (brush is not null)
        {
            canvas.FillTextPath(path, brush, origin, _paint, _fillRule);
        }

        if (pen is not null)
        {
            canvas.Draw(pen, path);
        }
    }
}
