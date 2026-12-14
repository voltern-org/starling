# Migrate all rendering paths

Use the [proposed rendering architecture](rendering.md) for every producer
and consumer. Make one breaking managed release after steps 1 to 6 pass.
Qualify the GPU backend and each host pairing on hardware in step 7.

## Sequence the work

| Order | Change | Required evidence before proceeding |
|---|---|---|
| 1 | Record current CPU results and resource use. Add failing contract tests for the new behavior. Prototype one real host importing a texture from the intended device. | Keep reference images, per-case results and transfer counts. Verify device access, lifetime and queue synchronization before fixing the public texture API. |
| 2 | Introduce neutral image versions, target ownership, pass submission and explicit export. Implement CPU storage and an opaque test device with controllable completion. | A standalone display list renders through both devices. The opaque device can present a result without a pixel accessor. Hold frame A while rendering B. |
| 3 | Move replay and intermediate effects to the shared plan. Separate the CPU and experimental adapters. Change the WebAssembly build in the same step. | Account for every [paint operation](#cover-every-display-item). Verify CPU output with full and partial updates. The sample builds without editing C# source at build time. |
| 4 | Move every [image producer](#migrate-image-producers) to versioned inputs. Route canvas and text services through the selected device before scripts start. | A nested page can draw, change and detach resources while an older frame remains leased. No intermediate requires download. |
| 5 | Replace retained pixels with one scene planner. Bind presentation state to each output. Route all engine, plugin and standalone entry points through the same executor. | Two outputs at different rates, a load preview and a concurrent capture preserve their own versions. Compare each incremental result with a full replay. |
| 6 | Migrate [consumers](#switch-all-consumers) and remove the old interactive bitmap API. Publish updated examples with the package. | Compile every caller. Verify native, WebAssembly, package, headless and host behavior. Enforce the new boundaries in tests. |
| 7 | Implement all passes on the selected GPU device. Validate texture sampling and rendering into a supplied target. | Meet the [hardware checks](#qualify-each-device-and-host). Mark untested pairings unverified. |

Keep old entry points as temporary adapters during implementation. Cut over
all managed consumers together. Keep CPU as the supported default. A failed
GPU qualification leaves CPU available. Do not ship two scene planners.

## Assign the contracts

- **Starling.Common** owns neutral geometry for pixel extents, image
  descriptors, source identities and read leases used by the DOM and canvas.
  Keep [`DecodedImage`](../src/Starling.Common/Image/DecodedImage.cs) for
  decoded input and `RenderedBitmap` for export. Move
  `CpuViewportPixelSize` to shared checked extent calculation. Keep byte-array
  limits on byte-backed allocations and enforce device limits on every target.
- **Starling.Paint** owns the pass planner, device interface, built-in
  adapters, sampling, font services and export. Replace
  [`IPaintBackendFactory`](../src/Starling.Paint/Backend/IPaintBackendFactory.cs)
  with a factory for a device and matching services. Move `PaintCaches`
  behind the implementation. Keep Six Labors types and calls in Paint.
- **Starling.Engine** owns live document state, scene publication, timing
  and per-output delivery. **Hosts** own dispatch, target acquisition and
  presentation. Keep desktop types and graphics interop out of Engine.
  Keep new graphics interop in the host integration. Keep native decoding
  in Starling.Codecs.
- Resolve [environment selection](../src/Starling.Paint/Backend/PaintBackendSelector.cs)
  in the standalone host factory. Preserve the [AppHost](../src/Starling.AppHost/AppHost.cs)
  flags and errors for invalid selections. An embedded session uses its
  configured device. Avoid process-wide device state. Isolate the existing
  opt-in WebGPU adapter. Do not base new capabilities on it.

## Cover every display item

Move bracket matching, bounds, transform and clip stacks, effect dependencies
and pass order out of [`ImageSharpBackend`](../src/Starling.Paint/Backend/ImageSharpBackend.cs).
Keep backend-specific raster code behind the executor. Use
[`DisplayItem`](../src/Starling.Paint/DisplayList/DisplayItem.cs) as the
inventory. Check the following groups against the concrete types in tests.

| Items | Preserve and verify |
|---|---|
| `FillRect`, `StrokeRect`, `FillRoundedRect`, `StrokeRoundedRect`, `DrawBorderSides`, `StrokeSegments` | Pixel alignment, per-corner radii, dashes, outlines, form controls and clipping. Preserve the opaque page clear and transparent isolated groups. |
| `PushTransform`, `PopTransform`, `PushClip`, `PopClip`, `PushClipPath`, `PopClipPath` | Scroll origin, sticky and fixed positioning, transform order, every [clip shape](../src/Starling.Paint/DisplayList/ClipShape.cs), nested clip restoration across passes. |
| `DrawText`, `DrawTextDecoration`, `DrawTextShadow`, `DrawBoxShadow` | Glyph positioning and coverage, transformed and color glyphs, decorations, shadow spread, blur, inset and cache identity. |
| `DrawImage`, `DrawVectorImage`, `DrawBackgroundLayer`, `DrawBorderImage` | Source crop, resolution, scaling, repetition, gradient interpolation, tile phase, rounded clips, nine-slice borders and visible windows. |
| `PushMask`, `PopMask` | Tiled and glyph sources, `background-clip: text`, mask mode, linear luminance and alpha. Keep coverage separate from color. |
| `PushFilter`, `PopFilter`, `PushBlendGroup`, `PopBlendGroup` | All `FilterFunctionKind` and [`BlendMode`](../src/Starling.Paint/DisplayList/BlendMode.cs) values. Preserve order, opacity, isolation, background blending, blur edges, drop-shadow offsets and filter margins. |
| `DrawBackdropFilter` | Preserve [root selection and read order](../src/Starling.Paint/Backend/ImageSharp/ImageSharpBackend.Backdrop.cs), own groups, intervening transforms and rounded clips. Test the [known gaps](roadmap.md#boundaries) separately. |
| `PushPlane`, `PopPlane` | Preserve [plane ordering](../src/Starling.Paint/DisplayList/PlaneDepthSorter.cs), one source per split plane, perspective, backface rules, edge coverage, mip levels and [sampling](../src/Starling.Paint/Backend/PlaneSampler.cs). Match hit testing. |

Keep shared operations at the level of ordered draws and effects. A device
can use native brushes or draw a tile pass. Replace `_useWebGpu` decisions
such as `FillTiled` with backend implementations. Preserve CPU kernels in
[Compositing](../src/Starling.Paint/Compositing) as the pixel reference.
Keep full replay for unsafe damage, including backdrops and projected planes,
until tests prove narrower bounds. Preserve the CPU raster origin, guard
area and full canvas where antialiasing depends on it.

## Migrate image producers

### Images and text

- Replace `ImageSource.PixelsAtConcreteSize` as the universal source contract.
  Keep [`IImageResolver`](../src/Starling.Layout/Tree/IImageResolver.cs) and
  layout boxes concerned with selection, availability and natural size.
  Use actual buffer dimensions for crop coordinates after decoder downscaling.
  Preserve `srcset`, `picture`, CSS `image-set()`, request modes, posters,
  list markers, failure states and alternate text.
- Import [decoded inputs](../src/Starling.Paint/RasterImageDecoder.cs) once
  per resident variant. Hold `BorrowPixels` until the upload finishes.
  Preserve platform codec selection, decode limits and first-frame decoding.
  Include the source revision in the key so a later frame can replace it.
- Pair measurement and rendering for layout, text controls, the select
  picker, canvas, SVG and plugins. Replace direct `ImageSharpTextMeasurer`
  construction in [Engine](../src/Starling.Engine/Engine.cs),
  [SelectPickerLayout](../src/Starling.Engine/Interaction/SelectPickerLayout.cs)
  and [PluginModule](../src/Starling.Native/PluginModule.cs).
  Preserve [shaped positions](../src/Starling.Layout/Text/ShapedRun.cs),
  font fallback, face versions, spacing and subpixel placement. Only reuse
  prepared glyph data with its matching shaper. Invalidate affected
  measurements and rasters when web fonts change.

### Child documents

- Replace [`FrameSurfaces.Snapshot`](../src/Starling.Dom/FrameSurfaces.cs)
  and the bitmap conversion in [`LiveFrame.Paint`](../src/Starling.Engine/EngineFrames.cs)
  with a child scene reference for `iframe` and `object`. Move late resource
  loads out of paint first. Culling must not suppress requests, layout that
  scripts can observe or load completion.
- Preserve the nesting limit, document origins, local scroll and font state.
  Key child results on document generation, nested content versions, content
  box, current scale and scrollbar mode. Render visible dependencies before
  their parent. On removal, detach the live document immediately and keep
  only resources needed by pinned scenes.

### SVG

- Keep the [retained scene](../src/Starling.Paint/Svg/InlineSvgScene.cs),
  reference tracking, cycle guards, hit-test geometry, `currentColor`,
  viewport mapping and region updates. Freeze mutable nodes and convert
  library-specific paths, colors and text to neutral commands.
- Replace byte-backed [vector raster caching](../src/Starling.Common/Image/VectorImage.cs)
  and [SVG region writes](../src/Starling.Paint/Svg/SvgImage.cs) with device
  versions. A scoped `BorrowedRaster` cannot cross deferred submission.
  Avoid eager rasterization for the budget key in
  [`ImageFetcher.Admit`](../src/Starling.Engine/ImageFetcher.Cache.cs).
- Translate [SVG drawing and effects](../src/Starling.Paint/Svg/SvgRenderer.cs)
  for inline, external and tiled uses. Include nested viewports, `use`, markers,
  gradients, patterns, paths, text, masks and clips. Preserve named filter
  results, `SourceGraphic`, `SourceAlpha`, blur, offset, flood and blend.
  Preserve [`image` hit testing](../src/Starling.Paint/Svg/SvgRenderer.Geometry.cs).
  Track unsupported primitives and SVG `image` painting separately.

### Canvas and script access

- Inject canvas services through [`EngineCanvasHost`](../src/Starling.Engine/EngineCanvasHost.cs)
  for parser scripts, late realms, child frames and one-shot renders. Migrate
  [canvas bindings](../src/Starling.Bindings/CanvasBindings.cs),
  [DOM hooks](../src/Starling.Dom/CanvasElements.cs), [HTML canvas](../src/Starling.Html/Canvas)
  and [paint operations](../src/Starling.Paint/Canvas) together.
- Replace [`ICanvasSurface.Snapshot`](../src/Starling.Common/Canvas/ICanvasSurface.cs),
  `CanvasPatternPaint.Image` and `CanvasClip.Coverage` with image and coverage
  versions. Preserve paths, saved state, gradients, shadows, text, smoothing,
  opacity, clipping and every [composite operation](../src/Starling.Common/Canvas/CanvasDrawState.cs).
  Some composites change the entire clip outside the source geometry.
- Freeze the source at each draw, pattern creation or `ImageBitmap` operation.
  Test overlapping self-copy, crop and resize, bitmap close, transfer from
  `OffscreenCanvas`, context reset, zero size and opaque canvases.
  Track origin cleanliness per consuming source and realm. Check it before
  any script pixel read or encoding. Preserve taint across all transfers.
- Keep `ImageData` accessible to script. `getImageData` reads the intersecting
  region synchronously and pads outside pixels with transparent black.
  `putImageData` uploads changed rows. Preserve `toDataURL`, `toBlob` and
  `convertToBlob` timing, format, quality and error behavior. Ordinary drawing
  and transfers must work with CPU mapping disabled.

### Memory and cache isolation

Preserve the [page pixel budget](../src/Starling.Common/Image/PixelBudget.cs)
and `PixelScope` ownership, including shared charges, transfer and realm
teardown. Use one charge for aliases of the same logical allocation. Charge
copies separately. Track actual CPU and device residency independently,
including staging, temporary layers, clip masks, mip levels, glyphs, tiles,
shadows and pending work. Evict unused versions first. Reclaim physical
bytes only after retirement.

Partition cache entries by page, device generation, source identity,
revision and raster variant. Include size, scale, format, sampling and usage where they
affect the result. Preserve existing layer and vector limits. Check strides,
byte counts and device dimensions before allocation. Tile with the necessary
effect margins or report a limit error. Never silently drop a group.

## Switch all consumers

### Engine entry points

- Route `Painter.RenderDocument`, `RenderWithStyle`, `PaintLaidOut` and
  `PaintDisplayList` through the shared planner. Retire `PaintCpuViewport`,
  `RepaintCpuViewportRegion` and direct backend construction in callers.
  Route `StarlingEngine.RenderFrame`, `RenderViewport` and
  [`BrowserSession`](../src/Starling.Engine/BrowserSession.cs) through the
  same service. Keep one-shot PNG export and [render limits](../src/Starling.Engine/RenderLimits.cs).
  Scope leases across every error return and budget checkpoint.
- Replace `PageSession.RenderAsync` and the session-wide `NeedsRenderAsync` with
  [per-output acquisition](rendering.md#expose-typed-frames-to-hosts).
  Keep `GetFrameSizeAsync` free of paint. Preserve manual and wall clocks,
  `AdvanceAsync`, input coordinates, caret timing, pickers and overlay scrollbars.
- Replace `LoadFrame` with an optional per-output preview. Pin the first
  scene before deferred scripts or images change it. Preserve the navigation
  handoff, stop and cancellation points. A preview must not acknowledge the
  final document. Invalidate abandoned previews and redraw any surviving page.
  For the native callback, reserve CPU export capacity and pause navigation
  at the first scene. Deliver the callback outside the session lock before
  resuming navigation. Keep `starling_stop` callable during the callback.
  Check callback replacement and destruction during an active load.
- Keep viewport capture available without an output. A timed full-page
  export keeps the existing 30,000 CSS pixel height cap and separate layout.
  Use explicit snapshot exports for [PNG](../src/Starling.Paint/PngOutput.cs),
  comparisons and golden tests. Exercise both native frame functions with
  undersized buffers before a successful render.

### Hosts and tools

| Consumer | Required change or preserved boundary |
|---|---|
| [Avalonia](../samples/AvaloniaBrowser), [Uno](../samples/UnoBrowser), [MAUI](../samples/MauiBrowser), [Goo](../samples/GooBrowser) | Convert bitmap events to leased delivery. Dispose discarded dispatcher work. Respect destination stride. Retain through Skia or Core Graphics release callbacks. Keep owned premultiplied copies where required. |
| [C interface](../src/Starling.Native/starling.h) and [C host](../samples/NativeHost) | Preserve the application binary interface. Keep `starling_needs_render` a cheap query. Check page and plugin buffer capacity before acquisition. Keep dimensions, errors and dirty state on short buffers. Accept only after successful RGBA copy. Pin callback bytes only during the call. Drain callbacks on replacement and destruction. |
| [Native plugins](../src/Starling.Native/NativePlugin.cs), [UI](../src/Starling.Ui/UiView.Paint.cs) and WebAssembly widgets | Use standalone list submission for draw and widget plugins. Preserve module contracts and plugin buffer exports. Test both plugin types. |
| [Swift](../samples/SwiftHost), [GPUI](../samples/GpuiHost), [ImGui](../samples/ImGuiHost) | Keep explicit CPU adapters for Core Graphics, BGRA conversion and OpenGL upload. For direct texture sharing, add versioned native acquisition, retain, release, ready and completion operations with device-specific views. Cover page, load and plugin frames. Never reinterpret existing byte pointers. |
| [Terminal](../src/Starling.Headless/Browse/PageDriver.cs) and [CLI](../src/Starling.Headless/Program.cs) | Preserve frame sequences, cropping and scrollbars. Keep owned rows or a lease through terminal strip comparisons, inline encoding and shared-memory writes. |
| [MCP screenshots](../src/Starling.Mcp.Browser/BrowserTools.cs) and [IPC](../src/Starling.Ipc/IpcContracts.cs) | Export pixels and CSS geometry from the same scene. Keep pending display changes intact. Preserve the serialized `FrameReady` blob contract. Never serialize process-local handles. |
| [SiteDemo](../samples/SiteDemo/Starling.Paint/Starling.Paint.csproj) | Replace `EditBackendForWasm` and `CompileBackendForWasm` source rewriting with CPU-only source selection. Use the portable `pixels.AsSpan()` overload in shared CPU code. Verify the net10.0-netwasm build and [owned byte array](../samples/SiteDemo/StarlingDemo/Entry.cs) used by JavaScript `ImageData`. |
| [Benchmarks](../bench/README.md) and [page replay](../bench/Starling.PageReplay/PageRun.cs) | Migrate direct backend constructors, first paint, interaction and animation runs. Measure export separately. Retain the exact frame for pixel checks and saved images. |
| [Package](../src/Starling.Package/Starling.Package.csproj) and [release settings](../.github/workflows/pack.yml) | Verify module bundling, imported Paint dependencies, license boundaries, native assets, trimming and ahead-of-time builds. Update package descriptions, README, embedding, host, CLI, MCP, sample and site guides at cutover. |

## Verify the migration

Use the [test guide](../tests/README.md), [build instructions](development.md)
and [benchmarks](../bench/README.md). Record the same inputs and results
before and after each step. Count every defined case, including unsupported,
failed, skipped and missing corpus cases. Preserve existing tolerances and
passing counts. Record failures by case. Keep known gaps separate from
regressions.

| Check | Extend these tests and require this result |
|---|---|
| Boundaries | Extend [`NeutralSeamTests`](../tests/Starling.Paint.Tests/Architecture/NeutralSeamTests.cs) and [`NeutralStubProofTests`](../tests/Starling.Paint.Tests/Architecture/NeutralStubProofTests.cs). Check all contract namespaces and generic members. Fail on concrete graphics types, mandatory pixel buffers or backend switches in shared code. Check command coverage against the concrete types and enum values. |
| Pixels | Compare unchanged CPU fixtures byte for byte where deterministic. Run Paint goldens, filters, masks, blending, shadows, transforms, text, gradients, SVG and `ResvgCorpusTests`. Compare full and incremental results for every frame in `RetainedFrameRepaintTests` and `RetainedPageAgreementTests`. |
| Image lifetime | Run Common image and budget tests, Codecs, Bindings canvas and pixel budget tests, `CanvasRasterizerTests`, `InlineSvgRepaintTests`, `SvgImageRasterTests`, `CanvasFrameTests`, `EngineIFrameRenderTests` and `PageSessionFrameRenderTests`. Verify early close, eviction, transfer and realm teardown. |
| Delivery | Extend `PageSessionFrameTests`, `PageSessionLoadFrameTests`, `PageSessionStopTests`, `PageSessionFrameLimitTests` and `PageMcpServerTests`. Exercise manual and live clocks, preview rollback, captures between acquire and accept, and a host with no output. |
| Races | Use deterministic fake queues and completion signals. Rotate stale slots, skip frames, reverse completions, cancel before and after submission, exhaust slots, fail partial writes, resize, navigate, lose a device and dispose with outstanding leases. Assert no stale delivery, deadlock, leaked charge or premature reuse. |
| Distribution | Run the full solution and relevant external corpora. Include Native, UI, Headless, IPC, MCP, Avalonia and end-to-end tests. Build hosts outside the solution, run the C host against the native library, consume packed artifacts and run [the MCP package check](../tools/check-mcp-browser-package.sh). Use [Aspire sites](development.md#run-a-demo-through-http) for demo checks. |

### Prove composition works without CPU access

Use an opaque test device that records reads, writes and lifetimes. Reject
any attempt to access pixels outside an explicit import or export. Render
a parent with a filtered child containing a changing SVG, a canvas pattern
and a transferred offscreen bitmap. Add a mask, backdrop and split plane.
Keep frame A while changing scale and removing the child. Deliver B to a
second output. Verify both resource histories. Repeat on a pixel-capable
device and export A after B. Check that A has its original contents.

With all presentation slots held, run a script that draws, reads pixels
and encodes a canvas. It must complete without a UI callback or a free
display slot. Check that a tainted read fails before a transfer starts.

### Qualify each device and host

Record backend, device, driver, host, format, scale, scene and transfer
reason. Use [structured telemetry](development.md#inspect-runtime-telemetry)
and a device trace. Measure cold and warm frame time, allocations, peak
resident bytes, waits, copies, uploads, readbacks and missed frames.

- Require zero device-to-CPU transfers for ordinary composition and
  presentation, including intermediate passes. Count script reads, explicit
  exports, decoder uploads, device-local copies and host transfers separately.
- Require no full-frame allocation or copy to lease an unchanged retained
  image. Check stable memory use under sustained animation and slow hosts.
- Compare supported visual cases with the CPU reference. Test nontrivial
  stride, transparency, color conversion, fractional scale, oversized targets,
  multiple frames in flight, device loss and recovery. Verify both leased
  texture sampling and a one-use host target.
- Publish the passing combinations and unresolved failures. An opaque
  backend can prove that the contract permits rendering without pixel access.
  Only hardware evidence can establish the transfers a real integration uses.
