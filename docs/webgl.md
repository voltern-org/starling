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
| `OES_texture_float` | `texImage2D` and `texSubImage2D` accept `FLOAT` with a `Float32Array` or a DOM source. Float texels keep their values unclamped. A float texture filters only with `NEAREST` or `NEAREST_MIPMAP_NEAREST`; with another filter it is incomplete. An `RGBA` float texture is a complete color attachment. Shader output into it is not clamped, and `readPixels` reads it as `RGBA` `FLOAT` into a `Float32Array`. Enabling it also enables `WEBGL_color_buffer_float` and `EXT_float_blend`. |
| `OES_texture_float_linear` | Float textures accept every filter. |
| `WEBGL_color_buffer_float` | `renderbufferStorage` accepts `RGBA32F_EXT`. `clearColor` and `blendColor` keep values outside [0, 1]; a fixed-point buffer clamps them when it uses them. `getFramebufferAttachmentParameter` answers `FRAMEBUFFER_ATTACHMENT_COMPONENT_TYPE_EXT` with `FLOAT` or `UNSIGNED_NORMALIZED_EXT`. |
| `EXT_float_blend` | Draws blend into 32-bit float color buffers without clamping. Without it, such a draw records `INVALID_OPERATION`. |
| `OES_texture_half_float` | `texImage2D` and `texSubImage2D` accept `HALF_FLOAT_OES` with a `Uint16Array` or a DOM source. Texels, render output, clears and blends into half-float images round to half precision. Filtering follows the float texture rule. Enabling it also enables `EXT_color_buffer_half_float`. |
| `OES_texture_half_float_linear` | Half-float textures accept every filter. |
| `EXT_color_buffer_half_float` | `renderbufferStorage` accepts `RGBA16F_EXT` and `RGB16F_EXT`, and an `RGBA` half-float texture is a complete color attachment. Blending into them needs no other extension. The color clamping rules of `WEBGL_color_buffer_float` apply. |
| `WEBGL_depth_texture` | `texImage2D` accepts `DEPTH_COMPONENT` with `UNSIGNED_SHORT` or `UNSIGNED_INT`, and `DEPTH_STENCIL` with `UNSIGNED_INT_24_8_WEBGL`, for level 0 of a 2D texture with null pixels. Such a texture is a complete `DEPTH_ATTACHMENT` or `DEPTH_STENCIL_ATTACHMENT`. Sampling returns the depth in red, green and blue, and 1 in alpha. Sub-image uploads, copies and `generateMipmap` record `INVALID_OPERATION` for it. A `DEPTH_STENCIL` attachment reports 24 `DEPTH_BITS`. |
| `EXT_texture_filter_anisotropic` | `texParameterf` and `texParameteri` accept `TEXTURE_MAX_ANISOTROPY_EXT` from 1, and `MAX_TEXTURE_MAX_ANISOTROPY_EXT` is 16. An implicit lookup with a value above 1 takes up to that many samples along the longer axis of the pixel's footprint, and selects the level from the footprint length divided by the sample count. |
| `EXT_shader_texture_lod` | Fragment shaders with `#extension GL_EXT_shader_texture_lod : enable` can call `texture2DLodEXT`, `texture2DProjLodEXT`, `textureCubeLodEXT`, `texture2DGradEXT`, `texture2DProjGradEXT` and `textureCubeGradEXT`. A gradient lookup selects its level, and its anisotropic samples, from the given gradients as an implicit lookup does from the quad's. The `GL_EXT_shader_texture_lod` macro is defined after `getExtension`. |
| `EXT_frag_depth` | Fragment shaders with `#extension GL_EXT_frag_depth : enable` can write `gl_FragDepthEXT`. The depth test and depth write use its value clamped to [0, 1]; a fragment that does not write it keeps its own depth. The `GL_EXT_frag_depth` macro is defined after `getExtension`. |
| `WEBGL_draw_buffers` | Framebuffers accept `COLOR_ATTACHMENT1_WEBGL` to `COLOR_ATTACHMENT3_WEBGL`; `MAX_DRAW_BUFFERS_WEBGL` and `MAX_COLOR_ATTACHMENTS_WEBGL` are 4. `drawBuffersWEBGL` selects the draw buffers with the EXT_draw_buffers errors. With `#extension GL_EXT_draw_buffers`, `gl_FragData` has 4 elements and draw buffer i takes `gl_FragData[i]`; a shader that writes `gl_FragColor` sends it to every draw buffer. Without the directive, a draw with more than one draw buffer and a color mask that writes records `INVALID_OPERATION`. Clears write every draw buffer. One image at two color attachment points makes the framebuffer `FRAMEBUFFER_UNSUPPORTED`. `gl_MaxDrawBuffers` is 4 in shaders compiled after `getExtension`. |
| `EXT_sRGB` | `texImage2D` accepts `SRGB_EXT` and `SRGB_ALPHA_EXT` with `UNSIGNED_BYTE`, and `renderbufferStorage` accepts `SRGB8_ALPHA8_EXT`. Sampling linearizes red, green and blue of each texel before filtering. Draws, blends and clears into an `SRGB_ALPHA_EXT` texture or `SRGB8_ALPHA8_EXT` renderbuffer read the destination as linear and store the sRGB encoding; `readPixels` returns the stored bytes. An `SRGB_EXT` texture is not a complete color attachment. `getFramebufferAttachmentParameter` answers `FRAMEBUFFER_ATTACHMENT_COLOR_ENCODING_EXT` with `SRGB_EXT` or `LINEAR`. `generateMipmap` on an sRGB texture, `copyTexImage2D` to an sRGB format and copies between sRGB and linear images record errors. |
| `WEBGL_compressed_texture_s3tc` and `WEBGL_compressed_texture_s3tc_srgb` | `compressedTexImage2D` and `compressedTexSubImage2D` accept the four DXT1, DXT3 and DXT5 formats of each extension, with the byte length, block size and sub-image alignment errors of each extension. The context decodes the blocks to 8-bit RGBA when they are specified, so sampling and filtering are the same as for an `RGBA` texture. `RGB_DXT1` stays opaque where `RGBA_DXT1` decodes its three-color code 3 as transparent black. The sRGB formats linearize each texel before filtering, as `EXT_sRGB` textures do. `COMPRESSED_TEXTURE_FORMATS` lists the formats of the enabled extensions. A compressed texture is not a color attachment, a copy target or a `generateMipmap` target. |
| `KHR_parallel_shader_compile` | `getShaderParameter` and `getProgramParameter` answer `COMPLETION_STATUS_KHR` with true, because `compileShader` and `linkProgram` finish before they return. `MAX_SHADER_COMPILER_THREADS_KHR` and `maxShaderCompilerThreadsKHR` are not supported, as the extension specifies. |
| `ANGLE_instanced_arrays` | `drawArraysInstancedANGLE` and `drawElementsInstancedANGLE` run the draw once per instance. An array with divisor n gives element floor(instance / n). An instanced draw needs an active attribute from an enabled array with divisor 0. The range checks cover the last instance of each instanced array. |

