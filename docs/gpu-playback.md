# Connect a graphics device to Starling

Use `BrowserTexture<TTexture>.CreateGpu(width, height, options, host)` for a new framework. The host owns the graphics queue. Starling owns the page, render plan, pipelines, shader math, pass order and resource reuse. Check the [rendering differences](browser-textures.md#check-whether-the-gpu-path-fits-your-page) before choosing GPU playback.

## Implement two public interfaces

1. Implement [IBrowserGpuHost](../src/Starling.Engine/BrowserGpuDevice.cs). Call `BrowserGpuFrame.ValidateSize(width, height)` and check the device limit before allocating an RGBA8 renderable and sampleable output. The host exposes its framework wrapper as `Texture`. The browser takes ownership on success. Dispose the host yourself if creation fails.
2. Implement `IBrowserGpuDevice<T>` for your native handle type. It can differ from the public texture type. Create one `BrowserGpuPlayback<T>` per output generation. Validate the format, pipeline, two texture samplers and eight four-component parameters before drawing. Report the device's maximum 2D texture dimension.
3. In `SubmitAsync`, switch to the device thread. Check the output dimensions against `frame.Width` and `frame.Height`. Call `playback.Render(frame, outputHandle)` once. Complete the task only when the queue accepts all work. The frame is borrowed until then. Never wait for the page from a device callback.
4. In `Upload`, copy RGBA8 bytes unchanged before returning. Starling premultiplies decoded images and stores glyph coverage in alpha. `CreateTarget` creates a renderable and sampleable temporary of the requested dimensions. Use UNorm views for all playback resources. Convert the completed page for linear sampling only at the output boundary. Preserve contents between passes. `Release` retires a handle after its last GPU use.
5. `Begin` binds the target. Clear the whole target when the color is present. Otherwise load it. `Draw` binds the two supplied handles with linear clamp sampling. Draw the rectangle in parameter zero with top-left pixel coordinates and local UVs from zero to one. Use premultiplied source-over: source factor one, destination factor one minus source alpha for both RGB and alpha. `End` must tolerate a failed `Begin`, unbind the attachment and allow sampling.

`Draw` receives a `BrowserGpuPipeline` before the texture handles. Bind that program on each change, including changes within a pass. Treat parameters after the draw rectangle as opaque. Ship the adapter and generated shaders with the matching engine version. The pipeline set and parameter layout can change between versions.

For GLSL 450, use `BrowserGpuShaders.Vertex` and `BrowserGpuShaders.Fragment(pipeline)` with a fullscreen triangle and a scissor at parameter zero.

For another shading language, add a container to the [offline shader generator](../tools/GpuShaders/README.md). Keep the common expressions. Do not dispatch on CSS or operation numbers in a host. See [Godot](../src/Starling.Hosting.Godot/GpuTarget.cs) for render-thread submission and [Stride](../src/Starling.Hosting.Stride/GraphicsContextExtensions.cs) for recording on a caller-owned command list.

## Keep one ordered submission in flight

`UpdateAsync` permits one pending submission. Busy or unchanged calls return false. A successful update makes the texture available to later draws on the same queue. It is not a GPU fence. Order prior readers before the next write, or wait for their fence. If your API does not defer destruction, wait for completion before the next update. Do not retain handles beyond reset or disposal.

Starling redraws the output on every changed frame. Preserve scratch pixels between submissions until `Release`. Starling can skip a scratch pass when it still owns the same target and only that pass writes it. The clear color, draw order, pipelines, parameters and both inputs must match the previous frame. Inputs must be the same immutable sources or earlier layers that Starling also reused. Starling redraws passes that load existing pixels, share a target or sample the output, and all their consumers.

Starling retires sources that leave the frame and reuses equal-sized targets after the last ordered read. It reserves sources and targets before the first pass. Each axis is limited to the smaller of 16,384 pixels and the device limit. The playback output, all source pixels together and all scratch targets together each have a separate 128 MiB RGBA8 limit. A frame may use 16,384 sources, 128 scratch targets, 65,536 plan passes and 65,536 draws. These limits exclude driver overhead, glyph shaping, CPU copies, presentation conversions and resources awaiting a fence.

The bundled hosts rely on framework retirement. Finish recording and submit all readers before the next update. No manual fence is needed for ordinary updates on the same queue.

- MonoGame DesktopGL [queues deletions until presentation](https://github.com/MonoGame/MonoGame/blob/76ed1c24f7dbe91421023c553978fa723548b22a/MonoGame.Framework/Platform/Graphics/GraphicsDevice.OpenGL.cs#L609-L629). Keep presenting frames. OpenGL retains objects used by pending commands.
- Godot [waits for the frame fence before releasing native objects](https://github.com/godotengine/godot/blob/6b1d9928daae3867beddb1110a99468b4b09cf34/servers/rendering/rendering_device.cpp#L8305-L8334).
- Stride Vulkan [queues native texture resources](https://github.com/stride3d/stride/blob/77eebe50bd887f8188d13854ff703ab26dcc50c7/sources/engine/Stride.Graphics/Vulkan/Texture.Vulkan.cs#L457-L506). Its [collector checks the frame fence](https://github.com/stride3d/stride/blob/77eebe50bd887f8188d13854ff703ab26dcc50c7/sources/engine/Stride.Graphics/Vulkan/GraphicsDevice.Vulkan.cs#L1458-L1486). Call `End` after submission when managing frames yourself.

## Recover from errors

Throw on failed allocation or recording. Release partially created objects. Stop sampling after a recording failure because the output may contain a partial frame. Discard or drain the failed commands before retrying. Starling leaves the version pending and replaces uploads and scratch targets on retry. If submission fails after `Render` returns, invalidate the host resources and replace playback before retrying. If a caller discards an accepted command list, call `ResetAsync` before the next update.

Report device loss through `IsLost`. Stop using invalid handles. On `ResetAsync`, replace the output and playback object. Return a new `Texture` instance even when the dimensions stay the same. Starling uses object identity to detect replacement if retirement fails. Dispose the old resources on their owning queue. Release the output yourself: playback owns only its uploaded sources and scratch targets. A new graphics device requires a new browser. See [resize and disposal](browser-textures.md#send-input-and-release-the-texture).
