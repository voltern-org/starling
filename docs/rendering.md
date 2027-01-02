# Choose how to display a page

Your app can display a page in a window, draw it on a game object or save an image.

- For general pages, use the default ImageSharp CPU renderer. It reuses the pixels when the page stays the same.
- For MonoGame, Godot .NET or Stride, use a [browser texture](browser-textures.md). Choose CPU uploads for general pages or direct GPU drawing for text, raster images and solid rectangles.
- To draw into your own Vulkan or Metal textures, use the [Vello GPU adapter](../samples/VelloGpu/README.md). See how to [display a page on a rotating cube](../samples/VelloHost/README.md) or [combine two pages into one image](../samples/MetalHost/README.md).

The Metal example ran on Apple’s virtual GPU. The [Windows x64 example](../samples/VelloGpu/README.md#build-and-consume-windows-x64-assets) ran under Wine with software Vulkan. Verify native Windows and physical Vulkan devices separately.

## How thin backgrounds paint

The CPU renderer rounds the edges of solid block backgrounds to device pixels.
It keeps a positive width or height at least one device pixel wide or tall.
This rounding does not change the CSS size that scripts read.

## Build with Blood resampling and blur on Linux x64

Starling crops oversized images and layers directly for whole-pixel shifts at 1:1 scale.
For other axis-aligned draws, source builds can use Blood to sample the visible area.
The filter reads up to four pixels per output pixel. ImageSharp handles rotation,
perspective, large reductions and samples outside the padded image.
Starling also uses ImageSharp if the library fails to load.

Blood runs both passes of the exact Gaussian blur when the standard deviation
is below 8 device pixels. Each tile reuses matching rows within that blur.
Repeated patterns benefit more than photos. Larger layer blurs still use the
reduced image and three box passes.

First [build the required font library](development.md#build-the-font-library) with Blood 0.0.25. Set `StarlingFontLibrary` to its absolute path before switching compilers.
Install [Blood 0.0.28](https://github.com/anomalyco/blood/releases/tag/v0.0.28) and Clang 16 or later for the optional image library.
From the repository root, build the library for the host and pass its absolute path to the app build:

```sh
mkdir -p artifacts
lib="$PWD/artifacts/libstarling_resample.so"
(cd src/Starling.Paint/Blood && BLOOD_CPU=generic blood build resample --release --emit cdylib -o "$lib")
dotnet publish src/Starling.Headless -c Release -p:PublishAot=false -p:StarlingBloodLibrary="$lib" -o artifacts/headless
```

For hosts that support x86-64-v3, use `BLOOD_CPU=x86-64-v3` for wider vector operations.
Keep `generic` when the app must also run on older processors.

The publish step copies the library beside the app. The library uses the system C runtime.
It runs no other programs and needs no Blood compiler at runtime.
Omit `StarlingBloodLibrary` to use ImageSharp for resampling and blur.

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
Standalone SVG documents use the same scene renderer as inline SVG. Each unsized root axis fills the viewport.
SVG masks clip to the specified user-space region or to a region relative to the target geometry, excluding strokes.
SVG plans pin a detached tree for each generation, including reachable references outside the root.
Edits to the live tree cannot change an earlier plan. The last reader releases the snapshot's cache pin.
The experimental standalone ImageSharp WebGPU path still reads pixels back. WebAssembly compiles CPU sources only.
