# Embed Starling in Blazor

`StarlingView` renders trusted HTML and forwards clicks to the page. Use .NET 11 with Interactive Server and the [native font library](https://github.com/voltern-org/starling/blob/main/docs/packages/Starling.Engine.md). Standalone Blazor WebAssembly cannot load this library to render text.

**Only pass HTML you trust.** In Interactive Server, scripts and resource requests run with the server's network access. A data URL does not isolate untrusted input.

In standalone WebAssembly, each view starts a dedicated Web Worker with its own .NET runtime. The worker runs page scripts and uploads opaque pixels directly from WebAssembly memory to an `OffscreenCanvas`. It transfers the bitmap to the visible canvas. Disposing the view terminates its worker. Interactive Server encodes the leased pixels as a PNG to limit network traffic.

Translucent frames retain one RGBA copy because canvas alpha conversion can change the original colors. Browsers without `OffscreenCanvas` use the same fallback. Browsers without `bitmaprenderer` draw the transferred bitmap into a 2D canvas.

Each WebAssembly canvas can cache up to 4 MiB of path and coverage data for repeated fills.

Serve the component's static assets and allow same-origin module workers. Keep the Blazor import map so the worker can load the published runtime. Use self-contained HTML with inline scripts and styles. The component blocks external HTTP and WebSocket requests in this mode. Native codecs and Wasmtime for WebAssembly inside the embedded document are unavailable.

## Add a view

Install `Starling.Blazor` in the project that renders the component. It brings in `Starling.Engine`.

In an interactive page, add:

```razor
@using Starling.Blazor

<StarlingView Html="@document" Width="640" Height="320" Label="Change color" />

@code {
    private const string document = """
        <!doctype html>
        <title>Color</title>
        <body style="margin:0;height:320px;background:coral">
        <script>
          document.addEventListener('click', () => document.body.style.background = 'teal');
        </script>
        """;
}
```

No Starling service registration, scripts or stylesheets are needed. Disable prerendering on the interactive parent to avoid running the document twice.

## Control the session

- `Width` and `Height` default to 800 × 600 CSS pixels. The image scales to the container width. Enter and Space click the center.
- Changing `Html`, `Width` or `Height` starts a new session. Increment `Revision` to reload the same input and reuse the worker, even offline. Changing `@key` replaces the entire view and its worker. Other parent renders preserve the page.
- `FrameChanged` receives a `StarlingFrame` after load and each successful click. Use `Title` for the document title. In WebAssembly, read `PngDataUrl` in the download handler. Binding it to a link encodes every frame. Retaining a frame keeps its canvas or RGBA buffer alive until export.

The component captures discrete frames. It does not stream animations, expose the page's accessibility tree or forward text, scrolling or drag input.
