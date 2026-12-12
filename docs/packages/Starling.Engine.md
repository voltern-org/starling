# Starling.Engine

Starling is an experimental web engine written in .NET. It has its own HTML parser, DOM, CSS, layout, CPU paint and JavaScript engine. This package lets a .NET app load, drive and render pages without a window.

The package is a preview. It targets .NET 11 and is not a sandbox for hostile content.

The package includes native libraries for Vello CPU and Wasmtime. Keep the native assets for your platform when deploying. You do not need Rust to use the package.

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
using var frame = await page.RenderAsync();
// frame.Rgba contains top-down RGBA bytes, with frame.Width * 4 bytes per row.
```

On Linux, AVIF requires libavif. Oversized JPEG images require libturbojpeg. See the [image decoding requirements](https://github.com/voltern-org/starling/blob/main/docs/development.md).

See [page sessions](https://github.com/voltern-org/starling/blob/main/docs/page-session.md) for the full API, ownership rules and current limits.

## Migrate direct paint callers

`PageSession` still returns straight-alpha RGBA pixels. If you use `Starling.Paint` directly, replace `ImageSharpTextMeasurer` with `VelloTextMeasurer` and `ImageSharpCanvasRasterizer` with `VelloCanvasRasterizer`. `SvgElementGeometry.Path` now returns `Starling.Paint.Vello.VectorPath?`. Use `Bounds` for its extents and `Flatten()` for the contours.

Starling is licensed under Apache-2.0. Third-party notices are in `THIRD_PARTY_NOTICES.md` in this package.
