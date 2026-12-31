# Starling.Engine

Embed a live web page in your app. Open a link, fill out a form, read the result or save a screenshot. Starling handles HTML, CSS and JavaScript. Your app decides where to display the page.

The package is a preview. It targets .NET 11 and is not a sandbox for hostile content.

Text requires the native `starling_fonts` library. The release package includes it for Linux x64 and arm64, macOS arm64 and Windows x64. NuGet also supplies it to apps that reference `Starling.Blazor` or `Starling.Mcp.Browser`. On other platforms, [supply the matching library](https://github.com/voltern-org/starling/blob/main/docs/development.md#build-the-font-library) beside the app.

```csharp
using Starling.Engine;

await using var page = new PageSession(
    new RenderOptions(new ViewportSize(800, 600), 16));

var load = await page.NavigateAsync("https://example.com/");
if (load.IsErr)
{
    throw new InvalidOperationException(load.Error.Message);
}

var headings = await page.QueryAsync("h1");
using var frame = await page.BitmapOutput.AcquireAsync();
ReadOnlyMemory<byte> rgba = frame.View.Rgba;
```

Dispose the frame after reading the pixels. Use `page.CaptureAsync()` for an independent bitmap without accepting a presentation.

For MonoGame, Godot .NET or Stride, use a [browser texture](https://github.com/voltern-org/starling/blob/main/docs/browser-textures.md). Choose CPU uploads for general pages. Use direct GPU drawing for text, raster images and solid rectangles.

Starling uses ImageSharp on the CPU by default. For Vello, install the matching [Starling.Rendering.Vello](https://github.com/voltern-org/starling/blob/main/docs/packages/Starling.Rendering.Vello.md) package. Choose the renderer before creating the session.

On Linux, AVIF requires libavif. Oversized JPEG images require libturbojpeg. See the [image decoding requirements](https://github.com/voltern-org/starling/blob/main/docs/development.md).

See [page sessions](https://github.com/voltern-org/starling/blob/main/docs/page-session.md) for the full API, ownership rules and current limits.

Starling is licensed under Apache-2.0. Third-party notices are in `THIRD_PARTY_NOTICES.md` in this package.
