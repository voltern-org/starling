# Native host

`main.c` calls the Starling engine through the NativeAOT shared library `libStarling.Native.dylib`. The C interface is in [starling.h](../../src/Starling.Native/starling.h).

The program loads `page.html` and writes the first frame as `native`. It then checks the history exports: URL and title text, a link click, back, forward, reload, and a stop that cancels a load from a second thread. After that it calls each input export once and checks the rendered pixels: click, pointer move, key press, typed text, timer advance, scroll and resize. It also types "å" and checks that the page saw a `keydown` with that key. It writes the frame after typing as `native-input`. Then it checks the frame pipeline: the dirty flag after an idle advance, a scroll, a short-buffer render and a full render, the frame size and pixels at device scale 2, written as `native-scale2`, and the size back at scale 1. Then it checks the modifier and button exports through the page title: Shift+Tab moves focus back, and a pointer down, held move and up over one element give one click. It also checks that an unknown modifier bit or button fails. It resizes a new session before its first load and checks that the first frame has that size. It checks the per-session error codes: no page, no focused text control, a missing file, a buffer too small and a stopped load, whose text it also reads from a second thread. It checks that `starling_cursor` reports the default cursor before the first load and the pointer cursor over a link. Each frame is saved as `.rgba` (raw bytes) and `.ppm`. The program exits with 1 if any check sees no change.

For cancellation checks, a loopback server receives the navigation request and holds its response. The harness checks that `starling_stop` and `starling_session_destroy` each cancel an active load without help from the other. It also checks that a stop on an idle session does not cancel the next load, and that a stop on a destroyed session does not affect its replacement.

## Build and run on macOS arm64

```bash
dotnet publish src/Starling.Native -c Release -r osx-arm64 -o samples/NativeHost/bin
```

```bash
clang -O2 -o samples/NativeHost/bin/nativehost samples/NativeHost/main.c
```

```bash
mkdir -p samples/NativeHost/bin/frames && samples/NativeHost/bin/nativehost samples/NativeHost/bin/libStarling.Native.dylib "file://$PWD/samples/NativeHost/page.html" samples/NativeHost/bin/frames
```

## Deploy the library

Put `libwasmtime.dylib` in the same folder as `libStarling.Native.dylib`. The engine loads it for every page that runs scripts. The other `.dylib` files in the publish folder serve the opt-in ImageSharp WebGPU rasterizer and are not needed for CPU paint.
