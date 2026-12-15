# WebGL

Starling implements the WebGL 1.0 `WebGLRenderingContext` on the CPU. `getContext("webgl")` (or `"experimental-webgl"`) on a `<canvas>` or an `OffscreenCanvas` returns a context whose shaders compile to managed code. The drawing buffer is a Starling bitmap, so page paint, `toDataURL`, `toBlob`, `convertToBlob`, `transferToImageBitmap` and `drawImage` read it like a 2D canvas. The context uses no GPU and no native code.

`getContext("webgl2")` returns null. `getSupportedExtensions()` returns an empty list, and `getExtension()` returns null.

## What works

- Shaders: the GLSL ES 1.00 language with the WebGL 1.0 §6 limits. This covers the preprocessor, structures, arrays, user functions with `in`, `out` and `inout` parameters, the built-in functions of GLSL ES 1.00 §8 and `discard`. Loops must have the Appendix A form, so `while` and `do` do not compile. Fragment shaders must declare a float precision before they declare a float variable. Compile and link errors appear in the info logs.
- Programs: attribute locations, `bindAttribLocation`, varying and uniform matching across stages, active attribute and uniform queries, `getUniform`, and type and range checks on every `uniform*` call.
- Drawing: `drawArrays` and `drawElements` with all seven primitive modes, and 8-bit and 16-bit indices. Triangles use the top-left fill rule and perspective-correct varyings, and are clipped at the near plane. Lines are 1 pixel wide, and points are squares of up to 64 pixels.
- Per-fragment operations: scissor, stencil (front and back), depth, blending with every factor and equation, color masks, culling and polygon offset.
- Textures: 2D and cube maps in the `RGBA`, `RGB`, `ALPHA`, `LUMINANCE` and `LUMINANCE_ALPHA` formats with the unsigned byte and packed 16-bit types. Sources are `ArrayBufferView`s, `ImageData`, `<img>`, `<canvas>`, `ImageBitmap` and `OffscreenCanvas`, and the unpack flip, premultiply and alignment settings apply. The context also supports `texSubImage2D`, `copyTexImage2D`, `copyTexSubImage2D`, `generateMipmap`, wrap modes, nearest and linear filters, and the completeness rules for sides that are not a power of two. An incomplete texture samples as opaque black.
- Framebuffers: texture and renderbuffer attachments (`RGBA4`, `RGB565`, `RGB5_A1`, `DEPTH_COMPONENT16`, `STENCIL_INDEX8` and `DEPTH_STENCIL`), completeness checks and feedback-loop errors.
- Readback: `readPixels` with `RGBA` and `UNSIGNED_BYTE` into a `Uint8Array`, with `PACK_ALIGNMENT`. Pixels outside the framebuffer leave the destination unchanged.
- Errors: `getError` keeps the first error since the last call. An object from another context, a deleted object passed to a bind call, and the WebGL 1.0 §6 draw and upload checks give the specified errors.
- Images from another origin: `texImage2D` throws `SecurityError` for them, so a WebGL canvas never becomes unreadable.

The drawing buffer and every texture and renderbuffer image count against the page's canvas pixel budget. `getContext` returns null when the drawing buffer does not fit. An upload that does not fit records `OUT_OF_MEMORY`. A side longer than 4096 pixels shrinks to 4096 and keeps its aspect ratio.

## Limits

These differences from a GPU browser affect what a page renders:

- The renderer has no multisampling. `getContextAttributes().antialias` is false.
- The drawing buffer is not cleared after the page paints. A page that relies on `preserveDrawingBuffer: false` to see a cleared buffer sees its last frame.
- A fragment shader runs one pixel at a time, so it has no screen-space derivatives. Minification uses the base level unless a shader passes a bias, and the Lod forms of the texture functions are the only way to select another level.
- Lines are always 1 pixel wide. `ALIASED_LINE_WIDTH_RANGE` is `[1, 1]`.
- Color, depth and stencil keep 8-bit, float and 8-bit precision for every format. An `RGBA4` or `RGB565` target quantizes written colors to its bits, but depth does not quantize to 16 bits.
- Shaders compute in single-precision floats for every precision qualifier. `int` arithmetic is exact up to 2^24.
- The context is never lost, and it fires no context events.
- `drawingBufferStorage`, `drawingBufferColorSpace` and `unpackColorSpace` are not implemented. Video frames are not a texture source.
- Uniform and varying limits count whole vectors without packing.

## Code

The context and its compiler are in `src/Starling.Html/WebGL`. The script bindings are generated from `testdata/webref/idl/webgl1.idl` and `tools/Starling.IdlGen/Data/interface-bindings/webgl.json`. `src/Starling.Bindings/WebGLBindings.cs` holds the hand-written members.

## Next steps

- Shade fragments in 2×2 quads to give derivatives, mipmap level selection and `OES_standard_derivatives`.
- Add the extensions that pages most often require, such as `OES_texture_float`, `OES_element_index_uint`, `ANGLE_instanced_arrays` and `OES_vertex_array_object`.
- Clear the drawing buffer after paint when `preserveDrawingBuffer` is false.
- WebGL 2.
