# Use a rendering device

ImageSharp CPU is the supported renderer. An unchanged bitmap lease reuses the same pixels.
The [Vulkan host](../samples/TextureHost/README.md) and [Vello GPU adapter](../samples/VelloGpu/README.md)
demonstrate texture interoperability for a subset of plans. The [package example](../samples/VelloHost/README.md)
samples a browser texture and writes a transparent overlay directly into a host image.
The physical Mac benchmark measured Metal rendering. Host-owned Vulkan interoperability was tested on software only.

## Choose how the host receives frames

Set `RenderOptions.Rendering` before constructing `PageSession` to supply bitmap, text and canvas factories.
Use [the page loop](page-session.md) to advance time. Give each consumer its own output.

| Host operation | Contract |
| --- | --- |
| Present changed content | Call `PresentIfChangedAsync` on the output from `CreateBitmapOutput` or `CreateOutput(device, present)`. Return true only after acceptance. Busy outputs skip the request. |
| Borrow pixels | Dispose the lease from `BitmapOutput.AcquireAsync`. Its `View.Rgba` is top-down straight-alpha RGBA8. Never write to it. |
| Keep a frame | Call `Retain()` before returning from the presenter. Dispose the reader after any queued work finishes. |
| Export | Call `ExportAsync` on the lease for that exact version. `CaptureAsync` uses separate bitmap storage for the current viewport. Neither acknowledges a presentation. |
| Handle a lost target | A presentation error discards the slot and propagates. A declined frame can reuse its slot. If `IsLost` is true, create an output on a replacement device. The old device cannot export lost textures. |

The session freezes a scene under its lock. Device submission and delivery run outside the lock.
Each output serializes its own submissions. Do not await another delivery on the same output inside its callback.
The synchronous load preview still uses an owned bitmap. The native ABI copies to caller storage only after checking capacity.

## Implement a device

`IRenderDevice<TView>.SubmitAsync` receives an ordered `RenderPlan` and an optional previous lease.
Run `Preflight` before writing. It checks nested document plans too. Each pass names the versions it reads and writes.
Use the clip's transform at clip creation. A group reads its completed layer when it composites into its parent.
Only reuse an exclusive target matching `DamageBase`, scale and extent. Otherwise replay in full.
Publish a `FrameLease<TView>` after writes complete. The release callback returns storage after the last reader.

ImageSharp and Vello CPU still execute the frozen display list with their own raster kernels.
ImageSharp rasterizes the viewport and restricts the final copy to damage when possible.
Child documents expose nested plans. Bitmap consumers rasterize them on demand.
Inline SVG plans pin a detached tree for each generation, including reachable references outside the root.
Edits to the live tree cannot change an earlier plan. The last reader releases the snapshot's cache pin.
The experimental standalone ImageSharp WebGPU path still reads pixels back. WebAssembly compiles CPU sources only.

## Vello GPU presented Starling pages without implicit readback

