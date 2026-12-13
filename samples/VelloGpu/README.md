# Present Starling frames with Vello GPU

`Starling.Rendering.Vello` is an optional rendering package for Linux Vulkan and macOS Metal.
It does not change the engine package or the default CPU renderer.
Use it for [the shared encoder's supported plans](../TextureHost/README.md).
Unsupported input fails before replay. There is no CPU raster fallback.

## Connect a host

Reference `Starling.Rendering.Vello`. Supply an Xlib display and window on screen 0,
or zero and a `CAMetalLayer` pointer. Keep the handles valid until detach or disposal.
Use the page's **device pixel** extent. The adapter selects a device and owns its queue.

```csharp
using var device = new VelloDevice(new ImageExtent(width, height));
device.AttachSurface(display, window);
using var output = page.CreateOutput(device, device.PresentAsync);
await output.PresentIfChangedAsync(cancellationToken);
```

Keep the device and output across frames. Advance the page from the host loop.
Call `AttachSurface(0, 0)` to detach. Replace the output and device on resize or device loss.
Attach a replacement surface after surface loss. An occluded, outdated or timed-out surface
declines the frame. An offscreen host can acquire and export without attaching a surface.

The device replays each changed plan in full. Vello rasterizes runs of solid vector paths,
including glyph outlines. Shared compute passes handle other paints, masks, shadows,
filters, images, projections and composition. The CPU supplies geometry, plan data and
decoded sources, including canvas snapshots. Layers and finished frames stay on the device.
Submission waits for completion before publishing a lease. Two live versions can coexist.
Dispose readers before requesting a third version. Presentation samples the lease on the same
queue. Only `ExportAsync` copies pixels to the CPU. For a host-owned Vulkan device, see [VelloHost](../VelloHost/README.md).

## Run the checks

Install the repository .NET SDK, stable Rust with Cargo, and `glslangValidator`
(`glslang-tools` on Debian or `glslang` on Homebrew). Linux requires Vulkan and Xlib.
macOS requires the Xcode command line tools. Run from the repository root:

```sh
dotnet build samples/VelloGpu/Checks -p:UseAppHost=false
checks=samples/VelloGpu/Checks/bin/Debug/net11.0/Checks.dll
dotnet "$checks" --compare
mkdir normal-trace export-trace
STARLING_VELLO_TRACE="$PWD/normal-trace" dotnet "$checks"
STARLING_VELLO_TRACE="$PWD/export-trace" dotnet "$checks" --export
```

On a headless Linux host, prefix each display command with `xvfb-run -a`.
Use fresh trace directories. Traces can include page data. Compare `Present(`,
`CopyTextureToBuffer`, `MAP_READ`, `WriteTexture` and `CopyBufferToTexture` in each
`trace.ron` with [the measured counts](../../docs/rendering.md#vello-gpu-presented-starling-pages-without-implicit-readback).
`--compare` runs separately because every comparison exports pixels.

## Benchmark full-frame rendering

Run the Release build without tracing or a paint backend override:

```sh
dotnet build samples/VelloGpu/Checks -c Release -p:UseAppHost=false
dotnet samples/VelloGpu/Checks/bin/Release/net11.0/Checks.dll --benchmark > frames.csv 2> pixels.log
```

Each pair replays the same frozen Starling plan on ImageSharp CPU and Vello GPU.
The timer covers submission through completion and lease disposal. It includes host encoding
and GPU waits. It excludes navigation, layout, plan creation, presentation and pixel export.
An untimed export checks the mean absolute difference across all RGBA channels.

Exclude sweep 0 from steady-state results. Sweeps 1 and 2 run the sizes in opposite orders.
Each scene starts with six unrecorded pairs. The next 40 pairs alternate which renderer runs first.
Pool the two measured sweeps for 80 pairs per scene and size. Width and height are device pixels.
The 2× case uses a 1440 × 900 CSS viewport. These synthetic scenes measure full repaints,
not cached frames, scrolling or display refresh rate.
