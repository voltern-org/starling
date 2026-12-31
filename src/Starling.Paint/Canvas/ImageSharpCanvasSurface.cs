// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Html.Canvas;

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
    private readonly RgbPixelFormat _format;
    private ImageVersion _version = ImageVersion.Create();
    private DecodedImage? _snapshot;

    public ImageSharpCanvasSurface(ImageSharpCanvasRasterizer rasterizer, int width, int height, bool opaque, RgbPixelFormat format = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _rasterizer = rasterizer;
        _format = format;
        Width = width;
        Height = height;
        _pixels = new byte[checked(width * height * format.BytesPerPixel)];
        _opaque = opaque;
        if (opaque)
        {
            FillOpaqueBlack();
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
        Draw(shape.Bounds, area => FillCoverage(area, path, shape, intersection), CanvasSampler.Create(paint, state.Transform, state.ImageFilter, _format), state);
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

        var coverage = CanvasCoverage.Fill(area, shape, rule, retain: true);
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

        Draw(outline.Bounds, area => CanvasCoverage.Fill(area, outline, IntersectionRule.NonZero), CanvasSampler.Create(paint, state.Transform, state.ImageFilter, _format), state);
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

        var layout = _rasterizer.LayoutText(run.Text, run.Font, run.Options);
        var bounds = ImageSharpCanvasRasterizer.TextDeviceBounds(run, layout, stroke, state.Transform);
        Draw(bounds, area => ImageSharpCanvasRasterizer.RasterizeText(area, run, layout, stroke, state.Transform),
            CanvasSampler.Create(paint, state.Transform, state.ImageFilter, _format), state);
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
            repeatX: false, repeatY: false, state.ImageFilter, transparentOutside: false, _format);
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

        using var coverage = CanvasCoverage.Fill(area, shape, IntersectionRule.NonZero);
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
                if (_format.Float16)
                {
                    var channels = MemoryMarshal.Cast<byte, Half>(_pixels.AsSpan());
                    if (_opaque)
                    {
                        channels[o] = (Half)((float)channels[o] * (1 - keep));
                        channels[o + 1] = (Half)((float)channels[o + 1] * (1 - keep));
                        channels[o + 2] = (Half)((float)channels[o + 2] * (1 - keep));
                    }
                    else
                    {
                        channels[o + 3] = (Half)((float)channels[o + 3] * (1 - keep));
                        if (channels[o + 3] == (Half)0)
                        {
                            channels.Slice(o, 3).Clear();
                        }
                    }

                    continue;
                }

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
        if (_snapshot is not null)
        {
            _pixels = new byte[_pixels.Length];
            _snapshot = null;
        }
        else if (!_opaque)
        {
            _pixels.AsSpan().Clear();
        }

        _version = _version.Next();
        if (_opaque)
        {
            FillOpaqueBlack();
        }
    }

    private void FillOpaqueBlack()
    {
        if (_format.Float16)
        {
            var pixels = MemoryMarshal.Cast<byte, Half>(_pixels.AsSpan());
            pixels.Clear();
            for (int i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = (Half)1;
            }
        }
        else
        {
            MemoryMarshal.Cast<byte, Rgba32>(_pixels.AsSpan()).Fill(new Rgba32(0, 0, 0, 255));
        }
    }

    public CanvasClip IntersectClip(CanvasClip? current, CanvasPath path, CanvasFillRule rule)
    {
        byte[]? mask = null;
        if (CanvasGeometry.ToPath(path)?.AsClosedPath() is { } shape)
        {
            var area = CanvasCoverage.PixelArea(shape.Bounds, Bounds);
            if (!area.IsEmpty)
            {
                using var coverage = CanvasCoverage.Fill(area, shape, rule == CanvasFillRule.Evenodd ? IntersectionRule.EvenOdd : IntersectionRule.NonZero, retain: area == Bounds);
                if (area == Bounds)
                {
                    mask = coverage.Alpha;
                }
                else
                {
                    mask = new byte[Width * Height];
                    for (var y = 0; y < area.Height; y++)
                    {
                        coverage.Alpha.AsSpan(y * area.Width, area.Width).CopyTo(mask.AsSpan((area.Y + y) * Width + area.X));
                    }
                }
            }
        }

        if (mask is null)
        {
            return new CanvasClip(Width, Height, new byte[Width * Height]);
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
        int size = _format.BytesPerPixel;
        var output = destination[..(width * height * size)];
        var area = Rectangle.Intersect(new Rectangle(x, y, width, height), Bounds);
        if (area.Width != width || area.Height != height)
        {
            output.Clear();
        }
        else if (area.Width == Width)
        {
            _pixels.AsSpan(area.Top * Width * size, output.Length).CopyTo(output);
            return;
        }
        for (var row = area.Top; row < area.Bottom; row++)
        {
            var target = ((row - y) * width + (area.Left - x)) * size;
            _pixels.AsSpan((row * Width + area.Left) * size, area.Width * size).CopyTo(output[target..]);
        }
    }

    public void WritePixels(int x, int y, int width, int height, ReadOnlySpan<byte> source, int sourceStride)
    {
        if (x < 0 || y < 0 || width < 0 || height < 0 || x + width > Width || y + height > Height)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "The rectangle must lie inside the bitmap.");
        }

        int size = _format.BytesPerPixel;
        if (width == Width && sourceStride == width * size)
        {
            var rows = source[..(sourceStride * height)];
            if (_snapshot is not null && height == Height)
            {
                // A complete replacement leaves the previous snapshot intact.
                _pixels = rows.ToArray();
                _snapshot = null;
                _version = _version.Next();
            }
            else
            {
                BeginWrite();
                rows.CopyTo(_pixels.AsSpan(y * sourceStride));
            }
        }
        else
        {
            BeginWrite();
            for (var row = 0; row < height; row++)
            {
                source.Slice(row * sourceStride, width * size).CopyTo(_pixels.AsSpan(((y + row) * Width + x) * size));
            }
        }

        if (_opaque)
        {
            MakeOpaque(new Rectangle(x, y, width, height));
        }
    }

    public DecodedImage Snapshot() => _snapshot ??= CanvasColors.Snapshot(Width, Height, _pixels, _version, _format);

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
        var filter = state.Filter as CanvasFilterChain;
        if (sampler is null || (filter is null && !(state.GlobalAlpha > 0) && state.Composite != CanvasCompositeOperation.Clear))
        {
            DrawNothing(state);
            return;
        }

        var sourceBounds = deviceBounds;
        var padding = 0;
        var globalAlpha = state.GlobalAlpha;
        if (filter is not null)
        {
            // HTML drawing model: global alpha applies to the filter input, not its output.
            state = state with { GlobalAlpha = 1 };
            // A large offset can cross the bitmap but must not allocate a layer as large as the offset.
            var spread = (float)Math.Min(MaxShadowOffset, filter.Reach);
            deviceBounds.Inflate(spread, spread);
            padding = (int)Math.Min(CanvasBlur.Extent(CanvasBlur.MaxSigma), filter.Reach);
        }

        // Intersect the filter's output extent with the input that can reach the bitmap.
        var area = CanvasCoverage.PixelArea(deviceBounds, Rectangle.Inflate(Bounds, padding, padding));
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
            var reach = Rectangle.Inflate(Bounds, extent + padding, extent + padding);
            reach.Offset(-dx, -dy);
            var shadowArea = CanvasCoverage.PixelArea(deviceBounds, reach);
            if (!shadowArea.IsEmpty)
            {
                // One coverage serves the shadow and the shape when the two
                // areas overlap enough that their union costs no more than both.
                // Pixels of it outside the bitmap composite to nothing.
                var union = Rectangle.Union(area, shadowArea);
                var shared = !area.IsEmpty && (long)union.Width * union.Height <= (long)area.Width * area.Height + (long)shadowArea.Width * shadowArea.Height;
                using var coverage = rasterize(shared ? union : shadowArea);
                var layer = new CoverageLayer(coverage, sampler);
                using var filtered = filter is null ? null : FilteredLayer.Create(layer, filter, globalAlpha, sourceBounds);
                CanvasLayer source = filtered is null ? layer : filtered;
                CompositeShadow(source, shadowArea, shadow.Color, dx, dy, sigma, extent, state);
                if (shared)
                {
                    Composite(source, state);
                    return;
                }
            }
        }

        if (area.IsEmpty)
        {
            Composite(CanvasLayer.Empty, state);
            return;
        }

        using var shape = rasterize(area);
        var paint = new CoverageLayer(shape, sampler);
        using var result = filter is null ? null : FilteredLayer.Create(paint, filter, globalAlpha, sourceBounds);
        Composite(result is null ? paint : result, state);
    }

    private static CanvasShadow? ActiveShadow(CanvasShadow? shadow) =>
        shadow is { Color.Alpha: > 0 } && (shadow.Blur > 0 || shadow.OffsetX != 0 || shadow.OffsetY != 0) ? shadow : null;

    // HTML §4.12.5.1.19: the shadow is the source alpha, blurred, offset and
    // colored with the shadow color.
    private void CompositeShadow(CanvasLayer source, Rectangle sourceArea, CanvasColor color, int dx, int dy, double sigma, int extent, CanvasDrawState state)
    {
        var area = Rectangle.Inflate(sourceArea, extent, extent);
        var length = checked(area.Width * area.Height);
        // The padded shadow and the coverage mask are live together.
        // Rent the exact shadow size to avoid two rounded-up frame buffers.
        using var alpha = Configuration.Default.MemoryAllocator.Allocate<byte>(length);
        var channel = alpha.Memory.Span;
        if (extent != 0)
        {
            channel.Clear();
        }

        for (var y = 0; y < sourceArea.Height; y++)
        {
            var row = channel.Slice((y + extent) * area.Width + extent, sourceArea.Width);
            source.CopyAlpha(sourceArea.X, sourceArea.Y + y, row);
        }

        CanvasBlur.Blur(channel, area.Width, area.Height, sigma);
        area.Offset(dx, dy);
        Composite(new MaskLayer(area, alpha.Memory, color), state);
    }

    private void Composite(CanvasLayer layer, CanvasDrawState state)
    {
        BeginWrite();
        if (_format.Float16)
        {
            CanvasCompositor.CompositeHalf(MemoryMarshal.Cast<byte, Half>(_pixels.AsSpan()), Width, Height,
                layer, state.Composite, state.GlobalAlpha, state.Clip);
        }
        else
        {
            CanvasCompositor.Composite(_pixels, Width, Height, layer, state.Composite, state.GlobalAlpha, state.Clip);
        }

        if (_opaque)
        {
            MakeOpaque(CanvasCompositor.IsUnbounded(state.Composite) ? Bounds : Rectangle.Intersect(layer.Area, Bounds));
        }
    }

    // An opaque bitmap shows every pixel over opaque black.
    private void MakeOpaque(Rectangle area)
    {
        if (_format.Float16)
        {
            var pixels = MemoryMarshal.Cast<byte, Half>(_pixels.AsSpan());
            for (int y = area.Top; y < area.Bottom; y++)
            {
                for (int x = area.Left; x < area.Right; x++)
                {
                    int i = (y * Width + x) * 4;
                    float alpha = Math.Clamp((float)pixels[i + 3], 0, 1);
                    pixels[i] = (Half)((float)pixels[i] * alpha);
                    pixels[i + 1] = (Half)((float)pixels[i + 1] * alpha);
                    pixels[i + 2] = (Half)((float)pixels[i + 2] * alpha);
                    pixels[i + 3] = (Half)1;
                }
            }

            return;
        }

        if (area.Width == Width)
        {
            MakeOpaque(_pixels.AsSpan(area.Top * Width * 4, area.Height * Width * 4));
            return;
        }

        for (var y = area.Top; y < area.Bottom; y++)
        {
            MakeOpaque(_pixels.AsSpan((y * Width + area.Left) * 4, area.Width * 4));
        }
    }

    private static void MakeOpaque(Span<byte> pixels)
    {
        if (Vector128.IsHardwareAccelerated)
        {
            if (pixels.Length >= Vector128<byte>.Count)
            {
                // Keep the original final pixels before overlapping stores.
                var tail = pixels[^Vector128<byte>.Count..];
                var last = Vector128.Create<byte>(tail);
                while (pixels.Length >= Vector128<byte>.Count)
                {
                    OverBlack(Vector128.Create<byte>(pixels)).CopyTo(pixels);
                    pixels = pixels[Vector128<byte>.Count..];
                }
                if (!pixels.IsEmpty)
                {
                    OverBlack(last).CopyTo(tail);
                }
            }
            else
            {
                OverBlackScalar(pixels);
            }
            return;
        }

        OverBlackScalar(pixels);
    }

    private static Vector128<byte> OverBlack(Vector128<byte> pixels)
    {
        var opaque = Vector128.Create((byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
        if ((pixels & opaque) == opaque)
        {
            return pixels;
        }

        var alpha = Vector128.Shuffle(pixels, Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15));
        var lower = Scale(Vector128.WidenLower(pixels), Vector128.WidenLower(alpha));
        var upper = Scale(Vector128.WidenUpper(pixels), Vector128.WidenUpper(alpha));
        return Vector128.Narrow(lower, upper) | opaque;

        // Exact rounded division by 255 for products in [0, 255 * 255].
        static Vector128<ushort> Scale(Vector128<ushort> color, Vector128<ushort> alpha)
        {
            var biased = color * alpha + Vector128.Create((ushort)128);
            return (biased + (biased >> 8)) >> 8;
        }
    }

    private static void OverBlackScalar(Span<byte> pixels)
    {
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var alpha = pixels[i + 3];
            if (alpha == 255)
            {
                continue;
            }
            pixels[i] = (byte)((pixels[i] * alpha + 127) / 255);
            pixels[i + 1] = (byte)((pixels[i + 1] * alpha + 127) / 255);
            pixels[i + 2] = (byte)((pixels[i + 2] * alpha + 127) / 255);
            pixels[i + 3] = 255;
        }
    }
}
