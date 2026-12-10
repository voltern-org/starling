# Model Context Protocol

Starling has a loopback Model Context Protocol (MCP) server. Any host that owns a [PageSession](page-session.md) can start it with one call. An agent can then load pages, send input, read the page and take screenshots. The headless host and the telemetry daemon use the same server for telemetry.

## Let an agent drive a page

### From .NET

Install the `Starling.Mcp.Browser` NuGet package, or reference `src/Starling.Mcp.Browser/Starling.Mcp.Browser.csproj` from a source checkout. The package brings `Starling.Engine` of the same version.

```bash
dotnet add package Starling.Mcp.Browser
```

Start the server on the session:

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

A client that drives the page can read what the page shows. It can also act as the user on the sites the page is signed in to. The server therefore serves only clients that send the host's token in each request:

```text
Authorization: Bearer <token>
```

The token is an RFC 6750 `b64token`, such as 32 random bytes as base64url text. `McpClientAccess.Bearer.Generate()` makes one.

| Request | Response |
|---|---|
| No `Authorization` header | 401 with `WWW-Authenticate: Bearer realm="starling"` |
| Another token | 401 with `WWW-Authenticate: Bearer realm="starling", error="invalid_token"` |

`McpClientAccess.Anonymous.Instance` and `starling_mcp_start_anonymous` serve any process on the machine, with no token.

`StarlingMcpServer.SetAccess`, `starling_mcp_set_token` and `starling_mcp_set_anonymous` change the access of a running server. The next request uses the new access, and a client with the old token gets 401. The server keeps running, so its status keeps its clients and activity.

`browser_navigate` loads only `http`, `https` and `data` URLs and `about:blank`. It refuses a `javascript:` URL, which would run script in the page, and a `file:` URL. A page that is not a `file:` page cannot load `file:` URLs, and an HTTP redirect to `file:` fails.

`browser_query` and `browser_inspect` leave out password values. A password field's `value` is null, and its serialized HTML has no `value` attribute. A screenshot shows a password as mask characters. A selector can still match a password field's `value` attribute, so a client can find a password that the page wrote into that attribute one character at a time. Typing changes no attribute.

### What the host keeps doing

The server runs on its own threads. The page session runs one call at a time, so the agent's calls and the host's calls take turns. The host keeps its frame loop: `AdvanceAsync` or `starling_advance`, then a render when `NeedsRenderAsync` or `starling_needs_render` says the frame changed. That loop runs the page's animation frames and shows what the agent did. The engine runs the page's timers, loads and network work by itself between calls. A `browser_screenshot` does not clear that flag.

A host that starts the server before its first load must run its frame loop before a page exists. `AdvanceAsync` throws `NoPageLoadedException` until then, and `starling_advance` fails with `STARLING_ERROR_NO_PAGE`.

`PageSession.Stop` and `starling_stop` stop the load in progress, whoever started it. A tool call that was waiting for that load returns an error.

### Show clients and activity

`StarlingMcpServer.GetStatus` and `starling_mcp_status` return what the server served:

| Field | Content |
|---|---|
| Refused | The number of requests that got 401. |
| Clients | Up to 16 clients, most recent first: name, version, tool calls and the time last seen. |
| Activity | The last 50 tool calls and refusals, newest first. |

A tool call entry has the client, the tool, a summary, the result and the duration. The summary is the URL for `browser_navigate`, the selector for `browser_click_selector`, `browser_focus`, `browser_query` and `browser_computed_style`, and the point for `browser_click`, `browser_move` and `browser_scroll_to`. For `browser_type` and a clipboard write it is only the number of characters. The status never holds the token, typed text, keys or clipboard text.

A client takes its name from the `clientInfo` of its `initialize` request. The server then sends an `MCP-Session-Id` header, and the client's later requests carry it. A request without a known session ID is named by its `User-Agent`. A refusal records only the reason and the `User-Agent`, because the server cannot trust a name from a client it refused. Names are at most 64 characters and summaries at most 160, with control characters removed.

`BrowserTools.Groups` and `starling_mcp_tools` list the browser tools in four groups: Navigate, Read, Input and Other. `starling_mcp_tools` needs no session.

### In the samples

The [Swift host](../samples/SwiftHost/README.md), the [MAUI browser](../samples/MauiBrowser/README.md) and the [Avalonia browser](../samples/AvaloniaBrowser/README.md) have an MCP button at the right of the toolbar. It is green while the server is on. It opens a sidebar on the right of the page:

