# WebGL

Starling implements the WebGL 1.0 `WebGLRenderingContext` on the CPU. `getContext("webgl")` (or `"experimental-webgl"`) on a `<canvas>` or an `OffscreenCanvas` returns a context whose shaders compile to managed code. The drawing buffer is a Starling bitmap, so page paint, `toDataURL`, `toBlob`, `convertToBlob`, `transferToImageBitmap` and `drawImage` read it like a 2D canvas. The context uses no GPU and no native code.

`getContext("webgl2")` returns null.

## Extensions

`getSupportedExtensions()` lists the extensions below. `getExtension()` enables one and returns the same object on each call. Names match without regard to ASCII case. The extension interfaces have no global constructor, as `[LegacyNoInterfaceObject]` requires.

| Extension | Effect |
|---|---|
| `OES_standard_derivatives` | Fragment shaders with `#extension GL_OES_standard_derivatives : enable` can call `dFdx`, `dFdy` and `fwidth`. The `GL_OES_standard_derivatives` macro is defined after `getExtension`. `hint()` accepts `FRAGMENT_SHADER_DERIVATIVE_HINT_OES`. |
| `EXT_blend_minmax` | `blendEquation` and `blendEquationSeparate` accept `MIN_EXT` and `MAX_EXT`. |
| `OES_element_index_uint` | `drawElements` accepts `UNSIGNED_INT` indices. |
| `OES_vertex_array_object` | A vertex array object holds the attribute arrays, their divisors and the element array buffer. Current attribute values stay context state. `isVertexArrayOES` is true once an object has been bound. Deleting a buffer detaches it only from the bound vertex array. |
| `ANGLE_instanced_arrays` | `drawArraysInstancedANGLE` and `drawElementsInstancedANGLE` run the draw once per instance. An array with divisor n gives element floor(instance / n). An instanced draw needs an active attribute from an enabled array with divisor 0. The range checks cover the last instance of each instanced array. |

## What works

- Shaders: the GLSL ES 1.00 language with the WebGL 1.0 §6 limits. This covers the preprocessor, structures, arrays, user functions with `in`, `out` and `inout` parameters, the built-in functions of GLSL ES 1.00 §8 and `discard`. Loops must have the Appendix A form, so `while` and `do` do not compile. Fragment shaders must declare a float precision before they declare a float variable. Compile and link errors appear in the info logs.
- Programs: attribute locations, `bindAttribLocation`, varying and uniform matching across stages, active attribute and uniform queries, `getUniform`, and type and range checks on every `uniform*` call.
- Drawing: `drawArrays` and `drawElements` with all seven primitive modes, and 8-bit and 16-bit indices. Triangles use the top-left fill rule and perspective-correct varyings, and are clipped at the near plane. Lines are 1 pixel wide, and points are squares of up to 64 pixels.
- Per-fragment operations: scissor, stencil (front and back), depth, blending with every factor and equation, color masks, culling and polygon offset.
- Derivatives: a fragment shader that calls a derivative function, or that samples a texture whose minification and magnification filters differ, runs in aligned 2×2 pixel quads. Pixels of a quad that the primitive does not cover run as helper invocations and write nothing. A derivative is the difference across the quad's row or column. Implicit texture lookups use it to select the mipmap level (OpenGL ES 2.0 §3.7.7), plus any bias.
- Textures: 2D and cube maps in the `RGBA`, `RGB`, `ALPHA`, `LUMINANCE` and `LUMINANCE_ALPHA` formats with the unsigned byte and packed 16-bit types. Sources are `ArrayBufferView`s, `ImageData`, `<img>`, `<canvas>`, `ImageBitmap` and `OffscreenCanvas`, and the unpack flip, premultiply and alignment settings apply. The context also supports `texSubImage2D`, `copyTexImage2D`, `copyTexSubImage2D`, `generateMipmap`, wrap modes, nearest and linear filters, and the completeness rules for sides that are not a power of two. An incomplete texture samples as opaque black.
- Framebuffers: texture and renderbuffer attachments (`RGBA4`, `RGB565`, `RGB5_A1`, `DEPTH_COMPONENT16`, `STENCIL_INDEX8` and `DEPTH_STENCIL`), completeness checks and feedback-loop errors.
- Drawing buffer lifetime: with `preserveDrawingBuffer: false`, a draw or clear to the drawing buffer queues a presentation in the next rendering update of the page's event loop. The presentation keeps the frame for the page to paint and resets color, depth and stencil to their initial values. `readPixels`, `toDataURL`, `toBlob` and `drawImage` read the drawing buffer, so they see the cleared buffer after presentation. With `preserveDrawingBuffer: true`, and for an `OffscreenCanvas`, the buffer keeps its contents. The presented frame counts against the pixel budget; when it does not fit, the buffer is not cleared.
- Readback: `readPixels` with `RGBA` and `UNSIGNED_BYTE` into a `Uint8Array`, with `PACK_ALIGNMENT`. Pixels outside the framebuffer leave the destination unchanged.
- Errors: `getError` keeps the first error since the last call. An object from another context, a deleted object passed to a bind call, and the WebGL 1.0 §6 draw and upload checks give the specified errors.
- Images from another origin: `texImage2D` throws `SecurityError` for them, so a WebGL canvas never becomes unreadable.

The drawing buffer and every texture and renderbuffer image count against the page's canvas pixel budget. `getContext` returns null when the drawing buffer does not fit. An upload that does not fit records `OUT_OF_MEMORY`. A side longer than 4096 pixels shrinks to 4096 and keeps its aspect ratio.

## Limits

These differences from a GPU browser affect what a page renders:

- The renderer has no multisampling. `getContextAttributes().antialias` is false.
- The rendering update before a frame's animation callbacks stands for the compositing operation of WebGL 1.0 §2.2. A browser composites after those callbacks. So a task that runs between two frames still reads the last drawn frame, where a browser would read a cleared buffer.
- Lines shade one pixel at a time, so their derivatives are zero and their implicit lookups use the bias as the level of detail.
- A quad reruns its four invocations until the values passed to derivative functions stop changing, at most 4 times. A derivative of a derivative therefore stays exact, but a quad costs at least two shader runs per pixel.
- Derivatives in non-uniform control flow, and after a `discard` in one lane, are zero where a lane did not reach the call. GLSL ES leaves these values undefined.
- Lines are always 1 pixel wide. `ALIASED_LINE_WIDTH_RANGE` is `[1, 1]`.
- Color, depth and stencil keep 8-bit, float and 8-bit precision for every format. An `RGBA4` or `RGB565` target quantizes written colors to its bits, but depth does not quantize to 16 bits.
- Shaders compute in single-precision floats for every precision qualifier. `int` arithmetic is exact up to 2^24.
- The context is never lost, and it fires no context events.
- `drawingBufferStorage`, `drawingBufferColorSpace` and `unpackColorSpace` are not implemented. Video frames are not a texture source.
- Uniform and varying limits count whole vectors without packing.

## Code

The context and its compiler are in `src/Starling.Html/WebGL`. The script bindings are generated from `testdata/webref/idl/webgl1.idl`, the extension IDL files, and `tools/Starling.IdlGen/Data/interface-bindings/webgl.json`. `src/Starling.Bindings/WebGLBindings.cs` holds the hand-written members.

## Next steps

- Add `OES_texture_float` and the other texture format extensions that pages often require.
- WebGL 2.
