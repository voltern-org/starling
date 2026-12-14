# Starling.Hosting.MonoGame

Draw a live page with `SpriteBatch` in a .NET 11 MonoGame DesktopGL game.
Use CPU uploads for general pages or draw directly into a GPU `RenderTarget2D`.
Both paths expose a `Texture2D` with premultiplied alpha. Use the default `SpriteBatch` blend mode.

## Install the DesktopGL adapter

Configure the [local NuGet sources](https://github.com/voltern-org/starling/blob/main/docs/browser-textures.md#install-one-adapter). Install `Starling.Hosting.MonoGame` in your game project.
NuGet installs `Starling.Engine` and `MonoGame.Framework.DesktopGL`. Use this adapter with DesktopGL only.

## Draw a general page

Keep `browser` as a field. Place each block in the named game method.
This example waits for local HTML during `LoadContent`. For a remote page, check the navigation task each frame.

```csharp
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Starling.Engine;
using Starling.Hosting.MonoGame;

private BrowserTexture<Texture2D> browser = null!;

// LoadContent
browser = GraphicsDevice.CreateBrowserTexture(800, 600,
    new BrowserTextureOptions { Transparent = true });
browser.NavigateAsync("data:text/html,<h1>Score: 0</h1>").GetAwaiter().GetResult();

// Update
browser.UpdateAsync().GetAwaiter().GetResult();

// Draw, including frames where UpdateAsync returned false
spriteBatch.Begin();
spriteBatch.Draw(browser.Texture, Vector2.Zero, Color.White);
spriteBatch.End();

// UnloadContent
browser.DisposeAsync().AsTask().GetAwaiter().GetResult();
```

Use the graphics thread for all browser operations. If it has a synchronization context, await calls instead of blocking.
`CreateBrowserTexture` calls `SetData` once per new frame version.

## Draw a live score on the GPU

Replace the `LoadContent` block with this code:

```csharp
browser = GraphicsDevice.CreateGpuBrowserTexture(800, 600,
    new BrowserTextureOptions { Transparent = true });
var html = """
    <!DOCTYPE html>
    <div id="score">Score: 0</div>
    <script>
      let score = 0;
      document.addEventListener('keydown', () => {
        document.getElementById('score').textContent = 'Score: ' + (++score);
      });
    </script>
    """;
browser.NavigateAsync("data:text/html," + System.Uri.EscapeDataString(html))
    .GetAwaiter().GetResult();
```

On each key press, send the event before `UpdateAsync`:

```csharp
browser.Page.PressKeyAsync("a").GetAwaiter().GetResult();
```

Starling uploads source textures and plays the engine’s draw passes on the graphics device.
`SpriteBatch` samples the output directly. The adapter never reads the frame back to the CPU.
For pages that the GPU path does not support, use `CreateBrowserTexture`.

The adapter limits texture dimensions to 2048 pixels for Reach and 4096 for HiDef.
Finish the batch and detach the old texture before `ResizeAsync(width, height)` or `ResetAsync()`.
Call `ResetAsync()` after MonoGame resets the device. Both operations keep the page open.
Call `UpdateAsync()` and draw the new `browser.Texture` instead of caching the old one.

## Protect the game’s render targets

Call `UpdateAsync` between batches. Bind the back buffer or a separate `PreserveContents` target.
Starling rejects other targets because MonoGame can clear them when it restores the bindings.
Never bind the browser texture as your render target.

The adapter restores target bindings, back buffer usage, viewport, scissor, blend, depth, stencil and rasterizer state.
It also restores the index buffer and the textures and samplers in pixel slots zero and one.
Reapply your effect before the next custom draw.

Dispose the browser before the graphics device. The browser releases the page and its GPU resources.
