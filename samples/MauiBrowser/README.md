# MAUI browser sample

A small .NET MAUI browser shell over `PageSession`. It has back, forward, reload or stop, and an address bar. It runs on Mac Catalyst on Apple silicon.

## Run

Install the Mac Catalyst workload into the SDK that [global.json](../../global.json) picks. Then run from this folder:

```bash
dotnet workload install maui-maccatalyst
dotnet build -t:Run -c Release
```

Use Release. A Debug build of a Mac Catalyst app paints a page frame about 50 times slower.

## Run the Native AOT build

The project publishes with Native AOT. From the repository root:

```bash
tools/run-maui-browser.sh
```

The script publishes the app to `artifacts/maui-browser/Starling.app` and starts it. It publishes again only when a file in `samples/MauiBrowser`, `src` or the root build settings is newer than the last publish. A publish takes about three minutes.

The build excludes the iOS static libraries of the opt-in WebGPU backend and turns off Silk.NET's static SDL binding. Mac Catalyst would otherwise link those iOS libraries and fail. To drop the SDL symbols, the project edits `_ProcessedReferenceNativeSymbol`, a private item of the Mac Catalyst SDK. An SDK update can break this.

## Limits

- Wasmtime has no Mac Catalyst native library. The project bundles the macOS arm64 `libwasmtime.dylib`, so the app runs on Apple silicon only.
- Pages render at one device pixel per CSS pixel. Retina displays scale them up.
- The host advances and paints the whole page on a timer. While frames stay the same, it slows to one frame a second.
