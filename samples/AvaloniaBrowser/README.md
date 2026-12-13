# Avalonia browser sample

An [Avalonia](https://docs.avaloniaui.net/) 12 browser shell with one live `PageSession` per tab. It has been run on Linux under X11 only.

The window has back, forward, reload or stop, an address bar, an error row and a loading bar. The page receives primary, middle and right button presses, wheel scrolling, keys and text. The mouse pointer takes the shape the page asks for. Copy, cut and paste shortcuts exchange plain text between the page and the system clipboard. They use Command on macOS and Control elsewhere. The MCP button opens a sidebar that lets an agent drive the page.

## Use tabs

| Action | Mouse | Keyboard |
|---|---|---|
| Open a blank tab | Click + | Ctrl+T (Command+T on macOS) |
| Open a link in a background tab | Middle-click or Ctrl+click (Command+click on macOS) | |
| Switch tabs | Click a tab title | Ctrl+Tab or Ctrl+Shift+Tab |
| Close a tab | Click its × | Ctrl+W (Command+W on macOS) closes the active tab |

Tabs share cookies. Each tab keeps its page, history and address. Links, forms and user-activated `window.open()` calls that request a new tab open in the foreground. A named target reuses the open tab with that name. Closing the last tab closes the window.

## Run

No workload is needed. Run from this folder:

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
tools/run-avalonia-browser.sh
```

Publish and start a Native AOT build instead:

```bash
tools/run-avalonia-browser.sh --aot
```

Either form takes a URL or an absolute file path as its last argument:

```bash
tools/run-avalonia-browser.sh https://example.com
```

| Mode | Output | First build |
|---|---|---|
| Default | `artifacts/avalonia-browser/coreclr/Starling.AvaloniaBrowser` | About 40 seconds |
| `--aot` | `artifacts/avalonia-browser/aot/Starling.AvaloniaBrowser` | About 2 minutes |

The times are with the engine projects already built. The script rebuilds when the sample, its fonts, engine source or root build settings change. Otherwise it starts the existing app. A second run waits while another run builds.

Native AOT on Linux needs `clang`. The script passes `StarlingAot=true`, and the project turns on `PublishAot` for itself only. A global `-p:PublishAot=true` would also run trim analysis on each engine library as it compiles.

## Let an agent drive the page

The sidebar works as in the [MAUI sample](../MauiBrowser/README.md#let-an-agent-drive-the-page). Its switch starts and stops the [MCP server](../../docs/mcp.md#in-the-samples) on the page session at `http://127.0.0.1:3078/mcp`. Token mode copies or rolls the token. Anonymous mode serves any process on the machine, after a confirmation.

The server stays with the tab that started it, even in the background. Stop it before starting it in another tab. Closing its tab stops the server.

Set `STARLING_MCP_TOKEN` to use that token instead of a new one per tab. Set `STARLING_MCP_URL` to another loopback URL to change that address and start the server on the first tab.

## How it drives the page

Each tab calls the engine once per frame, every 33 ms, on a pool thread. Each call applies the input that arrived since the last one, runs one frame of page work and paints when the page changed. Input that arrives during a slow call waits for the next one. Bursts of moves, resizes and scrolls merge into one engine call.

A page with scripts shows its first frame while the rest of its load runs. The loading bar also shows when a call takes longer than 150 ms, such as a load that a link click starts.

## Limits

- Text arrives as committed characters. The sample does not connect input method composition.
- Wheel input scrolls 40 CSS pixels for each line Avalonia reports. This has not been tuned for trackpads.
- `PresentIfChangedAsync` sends changed frames to the UI thread. The view copies the borrowed pixels into an Avalonia bitmap before the callback returns.
- The sample embeds the Geist fonts from the MAUI sample's folder.
