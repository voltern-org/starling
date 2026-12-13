# Starling.Rendering.Vello

This optional package adds Vello CPU bitmap rendering and Vello GPU texture rendering to Starling.Engine.
Install matching package versions. Check that the package includes both native libraries for your runtime.
Windows x64 and Linux use Vulkan. macOS uses Metal. The CPU path does not require a GPU driver.
The package uses the engine's font metrics and script canvas services. Neither renderer silently switches to CPU page paint for unsupported plans.

## Choose CPU rendering before navigation

```csharp
using Starling.Engine;
using Starling.Rendering.Vello;

var options = new RenderOptions(new ViewportSize(800, 600)) { Rendering = VelloCpu.CreateServices() };
await using var page = new PageSession(options);
await page.NavigateAsync("data:text/html,<body style='background:teal'>");
await page.WhenLoadedAsync();
using var bitmap = await page.BitmapOutput.AcquireAsync();
ReadOnlyMemory<byte> pixels = bitmap.View.Rgba;
```

Omit `Rendering` to use ImageSharp CPU. Vello CPU does not load the GPU library.

## Queue frames on a Vello-owned device

`VelloDevice.SubmitAsync` waits for GPU completion. Use `CreateQueuedRenderer()` to return after submission instead.
Only devices that own their queue support this mode. Keep the display and window valid until detach or device disposal.

```csharp
using var device = new VelloDevice(new Starling.Common.Image.ImageExtent(800, 600));
device.AttachSurface(display, window);
var queued = device.CreateQueuedRenderer();
var options = new RenderOptions(new ViewportSize(800, 600)) { Rendering = queued.Services };
await using var page = new PageSession(options);
using var output = page.CreateOutput(queued, device.PresentAsync);
await page.NavigateAsync(url);
await page.WhenLoadedAsync();
await output.PresentIfChangedAsync();
```

Rendering and presentation use the same GPU queue. No CPU wait is needed between them.
For offscreen rendering, omit `AttachSurface` and use `page.CreateTextureOutput(queued)`.
Dispose each lease when finished. A retained lease protects one of the two texture slots from reuse.
Only `ExportAsync` reads pixels back. Device disposal drains the queue and leaves retained frames available for export.

To time a batch, call `device.WaitForCompletion()` before starting the timer and again before stopping it.
The method blocks for submitted GPU work, not display refresh.

## Sample a Metal texture or supply your own

Use live pointers to an `MTLDevice` and its default-capacity `newCommandQueue`.
Share one context per queue. Hold `context.QueueLock` from host command buffer creation through commit.
Do not leave uncommitted buffers on this queue when calling Starling. They can block GPU completion.

```csharp
var context = new MetalContext(devicePointer, queuePointer);
using var renderer = new VelloDevice(extent, context);
var options = new RenderOptions(new ViewportSize(extent.Width, extent.Height)) { Rendering = renderer.Services };
await using var page = new PageSession(options);
using var output = page.CreateTextureOutput(renderer);
await page.NavigateAsync(url);
await page.WhenLoadedAsync();
using var frame = await output.AcquireAsync();
nint texture = frame.View.MetalTexture;
```

Starling submits on the supplied queue and waits for completion. The pointer is borrowed.
Keep the lease until the host sampling command buffer completes. Do not export during host sampling.
For direct output, replace the texture output with these calls:

```csharp
using var target = renderer.ImportTexture(new MetalTexture(texturePointer));
using var output = page.CreateTargetOutput(target);
await page.NavigateAsync(url);
await page.WhenLoadedAsync();
if (await output.PresentIfChangedAsync())
{
    using var reader = target.Acquire();
    // Complete host sampling on the shared queue before disposing the reader.
}
```

Supply an initialized, hazard-tracked `RGBA8Unorm` 2D texture of matching extent with one sample,
level and layer. Enable `ShaderRead` and `ShaderWrite`. Do not pass a view, sparse, memoryless,
aliasable or framebuffer-only texture. The renderer retains the objects. Keep backing storage valid
and exclusive through the final reader. Never pass stale pointers or objects of the wrong type.
See [MetalHost](https://github.com/voltern-org/starling/tree/main/samples/MetalHost) for retained sampling and direct rendering.

## Sample a Vulkan page on the host queue

Use Vulkan 1.3 and the same `VulkanContext` for every renderer sharing a queue. Pass live handles from the host.
Create a `PageSession` with the renderer's services before any script runs.

```csharp
var context = new VulkanContext(instance, physicalDevice, device, queue, queueFamily);
using var renderer = new VelloDevice(new Starling.Common.Image.ImageExtent(800, 600), context);
var options = new RenderOptions(new ViewportSize(800, 600)) { Rendering = renderer.Services };
await using var page = new PageSession(options);
using var output = page.CreateTextureOutput(renderer);
await page.NavigateAsync(url);
await page.WhenLoadedAsync();
using var frame = await output.AcquireAsync();
ulong image = frame.View.VulkanImage;
```

The frame is complete on return. Sample the straight-alpha RGBA8 image in `GENERAL` on the same queue.
Serialize host submissions with `context.QueueLock`. Insert a memory barrier from compute writes to shader reads.
Keep `frame` or a `frame.Retain()` reader until the host fence signals. A third live version cannot overwrite either of the two leased slots.
Only `await frame.ExportAsync(token)` copies the texture into a CPU bitmap. Do not export during host sampling.

## Render directly into a host image

```csharp
using var target = renderer.ImportTexture(new VulkanTexture(device, imageHandle, extent, format, usage, samples));
using var output = page.CreateTargetOutput(target);
if (await output.PresentIfChangedAsync())
{
    using var read = target.Acquire();
    // Submit host sampling and wait for completion before releasing read.
}
```

Set `Transparent = true` on the renderer for an overlay. Leave the page background transparent.
One target can be attached at a time. Writes decline while a target reader exists. Retry after its fence and disposal.
Keep all handles, allocations and the queue alive through the last reader, target and renderer.

Supply the actual Vulkan creation metadata. Only optimal, bound, single-layer, single-mip, single-sample
`R8G8B8A8_UNORM` 2D images of the renderer's pixel extent are supported. Enable `STORAGE`, `SAMPLED`
and `TRANSFER_SRC`. Initialize the image and transition it to `GENERAL` before import.
The renderer checks declared metadata, device identity and queue index zero. Vulkan cannot verify arbitrary raw handles,
their lifetimes or all enabled features after creation. Invalid handles can crash the process.
Enable wgpu-hal 30's required instance and device extensions and feature chain for the default device.
See [the working Vulkan host](https://github.com/voltern-org/starling/tree/main/samples/VelloHost) for creation and barriers.
