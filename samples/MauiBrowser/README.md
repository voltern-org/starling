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

The script builds again only when a file in `samples/MauiBrowser`, `src` or the root build settings is newer than the mode's last build. Otherwise it starts the existing app. A second run waits while another run builds.

## Native AOT

The Native AOT publish excludes the iOS static libraries of the opt-in WebGPU backend and turns off Silk.NET's static SDL binding. Mac Catalyst would otherwise link those iOS libraries and fail. To drop the SDL symbols, the project edits `_ProcessedReferenceNativeSymbol`, a private item of the Mac Catalyst SDK. An SDK update can break this.

## Limits

- Wasmtime has no Mac Catalyst native library. The project bundles the macOS arm64 `libwasmtime.dylib`, so the app runs on Apple silicon only.
- The host advances and paints the whole page on a timer. While frames stay the same, it slows to one frame a second.
