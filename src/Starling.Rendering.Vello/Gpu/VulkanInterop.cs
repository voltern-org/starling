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

public sealed partial class VelloDevice
{
    private readonly VulkanContext? _context;
    private Target? _target;

    /// <summary>Borrow a graphics and compute queue. The host must enable the wgpu Vulkan features before device creation.</summary>
    public VelloDevice(ImageExtent extent, VulkanContext context)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Borrowed Vulkan devices require Linux.");
        }

        ArgumentNullException.ThrowIfNull(context);
        _extent = extent;
        _context = context;
        _gate = context.QueueLock;
        lock (_gate)
        {
            Check(Borrow(extent.Width, extent.Height, context.Instance, context.PhysicalDevice, context.Device,
                context.Queue, context.QueueFamily, out _host));
        }
    }

    /// <summary>Borrow an initialized VkImage in GENERAL. The host owns the allocation through target disposal and all retained reads.</summary>
    public Target ImportTexture(VulkanTexture texture)
    {
        const uint rgba8Unorm = 37;
        const uint requiredUsage = 0x1 | 0x4 | 0x8; // TRANSFER_SRC | SAMPLED | STORAGE
        if (_context is null || texture.Device != _context.Device || texture.Image == 0 ||
            texture.Extent != _extent || texture.Format != rgba8Unorm || texture.Samples != 1 ||
            (texture.Usage & requiredUsage) != requiredUsage)
        {
            throw new NotSupportedException("Expected a same-device, matching, single-sample RGBA8 UNORM Vulkan image with storage, sampling and transfer-source usage.");
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Check(0);
            if (_target is not null)
            {
                throw new InvalidOperationException("Release the previous target and its readers first.");
            }

            Check(Import(_host, texture.Image));
            return _target = new Target(this, texture.Image);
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
                _owner.Check(Draw(_owner._host, ImportedSlot, batch.Commands, batch.Commands.Length,
                    batch.Data, batch.Data.Length, batch.Pixels));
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

    [LibraryImport(Library, EntryPoint = "vulkan_image")]
    private static partial nint GetImage(nint host, int slot, out ulong image);

    [LibraryImport(Library, EntryPoint = "import_vulkan")]
    private static partial nint Import(nint host, ulong image);
}
