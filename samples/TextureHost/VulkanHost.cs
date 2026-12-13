// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Paint;
using static Starling.Rendering.Vello.GpuCommands;

namespace TextureHost;

internal sealed record Texture(VulkanHost Owner, nint Image);

internal sealed partial class VulkanHost : IRenderDevice<Texture>, IDisposable
{
    private readonly Lock _gate = new();
    private readonly ImageExtent _extent;
    private readonly Stack<nint> _free = new(2);
    private nint _host;
    private bool _disposed;
    private volatile bool _lost;
    private Drawable? _active;

    public bool IsLost => _lost;

    public void LoseNextSubmission()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            LoseNextSubmission(_host);
        }
    }

    public int Captures { get; private set; }
    public long PeakLayerBytes { get; private set; }

    public (ulong WaitNs, ulong Constants, ulong Samples, ulong ReadBytes, ulong SourceBytes) Counters()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_host == 0, this);
            ReadCounters(_host, out var wait, out var constants, out var samples, out var reads, out var uploads);
            return (wait, constants, samples, reads, uploads);
        }
    }

    public VulkanHost(ImageExtent extent)
    {
        _extent = extent;
        Check(Create(extent.Width, extent.Height, out _host, out var first, out var second));
        _free.Push(first);
        _free.Push(second);
    }

    public ValueTask<IFrameLease<Texture>> SubmitAsync(RenderPlan plan, IFrameLease<Texture>? previous, CancellationToken cancellationToken)
    {
        var batch = Prepare(plan, cancellationToken);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            CheckDevice();
            if (!_free.TryPop(out var image))
            {
                throw new InvalidOperationException("Both host textures still have readers.");
            }

            try
            {
                Replay(image, 0, batch);
                var descriptor = new ImageDescriptor(ImageVersion.Create(), _extent, plan.Scale);
                return ValueTask.FromResult<IFrameLease<Texture>>(FrameLease<Texture>.Create(
                    new Texture(this, image), descriptor, () => Release(image), token => ValueTask.FromResult(Capture(image, token))));
            }
            catch
            {
                _free.Push(image);
                throw;
            }
        }
    }

    private void Replay(nint image, nint source, Batch batch)
    {
        Check(Draw(_host, image, source, batch.Commands, batch.Commands.Length, batch.Data, batch.Data.Length, batch.Pixels, batch.Uploaded));
        PeakLayerBytes = Math.Max(PeakLayerBytes, (long)batch.Pixels * sizeof(uint));
    }

    private Batch Prepare(RenderPlan plan, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_extent != plan.Extent)
        {
            throw new NotSupportedException("Plan and host extents differ.");
        }

        return new Encoder(cancellationToken, new PlanBuffers()).Encode(plan, false);
    }

    public Drawable Acquire(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            CheckDevice();
            Check(AcquireImage(_host, out var image));
            return _active = new Drawable(this, image);
        }
    }

    public sealed class Drawable(VulkanHost owner, nint image) : IDisposable
    {
        private bool _written;

        public void Render(RenderPlan plan, CancellationToken cancellationToken)
        {
            Write(0, owner.Prepare(plan, cancellationToken), cancellationToken);
        }

        public void Sample(IFrameLease<Texture> frame, CancellationToken cancellationToken)
        {
            using var reader = frame.Retain();
            if (reader.View.Owner != owner || reader.Descriptor.Extent != owner._extent)
            {
                throw new NotSupportedException("Sampling requires the same Vulkan device, queue and extent.");
            }

            Write(reader.View.Image, new Batch(new PlanBuffers(), 0, 0), cancellationToken);
        }

        private void Write(nint source, Batch batch, CancellationToken cancellationToken)
        {
            lock (owner._gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireActive();
                if (_written)
                {
                    throw new InvalidOperationException("Drawable already written.");
                }

                owner.Replay(image, source, batch);
                _written = true;
            }
        }

        public RenderedBitmap Capture(CancellationToken cancellationToken)
        {
            lock (owner._gate)
            {
                RequireWritten();
                return owner.Capture(image, cancellationToken);
            }
        }

        public void Present()
        {
            lock (owner._gate)
            {
                RequireWritten();
                Finish(true);
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (owner._active == this)
                {
                    Finish(false);
                }
            }
        }

        private void RequireActive()
        {
            ObjectDisposedException.ThrowIf(owner._active != this, this);
            owner.CheckDevice();
        }

        private void RequireWritten()
        {
            RequireActive();
            if (!_written)
            {
                throw new InvalidOperationException("Drawable not written.");
            }
        }

        private void Finish(bool present)
        {
            owner._active = null;
            var error = FinishImage(owner._host, present ? 1 : 0);
            owner.DestroyIfIdle();
            owner.Check(error);
        }
    }

    private RenderedBitmap Capture(nint image, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckDevice();
            var pixels = new byte[_extent.RgbaLength];
            Check(ReadPixels(_host, image, pixels));
            Captures++;
            return new RenderedBitmap(_extent.Width, _extent.Height, pixels);
        }
    }

    private void Release(nint image)
    {
        lock (_gate)
        {
            _free.Push(image);
            DestroyIfIdle();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            DestroyIfIdle();
        }
    }

    private void DestroyIfIdle()
    {
        if (_disposed && _active is null && _free.Count == 2 && _host != 0)
        {
            Destroy(_host);
            _host = 0;
        }
    }

    private void CheckDevice()
    {
        if (_lost)
        {
            throw new RenderDeviceLostException();
        }
    }

    private void Check(nint error)
    {
        if (error != 0)
        {
            var message = Marshal.PtrToStringUTF8(error);
            if (message == "VK_ERROR_DEVICE_LOST")
            {
                _lost = true;
                throw new RenderDeviceLostException();
            }

            throw new InvalidOperationException(message);
        }
    }

    [LibraryImport("texturehost", EntryPoint = "loseNextSubmission")]
    private static partial void LoseNextSubmission(nint host);

    [LibraryImport("texturehost", EntryPoint = "create")]
    private static partial nint Create(int width, int height, out nint host, out nint first, out nint second);

    [LibraryImport("texturehost", EntryPoint = "destroy")]
    private static partial void Destroy(nint host);

    [LibraryImport("texturehost", EntryPoint = "counters")]
    private static partial void ReadCounters(nint host, out ulong waits, out ulong constants, out ulong samples, out ulong reads, out ulong uploads);

    [LibraryImport("texturehost", EntryPoint = "acquire")]
    private static partial nint AcquireImage(nint host, out nint image);

    [LibraryImport("texturehost", EntryPoint = "finish")]
    private static partial nint FinishImage(nint host, int present);

    [LibraryImport("texturehost", EntryPoint = "draw")]
    private static partial nint Draw(nint host, nint target, nint source, ReadOnlySpan<Dispatch> commands, int count,
        ReadOnlySpan<int> data, int words, int pixels, int uploaded);

    [LibraryImport("texturehost", EntryPoint = "capture")]
    private static partial nint ReadPixels(nint host, nint image, [Out] byte[] pixels);
}
