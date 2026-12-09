# Model Context Protocol

Starling has a loopback Model Context Protocol (MCP) server. Any host that owns a [PageSession](page-session.md) can start it with one call. An agent can then load pages, send input, read the page and take screenshots. The headless host and the telemetry daemon use the same server for telemetry.

## Let an agent drive a page

### From .NET

Reference the `Starling.Mcp.Browser` project and start the server on the session. The Starling NuGet package does not include that project yet.

```csharp
await using var page = new PageSession(new RenderOptions(new ViewportSize(1024, 768), 16));
await using var mcp = await PageMcpServer.StartAsync(page, new Uri("http://127.0.0.1:3078/mcp"), ct);
```

Dispose the server before the page. Disposal cancels the tool calls in flight.

### From C, Swift or another language

Call the C interface in [starling.h](../src/Starling.Native/starling.h):

```c
starling_session *session = starling_session_create(1024, 768);
starling_mcp_start(session, "http://127.0.0.1:3078/mcp");
```

`starling_mcp_stop` stops the server. `starling_session_destroy` stops it too.

### What the host keeps doing

The server runs on its own threads. The page session runs one call at a time, so the agent's calls and the host's calls take turns. The host keeps its frame loop: `AdvanceAsync` or `starling_advance`, then a render when `NeedsRenderAsync` or `starling_needs_render` says the frame changed. That loop runs the page's timers and shows what the agent did. A `browser_screenshot` does not clear that flag.

A host that starts the server before its first load must run its frame loop before a page exists. `AdvanceAsync` throws `NoPageLoadedException` until then, and `starling_advance` fails with `STARLING_ERROR_NO_PAGE`.

`PageSession.Stop` and `starling_stop` stop the load in progress, whoever started it. A tool call that was waiting for that load returns an error.

### In the samples

The [Swift host](../samples/SwiftHost/README.md) and the [MAUI browser](../samples/MauiBrowser/README.md) have a toolbar button that starts and stops the server. It listens at `http://127.0.0.1:3078/mcp`. The button is green while the server is on.

Set `STARLING_MCP_URL` to another loopback URL to change that address and to start with the server on:

```bash
STARLING_MCP_URL=http://127.0.0.1:4078/mcp tools/run-swift-browser.sh
```

The repository's `.mcp.json` registers `http://127.0.0.1:3078/mcp` as the `starling` server. For a harness that needs manual setup, register an HTTP MCP server with the same URL.

## Browser tools

Every tool returns `ok`, `url`, `title`, `canGoBack`, `canGoForward`, `isBusy`, `error` and `detail`. `isBusy` is true while the page has not fired `load`. Coordinates are CSS pixels from the viewport's top-left corner.

| Tool | Arguments | Result in `detail` |
|---|---|---|
| `browser_navigate` | `url` | `httpStatus`. Waits for the load. |
| `browser_back`, `browser_forward`, `browser_refresh` | | `httpStatus`. Waits for the load. |
| `browser_screenshot` | | A PNG image of the viewport, with its pixel size, the viewport's CSS size and `pixelsPerCssPixel` |
| `browser_inspect` | `includeHtml` | URL, title, HTTP status, viewport, scroll offset, console warnings and errors |
| `browser_console` | `minLevel`, `limit` | Console messages and script errors |
| `browser_network` | `limit` | HTTP requests: URL, method, status, duration, error |
| `browser_click` | `x`, `y` | |
| `browser_click_selector` | `selector` | Scrolls the first match into view and clicks its visible centre |
| `browser_move` | `x`, `y` | |
| `browser_scroll` | `deltaX`, `deltaY`, optional `x`, `y` | The page's scroll offset. The wheel turns at the viewport centre by default. |
| `browser_scroll_to` | `x`, `y` | The page's scroll offset |
| `browser_press_key` | `key`, `shift`, `ctrl`, `alt`, `meta` | |
| `browser_type` | `text`, `submit` | Needs a focused text control |
| `browser_focus` | `selector` | |
| `browser_wait` | `state` (`load`, `selector`, `text`, `url`), `value`, `timeoutMs` | An error when the time runs out |
| `browser_query` | `selector`, `limit`, `includeText`, `includeHtml` | Matches in tree order: tag name, id, form control value |
| `browser_computed_style` | `selector`, `property` | The computed value |
| `browser_clipboard` | `action` (`read`, `write`), `text` | The session clipboard's text. It is not the system clipboard. |

To click a point in a screenshot, divide the image coordinate by `pixelsPerCssPixel`.

`tools/list` returns the full input schema of each tool.

## Telemetry server

The headless host starts its MCP server only when `STARLING_HEADLESS_MCP_URL` is set. Run from the repository root:

```bash
STARLING_HEADLESS_MCP_URL=http://127.0.0.1:3078/mcp \
  dotnet run --project src/Starling.Headless -- render https://example.com -o example.png
```

After rendering, the process serves telemetry until Ctrl+C. This endpoint has the telemetry tools only. It does not load or control pages.

The telemetry daemon's endpoint defaults to `http://127.0.0.1:4319/mcp`.

Both expose `browser_telemetry_*` tools and the resources `telemetry://traces`, `telemetry://logs` and `telemetry://metrics`. The tools live in `Starling.Telemetry`, so a host that embeds only the engine does not load OpenTelemetry.

## Transport

The server implements the Streamable HTTP transport of MCP 2025-11-25 without sessions, on `ModelContextProtocol.Core` and `System.Net.HttpListener`. It needs no ASP.NET Core, so it runs in a Native AOT library.

- The endpoint is an `http` URL on a loopback host with a path, such as `http://127.0.0.1:3078/mcp`. A `localhost` endpoint also answers on `127.0.0.1`.
- A client sends each JSON-RPC message as a POST with `Accept: application/json, text/event-stream`. The server answers a request with one Server-Sent Events response, and a notification with 202.
- GET returns 405. The server opens no stream of its own and sends no notifications.
- A request whose `Host` header does not name the endpoint's host gets 404. A request with an `Origin` header that is not a loopback origin gets 403. A web page on another site therefore cannot call the server.
- The server has no authentication. Any process on the machine can connect to it.

`initialize` returns the server's capabilities, which follow the tool groups, resources and prompts that the host loaded.
