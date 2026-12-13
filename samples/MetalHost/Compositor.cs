// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Rendering.Vello;

internal sealed partial class Compositor : IDisposable
{
    private nint _host;
    private readonly ImageExtent _extent;
    public MetalContext Context { get; }
    public MetalTexture Overlay { get; }
    public MetalTexture WrongSize { get; }

    public Compositor(ImageExtent extent)
    {
        _extent = extent;
        Check(Open(extent.Width, extent.Height, out _host, out var device, out var queue,
            out var overlay, out var wrongSize));
        Context = new MetalContext(device, queue);
        Overlay = new MetalTexture(overlay);
        WrongSize = new MetalTexture(wrongSize);
    }

    public MetalTexture MakeView(VelloTexture frame)
    {
        ObjectDisposedException.ThrowIf(_host == 0, this);
        var view = MakeView(_host, frame.MetalTexture);
        return view != 0 ? new MetalTexture(view) : throw new InvalidOperationException("Cannot create texture view.");
    }

    public void ReleaseTestTextures()
    {
        ObjectDisposedException.ThrowIf(_host == 0, this);
        ReleaseTestTextures(_host);
    }

    public void Compose(VelloTexture page, VelloTexture overlay, RenderedBitmap? capture)
    {
        ObjectDisposedException.ThrowIf(_host == 0, this);
        if (overlay.MetalTexture != Overlay.Texture)
        {
            throw new InvalidOperationException("Expected the imported host texture.");
        }

        if (capture is not null && capture.Rgba.Length != _extent.RgbaLength)
        {
            throw new ArgumentException("Expected a full RGBA frame.", nameof(capture));
        }

        // The bridge waits for GPU completion before the caller releases either reader.
        lock (Context.QueueLock)
        {
            Check(Compose(_host, page.MetalTexture, overlay.MetalTexture, capture?.Rgba));
        }
    }

    public void Dispose()
    {
        Close(Interlocked.Exchange(ref _host, 0));
    }

    private static void Check(nint error)
    {
        if (error != 0)
        {
            throw new InvalidOperationException(Marshal.PtrToStringUTF8(error));
        }
    }

    [LibraryImport("metalhost", EntryPoint = "openHost")]
    private static partial nint Open(int width, int height, out nint host, out nint device, out nint queue,
        out nint overlay, out nint wrongSize);

    [LibraryImport("metalhost", EntryPoint = "composeHost")]
    private static partial nint Compose(nint host, nint page, nint overlay, [Out] byte[]? capture);

    [LibraryImport("metalhost", EntryPoint = "closeHost")]
    private static partial void Close(nint host);

    [LibraryImport("metalhost", EntryPoint = "makeView")]
    private static partial nint MakeView(nint host, nint texture);

    [LibraryImport("metalhost", EntryPoint = "releaseTestTextures")]
    private static partial void ReleaseTestTextures(nint host);
}
