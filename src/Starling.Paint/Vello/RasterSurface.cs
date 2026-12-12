// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Starling.Paint.Vello;

internal sealed partial class RasterSurface : IDisposable
{
    internal const int MaxPooledBytes = 16 * 1024 * 1024;
    private byte[]? _rental;
    private Memory<byte> _pixels;

    public RasterSurface(int width, int height)
        : this(new byte[ByteCount(width, height)], width, height)
    {
    }

    public RasterSurface(int width, int height, Rgba32 color)
        : this(width, height)
    {
        MemoryMarshal.Cast<byte, Rgba32>(_pixels.Span).Fill(color);
    }

    public RasterSurface(Memory<byte> pixels, int width, int height)
    {
        _pixels = pixels[..ByteCount(width, height)];
        Width = width;
        Height = height;
    }

    internal static RasterSurface Rent(int width, int height)
    {
        var length = ByteCount(width, height);
        if (length > MaxPooledBytes)
        {
            return new RasterSurface(width, height);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(length);
        buffer.AsSpan(0, length).Clear();
        return new RasterSurface(buffer, width, height) { _rental = buffer };
    }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public Rectangle Bounds => new(0, 0, Width, Height);
    internal bool Overlaps(RasterSurface other) => _pixels.Span.Overlaps(other._pixels.Span);

    public Rgba32 this[int x, int y]
    {
        get => Row(y)[x];
        set => Row(y)[x] = value;
    }

    public Span<Rgba32> Row(int y)
    {
        ObjectDisposedException.ThrowIf(_pixels.IsEmpty, this);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Height);
        return MemoryMarshal.Cast<byte, Rgba32>(_pixels.Span.Slice(y * Width * 4, Width * 4));
    }

    public void CopyPixelDataTo(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_pixels.IsEmpty, this);
        _pixels.Span.CopyTo(destination);
    }

    internal Memory<byte> DetachPixels()
    {
        ObjectDisposedException.ThrowIf(_pixels.IsEmpty, this);
        // A cached raster must never refer to a returned rental.
        var pixels = _rental is null ? _pixels : _pixels.ToArray();
        Dispose();
        return pixels;
    }

    public void Paint(Action<DrawingCanvas> draw) => draw(new DrawingCanvas(this));

    public void DrawImage(RasterSurface source, Point location, float opacity)
    {
        if (location.X >= Width || location.Y >= Height || location.X <= -source.Width || location.Y <= -source.Height || opacity <= 0)
        {
            return;
        }

        if (Overlaps(source))
        {
            using var snapshot = source.Clone();
            DrawImage(snapshot, location, opacity);
            return;
        }

        var left = Math.Max(0, location.X);
        var top = Math.Max(0, location.Y);
        var sourceX = left - location.X;
        var sourceY = top - location.Y;
        var width = Math.Min(Width - left, source.Width - sourceX);
        var height = Math.Min(Height - top, source.Height - sourceY);
        for (var y = 0; y < height; y++)
        {
            var input = source.Row(sourceY + y).Slice(sourceX, width);
            var output = Row(top + y).Slice(left, width);
            for (var x = 0; x < width; x++)
            {
                PixelBlend.Over(ref output[x], input[x], opacity);
            }
        }
    }

    public RasterSurface Clone()
    {
        ObjectDisposedException.ThrowIf(_pixels.IsEmpty, this);
        return new RasterSurface(_pixels.ToArray(), Width, Height);
    }

    public RasterSurface Crop(Rectangle area)
    {
        if (area.X < 0 || area.Y < 0 || area.Width > Width - area.X || area.Height > Height - area.Y)
        {
            throw new ArgumentOutOfRangeException(nameof(area));
        }

        ObjectDisposedException.ThrowIf(_pixels.IsEmpty, this);
        var result = Rent(area.Width, area.Height);
        for (var y = 0; y < area.Height; y++)
        {
            Row(area.Y + y).Slice(area.X, area.Width).CopyTo(result.Row(y));
        }

        return result;
    }

    public void Resize(int width, int height)
    {
        if (width == Width && height == Height)
        {
            return;
        }

        var pixels = new byte[ByteCount(width, height)];
        var sampler = new ImageSampler(this, Bounds, new RectangleF(0, 0, width, height), Matrix4x4.Identity);
        var output = MemoryMarshal.Cast<byte, Rgba32>(pixels.AsSpan());
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                output[(y * width) + x] = sampler.Sample(x, y);
            }
        }

        ReturnRental();
        _pixels = pixels;
        Width = width;
        Height = height;
    }

    public void Dispose()
    {
        _pixels = default;
        ReturnRental();
    }

    private void ReturnRental()
    {
        if (Interlocked.Exchange(ref _rental, null) is { } buffer)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int ByteCount(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        return checked(width * height * 4);
    }
}
