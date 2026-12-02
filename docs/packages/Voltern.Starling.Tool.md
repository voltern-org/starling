# Voltern.Starling.Tool

The `starling` command renders web pages to PNG with Starling, an experimental web engine written in .NET. Version 0.1 is a preview and needs the .NET 11 runtime.

```bash
dotnet tool install --global Voltern.Starling.Tool
starling render https://example.com -o example.png --viewport 1280x800
```

| Command | Result |
|---|---|
| `starling render <url-or-file> [-o out.png] [--viewport WxH] [--font-size N] [--dump-layout]` | Writes a PNG of the page. |
| `starling tokenize <file>` | Prints the HTML tokens of a file. |

On Linux, image decoding needs libpng, libjpeg and libwebp at runtime.

To embed the engine in a .NET app, use the `Voltern.Starling` package. See the [repository](https://github.com/voltern-org/starling) for documentation.

Starling is licensed under Apache-2.0. Third-party notices are in `THIRD_PARTY_NOTICES.md` in this package.
