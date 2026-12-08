# Swift host

A macOS AppKit app that shows one page drawn by the Starling engine. It calls the engine through the C interface in [starling.h](../../src/Starling.Native/starling.h).

## Run with the script

From the repository root, publish the engine library, build the app and start it:

```bash
tools/run-swift-browser.sh https://example.com/
```

The URL is optional. The library goes to `artifacts/swift-browser/lib` and the release build of the app to `artifacts/swift-browser/build`. The first run takes about 90 seconds.

The script republishes the library when engine source or root build settings change. It rebuilds the app when its sources or the library change. Otherwise it starts the existing app. A second run waits while another run builds.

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
