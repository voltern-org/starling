# Draw a page as a texture

`BrowserTexture<TTexture>` owns one live page and one framework texture. Draw the same texture each frame. Starling paints with ImageSharp CPU and uploads the full bitmap only when the frame version changes. The adapters never read pixels back from the GPU.

For direct GPU rendering, use the [Vello host examples](rendering.md). These framework adapters do not share native handles. DesktopGL lacks a public texture import API. Stride keeps its Vulkan image and queue internal. Godot exposes handles, but the adapter cannot guarantee queue synchronization and image lifetime across engines.

## Install one adapter

Target `net11.0`. Put the matching `Starling.Engine` and hosting packages in a local NuGet source. Map `Starling.*` to that source. Keep nuget.org and the `SixLabors.Fonts` preview source from [nuget.config](../nuget.config). Reference the hosting package in your game project. It brings in the engine.

| Package and example | Tested framework | Call `CreateBrowserTexture` on | Texture |
|---|---|---|---|
| [Starling.Hosting.MonoGame](../src/Starling.Hosting.MonoGame/README.md) | DesktopGL 3.8.6.1 | `GraphicsDevice` | `Texture2D` |
| [Starling.Hosting.Godot](../src/Starling.Hosting.Godot/README.md) | Godot 4.8 .NET | `RenderingServer.Singleton` | `ImageTexture` |
| [Starling.Hosting.Stride](../src/Starling.Hosting.Stride/README.md) | Stride.Graphics 4.4.3 | `GraphicsContext` | `Texture` |

## Update on the graphics thread

Use the framework's graphics thread for creation, updates and disposal. If it has a synchronization context, await each operation. For example, call this method from a Godot `TextureRect` while it is in the scene tree. Cancel and await the task before removing the control.

```csharp
using Godot;
using Starling.Engine;
using Starling.Hosting.Godot;
using System.Threading;
using System.Threading.Tasks;

static async Task DisplayAsync(TextureRect view, CancellationToken token)
{
    var graphics = RenderingServer.Singleton;
    await using var browser = graphics.CreateBrowserTexture(800, 600,
        new BrowserTextureOptions { Transparent = true });
    await browser.NavigateAsync("data:text/html,<h1>Score: 0</h1>", token);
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

Without a synchronization context, `UpdateAsync` waits for CPU painting on the calling thread. Start navigation once and keep its task. Check completion in the graphics loop so network requests do not block drawing. In MonoGame, import `Starling.Engine` and `Starling.Hosting.MonoGame` and keep these values between frames:

```csharp
var browser = GraphicsDevice.CreateBrowserTexture(800, 600);
var navigation = browser.NavigateAsync("https://example.com/");
bool ready = false;
```

Before drawing, check the task for errors and update the page. Continue drawing after an unchanged update.

```csharp
if (navigation.IsCompleted)
{
    navigation.GetAwaiter().GetResult();
    ready |= browser.UpdateAsync().GetAwaiter().GetResult();
}
if (ready)
{
    spriteBatch.Begin();
    spriteBatch.Draw(browser.Texture, Microsoft.Xna.Framework.Vector2.Zero,
        Microsoft.Xna.Framework.Color.White);
    spriteBatch.End();
}
```

For Stride, import `Starling.Hosting.Stride` and `Stride.Graphics`. Use `graphics.CreateBrowserTexture(800, 600)` with the same navigation and update pattern. Keep `graphics.CommandList` recording through the update. Bind the render target and viewport, then call `graphics.DrawTexture(browser.Texture, BlendStates.NonPremultiplied)`. The host submits the commands.

## Send input and manage lifetime

Map pointer coordinates into the texture's pixel dimensions. For example, `await browser.Page.ClickAsync(40, 20, token)` sends a click 40 pixels from the left and 20 from the top. Call `UpdateAsync` again to display changes. See [page sessions](page-session.md) for keyboard, scrolling and query APIs.

- `UpdateAsync` advances the page. It returns `true` after a successful upload, and `false` before navigation, during another update or for an unchanged version. A new version can have identical pixels. A failed upload can be retried.
- `Transparent` leaves uncovered pixels clear instead of white. CSS backgrounds still paint. MonoGame premultiplies alpha for `SpriteBatch`. Godot and Stride use straight alpha.
- Wait for the last draw to finish and detach the texture. Call `await browser.DisposeAsync()` before destroying the device. In a synchronous loop without a synchronization context, use `browser.DisposeAsync().AsTask().GetAwaiter().GetResult()`.
- Do not dispose the page or texture separately. Create a new browser to resize or replace a lost device. `Page.ResizeAsync` cannot resize the framework texture.
