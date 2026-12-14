// SPDX-License-Identifier: Apache-2.0
using Godot;
using Starling.Engine;

namespace Starling.Hosting.Godot;

public static class RenderingServerExtensions
{
    /// <summary>
    /// Create on Godot's main thread. Requires the global RenderingDevice.
    /// The browser owns the premultiplied RGBA8 texture. Dimensions are in pixels.
    /// </summary>
    public static async Task<BrowserTexture<Texture2Drd>> CreateGpuBrowserTextureAsync(
        this RenderingServerInstance server, int width, int height, BrowserTextureOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        ObjectDisposedException.ThrowIf(!GodotObject.IsInstanceValid(server), server);
        EnsureMainThread();
        BrowserGpuFrame.ValidateSize(width, height);

        var host = await GpuHost.CreateAsync(width, height);
        try
        {
            return BrowserTexture<Texture2Drd>.CreateGpu(width, height, options, host);
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// The browser owns the fixed-size texture. Create, update and dispose it on Godot's main thread.
    /// Width and height are in pixels.
    /// </summary>
    public static BrowserTexture<ImageTexture> CreateBrowserTexture(
        this RenderingServerInstance server, int width, int height, BrowserTextureOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        ObjectDisposedException.ThrowIf(!GodotObject.IsInstanceValid(server), server);
        EnsureMainThread();

        // Godot 4.8 documents a smaller limit for ImageTexture than for CPU images.
        const int maxTextureSize = 16_384;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, maxTextureSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, maxTextureSize);

        using var image = Image.CreateEmpty(width, height, false, Image.Format.Rgba8);
        var texture = ImageTexture.CreateFromImage(image)
            ?? throw new InvalidOperationException("Godot could not allocate the browser texture.");
        return BrowserTexture<ImageTexture>.CreateBitmap(width, height, options, texture, Upload, Release);

        void Upload(ImageTexture target, ReadOnlyMemory<byte> pixels)
        {
            EnsureMainThread();
            using var frame = Image.CreateFromData(width, height, false, Image.Format.Rgba8, pixels.Span);
            target.Update(frame);
        }

        static void Release(ImageTexture target)
        {
            EnsureMainThread();
            target.Dispose();
        }
    }

    internal static void EnsureMainThread()
    {
        if (OS.GetThreadCallerId() != OS.GetMainThreadId())
        {
            throw new InvalidOperationException("Create, update and dispose browser textures on Godot's main thread.");
        }
    }
}
