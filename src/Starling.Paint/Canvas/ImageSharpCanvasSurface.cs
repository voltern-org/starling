// SPDX-License-Identifier: Apache-2.0
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using Starling.Common.Canvas;
using Starling.Common.Image;

namespace Starling.Paint.Canvas;

/// <summary>
/// A canvas bitmap stored as straight-alpha RGBA bytes. Every drawing
/// operation rasterizes a coverage mask with ImageSharp.Drawing, fills it with
/// the paint, draws the shadow and then composites the result.
/// </summary>
internal sealed class ImageSharpCanvasSurface : ICanvasSurface
{
    private const double MaxShadowOffset = 3e7;

    private readonly ImageSharpCanvasRasterizer _rasterizer;
    private Queue<FillMask>? _masks;
    private int _maskBytes;
    private byte[] _pixels;
    private readonly bool _opaque;
    private ImageVersion _version = ImageVersion.Create();
    private DecodedImage? _snapshot;

    public ImageSharpCanvasSurface(ImageSharpCanvasRasterizer rasterizer, int width, int height, bool opaque)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _rasterizer = rasterizer;
        Width = width;
        Height = height;
        _pixels = new byte[checked(width * height * 4)];
        _opaque = opaque;
        if (opaque)
        {
            MakeOpaque(new Rectangle(0, 0, width, height));
        }
    }

    public int Width { get; }

    public int Height { get; }

    public int Version => unchecked((int)(_version.Revision - 1));

    private Rectangle Bounds => new(0, 0, Width, Height);

    public void Fill(CanvasPath path, CanvasFillRule rule, CanvasPaint paint, CanvasDrawState state)
    {
        if (CanvasGeometry.ToPath(path)?.AsClosedPath() is not { } shape)
        {
            DrawNothing(state);
            return;
        }

        var intersection = rule == CanvasFillRule.Evenodd ? IntersectionRule.EvenOdd : IntersectionRule.NonZero;
        Draw(shape.Bounds, area => FillCoverage(area, path, shape, intersection), CanvasSampler.Create(paint, state.Transform, state.ImageFilter), state);
    }

    private sealed record FillMask(CanvasPath Path, IntersectionRule Rule, CanvasCoverage Coverage, int Bytes);

    private CanvasCoverage FillCoverage(Rectangle area, CanvasPath path, IPath shape, IntersectionRule rule)
    {
        // Device paths already include the transform. A mask depends on geometry, not paint or clip.
        var budget = Math.Min(2L * _pixels.Length, 4 * 1024 * 1024);
        var pixels = (long)area.Width * area.Height;
        var bytes = pixels + path.Points.Count * sizeof(double) + path.Verbs.Count * sizeof(int);
        if (!OperatingSystem.IsBrowser() || bytes > budget || pixels < 4096)
        {
            return CanvasCoverage.Fill(area, shape, rule);
        }

        _masks ??= new();
        foreach (var mask in _masks)
        {
            if (mask.Coverage.Area == area && mask.Rule == rule && mask.Path.Verbs.SequenceEqual(path.Verbs)
                && mask.Path.Points.SequenceEqual(path.Points))
            {
                return mask.Coverage;
            }
        }

        var coverage = CanvasCoverage.Fill(area, shape, rule);
        while (_maskBytes + bytes > budget || _masks.Count >= 32)
        {
            _maskBytes -= _masks.Dequeue().Bytes;
        }

        _masks.Enqueue(new FillMask(path.Copy(), rule, coverage, (int)bytes));
        _maskBytes += (int)bytes;
        return coverage;
    }

    public void Stroke(CanvasPath path, CanvasStrokeStyle style, CanvasPaint paint, CanvasDrawState state)
    {
        if (CanvasGeometry.StrokeOutline(path, style, state.Transform) is not { } outline)
        {
            DrawNothing(state);
            return;
        }

        Draw(outline.Bounds, area => CanvasCoverage.Fill(area, outline, IntersectionRule.NonZero), CanvasSampler.Create(paint, state.Transform, state.ImageFilter), state);
    }

    public void FillText(CanvasTextRun run, CanvasPaint paint, CanvasDrawState state) =>
        DrawText(run, stroke: null, paint, state);

    public void StrokeText(CanvasTextRun run, CanvasStrokeStyle style, CanvasPaint paint, CanvasDrawState state) =>
        DrawText(run, style, paint, state);

    private void DrawText(CanvasTextRun run, CanvasStrokeStyle? stroke, CanvasPaint paint, CanvasDrawState state)
    {
        if (run.Text.Length == 0 || !state.Transform.IsInvertible)
        {
            DrawNothing(state);
            return;
        }

        var bounds = _rasterizer.TextDeviceBounds(run, stroke, state.Transform);
        Draw(bounds, area => _rasterizer.RasterizeText(area, run, stroke, state.Transform), CanvasSampler.Create(paint, state.Transform, state.ImageFilter), state);
    }

    public void DrawImage(DecodedImage image, CanvasRect source, CanvasRect destination, CanvasDrawState state)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (state.Transform.Invert() is not { } toUser)
        {
            DrawNothing(state);
            return;
        }

        var quad = new CanvasPath();
        quad.MoveTo(destination.X, destination.Y);
        quad.LineTo(destination.X + destination.Width, destination.Y);
        quad.LineTo(destination.X + destination.Width, destination.Y + destination.Height);
        quad.LineTo(destination.X, destination.Y + destination.Height);
        quad.Close();
        if (CanvasGeometry.ToPath(quad.Transformed(state.Transform)) is not { } shape)
        {
            DrawNothing(state);
            return;
        }

        var sx = source.Width / destination.Width;
        var sy = source.Height / destination.Height;
        var userToImage = new CanvasMatrix(sx, 0, 0, sy, source.X - destination.X * sx, source.Y - destination.Y * sy);
        var sampler = new CanvasSampler.ImageSampler(image.BorrowPixels(), userToImage.Multiply(toUser), source.X, source.Y, source.Width, source.Height,
            repeatX: false, repeatY: false, state.ImageFilter, transparentOutside: false);
        Draw(shape.Bounds, area => CanvasCoverage.Fill(area, shape, IntersectionRule.NonZero), sampler, state);
    }

    public void Clear(CanvasPath path, CanvasClip? clip)
    {
        if (CanvasGeometry.ToPath(path)?.AsClosedPath() is not { } shape)
        {
            return;
        }

        var area = CanvasCoverage.PixelArea(shape.Bounds, Bounds);
        if (area.IsEmpty)
        {
            return;
        }

        var coverage = CanvasCoverage.Fill(area, shape, IntersectionRule.NonZero);
        var clipCoverage = clip is null ? default : clip.Coverage.Span;
        BeginWrite();
        for (var y = area.Top; y < area.Bottom; y++)
        {
            for (var x = area.Left; x < area.Right; x++)
            {
                var keep = coverage.Alpha[(y - area.Y) * area.Width + (x - area.X)] / 255f;
                if (clip is not null)
                {
                    keep *= clipCoverage[y * Width + x] / 255f;
                }

                if (keep <= 0)
                {
                    continue;
                }

                var o = (y * Width + x) * 4;
                if (_opaque)
                {
                    var rest = 1 - keep;
                    _pixels[o] = (byte)MathF.Round(_pixels[o] * rest);
                    _pixels[o + 1] = (byte)MathF.Round(_pixels[o + 1] * rest);
                    _pixels[o + 2] = (byte)MathF.Round(_pixels[o + 2] * rest);
                    continue;
                }

                var alpha = (byte)MathF.Round(_pixels[o + 3] * (1 - keep));
                if (alpha == 0)
                {
                    _pixels[o] = _pixels[o + 1] = _pixels[o + 2] = 0;
                }

                _pixels[o + 3] = alpha;
            }
        }
    }

    public void ClearAll()
    {
        if (_snapshot is null)
        {
            Array.Clear(_pixels);
        }
        else
        {
            _pixels = new byte[_pixels.Length];
            _snapshot = null;
        }

        _version = _version.Next();
        if (_opaque)
        {
            MakeOpaque(Bounds);
        }
    }

    public CanvasClip IntersectClip(CanvasClip? current, CanvasPath path, CanvasFillRule rule)
    {
        var mask = new byte[Width * Height];
        if (CanvasGeometry.ToPath(path)?.AsClosedPath() is { } shape)
        {
            var area = CanvasCoverage.PixelArea(shape.Bounds, Bounds);
            if (!area.IsEmpty)
            {
                var coverage = CanvasCoverage.Fill(area, shape, rule == CanvasFillRule.Evenodd ? IntersectionRule.EvenOdd : IntersectionRule.NonZero);
                for (var y = 0; y < area.Height; y++)
                {
                    Array.Copy(coverage.Alpha, y * area.Width, mask, (area.Y + y) * Width + area.X, area.Width);
                }
            }
        }

        if (current is not null)
        {
            var previous = current.Coverage.Span;
            for (var i = 0; i < mask.Length; i++)
            {
                mask[i] = (byte)((mask[i] * previous[i] + 127) / 255);
            }
        }

        return new CanvasClip(Width, Height, mask);
    }

    public void ReadPixels(int x, int y, int width, int height, Span<byte> destination)
    {
        destination[..(width * height * 4)].Clear();
        var area = Rectangle.Intersect(new Rectangle(x, y, width, height), Bounds);
        for (var row = area.Top; row < area.Bottom; row++)
        {
            var target = ((row - y) * width + (area.Left - x)) * 4;
            _pixels.AsSpan((row * Width + area.Left) * 4, area.Width * 4).CopyTo(destination[target..]);
        }
    }

    public void WritePixels(int x, int y, int width, int height, ReadOnlySpan<byte> source, int sourceStride)
    {
        if (x < 0 || y < 0 || width < 0 || height < 0 || x + width > Width || y + height > Height)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "The rectangle must lie inside the bitmap.");
        }

        BeginWrite();
        for (var row = 0; row < height; row++)
        {
            source.Slice(row * sourceStride, width * 4).CopyTo(_pixels.AsSpan(((y + row) * Width + x) * 4));
        }

        if (_opaque)
        {
            MakeOpaque(new Rectangle(x, y, width, height));
        }
    }

    public DecodedImage Snapshot() => _snapshot ??= DecodedImage.FromSnapshot(Width, Height, _pixels, _version);

    private void BeginWrite()
    {
        // A snapshot can outlive this surface, including after an OffscreenCanvas transfer.
        if (_snapshot is not null)
        {
            _pixels = (byte[])_pixels.Clone();
            _snapshot = null;
        }

        _version = _version.Next();
    }

    // An operator that clears the destination where the source is transparent
    // still changes the bitmap when the shape covers nothing.
    private void DrawNothing(CanvasDrawState state)
    {
        if (CanvasCompositor.IsUnbounded(state.Composite))
        {
            Composite(CanvasLayer.Empty, state);
        }
    }

    private void Draw(RectangleF deviceBounds, Func<Rectangle, CanvasCoverage> rasterize, CanvasSampler? sampler, CanvasDrawState state)
    {
        using var image = sampler as CanvasSampler.ImageSampler;
        if (sampler is null || !(state.GlobalAlpha > 0))
        {
            DrawNothing(state);
            return;
        }

        var area = CanvasCoverage.PixelArea(deviceBounds, Bounds);
        CoverageLayer? layer = null;
        if (ActiveShadow(state.Shadow) is { } shadow)
        {
            // The shadow lands on the bitmap only from shape pixels within its
            // blur extent of the bitmap shifted back by the offset.
            // Geometry stays within ±1e7, so a larger offset moves the shadow
            // off the bitmap just the same.
            var dx = (int)Math.Round(Math.Clamp(shadow.OffsetX, -MaxShadowOffset, MaxShadowOffset));
            var dy = (int)Math.Round(Math.Clamp(shadow.OffsetY, -MaxShadowOffset, MaxShadowOffset));
            var sigma = shadow.Blur / 2;
            var extent = CanvasBlur.Extent(sigma);
            var reach = Rectangle.Inflate(Bounds, extent, extent);
            reach.Offset(-dx, -dy);
            var shadowArea = CanvasCoverage.PixelArea(deviceBounds, reach);
            if (!shadowArea.IsEmpty)
            {
                // One coverage serves the shadow and the shape when the two
                // areas overlap enough that their union costs no more than both.
                // Pixels of it outside the bitmap composite to nothing.
                var union = Rectangle.Union(area, shadowArea);
                var shared = !area.IsEmpty && (long)union.Width * union.Height <= (long)area.Width * area.Height + (long)shadowArea.Width * shadowArea.Height;
                var source = new CoverageLayer(rasterize(shared ? union : shadowArea), sampler);
                layer = shared ? source : null;
                Composite(ShadowLayer(source, shadowArea, shadow.Color, dx, dy, sigma, extent), state);
            }
        }

        Composite(layer ?? (area.IsEmpty ? CanvasLayer.Empty : new CoverageLayer(rasterize(area), sampler)), state);
    }

    private static CanvasShadow? ActiveShadow(CanvasShadow? shadow) =>
        shadow is { Color.Alpha: > 0 } && (shadow.Blur > 0 || shadow.OffsetX != 0 || shadow.OffsetY != 0) ? shadow : null;

    // HTML §4.12.5.1.19: the shadow is the source alpha, blurred, offset and
    // colored with the shadow color.
    private static MaskLayer ShadowLayer(CoverageLayer source, Rectangle sourceArea, CanvasColor color, int dx, int dy, double sigma, int extent)
    {
        var area = Rectangle.Inflate(sourceArea, extent, extent);
        var alpha = new byte[area.Width * area.Height];
        for (var y = 0; y < sourceArea.Height; y++)
        {
            for (var x = 0; x < sourceArea.Width; x++)
            {
                alpha[(y + extent) * area.Width + x + extent] = source.Alpha(sourceArea.X + x, sourceArea.Y + y);
            }
        }

        CanvasBlur.Blur(alpha, area.Width, area.Height, sigma);
        area.Offset(dx, dy);
        return new MaskLayer(area, alpha, color);
    }

    private void Composite(CanvasLayer layer, CanvasDrawState state)
    {
        BeginWrite();
        CanvasCompositor.Composite(_pixels, Width, Height, layer, state.Composite, state.GlobalAlpha, state.Clip);
        if (_opaque)
        {
            MakeOpaque(CanvasCompositor.IsUnbounded(state.Composite) ? Bounds : Rectangle.Intersect(layer.Area, Bounds));
        }
    }

    // An opaque bitmap shows every pixel over opaque black.
    private void MakeOpaque(Rectangle area)
    {
        for (var y = area.Top; y < area.Bottom; y++)
        {
            for (var x = area.Left; x < area.Right; x++)
            {
                var o = (y * Width + x) * 4;
                var alpha = _pixels[o + 3];
                if (alpha == 255)
                {
                    continue;
                }

                _pixels[o] = (byte)((_pixels[o] * alpha + 127) / 255);
                _pixels[o + 1] = (byte)((_pixels[o + 1] * alpha + 127) / 255);
                _pixels[o + 2] = (byte)((_pixels[o + 2] * alpha + 127) / 255);
                _pixels[o + 3] = 255;
            }
        }
    }
}
