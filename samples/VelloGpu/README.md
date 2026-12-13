# Present Starling frames with Vello GPU

`Starling.Rendering.Vello` supports Vulkan on Windows x64 and Linux, and Metal on macOS.
It does not change the engine package or the default CPU renderer.
Unsupported input fails before replay. There is no CPU raster fallback.

## Connect a host

Reference `Starling.Rendering.Vello`. Supply an Xlib display and window on screen 0,
or zero and a `CAMetalLayer` pointer. On Windows, pass `HINSTANCE` and `HWND` on the
window owner thread. Keep the handles valid until detach or disposal.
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
including glyph outlines. For unclipped solid polygons and boxes on one surface, the device
can keep coverage masks in a 2048 × 2048 GPU texture (16 MiB). The CPU caches glyph outlines.
Glyphs that can share a pixel stay together as one run. Integer device-pixel motion,
reordering and color changes reuse coverage. Vello rasterizes missing masks and copies
them into the atlas on the GPU. If the atlas fills, the device retries with an empty atlas.
If the frame still does not fit, Vello renders the paths without the atlas.
The device blends each tile in paint order into a new frame.
Other single vector runs render directly into the frame. Shared compute passes handle mixed paints, masks, shadows,
filters, images, projections and composition. The CPU supplies geometry, plan data and
decoded sources, including canvas snapshots. Layers and finished frames stay on the device.
By default, submission waits for completion before publishing a lease. Hosts using the
device's own queue can [queue frames](../../docs/packages/Starling.Rendering.Vello.md#queue-frames-on-a-vello-owned-device)
with `device.CreateQueuedRenderer()`. Two live versions can coexist.
Dispose readers before requesting a third version. Presentation samples the lease on the same
queue. Only `ExportAsync` copies pixels to the CPU. For host-owned devices and textures,
see [VelloHost](../VelloHost/README.md) or [MetalHost](../MetalHost/README.md).

## Build and consume Windows x64 assets

Install the x64 .NET SDK, Rust stable with the MSVC toolchain, Visual Studio C++ build tools
and the Vulkan SDK. Put `glslangValidator.exe` on `PATH`. Install a Vulkan driver for GPU rendering.
Run the two [pack commands](../VelloHost/README.md#build-the-local-packages) with the same version.
On Windows x64, Cargo produces `starling_vello_cpu.dll` and `starling_vello.dll` in the
respective `Cpu/native/target/release` and `Gpu/native/target/release` directories.

To cross-build from Linux, install MinGW-w64 GCC and `glslang-tools`. From the repository root:

```sh
rustup target add x86_64-pc-windows-gnu
assets="$PWD/.amp/in/orb-backup/assets"
mkdir -p "$assets/win-x64"
for kind in Cpu Gpu; do
  native="src/Starling.Rendering.Vello/$kind/native"
  cargo build --release --locked --target x86_64-pc-windows-gnu --manifest-path "$native/Cargo.toml" || exit 1
  cp "$native"/target/x86_64-pc-windows-gnu/release/starling_vello*.dll "$assets/win-x64/"
done
```

Pass `-p:VelloRuntimeAssets="$assets"` when packing Vello.
