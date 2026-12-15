# Goo browser sample

Open a web page in a [Goo](https://github.com/obselate/goo) window. Enter an address, follow links and use Back or Forward to revisit pages. You can reload the page or stop it while it loads.

## Run

The sample uses `PageSession` for the page and Vulkan for the window. Tests covered Apple silicon Macs and Linux with Wayland.
On Linux, start a Wayland session. On macOS, the Goo package supplies MoltenVK. Run from this folder:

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

## Limits

- The host advances the page about 30 times a second. `PresentIfChangedAsync` delivers only changed frames.
- Goo uploads a premultiplied copy of each borrowed bitmap as a new GPU image.
- Wheel input scrolls 100 CSS pixels for each wheel unit Goo reports. This has not been tuned for trackpads.
- On macOS, Goo 0.33.1 can stretch the whole window for a frame while it resizes. Goo sets no present scaling mode, so MoltenVK scales the last frame to the new size.
