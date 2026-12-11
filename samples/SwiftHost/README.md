# Swift host

A macOS AppKit app that shows one page drawn by the Starling engine. It calls the engine through the C interface in [starling.h](../../src/Starling.Native/starling.h).

A bar sweeps along the top of the page while a load to another document is in progress, until the page fires `load`. That includes a link the page follows inside a click: while an engine call runs longer than 150 ms, the app reads `starling_navigating` from the main thread. A call that runs longer than 500 ms with no load in progress, such as slow input or script, spins a small indicator at the end of the address bar instead. For a page with scripts, the engine returns at the page's first frame and runs the rest of the load on its own threads, so input reaches the page while it loads. The app calls the engine once per frame, every 33 ms, to run animation frames and draws when the page changed. The stop button stops the rest of the load. The mouse pointer takes the shape the page asks for, such as a hand over a link. Cut, Copy and Paste in the Edit menu, and their Command shortcuts, exchange plain text between the page and the macOS clipboard.

## Run with the script

From the repository root, publish the engine library and the bookmark plugin, build the app and start it:

```bash
tools/run-swift-browser.sh https://example.com/
```

The URL is optional. The sidebar shows the [WasmDirectPlugin](../WasmDirectPlugin) bookmarks unless `STARLING_PLUGIN_URL` or `STARLING_PLUGIN_WASM` is set. To run with no sidebar, set `STARLING_PLUGIN_WASM` to the empty string:

```bash
STARLING_PLUGIN_WASM= tools/run-swift-browser.sh https://example.com/
```

The library goes to `artifacts/swift-browser/lib` and the release build of the app to `artifacts/swift-browser/build`. The first run takes about 90 seconds.

The script republishes the library when engine source or root build settings change. It republishes the plugin when its project changes, and rebuilds the app when its sources or the library change. Otherwise it starts the existing app. A second run waits while another run builds.

## Build on macOS arm64

Run these from the repository root.

```bash
dotnet publish src/Starling.Native -c Release -r osx-arm64 -o samples/SwiftHost/bin
```

```bash
swift build --package-path samples/SwiftHost
```

To link a library published to another folder, set `STARLING_LIB_DIR` to that folder's absolute path for the `swift build` step.

## Run

```bash
samples/SwiftHost/.build/debug/SwiftHost https://example.com/
```

The URL is optional. Engine errors go to standard error.

Set `STARLING_PLUGIN_URL` to show a second page in a 300-point sidebar on the left. The sidebar has its own engine session. When that page sets its fragment to `open=<count>:<percent-encoded address>`, the main page opens the address.

Set `STARLING_PLUGIN_WASM` to the path of a WebAssembly plugin to show it in the same sidebar instead, with no page. The module's exports name one of two contracts:

- [ui.wit](../WasmDirectPlugin/Plugin/wit/ui.wit): the plugin returns draw operations and Starling paints them. [WasmDirectPlugin](../WasmDirectPlugin) is an example.
- [widgets.wit](../WasmWidgetPlugin/wit/widgets.wit): the plugin returns widgets. Starling lays them out, paints them in its own look and tells the plugin which action a press chose. [WasmWidgetPlugin](../WasmWidgetPlugin) is an example.

Both examples list bookmarks. When a plugin calls `open-url`, the main page opens the address. The app exits with an error when both variables are set.

Starling runs a plugin on `Starling.Wasm`, its own WebAssembly interpreter, so a plugin does not use `libwasmtime.dylib`.

The MCP button at the right of the toolbar opens a sidebar that lets an agent drive the main page over the [Model Context Protocol](../../docs/mcp.md#in-the-samples). Its switch starts and stops the server with `starling_mcp_start` and `starling_mcp_stop`. Its access controls call `starling_mcp_set_token` and `starling_mcp_set_anonymous` on the running server. While the sidebar is open, it reads `starling_mcp_status` each second for the clients and activity. It lists the tools from `starling_mcp_tools`. The server listens at `http://127.0.0.1:3078/mcp`. Set `STARLING_MCP_URL` to another loopback URL to change that address and to start with the server on. Set `STARLING_MCP_TOKEN` to use that token instead of a new one each run.

In both modes the main page opens only `http` and `https` addresses with a host. It ignores any other request.

To show the widget example, publish it and name it:

```bash
dotnet publish samples/WasmWidgetPlugin -c Release
```

```bash
STARLING_PLUGIN_WASM="$PWD/samples/WasmWidgetPlugin/bin/Release/net10.0-netwasm/publish/WasmWidgetPlugin.wasm" tools/run-swift-browser.sh https://example.com/
```

To run the app you built yourself with an example plugin, publish the plugin first:

```bash
dotnet publish samples/WasmDirectPlugin/Plugin -c Release
```

```bash
STARLING_PLUGIN_WASM="$PWD/samples/WasmDirectPlugin/Plugin/bin/Release/net10.0-netwasm/publish/WasmDirectPlugin.wasm" samples/SwiftHost/.build/debug/SwiftHost https://example.com/
```
