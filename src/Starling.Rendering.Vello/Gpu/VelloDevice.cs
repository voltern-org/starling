// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Engine;
using Starling.Paint;
using static Starling.Rendering.Vello.GpuCommands;

namespace Starling.Rendering.Vello;

public sealed class VelloTexture
{
    internal VelloTexture(int slot, ulong image)
    {
        Slot = slot;
        _image = image;
    }

    private readonly ulong _image;
    internal int Slot { get; }

    /// <summary>Borrowed VkImage in GENERAL layout. Keep the lease through the host fence.</summary>
    public ulong VulkanImage => _image != 0 ? _image : throw new NotSupportedException("Supply the host Vulkan device to sample a frame.");
}

public sealed partial class VelloDevice : ITextureRenderer<VelloTexture>, IDisposable
{
    private const string Library = "starling_vello";
    private readonly Lock _gate = new();
    private readonly ImageExtent _extent;
    private readonly VelloTexture?[] _readers = new VelloTexture?[2];
    private PlanBuffers? _buffers;
    private nint _host;
    private volatile bool _disposed;
    private volatile bool _lost;

    public RenderServices Services { get; } = VelloCpu.CreateServices();

    /// <summary>Clear uncovered root pixels to transparent black instead of white.</summary>
    public bool Transparent { get; init; }

    public VelloDevice(ImageExtent extent)
    {
        _extent = extent;
        Check(Create(extent.Width, extent.Height, out _host));
    }

    public bool IsLost
    {
        get
        {
            if (!_disposed && !_lost && _gate.TryEnter())
            {
                try
                {
                    _lost = _host != 0 && Lost(_host) != 0;
                }
                finally
                {
                    _gate.Exit();
                }
            }

            return _disposed || _lost;
        }
    }

    private Batch Prepare(RenderPlan plan, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.Extent != _extent)
        {
            throw new NotSupportedException("Plan and device extents differ.");
        }

        // Encoding can overlap another output's submission on the shared queue.
        var buffers = Interlocked.Exchange(ref _buffers, null) ?? new PlanBuffers();
        return new Encoder(cancellationToken, buffers).Encode(plan, Transparent);
    }

    private void Replay(int slot, Batch batch)
    {
        Check(Draw(_host, slot, batch.Commands, batch.Commands.Length, batch.Data, batch.Data.Length, batch.Pixels));
        Interlocked.Exchange(ref _buffers, batch.Buffers);
    }

    public ValueTask<IFrameLease<VelloTexture>> SubmitAsync(RenderPlan plan, IFrameLease<VelloTexture>? previous, CancellationToken cancellationToken)
    {
        var batch = Prepare(plan, cancellationToken);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            Check(0);
            var slot = Array.IndexOf(_readers, null);
            if (slot < 0)
            {
                throw new InvalidOperationException("Both textures still have readers.");
            }

            Replay(slot, batch);
            var descriptor = new ImageDescriptor(ImageVersion.Create(), _extent, plan.Scale);
            ulong image = 0;
            if (_context is not null)
            {
                Check(GetImage(_host, slot, out image));
            }

            var view = new VelloTexture(slot, image);
            var lease = FrameLease<VelloTexture>.Create(view, descriptor, () => Release(slot), token => Export(slot, token));
            _readers[slot] = view;
            return ValueTask.FromResult<IFrameLease<VelloTexture>>(lease);
        }
    }

    /// <summary>Borrow an Xlib display and window, or zero and a CAMetalLayer. Keep them valid until detach or disposal. Pass two zeros to detach.</summary>
    public void AttachSurface(nint display, nint window)
    {
        if (_context is not null)
        {
            throw new NotSupportedException("The Vulkan host owns presentation.");
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Check(Attach(_host, display, window));
        }
    }

    public ValueTask<bool> PresentAsync(IFrameLease<VelloTexture> frame, CancellationToken cancellationToken)
    {
        using var reader = frame.Retain();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            Check(0);
            var view = reader.View;
            if (view.Slot >= _readers.Length || _readers[view.Slot] != view)
            {
                throw new NotSupportedException("Presentation requires a live texture from this device.");
            }

            Check(Present(_host, view.Slot, out var shown));
            return ValueTask.FromResult(shown != 0);
        }
    }

    private ValueTask<RenderedBitmap> Export(int slot, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Check(0);
            var pixels = new byte[_extent.RgbaLength];
            Check(Capture(_host, slot, pixels, pixels.Length));
            return ValueTask.FromResult(new RenderedBitmap(_extent.Width, _extent.Height, pixels));
        }
    }

    private void Release(int slot)
    {
        lock (_gate)
        {
            _readers[slot] = null;
            DestroyIfIdle();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                try
                {
                    ThrowOnError(Attach(_host, 0, 0));
                }
                finally
                {
                    DestroyIfIdle();
                }
            }
        }
    }

    private void DestroyIfIdle()
    {
        if (_disposed && _target is null && _readers[0] is null && _readers[1] is null)
        {
            var host = _host;
            _host = 0;
            ThrowOnError(Destroy(host));
        }
    }

    private void Check(nint error)
    {
        if (_lost || (_host != 0 && Lost(_host) != 0))
        {
            _lost = true;
            throw new RenderDeviceLostException();
        }

        ThrowOnError(error);
    }

    private static void ThrowOnError(nint error)
    {
        if (error != 0)
        {
            throw new InvalidOperationException(Marshal.PtrToStringUTF8(error));
        }
    }

    [LibraryImport(Library, EntryPoint = "create")]
    private static partial nint Create(int width, int height, out nint host);

    [LibraryImport(Library, EntryPoint = "lost")]
    private static partial int Lost(nint host);

    [LibraryImport(Library, EntryPoint = "draw")]
    private static partial nint Draw(nint host, int slot, ReadOnlySpan<Dispatch> commands, int count, ReadOnlySpan<int> data, int words, int pixels);

    [LibraryImport(Library, EntryPoint = "attach")]
    private static partial nint Attach(nint host, nint display, nint window);

    [LibraryImport(Library, EntryPoint = "present")]
    private static partial nint Present(nint host, int slot, out int shown);

    [LibraryImport(Library, EntryPoint = "capture")]
    private static partial nint Capture(nint host, int slot, [Out] byte[] pixels, int length);

    [LibraryImport(Library, EntryPoint = "destroy")]
    private static partial nint Destroy(nint host);
}
