# Starling.Hosting.Godot

Display a live page in a Godot `TextureRect`, `Sprite2D` or material.
Choose `ImageTexture` for general pages or the Compatibility renderer.
Forward+ and Mobile can draw directly into a `Texture2Drd` without reading pixels back to the CPU.

## Install the adapter

Use Godot 4.8 .NET with the standard `GodotSharp` bindings and target `net11.0`.
Configure the [local Starling feed](https://github.com/voltern-org/starling/blob/main/docs/browser-textures.md#install-one-adapter) and the [Six Labors font source](https://github.com/voltern-org/starling/blob/main/nuget.config).

```sh
dotnet add package Starling.Hosting.Godot
```

## Display a general page

Call `ShowPageAsync` on Godot’s main thread after the control enters the scene tree.
Cancel the token and await the task before removing the control.
Starling uploads each new CPU frame to the same `ImageTexture` with straight alpha.

```csharp
using Godot;
using Starling.Engine;
using Starling.Hosting.Godot;
using System.Threading;
using System.Threading.Tasks;

static async Task ShowPageAsync(TextureRect view, CancellationToken token)
{
    await using var browser = RenderingServer.Singleton.CreateBrowserTexture(
        800, 600, new BrowserTextureOptions { Transparent = true });
    await browser.NavigateAsync("https://example.com/", token);
    await browser.UpdateAsync(token);
    view.Texture = browser.Texture;
    try
    {
        while (!token.IsCancellationRequested)
        {
            await view.ToSignal(view.GetTree(), SceneTree.SignalName.ProcessFrame);
            await browser.UpdateAsync(token);
        }
    }
    finally
    {
        view.Texture = null;
    }
}
```

`Transparent` leaves uncovered pixels clear. CSS backgrounds still paint.

## Draw a score directly into the GPU texture

Use Forward+ or Mobile. Replace the creation and navigation calls in `ShowPageAsync` with these lines:

```csharp
await using var browser = await RenderingServer.Singleton.CreateGpuBrowserTextureAsync(
    800, 600, new BrowserTextureOptions { Transparent = true });
using var material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.PremultAlpha };
const string hud = "<div id='score' style='font:32px/40px sans-serif;color:lime'>101</div>";
await browser.NavigateAsync("data:text/html," + System.Uri.EscapeDataString(hud), token);
```

Set `view.Material = material;` immediately before assigning `view.Texture`. Clear both properties in `finally`.
The material uses premultiplied alpha to match the GPU texture.

Starling supplies the shaders, source images and ordered drawing passes. Godot samples the output directly.
`UpdateAsync` waits for [the render thread](https://docs.godotengine.org/en/4.8/classes/class_renderingserver.html#class-renderingserver-method-call-on-render-thread) to record commands.
Godot’s global [RenderingDevice](https://docs.godotengine.org/en/4.8/classes/class_renderingdevice.html#class-renderingdevice-method-barrier) submits them and manages synchronization.

## Resize or reset the GPU texture

Detach the texture and finish prior draws on Godot’s main thread.
Call `await browser.ResizeAsync(width, height, token)` to change the viewport in pixels.
Use `await browser.ResetAsync(token)` to replace GPU resources at the current size.
Both calls keep the page. After the next successful `UpdateAsync`, assign `view.Texture = browser.Texture` again.
For `ImageTexture`, create a new browser to change the size.

## Release the browser

Detach the texture before `await using` disposes the browser on the main thread.
Finish disposal before Godot shuts down. The browser releases the page and texture.

Starling uses the Apache-2.0 license. See `THIRD_PARTY_NOTICES.md` in this package.
