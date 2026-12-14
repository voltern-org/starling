// SPDX-License-Identifier: Apache-2.0
using Starling.Engine;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering;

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
    /// Record page draws before host draws on the creating graphics thread. Rebind draw state
    /// after updating and sample with BlendStates.AlphaBlend. Dispose after GPU completion.
    /// </summary>
    public static BrowserTexture<Texture> CreateGpuBrowserTexture(this GraphicsContext graphics, int width, int height,
        BrowserTextureOptions? options = null)
    {
        var host = new TextureHost(graphics);
        var texture = host.Create(width, height, TextureHost.TargetFlags);
        try
        {
            return BrowserTexture<Texture>.CreateGpu(width, height, options, texture, host.Draw, host.ReleaseGpu);
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    private sealed class TextureHost(GraphicsContext graphics) : IBrowserGpuPass<Texture>
    {
        public const TextureFlags TargetFlags = TextureFlags.ShaderResource | TextureFlags.RenderTarget;
        private readonly int _graphicsThread = Environment.CurrentManagedThreadId;
        private Texture _target = null!;
        private PrimitiveQuad? _quad;
        private BrowserGpuRenderer<Texture>? _renderer;

        public Texture Create(int width, int height, TextureFlags flags)
        {
            ArgumentNullException.ThrowIfNull(graphics);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(height, Array.MaxLength / 4 / width);

            var device = CurrentCommands().GraphicsDevice;
            var format = device.ColorSpace == ColorSpace.Linear ? PixelFormat.R8G8B8A8_UNorm_SRgb : PixelFormat.R8G8B8A8_UNorm;
            return Texture.New2D(device, width, height, format, flags);
        }

        private void EnsureGraphicsThread()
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

        public ValueTask ReleaseGpu(Texture target)
        {
            Release(target);
            _quad?.Dispose();
            _renderer?.Dispose();
            return ValueTask.CompletedTask;
        }

        private CommandList CurrentCommands()
        {
            EnsureGraphicsThread();
            var commands = graphics.CommandList ?? throw new InvalidOperationException("Stride requires a command list.");
            ObjectDisposedException.ThrowIf(commands.IsDisposed, commands);
            ObjectDisposedException.ThrowIf(commands.GraphicsDevice.IsDisposed, commands.GraphicsDevice);
            return commands;
        }

        private CommandList CommandsFor(Texture target)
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

        public Texture Upload(BrowserSource source)
        {
            var texture = Create(source.Width, source.Height, TextureFlags.ShaderResource);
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

        public ValueTask Draw(Texture target, ReadOnlyMemory<BrowserFill> fills)
        {
            CommandsFor(target);
            _target = target;
            _renderer ??= new(this);
            _renderer.Render(fills.Span, target.Format == PixelFormat.R8G8B8A8_UNorm_SRgb);
            return ValueTask.CompletedTask;
        }

        public void Begin(in BrowserQuad clear)
        {
            var color = clear.Tint;
            graphics.CommandList.Clear(_target, new Color4(color.X, color.Y, color.Z, color.W));
            graphics.CommandList.SetRenderTargetAndViewport(null, _target);
        }

        public void End()
        {
            var commands = graphics.CommandList;
            if (!commands.IsDisposed && !_target.IsDisposed && !commands.GraphicsDevice.IsDisposed)
            {
                // ResetTargets leaves RenderTargetCount stale in Stride 4.4.3.
                commands.SetRenderTarget(null, null);
                commands.ResourceBarrierTransition(_target, BarrierLayout.ShaderResource);
            }
        }

        public void Draw(Texture texture, in BrowserQuad quad)
        {
            var rect = quad.Bounds;
            graphics.CommandList.SetViewport(new Viewport(rect.X, rect.Y, rect.Z, rect.W));
            _quad ??= new PrimitiveQuad(texture.GraphicsDevice);
            var clip = quad.ClipTransform;
            var transform = Matrix.Identity;
            transform.M11 = clip.X;
            transform.M22 = clip.Y;
            transform.M41 = clip.Z;
            transform.M42 = clip.W;
            _quad.Parameters.Set(SpriteBaseKeys.MatrixTransform, transform);

            var color = quad.Tint;
            var tint = new Color4(color.X, color.Y, color.Z, color.W);
            var blend = BlendStates.NonPremultiplied;
            blend.RenderTargets[0].AlphaSourceBlend = Blend.One;
            _quad.Draw(graphics, texture, texture.GraphicsDevice.SamplerStates.LinearClamp, tint, blend);
        }
    }
}
