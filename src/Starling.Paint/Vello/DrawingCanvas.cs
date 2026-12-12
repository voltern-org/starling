// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Paint.Vello;

internal sealed record DrawingOptions
{
    public Matrix4x4 Transform { get; init; } = Matrix4x4.Identity;
    public IntersectionRule IntersectionRule { get; init; }
}

internal sealed partial class DrawingCanvas(RasterSurface target)
{
    private sealed record Mask(Rectangle Area, byte[] Coverage);
    private readonly record struct State(DrawingOptions Options, Mask? Clip, RasterSurface Surface, float Opacity);

    private readonly Stack<State> _stack = new();
    private State _state = new(new DrawingOptions(), null, target, 1);

    public void Save(DrawingOptions options)
    {
        _stack.Push(_state);
        _state = _state with { Options = options };
    }

    public void SaveLayer(float opacity)
    {
        _stack.Push(_state);
        _state = _state with { Surface = new RasterSurface(target.Width, target.Height), Opacity = opacity };
    }

    public void Restore()
    {
        var child = _state;
        _state = _stack.Pop();
        if (child.Surface != _state.Surface)
        {
            _state.Surface.DrawImage(child.Surface, Point.Empty, child.Opacity);
            child.Surface.Dispose();
        }
    }

    public void Clip(VectorPath path) => _state = _state with { Clip = Rasterize(path) };

    public void Draw(Pen pen, VectorPath path) => Fill(pen.Brush, pen.GeneratePath(path));

    public void DrawImage(RasterSurface image, Rectangle source, RectangleF destination)
    {
        if (destination.Width > 0 && destination.Height > 0 && source.Width > 0 && source.Height > 0)
        {
            Fill(new ImageSampler(image, source, destination, _state.Options.Transform), new RectanglePolygon(destination));
        }
    }

    public void Fill(Brush brush, VectorPath path)
    {
        var transform = _state.Options.Transform;
        if (path is RectanglePolygon rect && rect.TryGetPixelBounds(transform, _state.Clip?.Area ?? target.Bounds, out var pixels))
        {
            FillPixels(brush.Transform(transform), pixels);
            return;
        }

        var (area, coverage) = Rasterize(path);
        if (coverage.Length == 0)
        {
            return;
        }

        var paint = brush.Transform(_state.Options.Transform);
        for (var y = 0; y < area.Height; y++)
        {
            var row = _state.Surface.Row(area.Y + y).Slice(area.X, area.Width);
            paint.Apply(row, coverage.AsSpan(y * area.Width, area.Width), area.X, area.Y + y, 1);
        }
    }

    // Every pixel in an aligned rectangle has full coverage. Only the clip can vary by row.
    private void FillPixels(Brush paint, Rectangle area)
    {
        if (area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        var clip = _state.Clip;
        Span<byte> full = clip is not null ? [] : area.Width <= 512 ? stackalloc byte[area.Width] : new byte[area.Width];
        full.Fill(255);
        for (var y = area.Top; y < area.Bottom; y++)
        {
            var row = _state.Surface.Row(y).Slice(area.X, area.Width);
            var coverage = clip is null ? full : clip.Coverage.AsSpan((y - clip.Area.Y) * clip.Area.Width + area.X - clip.Area.X, area.Width);
            paint.Apply(row, coverage, area.X, y, 1);
        }
    }

    public void Apply(VectorPath path, Action<RasterSurface> mutate)
    {
        if (_state.Clip is null && path is RectanglePolygon rect && rect.TryGetPixelBounds(_state.Options.Transform, target.Bounds, out var pixels))
        {
            if (pixels.Width > 0 && pixels.Height > 0)
            {
                using var input = _state.Surface.Crop(pixels);
                mutate(input);
                for (var y = 0; y < pixels.Height; y++)
                {
                    input.Row(y).CopyTo(_state.Surface.Row(pixels.Y + y)[pixels.X..]);
                }
            }

            return;
        }

        // Filters need the entire patch as input, even where the clip suppresses output.
        var (area, coverage) = Rasterize(path, cropToClip: false);
        if (coverage.Length == 0)
        {
            return;
        }

        using var patch = _state.Surface.Crop(area);
        mutate(patch);
        for (var y = 0; y < area.Height; y++)
        {
            var row = _state.Surface.Row(area.Y + y).Slice(area.X, area.Width);
            var result = patch.Row(y);
            for (var x = 0; x < area.Width; x++)
            {
                var amount = coverage[(y * area.Width) + x];
                if (amount == 255)
                {
                    row[x] = result[x];
                }
                else if (amount != 0)
                {
                    var before = row[x].ToScaledVector4();
                    var after = result[x].ToScaledVector4();
                    var weight = amount / 255f;
                    var alpha = float.Lerp(before.W, after.W, weight);
                    row[x] = alpha == 0 ? default : Rgba32.FromScaledVector4(
                        (Vector4.Lerp(before * before.W, after * after.W, weight) / alpha) with { W = alpha });
                }
            }
        }
    }

    private Mask Rasterize(VectorPath path, bool cropToClip = true)
    {
        var options = _state.Options;
        var bounds = path.Transform(options.Transform).Bounds;
        var limit = cropToClip && _state.Clip is { } mask ? mask.Area : target.Bounds;
        var left = Math.Clamp(Math.Floor(bounds.Left), limit.Left, limit.Right);
        var top = Math.Clamp(Math.Floor(bounds.Top), limit.Top, limit.Bottom);
        var right = Math.Clamp(Math.Ceiling(bounds.Right), limit.Left, limit.Right);
        var bottom = Math.Clamp(Math.Ceiling(bounds.Bottom), limit.Top, limit.Bottom);
        if (!(right > left && bottom > top))
        {
            return new Mask(Rectangle.Empty, []);
        }

        var area = Rectangle.FromLTRB((int)left, (int)top, (int)right, (int)bottom);
        var pixels = VelloRaster.Fill(path, options.Transform, options.IntersectionRule, area);
        if (_state.Clip is { } clip)
        {
            for (var y = 0; y < area.Height; y++)
            {
                for (var x = 0; x < area.Width; x++)
                {
                    var index = (y * area.Width) + x;
                    var cx = area.X + x - clip.Area.X;
                    var cy = area.Y + y - clip.Area.Y;
                    pixels[index] = (uint)cx < (uint)clip.Area.Width && (uint)cy < (uint)clip.Area.Height
                        ? (byte)(((pixels[index] * clip.Coverage[(cy * clip.Area.Width) + cx]) + 127) / 255)
                        : (byte)0;
                }
            }
        }

        return new Mask(area, pixels);
    }
}