The [optional adapter](../samples/VelloGpu/README.md) uses `PageSession.CreateOutput` and
[Vello 0.12.1](https://docs.rs/vello/0.12.1/vello/struct.Renderer.html#method.render_to_texture)
with wgpu 30.0.0, `use_cpu: false` and `render_to_texture`. The 31 × 19 page contained a masked SVG,
a canvas, a filtered child document and a backdrop filter. After navigation, the host alternated
the two live textures. An unchanged presentation request produced no additional frame.

The wgpu traces agreed on Linux llvmpipe (software Vulkan, Xvfb) and Apple's paravirtual Metal device.
Counts are per device and run. They exclude driver-internal transfers. Plan buffers include source pixels
from the 10 × 10 canvas. The host never uploads a rendered page for presentation.

| Operation | Ordinary run | Run with two explicit exports |
| --- | ---: | ---: |
| Presentations | 31 | 31 |
| Compute dispatches, including indirect | 66 | 66 |
| Vello fine raster passes | 3 | 3 |
| Host texture uploads | 0 | 0 |
| Texture-to-buffer copies | 0 | 2 |
| Readable staging buffers | 0 | 2 × 4,864 bytes |

After device disposal, explicit exports preserved the checked pixels in both versions.
Both adapters passed all 52 shared comparisons against ImageSharp CPU within their existing tolerances.
The largest channel difference was 30 of 255 on a text shadow. These results do not establish
hardware transfer costs, arbitrary page support or display timing.

## On M3 Max, Vello won on filters and ImageSharp won on text

Vello reduced median render time for a blurred, saturated gradient at all three sizes.
At 2880 × 1800, all 80 CPU renders exceeded 16.67 ms. No GPU render did.
ImageSharp had lower medians for the article and rounded cards in both measured sweeps.

Each cell shows median / 95th percentile in milliseconds for 80 full repaints.
The [benchmark](../samples/VelloGpu/README.md#benchmark-full-frame-rendering) excludes layout,
presentation and export. These are synthetic workloads. They do not measure display frame rate.

| Device pixels | Scene | ImageSharp CPU | Vello GPU |
| --- | --- | ---: | ---: |
| 1280 × 720 | Article | 0.48 / 0.90 | 7.84 / 13.07 |
| 1280 × 720 | Cards | 0.85 / 1.85 | 1.63 / 2.05 |
| 1280 × 720 | Effects | 2.38 / 3.41 | 1.80 / 3.57 |
| 1920 × 1080 | Article | 0.59 / 1.40 | 9.73 / 14.79 |
| 1920 × 1080 | Cards | 1.37 / 3.59 | 2.06 / 2.64 |
| 1920 × 1080 | Effects | 4.62 / 6.17 | 2.54 / 3.81 |
| 2880 × 1800 (2×) | Article | 1.34 / 3.27 | 10.48 / 15.46 |
| 2880 × 1800 (2×) | Cards | 2.83 / 6.46 | 3.05 / 3.71 |
| 2880 × 1800 (2×) | Effects | 37.93 / 40.32 | 6.97 / 8.67 |

The Release build ran on a 16-core CPU, 40-core GPU MacBook Pro with 128 GB of RAM,
macOS 26.6.2 and arm64 .NET 11.0.0 on AC power. A diagnostic build logged the selected
wgpu adapter at initialization: Apple M3 Max, Metal. The largest frame-wide mean absolute
channel difference was 0.48742 of 255 on the 720p article. The outputs were not pixel-identical.

## ImageSharp WebGPU presents without pixel export but reads status

On paravirtual Metal, 30 changing `WebGPUWindow` frames queued 30 distinct 36-byte scheduling readbacks.
These are asynchronous overflow checks, not image pixels. The probe inspected pending submission IDs and byte
lengths after frame disposal. The package exposes no public switch to disable them. Strict zero readback would
require an upstream change or a different renderer.

Starling could replace some CPU layers without changing ImageSharp. The package's `SaveLayer` with
`WebGPUGaussianBlurLayerEffect` and `WebGPUBackdropGaussianBlurLayerEffect` both blurred the test edge.
Only explicit exports checked those pixels. This does not establish GPU coverage of all Starling effects.

ImageSharp.Drawing.WebGPU 1.1.3 rejected Linux llvmpipe with `SoftwareAdapterUnsupported`.
On Apple's paravirtual Metal device, a temporary host replayed Starling commands into a `CAMetalLayer`
through `WebGPUSurfaceSession`. It submitted 30 frames without acquisition retries or calling `ReadbackImage`.
The last window capture matched all 6,144 expected raw RGB pixels. Converting the Apple Virtual display profile
to sRGB changed the colored pixels by up to 22 channel levels. In a separate run, processing window events
and capturing between frames blocked the next acquisition for 60 retries. The session did not report device loss.

This tests direct drawing only. The package does not expose public texture or queue handles for an independent
presenter. The standalone bitmap path still calls `ReadbackImage`, rasterizes some layers on the CPU and rejects
backdrop filters. No device transfer trace or physical GPU qualification is available.

Run the identity-transform text check on a supported adapter:

```sh
STARLING_PAINT_BACKEND=imagesharp-webgpu dotnet test tests/Starling.Paint.Tests -c Debug -p:UseAppHost=false --filter FullyQualifiedName~Identity_transform_text_paints_visible_pixels
```

## Check the two CPU adapters

Run `tools/VelloContract/run.sh` from the repository root with the pinned .NET SDK, stable Rust and a C compiler.
Fetch the [Vello CPU revision](https://github.com/voltern-org/starling/commit/a1d1fbce9d53a73de7e7f56ef339a10409a3d046) first.
The script builds separate trees with the same Common, plan, display-list container and submission contract.
It adds a Vello adapter, shares the SVG snapshot changes and makes the branch's font registry partial.
It leaves the branch's display-list builder and rasterizer intact. Both adapters passed the clipped rounded rectangle,
damage, scale and retained export checks. Both repeated two HTML pages and matched their own full replay after edits.
Vello always replays in full. The adapters differed at 788 and 781 of 21,504 pixels on the effects page,
and 839 and 831 on the gallery page, before and after edits. Most differences were in the headers.
These checks establish contract compatibility, not pixel parity or Vello GPU support.

## Unchanged CPU frames avoid a 3 MiB copy

The four 1024 × 768 captures matched [the CPU reference](https://github.com/voltern-org/starling/commit/8b73645074be287eefb9d1acdf3c30841bdc3e2a) byte for byte in RGBA and PNG.
The table compares owned `RenderAsync` results with borrowed `AcquireAsync` results. Each cell shows reference → lease.

| Fixture | First ms | First allocated bytes | Warm ms | Warm allocated bytes |
| --- | ---: | ---: | ---: | ---: |
| Red 37 × 95 rectangle | 222.789 → 222.453 | 7,338,216 → 3,990,944 | 2.629 → 0.017 | 3,147,820 → 1,233 |
| Paragraph: Starling 123 | 116.742 → 83.531 | 6,631,952 → 3,488,424 | 3.210 → 0.006 | 3,147,224 → 1,233 |
| Red to blue gradient, 39 × 119, blur 4 px | 205.502 → 99.419 | 6,652,568 → 3,877,848 | 1.384 → 0.005 | 3,146,679 → 1,233 |
| Canvas `fillRect(3,5,80,40)` | 29.512 → 13.246 | 6,528,192 → 3,187,392 | 2.577 → 0.005 | 3,146,989 → 1,233 |

Linux x64, Debug, manual clock, scale 1. After load, measure one acquisition and then average 30 unchanged acquisitions.
Dispose each result in the timed loop. Measure process allocations with `GC.GetTotalAllocatedBytes(true)` and time with `Stopwatch`.
Capture separately. Other builds ran concurrently. These timings are observations, not performance thresholds.

## Software Vulkan presented without image readback

Mesa llvmpipe ran the 31 × 19 headless swapchain with synchronization validation.
The first presentation took 84.020 ms, including 5.638 ms waiting for fences. It allocated 30,728 managed bytes,
used 2,356 layer bytes and sent 208 bytes of shader parameters. Sampling the retained texture 30 times averaged
0.471 ms, including 0.162 ms waiting for fences and 104 managed bytes per presentation.
No warm call exceeded 16.67 ms. Neither path uploaded pixels or read images back. These are synchronous calls, not display refresh.
Five explicit reads on this host copied 11,780 bytes.

The [Vulkan checks](../samples/TextureHost/README.md) compared 52 plans with ImageSharp CPU.
The largest channel difference was 34 of 255, on a glyph mask. Direct drawable replay matched lease export exactly.
The nested page uploaded one 400-byte canvas and presented without readback. Injected queue loss invalidated the old texture.
A replacement device replayed the filtered canvas. The comparison and recovery host used at most 12,964 layer bytes.
Its 106 explicit reads copied 249,736 bytes. The counters exclude driver transfers and allocation overhead.
Physical device loss, hardware transfer traces, memory and display deadlines remain unverified.
