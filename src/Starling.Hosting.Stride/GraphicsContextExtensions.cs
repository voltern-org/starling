// SPDX-License-Identifier: Apache-2.0
using Starling.Engine;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Vector = System.Numerics.Vector4;

namespace Starling.Hosting.Stride;

public static class GraphicsContextExtensions
{
    /// <summary>
    /// Update on the graphics thread while the context's current command list is recording.
    /// Submit all draws before disposing the browser on that thread. The browser owns the texture.
    /// </summary>
    public static BrowserTexture<Texture> CreateBrowserTexture(this GraphicsContext graphics, int width, int height,
        BrowserTextureOptions? options = null)
    {
        var host = new TextureHost(graphics);
        var texture = host.Create(width, height, TextureFlags.ShaderResource);
        return BrowserTexture<Texture>.CreateBitmap(width, height, options, texture, host.Upload, host.Release);
    }

    /// <summary>
    /// Record Vulkan draws on the creating graphics thread. Rebind draw state and sample with
    /// BlendStates.AlphaBlend. Submit each frame before the next update, resize, reset or disposal.
    /// </summary>
    public static BrowserTexture<Texture> CreateGpuBrowserTexture(this GraphicsContext graphics, int width, int height,
        BrowserTextureOptions? options = null)
    {
        BrowserGpuFrame.ValidateSize(width, height);
        var host = new GpuHost(graphics, width, height);
        try
        {
            return BrowserTexture<Texture>.CreateGpu(width, height, options, host);
        }
        catch
        {
            host.DisposeAsync().GetAwaiter().GetResult();
            throw;
        }
    }

    private class TextureHost(GraphicsContext graphics)
    {
        private readonly int _graphicsThread = Environment.CurrentManagedThreadId;

        public Texture Create(int width, int height, TextureFlags flags)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(height, Array.MaxLength / 4 / width);

            var device = CurrentCommands().GraphicsDevice;
            var format = device.ColorSpace == ColorSpace.Linear ? PixelFormat.R8G8B8A8_UNorm_SRgb : PixelFormat.R8G8B8A8_UNorm;
            return Texture.New2D(device, width, height, format, flags);
        }

        protected void EnsureGraphicsThread()
        {
            if (Environment.CurrentManagedThreadId != _graphicsThread)
            {
                throw new InvalidOperationException("Update and dispose the browser texture on the creating graphics thread.");
            }
        }

        public void Release(Texture target)
        {
            EnsureGraphicsThread();
            target.Dispose();
        }

        protected CommandList CurrentCommands()
        {
            ArgumentNullException.ThrowIfNull(graphics);
            EnsureGraphicsThread();
            var commands = graphics.CommandList ?? throw new InvalidOperationException("Stride requires a command list.");
            ObjectDisposedException.ThrowIf(commands.IsDisposed, commands);
            ObjectDisposedException.ThrowIf(commands.GraphicsDevice.IsDisposed, commands.GraphicsDevice);
            return commands;
        }

        protected CommandList CommandsFor(Texture target)
        {
            ObjectDisposedException.ThrowIf(target.IsDisposed, target);
            var commands = CurrentCommands();
            if (commands.GraphicsDevice != target.GraphicsDevice)
            {
                throw new InvalidOperationException("The command list and browser texture must use the same graphics device.");
            }

            return commands;
        }

