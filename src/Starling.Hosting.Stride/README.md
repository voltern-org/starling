# Starling.Hosting.Stride

Use a Starling page as a Stride `Texture`. Install `Starling.Hosting.Stride`
in a .NET 11 Stride project with `Stride.Graphics` 4.4.3.

Create the browser once on the graphics thread. `graphics` is the host's
`GraphicsContext`. Keep `browser` and `navigation` between frames.

```csharp
using Starling.Engine;
using Starling.Hosting.Stride;
using Stride.Graphics;

var browser = graphics.CreateBrowserTexture(800, 600,
    new BrowserTextureOptions { Transparent = true });
var navigation = browser.NavigateAsync("https://example.org/");
bool ready = false;
```

In a synchronous draw loop without a synchronization context, update before
drawing. Bind the render target and viewport as usual.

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

With a graphics-thread synchronization context, `await browser.UpdateAsync()`
instead of blocking. Keep the current command list recording until the update
finishes. The host submits the list. Each update uses `graphics.CommandList`
on the original device. Do not update between closing and resetting the list.

Starling paints on the CPU. Changed frames upload straight-alpha RGBA8 bytes
through `Texture.SetData`. Linear rendering uses an sRGB texture. Unchanged
frames reuse the previous contents. `Transparent` leaves uncovered pixels
transparent instead of white. Page backgrounds still paint.

After the last draw completes, call `await browser.DisposeAsync()` on the
graphics thread before disposing the device. The browser owns the texture
and page, not the command list or device. Create a new browser to resize.
