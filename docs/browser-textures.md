# Draw a page as a texture

Use `BrowserTexture<TTexture>` to display a live page in a game. The browser owns the page and keeps one texture across frames and navigations.

Choose the rendering path when you create the browser:

| Page content | Factory | What the adapter uploads |
|---|---|---|
| General pages | `CreateBrowserTexture` | A full CPU bitmap for each new frame version |
| Direct GPU playback | `CreateGpuBrowserTexture` or Godot’s `CreateGpuBrowserTextureAsync` | Glyph masks, decoded images, gradient ramps and a white pixel for solid fills, or a full bitmap on fallback |

## Check whether the GPU path fits your page

Starling draws into a framework texture. The GPU path handles scaled and transformed layers, projected planes, clipped paths, borders, text, shadows, raster and vector images, tiled gradients, masks, blends and filter chains. It compiles nested documents into GPU passes.

CPU paint remains the reference. GPU antialiasing, resampling, blur, color rounding and projected edges can differ. Check your page on the target device. Complex paths and large groups can exceed the [playback limits](gpu-playback.md#keep-one-ordered-submission-in-flight).

When the GPU compiler rejects an operation or exceeds a compilation limit, Starling paints the same frame on the CPU. It clears the output and draws the full bitmap into the existing texture. The page stays live. Starling tries direct playback again for each changed frame.

Fallback still requires a working graphics device and an output within the size limits. `UpdateAsync` reports CPU paint, upload and device errors. See [error recovery](gpu-playback.md#recover-from-errors).

The CPU shapes text, rasterizes individual glyphs, decodes images, prepares path geometry and samples gradient colors into one-dimensional ramps. Starling reuses visible glyph and image textures. A score change can require just one new glyph upload.

Starling renders SVG and nested documents with GPU passes. Other `VectorImage` implementations supply pixels through `Rasterize`. Starling uploads that source image at the transformed device size, subject to the image limits.

Starling compiles the complete plan before submission. [Shared GPU playback](gpu-playback.md) orders passes, assigns temporary textures and supplies shader parameters. The adapters bind resources and synchronize access. No adapter reads back the page or uploads CPU-rendered layers on this path.

For native Vulkan or Metal texture sharing, see the [Vello examples](rendering.md).

## Install one adapter

Target `net11.0`. Follow the package link for the draw loop, blend mode and disposal steps.

| Package | Framework | CPU texture | GPU texture |
|---|---|---|---|
| [Starling.Hosting.MonoGame](../src/Starling.Hosting.MonoGame/README.md) | DesktopGL 3.8.6.1 | `Texture2D` | `RenderTarget2D` exposed as `Texture2D` |
| [Starling.Hosting.Godot](../src/Starling.Hosting.Godot/README.md) | Godot 4.8 .NET | `ImageTexture` | `Texture2Drd` on Forward+ or Mobile |
| [Starling.Hosting.Stride](../src/Starling.Hosting.Stride/README.md) | Stride.Graphics 4.4.3 | `Texture` | `Texture` on Vulkan |

Tests covered software OpenGL and Vulkan on Linux. Verify the adapter on your target hardware and graphics API.

Build both packages from the same checkout. Replace `MonoGame` with `Godot` or `Stride` as needed.

```sh
dotnet pack src/Starling.Package -c Release -o feed
dotnet pack src/Starling.Hosting.MonoGame -c Release -o feed
```

Add `feed` as a local NuGet source. Map `Starling.*` to it. Keep nuget.org for other dependencies. Reference the hosting package in your game. NuGet installs `Starling.Engine` as a dependency. Check the [native font requirements](development.md#build-the-font-library) for your target.

## Update before drawing

1. Create the browser on the graphics thread. In Godot, use the main thread. Set `Transparent = true` to leave uncovered pixels clear. CSS backgrounds still paint.
2. Start `NavigateAsync` once. Await navigation or check its task each frame. Avoid blocking the graphics thread on network requests.
3. Call `UpdateAsync` each frame. Wait for the first `true` before drawing. It means the adapter accepted a new frame version. Two versions can have identical pixels.
4. Keep drawing the last texture when `UpdateAsync` returns `false`. This happens before navigation, during another update or when the version stays the same.

If the graphics thread has a synchronization context, await calls on that thread. Otherwise, `UpdateAsync` waits for frame preparation on the calling thread. Use the framework’s synchronization API to check when the GPU finishes drawing.

## Send input and release the texture

Map pointer coordinates to texture pixels. Send input through `browser.Page` before the next update:

```csharp
await browser.Page.ClickAsync(40, 20, token);
await browser.UpdateAsync(token);
```

See [page sessions](page-session.md) for keyboard input, scrolling and queries.

Finish the last draw and detach the texture before resize, reset or disposal. Call `await browser.ResizeAsync(width, height)` on a GPU browser to change the viewport and texture together. `Page.ResizeAsync` changes only the page. Call `await browser.ResetAsync()` to rebuild resources on a restored device. After either operation, call `UpdateAsync` and bind the new `Texture` after success. Create a new browser for a different device or to resize a CPU texture.

Call `await browser.DisposeAsync()` before destroying the device. The browser releases both the page and the texture.
