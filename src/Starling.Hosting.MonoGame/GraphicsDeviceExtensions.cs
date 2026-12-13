// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Starling.Engine;

namespace Starling.Hosting.MonoGame;

public static class GraphicsDeviceExtensions
{
    /// <summary>
    /// Width and height are in pixels. Create, update and dispose on the graphics thread.
    /// The browser owns the texture and uses premultiplied alpha for the default SpriteBatch blend.
    /// </summary>
    public static BrowserTexture<Texture2D> CreateBrowserTexture(
        this GraphicsDevice graphicsDevice, int width, int height, BrowserTextureOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(graphicsDevice);
        ObjectDisposedException.ThrowIf(graphicsDevice.IsDisposed, graphicsDevice);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, Array.MaxLength / 4 / width);

        int graphicsThread = Environment.CurrentManagedThreadId;
        Color[]? premultiplied = null;
        var texture = new Texture2D(graphicsDevice, width, height);
        return BrowserTexture<Texture2D>.CreateBitmap(width, height, options, texture, Upload, Release);

        void Upload(Texture2D target, ReadOnlyMemory<byte> pixels)
        {
            EnsureGraphicsThread();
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
            EnsureGraphicsThread();
            premultiplied = null;
            target.Dispose();
        }

        void EnsureGraphicsThread()
        {
            if (Environment.CurrentManagedThreadId != graphicsThread)
            {
                throw new InvalidOperationException("Update and dispose the browser texture on the creating graphics thread.");
            }
        }
    }
}
