# MAUI browser sample

A small .NET MAUI browser shell over `PageSession`. It has back, forward, reload or stop, and an address bar. It runs on Mac Catalyst on Apple silicon.

## Run

Install the Mac Catalyst workload into the SDK that [global.json](../../global.json) picks. Then run from this folder:

```bash
dotnet workload install maui-maccatalyst
dotnet build -t:Run -c Release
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

The MCP button at the right of the toolbar starts and stops the [Model Context Protocol server](../../docs/mcp.md#in-the-samples) on the page session. The server listens at `http://127.0.0.1:3078/mcp`, and an agent can load the first page. A client sends the token that the copy button copies. "Allow anonymous" serves any process on the machine instead, after a confirmation.

Set `STARLING_MCP_TOKEN` to use that token instead of a new one each run. Set `STARLING_MCP_URL` to another loopback URL to change that address and to start with the server on:

```bash
STARLING_MCP_URL=http://127.0.0.1:4078/mcp tools/run-maui-browser.sh
```

## Native AOT

The Native AOT publish excludes the iOS static libraries of the opt-in WebGPU backend and turns off Silk.NET's static SDL binding. Mac Catalyst would otherwise link those iOS libraries and fail. To drop the SDL symbols, the project edits `_ProcessedReferenceNativeSymbol`, a private item of the Mac Catalyst SDK. An SDK update can break this.

## Limits

- Wasmtime has no Mac Catalyst native library. The project bundles the macOS arm64 `libwasmtime.dylib`, so the app runs on Apple silicon only.
- The host advances and paints the whole page on a timer. While frames stay the same, it slows to one frame a second.