        public void Upload(Texture target, ReadOnlyMemory<byte> rgba)
        {
            var commands = CommandsFor(target);
            target.SetData(commands, rgba.Span);
            commands.ResourceBarrierTransition(target, BarrierLayout.ShaderResource);
        }
    }

    private sealed class GpuHost : TextureHost, IBrowserGpuHost<Texture>, IBrowserGpuDevice<Texture>
    {
        private readonly GraphicsContext _context;
        private BrowserGpuPlayback<Texture> _playback;
        private readonly QuadPipeline?[] _programs = new QuadPipeline?[Enum.GetValues<BrowserGpuPipeline>().Length];
        private QuadPipeline? _bound;
        private QuadPipeline? _conversion;
        private Texture? _css;
        private Texture? _target;

        public GpuHost(GraphicsContext context, int width, int height) : base(context)
        {
            if (GraphicsDevice.Platform != GraphicsPlatform.Vulkan)
            {
                throw new NotSupportedException("Stride GPU browser textures require Vulkan.");
            }

            _context = context;
            _playback = new(this);
            Texture = CreateOutput(width, height);
        }

        public Texture Texture { get; private set; }
        public void VerifyAccess() => EnsureGraphicsThread();

        public bool IsLost => Texture.IsDisposed || Texture.GraphicsDevice.IsDisposed ||
            Texture.GraphicsDevice.GraphicsDeviceStatus != GraphicsDeviceStatus.Normal;

        // Stride 4.4.3 reports zero on Vulkan. Use the Vulkan minimum in that case.
        public int MaxTextureSize => CurrentCommands().GraphicsDevice.Features.MaximumTexture2DSize is > 0 and var size ? size : 4096;

        private Texture CreateOutput(int width, int height)
        {
            var limit = MaxTextureSize;
            ArgumentOutOfRangeException.ThrowIfGreaterThan(width, limit);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(height, limit);
            return Create(width, height, TextureFlags.ShaderResource | TextureFlags.RenderTarget);
        }

        public Texture CreateTarget(int width, int height) => Texture.New2D(CurrentCommands().GraphicsDevice,
            width, height, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource | TextureFlags.RenderTarget);

        public Texture Upload(BrowserSource source)
        {
            var texture = Texture.New2D(CurrentCommands().GraphicsDevice, source.Width, source.Height,
                PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource);
            try
            {
                Upload(texture, source.Rgba);
                return texture;
            }
            catch
            {
                texture.Dispose();
                throw;
            }
        }

        public ValueTask SubmitAsync(BrowserGpuFrame frame)
        {
            var commands = CommandsFor(Texture);
            if (IsLost || (commands.GraphicsDevice.ColorSpace == ColorSpace.Linear) != (Texture.Format == PixelFormat.R8G8B8A8_UNorm_SRgb))
            {
                throw new InvalidOperationException("Reset the browser texture after device loss or a color space change.");
            }

            if (commands.GraphicsDevice.ColorSpace == ColorSpace.Linear)
            {
                _conversion ??= new QuadPipeline(commands.GraphicsDevice, "linear.bin", BlendStates.Opaque);
                _css ??= CreateTarget(frame.Width, frame.Height);
                _playback.Render(frame, _css);
                try
                {
                    try
                    {
                        Begin(Texture, null);
                        _conversion.Bind(commands);
                        _conversion.ConvertOutput(_context, _css);
                    }
                    finally
                    {
                        End();
                    }
                }
                catch
                {
                    // Discarding this list also discards the uploads recorded by playback.
                    var failed = _playback;
                    _playback = new(this);
                    failed.Dispose();
                    throw;
                }
            }
            else
            {
                _playback.Render(frame, Texture);
            }

            return ValueTask.CompletedTask;
        }

        public void Begin(Texture target, Vector? clear)
        {
            var commands = CommandsFor(target);
            _target = target;
            commands.ResourceBarrierTransition(target, BarrierLayout.RenderTarget);
            if (clear is { } color)
            {
                commands.Clear(target, new Color4(color.X, color.Y, color.Z, color.W));
            }

            commands.SetRenderTargetAndViewport(null, target);
            commands.SetScissorRectangle(new Rectangle(0, 0, target.Width, target.Height));
        }

        public void End()
        {
            var commands = _context.CommandList;
            var target = _target;
            _target = null;
            _bound = null;
            if (target is not null && !commands.IsDisposed && !target.IsDisposed && !commands.GraphicsDevice.IsDisposed)
            {
                // ResetTargets leaves RenderTargetCount stale in Stride 4.4.3.
                commands.SetRenderTarget(null, null);
                commands.ResourceBarrierTransition(target, BarrierLayout.ShaderResource);
            }
        }

        public void Draw(BrowserGpuPipeline pipeline, Texture first, Texture second, ReadOnlySpan<Vector> parameters)
        {
            var commands = CommandsFor(first);
            CommandsFor(second);
            var device = commands.GraphicsDevice;
            var program = _programs[(int)pipeline] ??= new QuadPipeline(device,
                pipeline.ToString().ToLowerInvariant() + ".bin", BlendStates.AlphaBlend);
            if (_bound != program)
            {
                program.Bind(commands);
                _bound = program;
            }

            program.Draw(_context, first, second, parameters);
        }

        public ValueTask ResetAsync(int width, int height)
        {
            var replacement = CreateOutput(width, height);
            try
            {
                ReleaseResources();
            }
            finally
            {
                Texture = replacement;
                _playback = new(this);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            EnsureGraphicsThread();
            ReleaseResources();
            return ValueTask.CompletedTask;
        }

        private void ReleaseResources()
        {
            using var texture = Texture;
            using var css = _css;
            using var conversion = _conversion;
            _css = null;
            _conversion = null;
            _bound = null;
            using var playback = _playback;
            foreach (ref var program in _programs.AsSpan())
            {
                using var owned = program;
                program = null;
            }
        }
    }
}
