# Starling.Engine

Starling is an experimental web engine written in .NET. It has its own HTML parser, DOM, CSS, layout, CPU paint and JavaScript engine. This package lets a .NET app load, drive and render pages without a window.

The package is a preview. It targets .NET 11 and is not a sandbox for hostile content.

The package depends on a `SixLabors.Fonts` preview that only the Six Labors feed has. Add that feed with the source and package mapping in [Starling’s NuGet configuration](https://github.com/voltern-org/starling/blob/main/nuget.config).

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

For MonoGame, Godot .NET or Stride, use a [browser texture](https://github.com/voltern-org/starling/blob/main/docs/browser-textures.md). The hosting packages upload changed CPU frames into one framework texture.

The package uses ImageSharp CPU and does not require WebGPU. To use Vello CPU or GPU, install the matching [Starling.Rendering.Vello](https://github.com/voltern-org/starling/blob/main/docs/packages/Starling.Rendering.Vello.md) package and set `RenderOptions.Rendering` before creating the session.

On Linux, AVIF requires libavif. Oversized JPEG images require libturbojpeg. See the [image decoding requirements](https://github.com/voltern-org/starling/blob/main/docs/development.md).

See [page sessions](https://github.com/voltern-org/starling/blob/main/docs/page-session.md) for the full API, ownership rules and current limits.

Starling is licensed under Apache-2.0. Third-party notices are in `THIRD_PARTY_NOTICES.md` in this package.
