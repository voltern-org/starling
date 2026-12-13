// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Starling.Engine;

namespace Starling.Hosting.MonoGame;

public static class GraphicsDeviceExtensions
{
    /// <summary>
    /// Draw solid fills, text and raster images into a browser-owned, premultiplied DesktopGL texture.
    /// Dimensions are in pixels. Create, update and dispose on the graphics thread.
    /// Update between passes, on the back buffer or a PreserveContents target. Reapply host effects afterwards.
    /// </summary>
    public static BrowserTexture<Texture2D> CreateGpuBrowserTexture(
        this GraphicsDevice graphicsDevice, int width, int height, BrowserTextureOptions? options = null)
    {
        Validate(graphicsDevice, width, height);
        int graphicsThread = Environment.CurrentManagedThreadId;
        var vertices = new VertexPositionColorTexture[4];
        var sources = new BrowserSourceCache<Texture2D>(static source => source.Dispose());
        Func<BrowserSource, Texture2D> upload = UploadSource;
        BasicEffect? effect = null;
        RenderTarget2D? texture = null;
        var sourceOver = new BlendState
        {
            ColorSourceBlend = Blend.SourceAlpha,
            AlphaSourceBlend = Blend.One,
            ColorDestinationBlend = Blend.InverseSourceAlpha,
            AlphaDestinationBlend = Blend.InverseSourceAlpha,
        };
        try
        {
            texture = new RenderTarget2D(graphicsDevice, width, height, false, SurfaceFormat.Color,
                DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            return BrowserTexture<Texture2D>.CreateGpu(width, height, options, texture, Draw, Release);
        }
        catch
        {
            sources.Dispose();
            sourceOver.Dispose();
            texture?.Dispose();
            throw;
        }

        Texture2D UploadSource(BrowserSource source)
        {
            var image = new Texture2D(graphicsDevice, source.Width, source.Height);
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

        ValueTask Draw(Texture2D target, ReadOnlyMemory<BrowserFill> fills)
        {
            EnsureGraphicsThread(graphicsThread);
            var targets = graphicsDevice.GetRenderTargets();
            foreach (var binding in targets)
            {
                if (binding.RenderTarget == target || binding.RenderTarget is not
                    (RenderTarget2D { RenderTargetUsage: RenderTargetUsage.PreserveContents } or
                     RenderTargetCube { RenderTargetUsage: RenderTargetUsage.PreserveContents }))
                {
                    throw new InvalidOperationException("Update on the back buffer or a separate PreserveContents target.");
                }
            }

            var commands = fills.Span;
            sources.Prepare(commands, upload);
            var hostTexture = graphicsDevice.Textures[0];
            var sampler = graphicsDevice.SamplerStates[0];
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
                graphicsDevice.Textures[0] = null;
                graphicsDevice.SetRenderTarget((RenderTarget2D)target);
                graphicsDevice.DepthStencilState = DepthStencilState.None;
                graphicsDevice.RasterizerState = RasterizerState.CullNone;
                effect ??= new BasicEffect(graphicsDevice)
                {
                    VertexColorEnabled = true,
                    Projection = Matrix.CreateOrthographicOffCenter(0, width, height, 0, 0, 1),
                };

                // Clear would inherit the host shader's draw-buffer mask until the first draw.
                for (int i = 0; i < commands.Length; i++)
                {
                    graphicsDevice.BlendState = i == 0 ? BlendState.Opaque : sourceOver;
                    ref readonly var fill = ref commands[i];
                    if (i == 0 || !ReferenceEquals(fill.Source, commands[i - 1].Source))
                    {
                        effect.TextureEnabled = fill.Source is not null;
                        effect.Texture = fill.Source is { } source ? sources[source] : null;
                        effect.CurrentTechnique.Passes[0].Apply();
                        graphicsDevice.SamplerStates[0] = SamplerState.LinearClamp;
                    }

                    var color = new Color(fill.R, fill.G, fill.B, fill.A);
                    int right = fill.X + fill.Width;
                    int bottom = fill.Y + fill.Height;
                    vertices[0] = new(new Vector3(fill.X, fill.Y, 0), color, new Vector2(fill.U0, fill.V0));
                    vertices[1] = new(new Vector3(right, fill.Y, 0), color, new Vector2(fill.U1, fill.V0));
                    vertices[2] = new(new Vector3(fill.X, bottom, 0), color, new Vector2(fill.U0, fill.V1));
                    vertices[3] = new(new Vector3(right, bottom, 0), color, new Vector2(fill.U1, fill.V1));
                    graphicsDevice.DrawUserPrimitives(PrimitiveType.TriangleStrip, vertices, 0, 2);
                }
            }
            finally
            {
                // DesktopGL otherwise clears a discard-mode back buffer when rebinding it.
                presentation.RenderTargetUsage = RenderTargetUsage.PreserveContents;
                try
                {
                    graphicsDevice.SetRenderTargets(targets);
                }
                finally
                {
                    presentation.RenderTargetUsage = usage;
                    graphicsDevice.Textures[0] = hostTexture;
                    graphicsDevice.SamplerStates[0] = sampler;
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

        ValueTask Release(Texture2D target)
        {
            EnsureGraphicsThread(graphicsThread);
            effect?.Dispose();
            sources.Dispose();
            sourceOver.Dispose();
            target.Dispose();
            return ValueTask.CompletedTask;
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
