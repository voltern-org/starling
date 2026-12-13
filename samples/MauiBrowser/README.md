# MAUI browser sample

Browse a page on your Mac or let an agent use it. Enter an address, follow links and use Back or Forward to revisit pages. Open the sidebar to connect an agent through the Model Context Protocol (MCP).

## Run

The sample uses .NET MAUI and Mac Catalyst on Apple silicon. Starling manages the page through `PageSession`.

Install the Mac Catalyst workload into the SDK that [global.json](../../global.json) picks. Then run from this folder:

```bash
dotnet workload install maui-maccatalyst
dotnet build -c Release -t:Build -t:Run
```

Use Release. A Debug build of a Mac Catalyst app paints a page frame about 50 times slower.

## Run with the script

From the repository root, build and start a Release build on CoreCLR:

```bash
tools/run-maui-browser.sh
```

Publish and start a Native AOT build instead:

```bash
tools/run-maui-browser.sh --aot
```

| Mode | Output | First build |
|---|---|---|
| Default | `artifacts/maui-browser/coreclr/Starling.app` | About 75 seconds |
| `--aot` | `artifacts/maui-browser/aot/Starling.app` | About 3 minutes |

The script rebuilds when the sample, shared browser input, engine source or root build settings change. Otherwise it starts the existing app. A second run waits while another run builds.

## Let an agent drive the page

The button with the MCP logo, at the right of the toolbar, opens the MCP sidebar. The switch in the sidebar starts and stops the [MCP server](../../docs/mcp.md#in-the-samples) on the page session. The logo turns green while the server is on. The server listens at `http://127.0.0.1:3078/mcp`, and an agent can load the first page.

The sidebar shows the server URL, the access mode, the URL schemes an agent can load, the clients, the latest tool calls and refused requests, and the tools. Token mode copies or rolls the token. Anonymous mode serves any process on the Mac, after a confirmation.

A change of access or a rolled token takes effect at the next request. The server keeps running. "Copy client config" copies a `.mcp.json` entry with the URL and, in token mode, the token.

Set `STARLING_MCP_TOKEN` to use that token instead of a new one each run. If the value is not a valid bearer token, the app shows an error and makes a new token. Set `STARLING_MCP_URL` to another loopback URL to change that address and to start with the server on:

```bash
STARLING_MCP_URL=http://127.0.0.1:4078/mcp tools/run-maui-browser.sh
```

## Native AOT

The Native AOT publish excludes the iOS static libraries of the opt-in WebGPU backend and turns off Silk.NET's static SDL binding. Mac Catalyst would otherwise link those iOS libraries and fail. To drop the SDL symbols, the project edits `_ProcessedReferenceNativeSymbol`, a private item of the Mac Catalyst SDK. An SDK update can break this.

## Limits

- Wasmtime has no Mac Catalyst native library. The project bundles the macOS arm64 `libwasmtime.dylib`, so the app runs on Apple silicon only.
- The host advances the page about 30 times a second. `PresentIfChangedAsync` delivers only changed frames.
- The host exports each changed frame to an independent pixel array for Core Graphics.
