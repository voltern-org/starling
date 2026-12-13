# Load a page and check the result from C

This program opens a local page, follows a link and types into a text field. It saves images so you can see how the page changes.

## Check the saved images

Each image has two files: `.rgba` for raw pixels and `.ppm` for viewing.

| File name | What to check |
|---|---|
| `native` | The first view of `page.html` |
| `native-input` | The page after typing |
| `native-scale2` | The page at twice the pixel density |

## What the program checks

`main.c` calls `libStarling.Native.dylib` through the C interface in [starling.h](../../src/Starling.Native/starling.h). The program exits with code 1 if an expected change fails to appear.

- Navigation: check the URL and title after following a link, going back or forward and reloading.
- Input: check clicks, pointer movement, keys, typing, timers, scrolling and resizing against the rendered pixels. Typing “å” must send that key in `keydown`. Shift+Tab moves focus back. Pressing, moving and releasing over one element produces one click.
- Display: check the cursor before loading and over a link. Check the dirty flag after an idle step, scrolling and rendering with short and full buffers. Check frame size and pixels at scale 2, then restore scale 1. Resize a new session before loading and check its first frame.
- Errors: check invalid buttons and modifiers, missing pages or files, missing text focus, short buffers and cancelled loads. Read the cancellation message from a second thread.

For cancellation checks, a local server holds a request open. The program stops a load from another thread. It checks that `starling_stop` and `starling_session_destroy` can each cancel a load independently. Stopping an idle or destroyed session must leave the next load or replacement session unaffected.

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
