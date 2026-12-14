# Draw a page as a texture

Use `BrowserTexture<TTexture>` to display a live page in a game. The browser owns the page and keeps one texture across frames and navigations.

Choose the rendering path when you create the browser:

| Page content | Factory | What the adapter uploads |
|---|---|---|
| General pages, including gradients, rounded corners and layers | `CreateBrowserTexture` | A full CPU bitmap for each new frame version |
| Text, raster images and solid rectangles only | `CreateGpuBrowserTexture` or Godot’s `CreateGpuBrowserTextureAsync` | New glyph masks, decoded images and one white pixel for solid fills |

## Check whether the GPU path fits your page

The GPU path draws directly into the texture your game samples. Use integer device-pixel edges for rectangles, images and rectangular clips. The GPU path supports translations only.

For unsupported drawing operations, `UpdateAsync` throws `NotSupportedException` before drawing. You can keep displaying the previous frame. To switch to CPU rendering, create a new browser.

The CPU shapes text, rasterizes individual glyphs and decodes images. Starling reuses each source texture while it remains visible. A score change can require just one new glyph upload.

Starling’s `BrowserGpuRenderer` converts all three kinds of content to textured quads. It sets their order, geometry, texture coordinates and tint. It uploads a four-byte white texture once for solid fills. Adapters bind the framework’s resources, submit the quads and synchronize access to the target. The GPU path never uploads a CPU-rendered page.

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

Add `feed` as a local NuGet source. Map `Starling.*` to it. Keep nuget.org and the `SixLabors.Fonts` preview source from [nuget.config](../nuget.config). Reference the hosting package in your game. NuGet installs `Starling.Engine` as a dependency.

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

Wait for the last draw to finish. Detach the texture and call `await browser.DisposeAsync()` before destroying the device. The browser releases both the page and the texture. Create a new browser to resize the texture or replace a lost device. `Page.ResizeAsync` changes only the page.
