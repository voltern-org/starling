# Embed Starling in Blazor

`StarlingView` renders trusted HTML to a PNG and forwards clicks to the page. Use .NET 11 with Interactive Server or standalone Blazor WebAssembly.

**Only pass HTML you trust.** In Interactive Server, scripts and resource requests run with the server's network access. A data URL does not isolate untrusted input.

In standalone WebAssembly, Starling runs in the browser after the initial download. Use self-contained HTML with inline scripts and styles. The component blocks external HTTP and WebSocket requests in this mode. Native codecs and Wasmtime for WebAssembly inside the embedded document are unavailable.

## Add a view

Configure the [Six Labors preview feed](https://github.com/voltern-org/starling/blob/main/nuget.config) for `SixLabors.Fonts`. Install `Starling.Blazor` in the project that renders the component. It brings in `Starling.Engine`.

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
- Changing `Html`, `Width` or `Height` starts a new session. Change the component's `@key` to reload the same input. Other parent renders preserve the page.
- `FrameChanged` receives a `StarlingFrame` after load and each successful click. Use `Title` for the document title and `PngDataUrl` for a download link.

The component captures discrete frames. It does not stream animations, expose the page's accessibility tree or forward text, scrolling or drag input.
