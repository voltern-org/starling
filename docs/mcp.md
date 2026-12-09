# Model Context Protocol

Starling has a loopback Model Context Protocol (MCP) server. Any host that owns a [PageSession](page-session.md) can start it with one call. An agent can then load pages, send input, read the page and take screenshots. The headless host and the telemetry daemon use the same server for telemetry.

## Let an agent drive a page

### From .NET

Reference the `Starling.Mcp.Browser` project and start the server on the session. The Starling NuGet package does not include that project yet.

```csharp
await using var page = new PageSession(new RenderOptions(new ViewportSize(1024, 768), 16));
var access = McpClientAccess.Bearer.Generate();
await using var mcp = await PageMcpServer.StartAsync(page, new Uri("http://127.0.0.1:3078/mcp"), access, ct);
```

Give `access.Token` to the agent. Dispose the server before the page. Disposal cancels the tool calls in flight.

### From C, Swift or another language

Call the C interface in [starling.h](../src/Starling.Native/starling.h):

```c
starling_session *session = starling_session_create(1024, 768);
starling_mcp_start(session, "http://127.0.0.1:3078/mcp", token);
```

The host makes `token` and gives it to the agent. `starling_mcp_stop` stops the server. `starling_session_destroy` stops it too.

### Who can connect

A client that drives the page can read what the page shows, including passwords typed into forms. It can also act as the user on the sites the page is signed in to. The server therefore serves only clients that send the host's token in each request:

```text
Authorization: Bearer <token>
```

The token is an RFC 6750 `b64token`, such as 32 random bytes as base64url text. `McpClientAccess.Bearer.Generate()` makes one.

| Request | Response |
|---|---|
| No `Authorization` header | 401 with `WWW-Authenticate: Bearer realm="starling"` |
| Another token | 401 with `WWW-Authenticate: Bearer realm="starling", error="invalid_token"` |

`McpClientAccess.Anonymous.Instance` and `starling_mcp_start_anonymous` serve any process on the machine, with no token.

`browser_navigate` loads only `http`, `https` and `data` URLs and `about:blank`. It refuses a `javascript:` URL, which would run script in the page, and a `file:` URL. A page that is not a `file:` page cannot load `file:` URLs, and an HTTP redirect to `file:` fails.

### What the host keeps doing

The server runs on its own threads. The page session runs one call at a time, so the agent's calls and the host's calls take turns. The host keeps its frame loop: `AdvanceAsync` or `starling_advance`, then a render when `NeedsRenderAsync` or `starling_needs_render` says the frame changed. That loop runs the page's timers and shows what the agent did. A `browser_screenshot` does not clear that flag.

A host that starts the server before its first load must run its frame loop before a page exists. `AdvanceAsync` throws `NoPageLoadedException` until then, and `starling_advance` fails with `STARLING_ERROR_NO_PAGE`.

`PageSession.Stop` and `starling_stop` stop the load in progress, whoever started it. A tool call that was waiting for that load returns an error.

### In the samples

The [Swift host](../samples/SwiftHost/README.md) and the [MAUI browser](../samples/MauiBrowser/README.md) have three MCP controls at the right of the toolbar:

| Control | Action |
|---|---|
| Allow anonymous | Serves any process on the machine, with no token. Asks for confirmation first. |
| Copy | Copies the token to the clipboard. |
| MCP button | Starts and stops the server. It is green while the server is on. |

The server listens at `http://127.0.0.1:3078/mcp`. A change to "Allow anonymous" restarts a running server. The app makes a new token each time it starts, unless `STARLING_MCP_TOKEN` is set.

Set `STARLING_MCP_URL` to another loopback URL to change that address and to start with the server on. It starts for clients with the token.

The repository's `.mcp.json` registers `http://127.0.0.1:3078/mcp` as the `starling` server. It sends the token from `STARLING_MCP_TOKEN`. To use it, set the same token for the app and for the agent:

```bash
export STARLING_MCP_TOKEN=$(openssl rand -hex 32)
```

```bash
STARLING_MCP_URL=http://127.0.0.1:3078/mcp tools/run-swift-browser.sh
```

Then start the agent from the same shell. For a harness that needs manual setup, register an HTTP MCP server with the same URL and an `Authorization: Bearer <token>` header.

## Browser tools

Every tool returns `ok`, `url`, `title`, `canGoBack`, `canGoForward`, `isBusy`, `error` and `detail`. `isBusy` is true while the page has not fired `load`. Coordinates are CSS pixels from the viewport's top-left corner.

| Tool | Arguments | Result in `detail` |
|---|---|---|
| `browser_navigate` | `url`: an `http`, `https` or `data` URL, or `about:blank` | `httpStatus`. Waits for the load. |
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
- The host chooses the clients the server serves with `McpClientAccess`, as [Who can connect](#who-can-connect) describes. The headless host and the telemetry daemon serve anonymous clients.
- MCP 2025-11-25 makes authorization optional. Its Authorization section says that an HTTP server that supports authorization SHOULD use OAuth 2.1 and protected resource metadata. Starling checks one static bearer token instead, and it publishes no protected resource metadata.

`initialize` returns the server's capabilities, which follow the tool groups, resources and prompts that the host loaded.
