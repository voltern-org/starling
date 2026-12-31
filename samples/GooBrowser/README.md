# Goo browser sample

Open a web page in a [Goo](https://github.com/obselate/goo) window. Enter an address, follow links and use Back or Forward to revisit pages. You can reload the page or stop it while it loads.

## Run

The sample uses `PageSession` for the page. Goo uses Metal on macOS and Vulkan on Linux.
On Linux, start a Wayland session. Run this command from the sample folder.

```bash
dotnet run -c Release
```

Pass a URL or an absolute file path to open it at start:

```bash
dotnet run -c Release -- https://example.com
```

## Run with the script

From the repository root, build and start a Release build on CoreCLR:

```bash
tools/run-goo-browser.sh
```

Publish and start a Native AOT build instead:

```bash
tools/run-goo-browser.sh --aot
```

| Mode | Output | First build |
|---|---|---|
| Default | `artifacts/goo-browser/coreclr/Starling.GooBrowser` | About 15 seconds |
| `--aot` | `artifacts/goo-browser/aot/Starling.GooBrowser` | About 1 minute |

The times are with the engine projects already built. The script rebuilds when the sample, shared browser input, engine source or root build settings change. Otherwise it starts the existing app. A second run waits while another run builds.

## Use the macOS resize fix

Goo 0.34.0 can stretch text while you drag a window edge. The [Metal patch](metal-live-resize.patch) presents the frame and the window size change in the same Core Animation transaction. If the next frame is late, the previous frame stays at its original scale in the top left corner.

To build the patched library once, run these commands from the repository root.

```bash
git clone --filter=blob:none --no-checkout https://github.com/obselate/goo.git artifacts/goo-metal/source
git -C artifacts/goo-metal/source checkout --detach e076cf9b5f23ce77bad85f1b6ab968dabdadd81a
git -C artifacts/goo-metal/source apply "$PWD/samples/GooBrowser/metal-live-resize.patch"
(cd artifacts/goo-metal/source && dotnet build Goo/Goo.gsproj -c Release -f net11.0)
tools/run-goo-browser.sh
```

On macOS, both build modes use the local `Goo.dll` while it exists. The build prints `Using local Goo Metal build` and the path. Move `artifacts/goo-metal/source` out of that directory to use the NuGet package again.

## Investigate a pause

GooBrowser writes `performance.log` in `~/Library/Logs/Starling/GooBrowser/` on macOS and under `Starling/GooBrowser/` in the local application data directory on Linux. At 4 MiB it keeps one previous file, `performance.log.1`.

Find the UTC time of the pause. Each operation records its start time, duration, status and trace ID when it finishes. `input.release` marks a mouse release. `session.wait` measures time waiting for another operation to release the page session. This wait can occur inside `input.dispatch`, `goo.advance` or `goo.present`. `goo.present` includes frame preparation (`paint.display_list`), `paint.submit` and delivery to the window. Durations can overlap. Do not add them.

The log keeps navigations, mouse releases, HTTP redirects and errors, and selected operations that take at least 50 ms. It omits URLs, page text and key values. The background writer drops entries if its queue fills. Browsing continues if the log is unavailable.

## Limits

- The host advances the page about 30 times a second. `PresentIfChangedAsync` delivers only changed frames.
- Goo uploads a premultiplied copy of each borrowed bitmap as a new GPU image.
- Wheel input scrolls 100 CSS pixels for each wheel unit Goo reports. This has not been tuned for trackpads.
