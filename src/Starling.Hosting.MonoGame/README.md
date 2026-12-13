# Starling.Hosting.MonoGame

Use a Starling page as a `Texture2D` in a .NET 11 MonoGame DesktopGL game.
Install `Starling.Hosting.MonoGame` in the game project. It depends on
`Starling.Engine` and `MonoGame.Framework.DesktopGL`.

In a DesktopGL game with no synchronization context, keep `browser` as a
field. This example waits for a local page during `LoadContent`.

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

Create, update and dispose the browser on the graphics thread. If your host
installs a graphics-thread synchronization context, await the calls instead
of blocking that thread. Dispose the browser before the graphics device.
The browser owns the texture. Do not dispose the texture separately.

DesktopGL has no public `Texture2D` API for importing a shared native image.
Starling paints on the CPU and calls `SetData` for changed frames only.
The texture keeps its original pixel dimensions. Transparent pages use a
reusable buffer to premultiply RGBA for `SpriteBatch`'s default `AlphaBlend`.
