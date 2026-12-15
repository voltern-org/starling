// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.Drawing.Processing.Backends;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Css.Values;
using LayoutRect = Starling.Layout.Rect;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.Backend;

internal sealed partial class ImageSharpBackend
{
    private static readonly Lazy<WebGPUEnvironmentError> _webGpuAvailability = new(WebGPUEnvironment.ProbeAvailability);

    // 8192 is WebGPU's guaranteed minimum maxTextureDimension2D. Larger
    // surfaces can fail texture creation on constrained adapters, and wgpu's
    // default uncaptured-error handler aborts the process before C# can catch
    // anything, so detect the overflow before allocating a texture.
    private const int MaxWebGpuTextureDimension = 8192;

    private static void ThrowWebGpuTargetOversized(int width, int height)
    {
        // wgpu's default uncaptured-error handler aborts the process when
        // texture creation exceeds maxTextureDimension2D. GPU sessions are
        // strict: an oversize texture is a render failure, not a CPU fallback.
        Activity.Current?.SetTag("raster.webgpu.failure_reason", "exceeds_max_texture_dimension");
        throw new InvalidOperationException(
            $"WebGPU paint target {width}x{height} exceeds the supported " +
            $"{MaxWebGpuTextureDimension}x{MaxWebGpuTextureDimension} texture limit.");
    }

    private static void EnsureWebGpuAvailable()
    {
        // Probe the WebGPU environment before constructing a render target so a
        // missing or blocked wgpu-native binary reports a clear error.
        var probe = _webGpuAvailability.Value;
        if (probe != WebGPUEnvironmentError.Success)
        {
            throw new InvalidOperationException(
                $"WebGPU paint backend requested via STARLING_PAINT_BACKEND=imagesharp-webgpu, " +
                $"but WebGPUEnvironment.ProbeAvailability returned {probe}. " +
                Environment.NewLine + Environment.NewLine +
                "Common causes: the wgpu-native library was not copied into the runtime layout " +
                "(check runtimes/<rid>/native/libwgpu_native.{dylib,so} in the app bundle), " +
                "no compatible GPU adapter is visible to the process, or a sandbox blocks " +
                "Metal/Vulkan/D3D12 access. Fall back to STARLING_PAINT_BACKEND=imagesharp " +
                "to use the pure-CPU rasterizer.");
        }
    }

    // GPU path: WebGPURenderTarget allocates an offscreen surface and exposes
    // the same DrawingCanvas API as the CPU path, so display-list replay stays
    // shared. The target starts transparent, so clear it to opaque white to
    // match the CPU image allocation.
    private RenderedBitmap RenderWebGpu(PaintList list, int width, int height, float scale, Matrix2D viewportTransform)
    {
        if (width > MaxWebGpuTextureDimension || height > MaxWebGpuTextureDimension)
        {
            ThrowWebGpuTargetOversized(width, height);
        }

        EnsureWebGpuAvailable();

        WebGPURenderTarget target;
        using (StarlingTelemetry.Span("paint", "raster.context_init"))
        {
            target = new WebGPURenderTarget(width, height);
        }

        using (target)
        {
            using var pendingImageSources = new DisposableBag { Backdrops = PlanBackdrops(list.Items, clipGroups: false) };
            pendingImageSources.Backdrops?.Frames.Add(new SurfaceFrame(null, null, Inline: false, Matrix4x4.Identity));

            DrawingCanvas canvas;
            using (StarlingTelemetry.Span("paint", "raster.surface_alloc"))
            {
                canvas = target.CreateCanvas();
            }

            using (canvas)
            using (StarlingTelemetry.Span("paint", "raster.command_record"))
            {
                // Flush seals queued commands into the canvas timeline so the GPU
                // pipeline executes before ReadbackImage samples the texture.
                // Without it, readback races the (un)submitted command buffer and
                // returns the initial clear color.
                ReplayList(canvas, list, width, height, scale, viewportTransform, pendingImageSources);
            }

            byte[] pixels;
            using (StarlingTelemetry.Span("paint", "raster.readback"))
            {
                using var image = target.ReadbackImage<Rgba32>();
                pixels = new byte[checked(width * height * 4)];
                image.CopyPixelDataTo(pixels);
            }

            return new RenderedBitmap(width, height, pixels);
        }
    }

    private void ReplayList(DrawingCanvas canvas, PaintList list, int width, int height, float scale,
        Matrix2D viewportTransform, DisposableBag pendingImageSources)
    {
        canvas.Clear(Brushes.Solid(Color.White), new Rectangle(0, 0, width, height));

        var transforms = new Stack<Matrix2D>();
        transforms.Push(viewportTransform);
        canvas.Save(new DrawingOptions { Transform = ToCanvasMatrix(viewportTransform, scale) });

        var target = new LayoutRect(0, 0, width / scale, height / scale);
        var items = list.Items;
        // Use index-based loop so PushMask can jump past its matching PopMask.
        var idx = 0;
        while (idx < items.Count)
        {
            idx = ApplyAt(canvas, items, idx, scale, pendingImageSources, transforms, target);
        }

        canvas.Restore();

        using (StarlingTelemetry.Span("paint", "raster.flush"))
        {
            canvas.Flush();
        }
    }
}
