# Starling.Hosting.Godot

Display a Starling page in a Godot `TextureRect`, `Sprite2D` or material.
Use Godot 4.8 .NET with the standard `GodotSharp` bindings and target `net11.0`.
Add the [Six Labors feed and source mapping](https://github.com/voltern-org/starling/blob/main/nuget.config) for the `SixLabors.Fonts` preview.

```sh
dotnet add package Starling.Hosting.Godot
```

Call this method on Godot's main thread. Cancel the token and await the task before removing the control.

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

Starling paints on the CPU and uploads changed frames as straight RGBA8.
Godot reuses one `ImageTexture`. The adapter does not share Vulkan or Metal handles.
`Transparent` leaves uncovered pixels clear. CSS backgrounds still paint.

Create, update and dispose the browser on Godot's main thread. The browser owns the texture and `browser.Page`.
Create a new browser to change the pixel dimensions.

Starling uses the Apache-2.0 license. See `THIRD_PARTY_NOTICES.md` in this package.
