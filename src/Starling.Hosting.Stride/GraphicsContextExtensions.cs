// SPDX-License-Identifier: Apache-2.0
using Starling.Engine;
using Stride.Graphics;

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
        ArgumentNullException.ThrowIfNull(graphics);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, Array.MaxLength / 4 / width);

        int graphicsThread = Environment.CurrentManagedThreadId;
        var device = CurrentCommands().GraphicsDevice;
        var format = device.ColorSpace == ColorSpace.Linear ? PixelFormat.R8G8B8A8_UNorm_SRgb : PixelFormat.R8G8B8A8_UNorm;
        var texture = Texture.New2D(device, width, height, format);
        return BrowserTexture<Texture>.CreateBitmap(width, height, options, texture, Upload, Release);

        void EnsureGraphicsThread()
        {
            if (Environment.CurrentManagedThreadId != graphicsThread)
            {
                throw new InvalidOperationException("Update and dispose the browser texture on the creating graphics thread.");
            }
        }

        void Release(Texture target)
        {
            EnsureGraphicsThread();
            target.Dispose();
        }

        CommandList CurrentCommands()
        {
            EnsureGraphicsThread();
            var commands = graphics.CommandList ?? throw new InvalidOperationException("Stride requires a command list.");
            ObjectDisposedException.ThrowIf(commands.IsDisposed, commands);
            ObjectDisposedException.ThrowIf(commands.GraphicsDevice.IsDisposed, commands.GraphicsDevice);
            return commands;
        }

        void Upload(Texture target, ReadOnlyMemory<byte> rgba)
        {
            ObjectDisposedException.ThrowIf(target.IsDisposed, target);
            var commands = CurrentCommands();
            if (commands.GraphicsDevice != target.GraphicsDevice)
            {
                throw new InvalidOperationException("The command list and browser texture must use the same graphics device.");
            }

            target.SetData(commands, rgba.Span);
            commands.ResourceBarrierTransition(target, BarrierLayout.ShaderResource);
        }
    }
}
