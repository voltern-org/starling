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

    private sealed class TextureHost(GraphicsContext graphics)
    {
        public const TextureFlags TargetFlags = TextureFlags.ShaderResource | TextureFlags.RenderTarget;
        private readonly int _graphicsThread = Environment.CurrentManagedThreadId;
        private Texture? _white;
        private PrimitiveQuad? _quad;
        private BrowserSourceCache<Texture>? _sources;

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
            _sources?.Dispose();
            _white?.Dispose();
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

        private Texture CreateSource(BrowserSource source)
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
            var commands = CommandsFor(target);
            // Stride defers native Vulkan and D3D12 destruction until the frame fence completes.
            _sources ??= new BrowserSourceCache<Texture>(static texture => texture.Dispose());
            _sources.Prepare(fills.Span, CreateSource);

            // Avoid Stride's CPU-initialized shared texture. Repeat the clear even on a retry.
            _white ??= Texture.New2D(target.GraphicsDevice, 1, 1, PixelFormat.R8G8B8A8_UNorm, TargetFlags);
            commands.Clear(_white, Color4.White);
            commands.ResourceBarrierTransition(_white, BarrierLayout.ShaderResource);

            try
            {
                commands.Clear(target, fills.Span[0].A == 0 ? default : Color4.White);
                commands.SetRenderTargetAndViewport(null, target);
                foreach (ref readonly var fill in fills.Span[1..])
                {
                    var color = new Color4(fill.R / 255f, fill.G / 255f, fill.B / 255f, fill.A / 255f);
                    if (target.Format == PixelFormat.R8G8B8A8_UNorm_SRgb)
                    {
                        color = color.ToLinear();
                    }

                    commands.SetViewport(new Viewport(fill.X, fill.Y, fill.Width, fill.Height));
                    if (fill.Source is { } source)
                    {
                        DrawSource(_sources[source], fill, color);
                    }
                    else
                    {
                        graphics.DrawTexture(_white, Color4.PremultiplyAlpha(color), BlendStates.AlphaBlend);
                    }
                }
            }
            finally
            {
                if (!commands.IsDisposed && !target.IsDisposed && !commands.GraphicsDevice.IsDisposed)
                {
                    // ResetTargets leaves RenderTargetCount stale in Stride 4.4.3.
                    commands.SetRenderTarget(null, null);
                    commands.ResourceBarrierTransition(target, BarrierLayout.ShaderResource);
                }
            }

            return ValueTask.CompletedTask;
        }

        private void DrawSource(Texture texture, in BrowserFill fill, Color4 tint)
        {
            // Map the requested UV subrectangle to the viewport in clip space (Y points up).
            _quad ??= new PrimitiveQuad(texture.GraphicsDevice);
            var transform = Matrix.Identity;
            transform.M11 = 1f / (fill.U1 - fill.U0);
            transform.M22 = 1f / (fill.V1 - fill.V0);
            transform.M41 = (1f - fill.U0 - fill.U1) * transform.M11;
            transform.M42 = (fill.V0 + fill.V1 - 1f) * transform.M22;
            _quad.Parameters.Set(SpriteBaseKeys.MatrixTransform, transform);

            // Multiply RGB by sampled alpha × tint alpha, but do not square the alpha channel.
            var blend = BlendStates.NonPremultiplied;
            blend.RenderTargets[0].AlphaSourceBlend = Blend.One;
            _quad.Draw(graphics, texture, texture.GraphicsDevice.SamplerStates.LinearClamp, tint, blend);
        }
    }
}
