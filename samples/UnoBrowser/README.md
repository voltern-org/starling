# Uno Platform browser sample

Open a web page in an Uno Platform window. Enter an address or follow a link. Use the toolbar to go back, go forward, reload the page or stop loading.

## Run

The app uses `PageSession` and Uno’s Skia desktop target, `net11.0-desktop`. Tests covered macOS and Linux with X11.
The root [global.json](../../global.json) selects Uno.Sdk 7.0.22 under `msbuild-sdks`. Run from this folder:

```bash
dotnet run -c Release
```

Pass a URL or an absolute file path to open it at start:

```bash
dotnet run -c Release -- https://example.com
```

A Debug build adds the Uno Studio toolbar in the top left corner. It sits over the back and forward buttons. Drag it aside.

## Run with the script

From the repository root, build and start a Release build on CoreCLR:

```bash
tools/run-uno-browser.sh
```

Publish and start a Native AOT build instead:

```bash
tools/run-uno-browser.sh --aot
```

Either form takes a URL or an absolute file path as its last argument:

```bash
tools/run-uno-browser.sh https://example.com
```

| Mode | Output | First build |
|---|---|---|
| Default | `artifacts/uno-browser/coreclr/Starling.UnoBrowser` | About 1 minute |
| `--aot` | `artifacts/uno-browser/aot/Starling.UnoBrowser` | About 2 minutes |

The script rebuilds when the sample, shared browser input, engine source or root build settings change. Otherwise it starts the existing app. A second run waits while another run builds.

Uno's macOS and Windows runtime assemblies report trim and AOT warnings. The project keeps those two summary warnings, IL2104 and IL3053, from failing the publish.

## Limits

- The host advances the page about 30 times a second. `PresentIfChangedAsync` delivers only changed frames.
- The view retains the frame lease until Skia releases the image pixels.

## Agent tools

Uno Platform offers two Model Context Protocol (MCP) servers. The docs server searches the Uno docs. The app server drives a running Uno app. To add both to Claude Code:

```bash
claude mcp add --scope user --transport http uno https://mcp.platform.uno/v1
claude mcp add --scope user --transport stdio "uno-app" -- dotnet dnx -y uno.devserver --mcp-app
```

The app server needs you to sign in to an Uno Platform account. Point it at `UnoBrowser.slnx` in this folder as its solution.
