# Use a rendering device

For MonoGame, Godot .NET or Stride, use a [browser texture](browser-textures.md) to upload changed CPU frames without managing leases.

ImageSharp CPU is the supported renderer. An unchanged bitmap lease reuses the same pixels.
The [Vello GPU adapter](../samples/VelloGpu/README.md) demonstrates texture interoperability for a subset of plans. The [Linux Vulkan](../samples/VelloHost/README.md)
and [macOS Metal](../samples/MetalHost/README.md) package examples sample a browser texture
and write a transparent overlay directly into a host image. Metal interop ran on Apple’s paravirtual device.
[Windows x64](../samples/VelloGpu/README.md#build-and-consume-windows-x64-assets) ran under Wine with software Vulkan.
Native Windows and physical Vulkan hardware remain unverified.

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