## What works

- Shaders: the GLSL ES 1.00 language with the WebGL 1.0 §6 limits. This covers the preprocessor, structures, arrays, user functions with `in`, `out` and `inout` parameters, the built-in functions of GLSL ES 1.00 §8 and `discard`. Loops must have the Appendix A form, so `while` and `do` do not compile. Fragment shaders must declare a float precision before they declare a float variable. Compile and link errors appear in the info logs.
- Programs: attribute locations, `bindAttribLocation`, varying and uniform matching across stages, active attribute and uniform queries, `getUniform`, and type and range checks on every `uniform*` call.
- Drawing: `drawArrays` and `drawElements` with all seven primitive modes, and 8-bit and 16-bit indices. Triangles use the top-left fill rule and perspective-correct varyings, and are clipped at the near plane. Starling clips lines at both the near and far planes. Lines are 1 pixel wide, and points are squares of up to 64 pixels. A triangle or point whose bounds cover at least 4096 pixels shades in bands of quad rows, one band per processor core, up to 8; the result does not depend on the number of bands.
- Per-fragment operations: scissor, stencil (front and back), depth, blending with every factor and equation, color masks, culling and polygon offset.
- Derivatives: a fragment shader that calls a derivative function, or that samples a texture whose minification and magnification filters differ, runs in aligned 2×2 pixel quads. Pixels of a quad that the primitive does not cover run as helper invocations and write nothing. A derivative is the difference across the quad's row or column. Implicit texture lookups use it to select the mipmap level (OpenGL ES 2.0 §3.7.7), plus any bias.
- Textures: 2D and cube maps in the `RGBA`, `RGB`, `ALPHA`, `LUMINANCE` and `LUMINANCE_ALPHA` formats with the unsigned byte and packed 16-bit types. Sources are `ArrayBufferView`s, `ImageData`, `<img>`, `<canvas>`, `<video>`, `ImageBitmap` and `OffscreenCanvas`. Both `texImage2D` and `texSubImage2D` read the current video frame, even while the poster shows. The unpack flip, premultiply and alignment settings apply. The context also supports `copyTexImage2D`, `copyTexSubImage2D`, `generateMipmap`, wrap modes, nearest and linear filters, and the completeness rules for sides that are not a power of two. An incomplete texture samples as opaque black.
- Framebuffers: texture and renderbuffer attachments (`RGBA4`, `RGB565`, `RGB5_A1`, `DEPTH_COMPONENT16`, `STENCIL_INDEX8` and `DEPTH_STENCIL`), completeness checks and feedback-loop errors. A framebuffer without a color attachment takes depth and stencil writes.
- `drawingBufferFormat` starts as `RGBA8`, or `RGB8` with `alpha: false`. `drawingBufferStorage` replaces the buffer without changing canvas attributes. It accepts `RGBA8`, `SRGB8_ALPHA8_EXT` with `EXT_sRGB`, and `RGBA16F_EXT` with `EXT_color_buffer_half_float`. Resizing preserves the format. With `alpha: false` it reports `INVALID_OPERATION`. A side above 4096 gives `INVALID_VALUE`.
- Drawing buffer lifetime: with `preserveDrawingBuffer: false`, a draw or clear to the drawing buffer queues a presentation in the next rendering update of the page's event loop. The presentation keeps the frame for the page to paint and resets color, depth and stencil to their initial values. `readPixels`, `toDataURL`, `toBlob` and `drawImage` read the drawing buffer, so they see the cleared buffer after presentation. With `preserveDrawingBuffer: true`, and for an `OffscreenCanvas`, the buffer keeps its contents. The presented frame counts against the pixel budget; when it does not fit, the buffer is not cleared.
- Readback: `readPixels` with `RGBA` and `UNSIGNED_BYTE` into a `Uint8Array`, with `PACK_ALIGNMENT`. Pixels outside the framebuffer leave the destination unchanged. A framebuffer object reads `COLOR_ATTACHMENT0`.
- Errors: `getError` keeps the first error since the last call. An object from another context, a deleted object passed to a bind call, and the WebGL 1.0 §6 draw and upload checks give the specified errors.
- Images from another origin: `texImage2D` throws `SecurityError` for them, so a WebGL canvas never becomes unreadable.

