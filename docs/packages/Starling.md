# Starling

The `starling` command renders web pages to PNG with Starling, an experimental web engine written in .NET. Version 0.1 is a preview. Installing it needs the .NET SDK, version 10 or later. On Linux x64 and arm64, macOS arm64 and Windows x64 the tool is a native executable. On other platforms it needs the .NET 11 runtime.

```bash
dotnet tool install --global Starling
starling render https://example.com -o example.png --viewport 1280x800
```

| Command | Result |
|---|---|
| `starling render <url-or-file> [-o out.png] [--viewport WxH] [--font-size N] [--dump-layout] [--allow-local-files]` | Writes a PNG of the page. `--font-size` sets the default font size in CSS px; it is 16 when omitted. |
| `starling browse <url-or-file> [--allow-local-files]` | Opens the page in the terminal. |

`--allow-local-files` lets a local page read the files in its own folder and below, from script and through `crossorigin` elements. A saved page that turns hostile could then read those files and send them out. Without the flag, the page's script reads no local file.
| `starling tokenize <file>` | Prints the HTML tokens of a file. |

`render` and `browse` tell the terminal what they are doing with the [Program Status Protocol](https://www.superlogical.com/rex/docs/build/program-status), an escape sequence numbered 7501. `render` says working, then done or error, when stderr is a terminal. `browse` says working while a page loads and idle once it is ready.

On Linux, AVIF requires libavif. Oversized JPEG images require libturbojpeg. See the [image decoding requirements](https://github.com/voltern-org/starling/blob/main/docs/development.md).

To embed the engine in a .NET app, use the `Starling.Engine` package. See the [repository](https://github.com/voltern-org/starling) for documentation.

Starling is licensed under Apache-2.0. Third-party notices are in `THIRD_PARTY_NOTICES.md` in this package.
