// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Rendering.Vello;

internal sealed partial class CubeHost : IDisposable
{
    private readonly nint _host;
    public VulkanContext Context { get; }
    public VulkanTexture Overlay { get; }

    public CubeHost(ImageExtent extent)
    {
        Check(Open(extent.Width, extent.Height, out _host, out var instance, out var physical,
            out var device, out var queue, out var family, out var image));
        Context = new VulkanContext(instance, physical, device, queue, family);
        // VkFormat R8G8B8A8_UNORM, transfer source/destination, sampled and storage.
        Overlay = new VulkanTexture(device, image, extent, 37, 0xF, 1);
    }

    public void Draw(VelloTexture cube, VelloTexture overlay, float angle, byte[]? capture)
    {
        if (capture is not null && capture.Length != Overlay.Extent.RgbaLength)
        {
            throw new ArgumentException("Expected a full RGBA frame.", nameof(capture));
        }

        // The example waits for its fence before returning. An asynchronous host
        // would retain both readers until its submission completes.
        lock (Context.QueueLock)
        {
            Check(Draw(_host, cube.VulkanImage, overlay.VulkanImage, angle, capture));
        }
    }

    public void Show() => Check(Show(_host));

    public int Poll(out int x, out int y) => Poll(_host, out x, out y);

    public void Dispose() => Close(_host);

    private static void Check(nint error)
    {
        if (error != 0)
        {
            throw new InvalidOperationException(Marshal.PtrToStringUTF8(error));
        }
    }

    [LibraryImport("cubehost", EntryPoint = "openHost")]
    private static partial nint Open(int width, int height, out nint host, out nint instance, out nint physical,
        out nint device, out nint queue, out uint family, out ulong image);

    [LibraryImport("cubehost", EntryPoint = "drawHost")]
    private static partial nint Draw(nint host, ulong cube, ulong overlay, float angle, [Out] byte[]? capture);

    [LibraryImport("cubehost", EntryPoint = "showHost")]
    private static partial nint Show(nint host);

    [LibraryImport("cubehost", EntryPoint = "pollHost")]
    private static partial int Poll(nint host, out int x, out int y);

    [LibraryImport("cubehost", EntryPoint = "closeHost")]
    private static partial void Close(nint host);
}
