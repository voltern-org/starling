# Starling

Use `starling browse` to follow links and fill out forms in your terminal. Use `starling render` to save a page as a PNG.

Starling is a preview. Install it as a .NET tool or [download a standalone build](#install-without-net).

The .NET tool needs the .NET SDK, version 10 or later. On Linux x64 and arm64, macOS arm64 and Windows x64 the tool is a native executable. On other platforms it needs the .NET 11 runtime and a matching [native font library](https://github.com/voltern-org/starling/blob/main/docs/development.md#build-the-font-library).

```bash
dotnet tool install --global Starling
starling browse https://example.com
```

`browse` opens in picture view, which needs a terminal with the Kitty graphics protocol, such as Kitty or Ghostty. Press `v` in any terminal to switch to a text outline of the page.

| Command | Result |
|---|---|
| `starling browse <url-or-file> [--allow-local-files] [--touch]` | Opens the page in the terminal. `--touch` sends presses and drags as one touch contact. |
| `starling render <url-or-file> [-o out.png] [--viewport WxH] [--font-size N] [--frames N] [--frame-step 16ms] [--dump-layout] [--allow-local-files] [--isolate [--timeout 30s] [--memory-limit 512M]]` | Writes a PNG of the page. `--font-size` sets the default font size in CSS px. It is 16 when omitted. `--frames` writes that many frames, `--frame-step` apart. `--isolate` renders in a [worker process](#render-in-a-worker-process). |
| `starling tokenize <file>` | Prints the HTML tokens of a file. |
| `starling completion <bash\|zsh\|fish\|powershell>` | Prints the tab-completion script for a shell. |

Options can come before or after the URL. `starling <command> --help` lists a command's options, and `starling --version` prints the version. `starling` exits with 0 on success, 1 when the command fails, 2 on a usage error and 130 when canceled with Ctrl+C or SIGTERM.

`--allow-local-files` lets a local page read the files in its own folder and below, from script and through `crossorigin` elements. A saved page that turns hostile could then read those files and send them out. Without the flag, the page's script reads no local file.

## Render in a worker process

`render --isolate` runs the render in a new `starling` process and waits for it. A crash or hang ends only that worker, and `render` reports the failure with exit code 1.

- `--timeout` stops the worker after that time, start-up included. It takes milliseconds or an `ms` or `s` suffix.
- `--memory-limit` sets the worker's managed heap limit through the .NET `DOTNET_GCHeapHardLimit` setting. `K`, `M` and `G` are powers of 1024. An allocation over the limit fails in the worker. A page script gets it as an uncaught error, and the page still renders.
- Ctrl+C or SIGTERM cancels the render. `render` kills a worker that has not exited 2 seconds later, then exits with 130.
- The worker writes into a hidden `.starling-render-*` folder beside the output. Its files replace the output files only when the render completes. A failed, timed-out or canceled render leaves the earlier output unchanged.
- With telemetry export on, the worker reports as the `starling-render-worker` service, and its spans sit under the `render.isolated` span of the render that started it.
- When its input closes, the worker cancels the render. It exits after 2 seconds if the render has not stopped, so it does not outlive a `render` process that was killed. A killed `render` process leaves its hidden folder behind.

The worker is not a sandbox. It runs as the same user, with the same file and network access, so `--allow-local-files` has the same risk. Each render starts its own worker, which adds the start-up time of one process.

## Browse a page

The picture and outline views both have a toolbar. Click `←` or `→` to move through history. Click `↻` to reload. While a page loads, click `■` or press Escape to stop. Click `EXIT` at the right to quit the browser. Click the address box or press Ctrl+L to type or paste a URL. Press Enter to open it or Escape to cancel. In terminals that support it, hold Shift to select outline text with the mouse.

Each tab keeps its page, view, scroll position and history. Tabs share cookies. Links and forms with `target="_blank"` and user-activated `window.open()` calls open foreground tabs. A named target reuses its tab until you close it. The toolbar shows the active tab number and total, such as `2/3`.

In picture view, Ctrl+click or middle-click a link to open a new background tab. The terminal must forward the mouse event to Starling.

With `--touch`, a tap activates its target unless the page cancels the touch. A swipe scrolls the innermost container that can move, then the page.

| Action | Toolbar | Keyboard |
|---|---|---|
| Open a tab and type an address | `+` | Ctrl+T |
| Switch to the previous tab | `‹` | Alt+P, Ctrl+Page Up or Ctrl+Shift+Tab |
| Switch to the next tab | `›` | Alt+N, Ctrl+Page Down or Ctrl+Tab |
| Close the active tab | `×` | Ctrl+W or Alt+W. Closing the last tab quits. |
| Quit the browser | `EXIT` | `q` while browsing |

With more than one tab open, `EXIT` and `q` ask “Do you want to close all tabs?” Press Y to quit. N, Enter or Escape keeps all tabs open.

Some terminals send Ctrl+Tab as Tab or keep Ctrl+W for themselves. Use Alt+N, Alt+P or Alt+W in those terminals.

| Input | Picture | Outline |
|---|---|---|
| Click | Clicks the page. A click in a text field or editable area starts typing. | — |
| Drag, Shift+click | Selects text | — |
| Wheel | Scrolls | — |
| `j` `k`, Down, Up | Scroll by a line | Move to the next or previous row |
| Space, Page Down, Page Up | Scroll by a page | Move by a page |
| `g` `G`, Home, End | Go to the top or bottom | Go to the first or last row |
| Tab, Shift+Tab | Go to the next or previous link or control | Same |
| `]` `[` | Go to the next or previous heading | Same |
| Enter | Activates the row. A text field starts typing. | Activates the row. A text field opens a prompt for its new value. |
| `i` | Starts typing | — |
| `y` | Copies the selection | — |
| `o` | Opens a URL | Same |
| `b` `f` `r` | Back, forward, reload | Same |
| `q` | Quits and closes all tabs | Same |

While typing, the bottom line shows `-- TYPING --`. Tab commands and Ctrl+L still work. Escape stops typing. The page runs its own editing keys, such as Shift with an arrow to select, Control or Alt with an arrow to move by word, Control+A to select all and Control+X to cut. Control+C quits `browse`, so use `y` to copy.

What the page copies or cuts goes to the system clipboard through the OSC 52 escape sequence, when the terminal allows it. Text pasted into the terminal goes to the page as a paste.

## Install without .NET

Each [GitHub release](https://github.com/voltern-org/starling/releases) has a native build for Linux x64 and arm64, macOS arm64 and Windows x64.

1. Download the archive for your platform and the checksum file:

   | Platform | Archive |
   |---|---|
   | Linux x64 | `starling-<version>-linux-x64.tar.gz` |
   | Linux arm64 | `starling-<version>-linux-arm64.tar.gz` |
   | macOS arm64 | `starling-<version>-osx-arm64.tar.gz` |
   | Windows x64 | `starling-<version>-win-x64.zip` |
   | Checksums | `starling-<version>-SHA256SUMS.txt` |

2. Check the archive in the download folder. On Linux, run `sha256sum -c --ignore-missing starling-<version>-SHA256SUMS.txt`. On macOS, run `shasum -a 256 -c --ignore-missing starling-<version>-SHA256SUMS.txt`. On Windows, compare `(Get-FileHash starling-<version>-win-x64.zip).Hash` with the archive's line in the file, ignoring case.
3. Extract the archive. It holds a `starling-<version>-<platform>` folder with the `starling` executable, its native libraries and the license notices. Keep these files together.
4. Add that folder to `PATH` in the shell's startup file, then run `starling --version`.

On macOS, with the archive for version 0.9.0:

```bash
mkdir -p ~/.local/opt
tar -xzf starling-0.9.0-osx-arm64.tar.gz -C ~/.local/opt
export PATH="$HOME/.local/opt/starling-0.9.0-osx-arm64:$PATH"
```

If macOS refuses to open `starling` because it cannot check the developer, remove the download mark from the folder:

```bash
xattr -dr com.apple.quarantine ~/.local/opt/starling-0.9.0-osx-arm64
```

## Complete commands with Tab

Load the script in the shell's startup file. Tab then completes commands, options and the shell names. Where no command or option matches, Tab completes file names.

| Shell | Startup file | Line |
|---|---|---|
| bash | `~/.bashrc` | `eval "$(starling completion bash)"` |
| zsh | `~/.zshrc`, after `compinit` | `source <(starling completion zsh)` |
| fish | `~/.config/fish/config.fish` | `starling completion fish \| source` |
| PowerShell | `$PROFILE` | `starling completion powershell \| Out-String \| Invoke-Expression` |

`render` and `browse` tell the terminal what they are doing with the [Program Status Protocol](https://www.superlogical.com/rex/docs/build/program-status), an escape sequence numbered 7501. `render` says working, then done or error, when stderr is a terminal. `browse` says working while a page loads and idle once it is ready.

On Linux, AVIF requires libavif. Oversized JPEG images require libturbojpeg. See the [image decoding requirements](https://github.com/voltern-org/starling/blob/main/docs/development.md).

To embed the engine in a .NET app, use the `Starling.Engine` package. See the [repository](https://github.com/voltern-org/starling) for documentation.

Starling is licensed under Apache-2.0. Third-party notices are in `THIRD_PARTY_NOTICES.md` in this package.
