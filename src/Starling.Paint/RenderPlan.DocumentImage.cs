// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Paint;

/// <summary>A nested viewport. Devices can consume its plan directly. Only bitmap consumers request a raster.</summary>
public sealed class DocumentImage(RenderPlan plan, IRenderDevice<BitmapView> bitmapDevice) : VectorImage(null), IDisposable
{
    private int _readers = 1;
    private int _disposed;

    public RenderPlan Plan { get; } = plan;
    public bool Transparent => bitmapDevice is BitmapRenderDevice { Transparent: true };
    public override NaturalSize Natural => NaturalSize.Partial(Plan.Viewport.Width, Plan.Viewport.Height, null);
    public override long ByteSize => 0;

    internal IDisposable Pin()
    {
        if (Interlocked.Increment(ref _readers) == 1)
        {
            Interlocked.Decrement(ref _readers);
            throw new ObjectDisposedException(nameof(DocumentImage));
        }

        return new Reader(this);
    }

    private sealed class Reader(DocumentImage image) : IDisposable
    {
        public void Dispose() => image.Release();
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _readers) == 0)
        {
            Plan.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Release();
        }
    }

    protected override void Render(Span<byte> rgba, int width, int height, float scale)
    {
        using var frame = bitmapDevice.SubmitAsync(Plan, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var source = frame.View;
        if (width == source.Width && height == source.Height)
        {
            source.Rgba.Span.CopyTo(rgba);
            return;
        }

        for (var y = 0; y < height; y++)
        {
            var row = (int)((long)y * source.Height / height) * source.Width;
            for (var x = 0; x < width; x++)
            {
                var column = (int)((long)x * source.Width / width);
                source.Rgba.Span.Slice((row + column) * 4, 4).CopyTo(rgba[((y * width + x) * 4)..]);
            }
        }
    }
}
