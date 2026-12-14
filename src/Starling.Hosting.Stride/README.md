# Starling.Hosting.Stride

Draw a live page as a Stride `Texture`. Match the blend state to the rendering path:

| Page | Factory | Blend state |
|---|---|---|
| General pages | `CreateBrowserTexture` | `BlendStates.NonPremultiplied` |
| Text, raster images and solid rectangles on Vulkan | `CreateGpuBrowserTexture` | `BlendStates.AlphaBlend` |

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

Replace the browser and navigation setup with this code. Use integer pixel edges for rectangles, images and rectangular clips.
Limit transforms to translations. For unsupported content, `UpdateAsync` throws `NotSupportedException` before drawing.
Use `CreateBrowserTexture` for those pages.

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
Reset the command list and resource group allocator before updating. Update outside active batches.

The update changes draw state. Bind the game’s render target (`output`) and viewport **after** updating.
Replace the draw call inside `if (ready)` with:

```csharp
var commands = graphics.CommandList;
commands.ResourceBarrierTransition(output, BarrierLayout.RenderTarget);
commands.SetRenderTargetAndViewport(null, output);
graphics.DrawTexture(browser.Texture, BlendStates.AlphaBlend);
```

Starling uploads new glyph masks, decoded images and one white pixel for solid fills. It draws directly into the texture and prepares it for sampling.
Keep the device color space fixed. Linear rendering uses an sRGB texture and premultiplies in linear RGB.
Gamma rendering uses UNorm.

## Submit Vulkan commands and release the browser

1. Record the update and sampling on the same command list. `UpdateAsync` returns before GPU completion.
2. Flush `graphics.ResourceGroupAllocator`. Submit each update before recording the next one.
3. Let Stride manage frame fences. If you manage frames yourself, pair `device.Begin()` with `device.End()`.
   Use `device.ExecuteCommandLists(1, [commands.Close()])` even for one list.
   In Stride 4.4.3, only the plural method releases retired resources after fence completion.
4. Wait for the final draw. Call `await browser.DisposeAsync()` on the graphics thread before disposing the device.
   The browser releases its page and texture. Create a new browser to resize the texture.

If recording fails, do not sample the partial frame. Retry if the command list remains usable.
If you discard a list containing an update, recreate the browser.