| Section | Content and controls |
|---|---|
| Header | A switch that starts and stops the server. |
| Endpoint | The URL, protocol version, transport and server name. Copies the URL. |
| Access | Token or Anonymous. Anonymous asks for confirmation first. The token shows only its first and last 4 characters. Copies or rolls the token. |
| Navigation | The URL schemes that `browser_navigate` loads. |
| Clients | Each client, its version, its calls and when it last called. |
| Activity | Each tool call and refusal. |
| Tools | The tools, in their groups. |
| Copy client config | Copies an `mcpServers` entry with the URL and the token. |

The server listens at `http://127.0.0.1:3078/mcp`. The app makes a new token each time it starts, unless `STARLING_MCP_TOKEN` is set. A change of access does not restart the server. A rolled token replaces the one from `STARLING_MCP_TOKEN`, so an agent that reads that variable gets 401 until it has the new token.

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
| `browser_query` | `selector`, `limit`, `includeText`, `includeHtml` | Matches in tree order: tag name, id, form control value. A password field's value is null. |
| `browser_computed_style` | `selector`, `property` | The computed value |
| `browser_clipboard` | `action` (`read`, `write`), `text` | The session clipboard's text. It is not the system clipboard. |

To click a point in a screenshot, divide the image coordinate by `pixelsPerCssPixel`.

`tools/list` returns the full input schema of each tool.

## Telemetry server

The headless host starts its MCP server only when `STARLING_HEADLESS_MCP_URL` is set. Run from the repository root:

```bash
STARLING_HEADLESS_MCP_URL=http://127.0.0.1:3078/mcp \
STARLING_HEADLESS_MCP_TOKEN=$STARLING_MCP_TOKEN \
  dotnet run --project src/Starling.Headless -- render https://example.com -o example.png
```

After rendering, the process serves telemetry until Ctrl+C. This endpoint has the telemetry tools only. It does not load or control pages. The repository's `.mcp.json` sends `STARLING_MCP_TOKEN` to port 3078, so the example gives the headless host that token.

The telemetry daemon's endpoint defaults to `http://127.0.0.1:4319/mcp`.

Both MCP endpoints require a bearer token, as the page server does. Each host reads its token from its own variable. When the variable is empty or not set, the host makes a token and prints it:

| Host | Variable | A token the host makes |
|---|---|---|
| Headless host | `STARLING_HEADLESS_MCP_TOKEN` | On stderr, as `[mcp] token <token>` |
| Telemetry daemon | `STARLING_DAEMON_TOKEN` | On the banner's `Token` line |

A host never prints a token from its variable. An invalid token leaves the headless host's MCP server off and stops the daemon. The daemon's REST routes and OpenTelemetry Protocol (OTLP) ports need the same token, as the [daemon README](../src/Starling.Telemetry.Daemon/README.md) describes.

Both expose `browser_telemetry_*` tools and the resources `telemetry://traces`, `telemetry://logs` and `telemetry://metrics`. The tools live in `Starling.Telemetry`, so a host that embeds only the engine does not load OpenTelemetry.

## Transport

The server implements the Streamable HTTP transport of MCP 2025-11-25 without session state, on `ModelContextProtocol.Core` and `System.Net.HttpListener`. It needs no ASP.NET Core, so it runs in a Native AOT library.

- The endpoint is an `http` URL on a loopback host with a path, such as `http://127.0.0.1:3078/mcp`. A `localhost` endpoint also answers on `127.0.0.1`.
- A client sends each JSON-RPC message as a POST with `Accept: application/json, text/event-stream`. The server answers a request with one Server-Sent Events response, and a notification with 202.
- GET and DELETE return 405. The server opens no stream of its own and sends no notifications.
- The `initialize` response carries an `MCP-Session-Id` of 32 hexadecimal digits. The ID only names the client in the status. The server does not require it, and it never answers 404 for an unknown ID.
- A request whose `Host` header does not name the endpoint's host gets 404. A request with an `Origin` header that is not a loopback origin gets 403. A web page on another site therefore cannot call the server.
- The host chooses the clients the server serves with `McpClientAccess`, as [Who can connect](#who-can-connect) describes. The headless host and the telemetry daemon require a token, as [Telemetry server](#telemetry-server) describes.
- MCP 2025-11-25 makes authorization optional. Its Authorization section says that an HTTP server that supports authorization SHOULD use OAuth 2.1 and protected resource metadata. Starling checks one static bearer token instead, and it publishes no protected resource metadata.

`initialize` returns the server's capabilities, which follow the tool groups, resources and prompts that the host loaded.