The drawing buffer and every texture and renderbuffer image count against the page's canvas pixel budget. `getContext` returns null when the drawing buffer does not fit. An upload that does not fit records `OUT_OF_MEMORY`. If `drawingBufferStorage` cannot allocate the replacement, it reports `OUT_OF_MEMORY` and keeps the previous buffer. A side longer than 4096 pixels shrinks to 4096 and keeps its aspect ratio.

## Limits

These differences from a GPU browser affect what a page renders:

- The renderer has no multisampling. `getContextAttributes().antialias` is false.
- The rendering update before a frame's animation callbacks stands for the compositing operation of WebGL 1.0 §2.2. A browser composites after those callbacks. So a task that runs between two frames still reads the last drawn frame, where a browser would read a cleared buffer.
- Lines shade one pixel at a time, so their derivatives are zero and their implicit lookups use the bias as the level of detail.
- A quad reruns its four invocations until the values passed to derivative functions stop changing, at most 4 times. A derivative of a derivative therefore stays exact, but a quad costs at least two shader runs per pixel.
- Derivatives in non-uniform control flow, and after a `discard` in one lane, are zero where a lane did not reach the call. GLSL ES leaves these values undefined.
- Lines are always 1 pixel wide. `ALIASED_LINE_WIDTH_RANGE` is `[1, 1]`.
- Color, depth and stencil keep 8-bit, float and 8-bit precision for every format. An `RGBA4` or `RGB565` target quantizes written colors to its bits, but depth does not quantize to 16 bits, also in a depth texture.
- Shaders compute in single-precision floats for every precision qualifier. `int` arithmetic is exact up to 2^24.
- Shaders run as trees of managed closures, one operation at a time. A heavy pass is slow: in a Release build on 4 cores, the three.js r149 `PMREMGenerator` takes about 8 seconds, where a GPU browser takes milliseconds.
- The context is never lost, and it fires no context events.
- Paint cannot convert between color spaces. The context omits `drawingBufferColorSpace` and `unpackColorSpace`.
- Uniform and varying limits count whole vectors without packing.
- Float and half-float images are stored as 32-bit floats; half-float images round each written value to half precision. `copyTexImage2D` and `copyTexSubImage2D` record `INVALID_OPERATION` when the source or target is a float image. An `RGB` float or half-float texture is not a complete color attachment. `readPixels` reads float buffers only as `RGBA` `FLOAT`.

## Code

The context and its compiler are in `src/Starling.Html/WebGL`. The script bindings are generated from `testdata/webref/idl/webgl1.idl`, the extension IDL files, and `tools/Starling.IdlGen/Data/interface-bindings/webgl.json`. `src/Starling.Bindings/WebGLBindings.cs` holds the hand-written members.

## Next steps

- Add the other extensions that pages often require. `WEBGL_compressed_texture_etc` stays unsupported: Khronos revision 7 says an implementation that decompresses the formats should not advertise it.
- WebGL 2.
