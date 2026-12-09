# Sample plugin modules

Published output of the two plugin samples. `Starling.Wasm.Tests` and `Starling.Native.Tests` load them.

| File | Source | Command |
|---|---|---|
| `WasmDirectPlugin.wasm` | `samples/WasmDirectPlugin/Plugin` | `dotnet publish samples/WasmDirectPlugin/Plugin -c Release` |
| `WasmWidgetPlugin.wasm` | `samples/WasmWidgetPlugin` | `dotnet publish samples/WasmWidgetPlugin -c Release` |

Each command writes the module to `bin/Release/net10.0-netwasm/publish/` in the sample's folder. The build gives the same bytes each time. After a change to a sample, publish it and copy the module here.
