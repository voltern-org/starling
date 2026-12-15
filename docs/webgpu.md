# WebGPU in pages

Pages can detect WebGPU, but Starling gives them no adapter. `navigator.gpu.requestAdapter()` always resolves with `null`, so a page takes its "WebGPU unavailable" path, as in a browser without a usable GPU.

The [WebGPU specification](https://gpuweb.github.io/gpuweb/) permits that answer in §4.2 `requestAdapter()`. Starling cannot return an adapter. §4.2.1 Adapter Capability Guarantees requires every adapter to support compressed textures, and its devices must accept WGSL shaders and pipelines. Starling has none of these, and `forceFallbackAdapter: true` does not change the answer. The ImageSharp WebGPU paint backend draws pages and does not supply a script adapter.

## What a secure page gets

All WebGPU interfaces are `[SecureContext]`. A page or dedicated worker that is not a secure context has none of them. [Page sessions](page-session.md#origins-and-storage) define a secure context.

| Member | Behavior |
|---|---|
| `navigator.gpu` | One `GPU` object for each `Navigator` and `WorkerNavigator` |
| `GPU.requestAdapter(options)` | Converts `options`, then resolves with `null` in a later task. An invalid `powerPreference` or a throwing getter rejects the promise. |
| `GPU.getPreferredCanvasFormat()` | `"rgba8unorm"`, the byte order of Starling's canvas pixels |
| `GPU.wgslLanguageFeatures` | An empty read-only set |
| `GPUBufferUsage`, `GPUMapMode`, `GPUTextureUsage`, `GPUShaderStage`, `GPUColorWrite` | Namespaces with the specified flag constants |
| `GPUValidationError`, `GPUOutOfMemoryError`, `GPUInternalError` | Construct from a message. `GPUError` is their base and has no constructor. |
| `GPUUncapturedErrorEvent` | Constructs from a type and an init dictionary with a required `error` |

## What pages do not get

- Interfaces that need an adapter: `GPUAdapter`, `GPUDevice`, `GPUBuffer`, `GPUQueue`, textures, shaders, pipelines, command encoders and query sets. Their names are absent from the global object.
- `canvas.getContext("webgpu")` returns `null`. `GPUCanvasContext` is absent.
- `GPUPipelineError`, `GPUCompilationInfo` and `GPUCompilationMessage`.

The script surface comes from the pinned `testdata/webref/idl/webgpu.idl` and the `WebGpu` group of the [binding generator](../tools/Starling.IdlGen/README.md).
