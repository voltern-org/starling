# Vulkan texture host

This Linux x64 sample implements `IRenderDevice<Texture>` outside the engine.
It tests same-device import, not external memory or cross-process sharing.
It uses a Vulkan headless swapchain, not a window or a mock presenter.

## Run the checks

Use the repository's .NET SDK. On Debian 13, install the native build tools,
Mesa software driver and Vulkan validation layer:

```sh
sudo apt-get install g++ libvulkan-dev glslang-tools mesa-vulkan-drivers vulkan-validationlayers
dotnet build samples/TextureHost -c Debug -p:UseAppHost=false -m:1
VK_DRIVER_FILES=/usr/share/vulkan/icd.d/lvp_icd.json \
VK_INSTANCE_LAYERS=VK_LAYER_KHRONOS_validation \
VK_LAYER_ENABLES=VK_VALIDATION_FEATURE_ENABLE_SYNCHRONIZATION_VALIDATION_EXT \
dotnet samples/TextureHost/bin/Debug/net11.0/TextureHost.dll
```

Omit `VK_DRIVER_FILES` to use the first enumerated device. The host needs
Vulkan 1.2, `VK_EXT_headless_surface`, `VK_EXT_swapchain_maintenance1`,
storage image writes without a format, and one compute and presentation queue.
It requires storage and transfer-source usage on an RGBA8 or BGRA8 UNORM drawable.
The build uses Vulkan-Hpp from Debian 13 (1.4.309).

The executable checks two live versions, rejection before drawing, sampling,
direct replay, abandonment, repeated presentation and export after host disposal.
It compares all pixels of each captured drawable with the corresponding lease.
It compares representative 31 × 19 plans against ImageSharp CPU and reports
the largest absolute difference across all RGBA bytes. Use the default paint
backend for these checks. The ellipse and fully rounded box each use both
backends. Their Vulkan pixels must also match. The executable checks source bytes
and requires zero intermediate readbacks. The Mesa `lvp` driver runs Vulkan
on the CPU (llvmpipe). This checks shader execution and synchronization,
not physical GPU compatibility or performance.
Check the Vulkan layer output for diagnostics as well as the exit code.

## Ownership and synchronization

The host allocates two optimal-tiled RGBA8 `VkImage` slots. The renderer
imports their handles by creating image views. It does not own the images.
`SubmitAsync` replays the full plan into a free slot. `Encoder` checks all
passes, including nested documents, before submission. It encodes commands,
geometry, colors, gradient stops and explicit decoded RGBA sources. One
host-coherent input buffer holds this data. Each raster version appears once
per replay. The host never uploads a rendered frame or rasterizes a layer.

The compute shader uses one device-local storage buffer for the viewport,
offscreen layers, child documents, backdrop snapshots and filter scratch space.
The host never maps that buffer. Each invocation owns a destination pixel.
Compute barriers separate dispatches. The final dispatch writes the viewport
into the supplied image. Both buffers must fit `maxStorageBufferRange`
individually. This sample keeps all layers allocated through the submission.
The renderer publishes a lease after the submission fence signals. The final
reader returns the slot. If both slots have readers, submission fails.

The host acquires one swapchain image and waits on its acquisition fence.
`Drawable.Sample` retains a reader through the sampling dispatch and fence.
`Drawable.Render` instead lends the swapchain image directly for plan replay.
The host transitions the drawable to `PRESENT_SRC_KHR`, presents it once and
waits on the presentation fence. Disposal without presentation destroys the
idle swapchain. The next acquisition creates another one. This avoids a crash
in Mesa 25.0.7's headless `vkReleaseSwapchainImagesEXT` path.
Only explicit lease export and drawable capture copy the image to a host-visible buffer.
`Captures` counts those requests. Native counters measure fence waits, shader
constants (push constants and input metadata), decoded source bytes, sampling
dispatches and image-to-buffer bytes. They exclude driver-internal transfers.
The 30 warm samples reuse a completed texture. The 16.67 ms threshold represents a 60 Hz budget.

For a `PageSession` with a matching viewport, use the same callback pattern:

```csharp
using var output = page.CreateOutput(host, (frame, token) =>
{
    using var target = host.Acquire(token);
    target.Sample(frame, token);
    target.Present();
    return ValueTask.FromResult(true);
});
await output.PresentIfChangedAsync(cancellationToken);
```

## Render pass coverage

The checks present a CSS background and a nested page from `PageSession`.
The nested page combines a masked SVG and a transferred canvas bitmap inside
a filtered iframe, a backdrop filter and two intersecting planes. Only the
10 × 10 canvas contributes source pixels. The checks also submit plans directly.
The Vulkan path supports these operations:

- White viewport and transparent group initialization, sRGB source-over,
  invertible affine transforms, rectangle and rounded rectangle fills and
  strokes, two-segment strokes, rounded box, ellipse and polygon clips,
  including nested unions and intersections.
- Inset and outer box shadows with rounded silhouettes, offset, spread and
  Gaussian blur. The shader cuts the inset hole before blur and clips the
  result to the padding box.
- Projective planes with convex piece clips. The shader maps pixel centers
  back to the plane and skips points behind the viewer. Split pieces share
  the same device-local layer and mip levels. The shader filters in
  premultiplied alpha with up to eight taps. It assigns translucent edge
  pixels to one piece and antialiases opaque splits in device space.
- Tiled backgrounds and alpha or luminance masks. Tiles can contain decoded
  images, nested `DocumentImage` plans or non-repeating sRGB gradients without
  hints. Gradients support linear, conic, explicit-radius circle and
  farthest-corner circle or ellipse geometry.
- Raster images with source rectangles, raster border slices and nested
  document views. The shader samples child surfaces without requesting bitmaps.
- Solid SVG fills, including transformed paths and shapes. The encoder reuses
  each vector surface at the same size and scale within a submission.
- Solid glyph outlines, glyph masks, text shadows, text decorations and styled
  borders. Paint supplies contours and font metrics. The shader rasterizes them.
- All 17 `BlendMode` values, filter chains and backdrop filters. The shader
  applies color operations, separable Gaussian blur and tinted drop shadows.
  Blur sigma cannot exceed 128 device pixels.

This is not pixel-equivalent to the CPU backend. Geometry uses 16 coverage
samples. Images and non-projective layers use nearest-neighbor sampling.
Plane mip levels store RGBA8. Projection precision, gradient rounding, conic
arc sampling, blur kernels, fractional bounds and backdrop edges can differ.
The sample rejects color or bitmap glyphs, SVG strokes, SVG paint servers,
SVG compositing, non-raster border images, other gradient variants and
non-sRGB brush colors before writing. It has no CPU raster fallback.
It uses synchronous waits and checks cancellation before submission. The
device loss check injects a submission failure and replaces the device.
The host does not restore a lost device in place, resize, replay incrementally
or pipeline submissions.
