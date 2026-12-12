// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;

namespace Starling.Paint.Vello;

internal sealed record DrawingOptions
{
    public Matrix4x4 Transform { get; init; } = Matrix4x4.Identity;
    public IntersectionRule IntersectionRule { get; init; }
}

internal sealed partial class DrawingCanvas(RasterSurface target)
{
    private enum MaskUse
    {
        Unknown = 0,
        Clip,
        Fill,
        Filter,
    }

    private sealed record Mask(Rectangle Area, byte[] Coverage) : IDisposable
    {
        public bool Rented { get; init; }

        public void Dispose()
        {
            if (Rented)
            {
                ArrayPool<byte>.Shared.Return(Coverage);
            }
        }
    }

    private readonly record struct State(DrawingOptions Options, Mask? Clip, RasterSurface Surface, float Opacity);

    private readonly Stack<State> _stack = new();
    private Dictionary<RectanglePolygon.MaskKey, byte[]>? _rectangleMasks;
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

    public void Clip(VectorPath path) => _state = _state with { Clip = Rasterize(path, MaskUse.Clip) };

    // Apply coverage directly to alpha, without expanding it to an RGBA surface.
    internal static void MaskAlpha(RasterSurface layer, VectorPath path, bool invert)
    {
        using var mask = path is RectanglePolygon rect && rect.TryGetPixelBounds(Matrix4x4.Identity, layer.Bounds, out var bounds)
            ? new Mask(bounds, [])
            : new DrawingCanvas(layer).Rasterize(path, MaskUse.Fill);
        var (area, coverage) = mask;
        for (var y = 0; y < layer.Height; y++)
        {
            var row = layer.Row(y);
            if (y < area.Top || y >= area.Bottom)
            {
                if (!invert)
                {
                    ClearAlpha(row);
                }

                continue;
            }

            if (!invert)
            {
                ClearAlpha(row[..area.Left]);
                ClearAlpha(row[area.Right..]);
            }

            var inside = row.Slice(area.Left, area.Width);
            if (coverage.Length == 0)
            {
                if (invert)
                {
                    ClearAlpha(inside);
                }

                continue;
            }

            var values = coverage.AsSpan((y - area.Top) * area.Width, area.Width);
            for (var x = 0; x < inside.Length; x++)
            {
                var alpha = invert ? 255 - values[x] : values[x];
                inside[x].A = (byte)((inside[x].A * alpha + 127) / 255);
            }
        }

        static void ClearAlpha(Span<Rgba32> row)
        {
            foreach (ref var pixel in row)
            {
                pixel.A = 0;
            }
        }
    }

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

        using var mask = Rasterize(path, MaskUse.Fill);
        var (area, coverage) = mask;
        if (coverage.Length == 0)
        {
            return;
        }

        var paint = brush.Transform(_state.Options.Transform);
        if (TrySampleRows(paint, area, coverage))
        {
            return;
        }

        for (var y = 0; y < area.Height; y++)
        {
            var row = _state.Surface.Row(area.Y + y).Slice(area.X, area.Width);
            paint.Apply(row, coverage.AsSpan(y * area.Width, area.Width), area.X, area.Y + y, 1);
        }
    }

    private bool TrySampleRows(Brush paint, Rectangle area, byte[]? coverage)
    {
        if (area.Width * area.Height < 262144 || paint is not ImageSampler sampler || Environment.ProcessorCount == 1
            || !sampler.CanSampleIndependently(_state.Surface))
        {
            return false;
        }

        SampleRows(sampler, area, coverage);
        return true;
    }

    private void SampleRows(ImageSampler sampler, Rectangle area, byte[]? coverage)
    {
        var stride = coverage is null ? 0 : area.Width;
        if (coverage is null)
        {
            coverage = new byte[area.Width];
            coverage.AsSpan().Fill(255);
        }

        Parallel.For(0, area.Height, y =>
        {
            var row = _state.Surface.Row(area.Y + y).Slice(area.X, area.Width);
            sampler.Apply(row, coverage.AsSpan(y * stride, area.Width), area.X, area.Y + y, 1);
        });
    }

    // Every pixel in an aligned rectangle has full coverage. Only the clip can vary by row.
    private void FillPixels(Brush paint, Rectangle area)
    {
        if (area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        var clip = _state.Clip;
        if (clip is null && paint is Brushes.SolidBrush { Color.A: 255 } solid)
        {
            for (var y = area.Top; y < area.Bottom; y++)
            {
                _state.Surface.Row(y).Slice(area.X, area.Width).Fill(solid.Color);
            }

            return;
        }

        if (clip is null && TrySampleRows(paint, area, null))
        {
            return;
        }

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
        using var mask = Rasterize(path, MaskUse.Filter);
        var (area, coverage) = mask;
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

    private Mask Rasterize(VectorPath path, MaskUse use)
    {
        var options = _state.Options;
        var bounds = path is RectanglePolygon rectangle
            ? rectangle.TransformedBounds(options.Transform)
            : path.Transform(options.Transform).Bounds;
        var limit = use != MaskUse.Filter && _state.Clip is { } mask ? mask.Area : target.Bounds;
        var left = Math.Clamp(Math.Floor(bounds.Left), limit.Left, limit.Right);
        var top = Math.Clamp(Math.Floor(bounds.Top), limit.Top, limit.Bottom);
        var right = Math.Clamp(Math.Ceiling(bounds.Right), limit.Left, limit.Right);
        var bottom = Math.Clamp(Math.Ceiling(bounds.Bottom), limit.Top, limit.Bottom);
        if (!(right > left && bottom > top))
        {
            return new Mask(Rectangle.Empty, []);
        }

        var area = Rectangle.FromLTRB((int)left, (int)top, (int)right, (int)bottom);
        // With identity transform Vello sees only the rectangle relative to the mask origin.
        // Keep at most 128 KiB of coverage per canvas. Clipping mutates the mask below.
        if (path is RectanglePolygon rect && _state.Clip is null && options.Transform.IsIdentity
            && (long)area.Width * area.Height <= 4096)
        {
            var masks = _rectangleMasks ??= [];
            var key = rect.GetMaskKey(area);
            if (!masks.TryGetValue(key, out var coverage))
            {
                if (masks.Count == 32)
                {
                    masks.Clear();
                }

                coverage = VelloRaster.Fill(path, options.Transform, options.IntersectionRule, area);
                masks.Add(key, coverage);
            }

            return new Mask(area, coverage);
        }

        // Clips survive the draw in saved canvas states. Only temporary masks can be rented.
        var length = checked(area.Width * area.Height);
        var rent = use != MaskUse.Clip && length is >= 64 * 1024 and <= RasterSurface.MaxPooledBytes;
        var pixels = rent ? ArrayPool<byte>.Shared.Rent(length) : new byte[length];
        var result = new Mask(area, pixels) { Rented = rent };
        try
        {
            VelloRaster.Fill(path, options.Transform, options.IntersectionRule, area, pixels.AsSpan(0, length));
        }
        catch
        {
            result.Dispose();
            throw;
        }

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

        return result;
    }
}
