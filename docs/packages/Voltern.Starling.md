# Voltern.Starling

Starling is an experimental web engine written in .NET. It has its own HTML parser, DOM, CSS, layout, CPU paint and JavaScript engine. This package lets a .NET app load, drive and render pages without a window.

Version 0.1 is a preview. It targets .NET 11 and is not a sandbox for hostile content.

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

On Linux, image decoding needs libpng, libjpeg and libwebp at runtime.

See [page sessions](https://github.com/voltern-org/starling/blob/main/docs/page-session.md) for the full API, ownership rules and current limits.

Starling is licensed under Apache-2.0. Third-party notices are in `THIRD_PARTY_NOTICES.md` in this package.
