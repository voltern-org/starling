// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Engine;
using Starling.Paint;

namespace Starling.Rendering.Vello;

/// <summary>Borrowed Vulkan 1.3 handles. Share one context across all users of queue index zero.</summary>
public sealed record VulkanContext(nint Instance, nint PhysicalDevice, nint Device, nint Queue, uint QueueFamily)
{
    /// <summary>Hold during host submissions. Keep the device alive through the last reader and renderer.</summary>
    public Lock QueueLock { get; } = new();
}

/// <summary>Values from VkImageCreateInfo for a bound, optimal 2D image with one mip and layer.</summary>
public sealed record VulkanTexture(nint Device, ulong Image, ImageExtent Extent, uint Format, uint Usage, uint Samples);

/// <summary>Live MTLDevice and default-capacity MTLCommandQueue pointers. Share one context per queue.</summary>
public sealed record MetalContext(nint Device, nint Queue)
{
    /// <summary>Hold from host command buffer creation through commit. Uncommitted buffers can block rendering.</summary>
    public Lock QueueLock { get; } = new();
}

/// <summary>A live MTLTexture pointer. Import retains the texture until the last target reader releases it.</summary>
public readonly record struct MetalTexture(nint Texture);

public sealed partial class VelloDevice
{
    private readonly nint _hostDevice;
    private Target? _target;

    /// <summary>Borrow a graphics and compute queue. The host must enable the wgpu Vulkan features before device creation.</summary>
    public VelloDevice(ImageExtent extent, VulkanContext context)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Borrowed Vulkan devices require Linux or Windows.");
        }

        ArgumentNullException.ThrowIfNull(context);
        _extent = extent;
        _hostDevice = context.Device;
        _gate = context.QueueLock;
        lock (_gate)
        {
            Check(Borrow(extent.Width, extent.Height, context.Instance, context.PhysicalDevice, context.Device,
                context.Queue, context.QueueFamily, out _host));
        }
    }

    /// <summary>Retain the host's Metal device and command queue for the lifetime of the renderer and its readers.</summary>
    public VelloDevice(ImageExtent extent, MetalContext context)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("Borrowed Metal devices require macOS.");
        }

        ArgumentNullException.ThrowIfNull(context);
        _extent = extent;
        _hostDevice = context.Device;
        _gate = context.QueueLock;
        lock (_gate)
        {
            Check(BorrowMetal(extent.Width, extent.Height, context.Device, context.Queue, out _host));
        }
    }

    /// <summary>Import a same-device RGBA8Unorm texture with shader read and write access.</summary>
    public Target ImportTexture(MetalTexture texture)
    {
        if (!OperatingSystem.IsMacOS() || _hostDevice == 0 || texture.Texture == 0)
        {
            throw new NotSupportedException("Supply a Metal context and a live texture.");
        }

        return ImportTarget((ulong)texture.Texture);
    }

    /// <summary>Borrow an initialized VkImage in GENERAL. The host owns the allocation through target disposal and all retained reads.</summary>
    public Target ImportTexture(VulkanTexture texture)
    {
        const uint rgba8Unorm = 37;
        const uint requiredUsage = 0x1 | 0x4 | 0x8; // TRANSFER_SRC | SAMPLED | STORAGE
        if (OperatingSystem.IsMacOS() || _hostDevice == 0 || texture.Device != _hostDevice || texture.Image == 0 ||
            texture.Extent != _extent || texture.Format != rgba8Unorm || texture.Samples != 1 ||
            (texture.Usage & requiredUsage) != requiredUsage)
        {
            throw new NotSupportedException("Expected a same-device, matching, single-sample RGBA8 UNORM Vulkan image with storage, sampling and transfer-source usage.");
        }

        return ImportTarget(texture.Image);
    }

    private Target ImportTarget(ulong image)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Check(0);
            if (_target is not null)
            {
                throw new InvalidOperationException("Release the previous target and its readers first.");
            }

            Check(Import(_host, image));
            return _target = new Target(this, image);
        }
    }

    public sealed class Target : IRenderTarget, IDisposable
    {
        private const int ImportedSlot = 2;
        private readonly VelloDevice _owner;
        private readonly VelloTexture _view;
        private ImageDescriptor? _version;
        private int _readers;
        private volatile bool _disposed;

        internal Target(VelloDevice owner, ulong image)
        {
            _owner = owner;
            _view = new VelloTexture(ImportedSlot, image);
        }

        public RenderServices Services => _owner.Services;
        public bool IsLost => _disposed || _owner.IsLost;

        public ValueTask<bool> RenderAsync(RenderPlan plan, CancellationToken cancellationToken)
        {
            var batch = _owner.Prepare(plan, cancellationToken);
            lock (_owner._gate)
            {
                ObjectDisposedException.ThrowIf(_disposed || _owner._disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                _owner.Check(0);
                if (_readers != 0)
                {
                    return ValueTask.FromResult(false);
                }

                _version = null;
                _owner.Replay(ImportedSlot, batch, queued: false);
                _version = new ImageDescriptor(ImageVersion.Create(), _owner._extent, plan.Scale);
                return ValueTask.FromResult(true);
            }
        }

        /// <summary>Hold until the host finishes sampling. Writes decline while any reader remains.</summary>
        public IFrameLease<VelloTexture> Acquire()
        {
            lock (_owner._gate)
            {
                ObjectDisposedException.ThrowIf(_disposed || _owner._disposed, this);
                _owner.Check(0);
                var version = _version ?? throw new InvalidOperationException("No completed target frame.");
                var frame = FrameLease<VelloTexture>.Create(_view, version, Release, token => _owner.Export(ImportedSlot, token));
                _readers++;
                return frame;
            }
        }

        private void Release()
        {
            lock (_owner._gate)
            {
                _readers--;
                DetachIfIdle();
            }
        }

        public void Dispose()
        {
            lock (_owner._gate)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    DetachIfIdle();
                }
            }
        }

        private void DetachIfIdle()
        {
            if (_disposed && _readers == 0)
            {
                _owner._target = null;
                try
                {
                    ThrowOnError(Import(_owner._host, 0));
                }
                finally
                {
                    _owner.DestroyIfIdle();
                }
            }
        }
    }

    [LibraryImport(Library, EntryPoint = "borrow_vulkan")]
    private static partial nint Borrow(int width, int height, nint instance, nint physical, nint device, nint queue, uint family, out nint host);

    [LibraryImport(Library, EntryPoint = "borrow_metal")]
    private static partial nint BorrowMetal(int width, int height, nint device, nint queue, out nint host);

    [LibraryImport(Library, EntryPoint = "frame_handle")]
    private static partial nint GetImage(nint host, int slot, out ulong image);

    [LibraryImport(Library, EntryPoint = "import_texture")]
    private static partial nint Import(nint host, ulong image);
}
