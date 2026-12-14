// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Starling.Engine;
using Parameter = System.Numerics.Vector4;

namespace Starling.Hosting.MonoGame;

public static class GraphicsDeviceExtensions
{
    /// <summary>
    /// Draw into a browser-owned, premultiplied DesktopGL texture. Reacquire it after resize or reset.
    /// Dimensions are in pixels. Create, update and dispose on the graphics thread.
    /// Update between passes, on the back buffer or a PreserveContents target. Reapply host effects afterwards.
    /// </summary>
    public static BrowserTexture<Texture2D> CreateGpuBrowserTexture(
        this GraphicsDevice graphicsDevice, int width, int height, BrowserTextureOptions? options = null)
    {
        Validate(graphicsDevice, width, height);
        var host = new GpuHost(graphicsDevice, width, height);
        try
        {
            return BrowserTexture<Texture2D>.CreateGpu(width, height, options, host);
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    private sealed class GpuHost : IBrowserGpuHost<Texture2D>, IDisposable
    {
        private readonly GraphicsDevice graphicsDevice;
        private readonly int graphicsThread = Environment.CurrentManagedThreadId;
        private TexturePass pass;
        private bool resetRequired;

        public GpuHost(GraphicsDevice graphicsDevice, int width, int height)
        {
            this.graphicsDevice = graphicsDevice;
            pass = new TexturePass(graphicsDevice, width, height);
            graphicsDevice.DeviceResetting += OnResetting;
        }

        private void OnResetting(object? sender, EventArgs args) => resetRequired = true;

        public Texture2D Texture => pass.Texture;
        public void VerifyAccess() => EnsureGraphicsThread(graphicsThread);
        public bool IsLost => resetRequired || Texture.IsDisposed || graphicsDevice.IsDisposed ||
            graphicsDevice.GraphicsDeviceStatus != GraphicsDeviceStatus.Normal;

        public ValueTask SubmitAsync(BrowserGpuFrame frame)
        {
            EnsureGraphicsThread(graphicsThread);
            if (IsLost)
            {
                throw new InvalidOperationException("Reset the browser texture after graphics device loss.");
            }

            var targets = graphicsDevice.GetRenderTargets();
            foreach (var binding in targets)
            {
                if (binding.RenderTarget == Texture || binding.RenderTarget is not
                    (RenderTarget2D { RenderTargetUsage: RenderTargetUsage.PreserveContents } or
                     RenderTargetCube { RenderTargetUsage: RenderTargetUsage.PreserveContents }))
                {
                    throw new InvalidOperationException("Update on the back buffer or a separate PreserveContents target.");
                }
            }

            var first = graphicsDevice.Textures[0];
            var second = graphicsDevice.Textures[1];
            var sampler0 = graphicsDevice.SamplerStates[0];
            var sampler1 = graphicsDevice.SamplerStates[1];
            var indices = graphicsDevice.Indices;
            var viewport = graphicsDevice.Viewport;
            var scissor = graphicsDevice.ScissorRectangle;
            var blend = graphicsDevice.BlendState;
            var factor = graphicsDevice.BlendFactor;
            var depth = graphicsDevice.DepthStencilState;
            var rasterizer = graphicsDevice.RasterizerState;
            var presentation = graphicsDevice.PresentationParameters;
            var usage = presentation.RenderTargetUsage;
            try
            {
                // DesktopGL otherwise clears a discard-mode back buffer when rebinding it.
                presentation.RenderTargetUsage = RenderTargetUsage.PreserveContents;
                pass.Playback.Render(frame, Texture);
            }
            finally
            {
                try
                {
                    graphicsDevice.SetRenderTargets(targets);
                }
                finally
                {
                    presentation.RenderTargetUsage = usage;
                    graphicsDevice.Textures[0] = first;
                    graphicsDevice.Textures[1] = second;
                    graphicsDevice.SamplerStates[0] = sampler0;
                    graphicsDevice.SamplerStates[1] = sampler1;
                    graphicsDevice.Indices = indices;
                    graphicsDevice.Viewport = viewport;
                    graphicsDevice.ScissorRectangle = scissor;
                    graphicsDevice.BlendState = blend;
                    graphicsDevice.BlendFactor = factor;
                    graphicsDevice.DepthStencilState = depth;
                    graphicsDevice.RasterizerState = rasterizer;
                }
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask ResetAsync(int width, int height)
        {
            EnsureGraphicsThread(graphicsThread);
            Validate(graphicsDevice, width, height);
            var previous = pass;
            pass = new TexturePass(graphicsDevice, width, height);
            resetRequired = false;
            previous.Dispose();
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            EnsureGraphicsThread(graphicsThread);
            graphicsDevice.DeviceResetting -= OnResetting;
            pass.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TexturePass : IBrowserGpuDevice<Texture2D>, IDisposable
    {
        private static readonly string[] ParameterNames = ["P0", "P1", "P2", "P3", "P4", "P5", "P6", "P7"];
        private static readonly byte[] Shader = LoadShader();
        private readonly GraphicsDevice device;
        private readonly Effect effect;
        private readonly Texture2D white;
        private SpriteBatch? batch;

        public TexturePass(GraphicsDevice device, int width, int height)
        {
            if (device.GraphicsDeviceStatus != GraphicsDeviceStatus.Normal)
            {
                throw new InvalidOperationException("The graphics device is unavailable.");
            }

            this.device = device;
            Playback = new BrowserGpuPlayback<Texture2D>(this);
            Texture = CreateTarget(width, height);
            try
            {
                effect = new Effect(device, Shader);
                white = new Texture2D(device, 1, 1);
                white.SetData(new[] { Color.White });
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public BrowserGpuPlayback<Texture2D> Playback { get; }
        public Texture2D Texture { get; }

        // DesktopGL does not expose the GL limit. Use the profile guarantees.
        public int MaxTextureSize => device.GraphicsProfile == GraphicsProfile.Reach ? 2048 : 4096;

        private static byte[] LoadShader()
        {
            using var stream = typeof(TexturePass).Assembly.GetManifestResourceStream("quad.mgfxo")!;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }

        public Texture2D CreateTarget(int width, int height)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(width, MaxTextureSize);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(height, MaxTextureSize);
            return new RenderTarget2D(device, width, height, false, SurfaceFormat.Color,
                DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
        }

        public Texture2D Upload(BrowserSource source)
        {
            var image = new Texture2D(device, source.Width, source.Height);
            try
            {
                if (MemoryMarshal.TryGetArray(source.Rgba, out var bytes))
                {
                    image.SetData(bytes.Array!, bytes.Offset, bytes.Count);
                }
                else
                {
                    image.SetData(source.Rgba.ToArray());
                }

                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        public void Begin(Texture2D target, Parameter? clear)
        {
            device.Textures[0] = null;
            device.Textures[1] = null;
            device.SetRenderTarget((RenderTarget2D)target);
            if (clear is { } color)
            {
                // GL.Clear inherits the host shader's draw-buffer mask until a COLOR0 draw.
                Submit(white, new Rectangle(0, 0, target.Width, target.Height),
                    new Color(color.X, color.Y, color.Z, color.W), BlendState.Opaque, null);
            }
        }

        public void Draw(BrowserGpuPipeline pipeline, Texture2D first, Texture2D second, ReadOnlySpan<Parameter> parameters)
        {
            effect.CurrentTechnique = effect.Techniques[(int)pipeline];
            effect.Parameters["Mask"].SetValue(second);
            for (int i = 0; i < ParameterNames.Length; i++)
            {
                var p = parameters[i];
                effect.Parameters[ParameterNames[i]].SetValue(new Vector4(p.X, p.Y, p.Z, p.W));
            }

            var rect = parameters[0];
            var destination = new Rectangle((int)rect.X, (int)rect.Y, (int)rect.Z, (int)rect.W);
            device.SamplerStates[1] = SamplerState.LinearClamp;
            Submit(first, destination, Color.White, BlendState.AlphaBlend, effect);
        }

        private void Submit(Texture2D source, Rectangle destination, Color color, BlendState blend, Effect? shader)
        {
            batch ??= new SpriteBatch(device);
            try
            {
                batch.Begin(SpriteSortMode.Deferred, blend, SamplerState.LinearClamp, effect: shader);
                batch.Draw(source, destination, color);
                batch.End();
            }
            catch
            {
                // End can fail before SpriteBatch drops the queued draw.
                batch.Dispose();
                batch = null;
                throw;
            }
        }

        public void End()
        {
            device.Textures[0] = null;
            device.Textures[1] = null;
            device.SetRenderTarget(null);
        }

        public void Release(Texture2D resource) => resource.Dispose();

        public void Dispose()
        {
            try
            {
                Playback.Dispose();
            }
            finally
            {
                batch?.Dispose();
                white?.Dispose();
                effect?.Dispose();
                Texture.Dispose();
            }
        }
    }

    /// <summary>
    /// Width and height are in pixels. Create, update and dispose on the graphics thread.
    /// The browser owns the texture and uses premultiplied alpha for the default SpriteBatch blend.
    /// </summary>
    public static BrowserTexture<Texture2D> CreateBrowserTexture(
        this GraphicsDevice graphicsDevice, int width, int height, BrowserTextureOptions? options = null)
    {
        Validate(graphicsDevice, width, height);
        int graphicsThread = Environment.CurrentManagedThreadId;
        Color[]? premultiplied = null;
        var texture = new Texture2D(graphicsDevice, width, height);
        return BrowserTexture<Texture2D>.CreateBitmap(width, height, options, texture, Upload, Release);

        void Upload(Texture2D target, ReadOnlyMemory<byte> pixels)
        {
            EnsureGraphicsThread(graphicsThread);
            if (options?.Transparent != true && MemoryMarshal.TryGetArray(pixels, out var segment))
            {
                target.SetData(segment.Array!, segment.Offset, segment.Count);
                return;
            }

            // SpriteBatch expects premultiplied color. The engine owns the straight RGBA buffer.
            var source = MemoryMarshal.Cast<byte, Color>(pixels.Span);
            premultiplied ??= new Color[source.Length];
            for (int i = 0; i < source.Length; i++)
            {
                premultiplied[i] = Color.FromNonPremultiplied(source[i]);
            }

            target.SetData(premultiplied);
        }

        void Release(Texture2D target)
        {
            EnsureGraphicsThread(graphicsThread);
            premultiplied = null;
            target.Dispose();
        }
    }

    private static void Validate(GraphicsDevice graphicsDevice, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(graphicsDevice);
        ObjectDisposedException.ThrowIf(graphicsDevice.IsDisposed, graphicsDevice);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, Array.MaxLength / 4 / width);
    }

    private static void EnsureGraphicsThread(int graphicsThread)
    {
        if (Environment.CurrentManagedThreadId != graphicsThread)
        {
            throw new InvalidOperationException("Update and dispose the browser texture on the creating graphics thread.");
        }
    }
}
