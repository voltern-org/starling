# Goo browser sample

A small [Goo](https://github.com/obselate/goo) browser shell over `PageSession`. It has back, forward, reload or stop, and an address bar. Goo draws the window with Vulkan. It has been run on macOS on Apple silicon only.

## Run

No workload is needed. The Goo package brings MoltenVK, its Vulkan driver for macOS. Run from this folder:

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

- The host advances and paints the whole page on a timer. While frames stay the same, it slows to one frame a second.
- The scrollbar cannot be dragged or clicked.
- Each new frame is copied and uploaded to the GPU as a new image.
- Wheel input scrolls 100 CSS pixels for each wheel unit Goo reports. This has not been tuned for trackpads.
- Goo ships a .NET 10 library. The sample runs it on .NET 11.
