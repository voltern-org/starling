# Starling.Hosting.Stride

Draw a live page as a Stride `Texture`. Match the blend state to the rendering path:

| Page | Factory | Blend state |
|---|---|---|
| General pages | `CreateBrowserTexture` | `BlendStates.NonPremultiplied` |
| GPU rendering on Vulkan | `CreateGpuBrowserTexture` | `BlendStates.AlphaBlend` |

Configure the [local NuGet sources](https://github.com/voltern-org/starling/blob/main/docs/browser-textures.md#install-one-adapter).
Install `Starling.Hosting.Stride` in a .NET 11 project with `Stride.Graphics` 4.4.3.

## Draw a general page

Create the browser once on the graphics thread. Use the game’s `GraphicsContext` for `graphics`.
Keep `browser`, `navigation` and `ready` between frames.

```csharp
using Starling.Engine;
using Starling.Hosting.Stride;
using Stride.Graphics;

var browser = graphics.CreateBrowserTexture(800, 600,
    new BrowserTextureOptions { Transparent = true });
var navigation = browser.NavigateAsync("https://example.org/");
bool ready = false;
```

Bind the render target and viewport. Use this loop without a synchronization context.
If the graphics thread has a synchronization context, await the calls instead of blocking.

```csharp
if (navigation.IsCompleted)
{
    navigation.GetAwaiter().GetResult();
    ready |= browser.UpdateAsync().GetAwaiter().GetResult();
    if (ready)
    {
        graphics.DrawTexture(browser.Texture, BlendStates.NonPremultiplied);
    }
}
```

Keep `graphics.CommandList` recording on the original device throughout each update.
The adapter uploads each new CPU frame with `Texture.SetData`. It uses straight alpha.
`Transparent` leaves uncovered pixels clear. CSS backgrounds still paint.

## Draw a live score on Vulkan

Set `StrideGraphicsApi` to `Vulkan` in the game project. Replace the browser and navigation setup with this code.
Use `CreateBrowserTexture` for pages that raise `NotSupportedException` during GPU updates.

```csharp
var browser = graphics.CreateGpuBrowserTexture(800, 600,
    new BrowserTextureOptions { Transparent = true });
var html = """
    <body style="margin:0">
    <div onclick="this.textContent='Score '+(++score)">Score 0</div>
    <script>var score=0;</script>
    """;
var navigation = browser.NavigateAsync("data:text/html," + System.Uri.EscapeDataString(html));
bool ready = false;
```

After navigation, call `await browser.Page.ClickAsync(5, 5)` to change the score.
Submit the previous frame before updating again. Reset the command list and resource group allocator for the new frame. Update outside active batches.

The update changes draw state. Bind the game’s render target (`output`) and viewport **after** updating.
Replace the draw call inside `if (ready)` with:

```csharp
var commands = graphics.CommandList;
commands.ResourceBarrierTransition(output, BarrierLayout.RenderTarget);
commands.SetRenderTargetAndViewport(null, output);
graphics.DrawTexture(browser.Texture, BlendStates.AlphaBlend);
```

Starling records the page passes on `graphics.CommandList` and leaves the texture ready for sampling.
Keep the device color space fixed. Starling composites CSS in RGBA8 UNorm in both modes.
Gamma mode exposes this texture directly. Linear mode uses one additional output-sized texture.
The final pass converts the composited color to premultiplied linear RGB in an sRGB target. Sampling decodes RGB and preserves alpha.
When Stride reports no texture size limit, Starling caps each axis at 4096 pixels.

## Submit Vulkan commands and manage the texture

1. Record the update and sampling on the same command list. `UpdateAsync` returns before GPU completion.
2. Flush `graphics.ResourceGroupAllocator`. If you manage frames yourself, pair `device.Begin()` with `device.End()`.
   Use `device.ExecuteCommandLists(1, [commands.Close()])` even for one list.
3. Submit all commands that use the texture before updating, resizing, resetting or disposing.
   Stride orders submissions and defers native texture destruction until its frame fence completes. Do not retain unsubmitted command lists across updates.
4. Call `await browser.ResizeAsync(width, height)` to change the viewport or `await browser.ResetAsync()` to replace GPU resources.
   Both replace the texture. Set `ready = false` and read `browser.Texture` again after the next successful update.
5. Call `await browser.DisposeAsync()` on the graphics thread before disposing the device.

If recording fails, do not sample the partial frame. If you discard a list containing an update, reset the browser before retrying.
