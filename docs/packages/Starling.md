# Starling

The `starling` command renders web pages to PNG with Starling, an experimental web engine written in .NET. Version 0.1 is a preview. Install it as a .NET tool, or [download a standalone build](#install-without-net) that needs no .NET.

The .NET tool needs the .NET SDK, version 10 or later. On Linux x64 and arm64, macOS arm64 and Windows x64 the tool is a native executable. On other platforms it needs the .NET 11 runtime.

```bash
dotnet tool install --global Starling
starling render https://example.com -o example.png --viewport 1280x800
```

| Command | Result |
|---|---|
| `starling render <url-or-file> [-o out.png] [--viewport WxH] [--font-size N] [--frames N] [--frame-step 16ms] [--dump-layout] [--allow-local-files]` | Writes a PNG of the page. `--font-size` sets the default font size in CSS px; it is 16 when omitted. `--frames` writes that many frames, `--frame-step` apart. |
| `starling browse <url-or-file> [--allow-local-files]` | Opens the page in the terminal. |
| `starling tokenize <file>` | Prints the HTML tokens of a file. |
| `starling completion <bash\|zsh\|fish\|powershell>` | Prints the tab-completion script for a shell. |

Options can come before or after the URL. `starling <command> --help` lists a command's options, and `starling --version` prints the version. `starling` exits with 0 on success, 1 when the command fails, 2 on a usage error and 130 when canceled with Ctrl+C or SIGTERM.

`--allow-local-files` lets a local page read the files in its own folder and below, from script and through `crossorigin` elements. A saved page that turns hostile could then read those files and send them out. Without the flag, the page's script reads no local file.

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

On macOS, with the archive for version 0.8.0:

```bash
mkdir -p ~/.local/opt
tar -xzf starling-0.8.0-osx-arm64.tar.gz -C ~/.local/opt
export PATH="$HOME/.local/opt/starling-0.8.0-osx-arm64:$PATH"
```

If macOS refuses to open `starling` because it cannot check the developer, remove the download mark from the folder:

```bash
xattr -dr com.apple.quarantine ~/.local/opt/starling-0.8.0-osx-arm64
```

## Complete commands with Tab

Load the script in the shell's startup file. Tab then completes commands, options and the shell names. Where no command or option matches, Tab completes file names.

| Shell | Startup file | Line |
|---|---|---|
| bash | `~/.bashrc` | `eval "$(starling completion bash)"` |
| zsh | `~/.zshrc`, after `compinit` | `source <(starling completion zsh)` |
| fish | `~/.config/fish/config.fish` | `starling completion fish \| source` |
| PowerShell | `$PROFILE` | `starling completion powershell \| Out-String \| Invoke-Expression` |

## Browse a page

`browse` shows a picture of the page in terminals with the Kitty graphics protocol. `v` switches between the picture and a text outline of the page.

Both views have a toolbar. Click `←` or `→` to move through history. Click `↻` to reload. While a page loads, click `■` or press Escape to stop. Click `×` at the right to quit the browser. Click the address box or press Ctrl+L to type or paste a URL. Press Enter to open it or Escape to cancel. In terminals that support it, hold Shift to select outline text with the mouse.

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
| `q` | Quits | Same |

While typing, the bottom line shows `-- TYPING --` and every key goes to the page. Escape stops typing. The page runs its own editing keys, such as Shift with an arrow to select, Control or Alt with an arrow to move by word, Control+A to select all and Control+X to cut. Control+C quits `browse`, so use `y` to copy.

What the page copies or cuts goes to the system clipboard through the OSC 52 escape sequence, when the terminal allows it. Text pasted into the terminal goes to the page as a paste.

`render` and `browse` tell the terminal what they are doing with the [Program Status Protocol](https://www.superlogical.com/rex/docs/build/program-status), an escape sequence numbered 7501. `render` says working, then done or error, when stderr is a terminal. `browse` says working while a page loads and idle once it is ready.

On Linux, AVIF requires libavif. Oversized JPEG images require libturbojpeg. See the [image decoding requirements](https://github.com/voltern-org/starling/blob/main/docs/development.md).

To embed the engine in a .NET app, use the `Starling.Engine` package. See the [repository](https://github.com/voltern-org/starling) for documentation.

Starling is licensed under Apache-2.0. Third-party notices are in `THIRD_PARTY_NOTICES.md` in this package.
