# Display a web page on a rotating cube

The app displays the same web page on all six sides of a rotating cube.
A second web page adds controls over the scene. Click **Switch sky** to change both pages from day to dusk.
Click **Dusk** to return to daylight.

## Build the local packages

On Linux, use the repository .NET SDK, stable Rust, `glslangValidator`, a C++17 compiler and Vulkan and X11 development headers.
Run from the repository root. Choose a fresh version after changes because NuGet caches restored packages.

```sh
version=0.1.0-vol188.3
feed="$PWD/.amp/in/orb-backup/feed"
dotnet pack src/Starling.Package -c Release -p:Version=$version -o "$feed"
dotnet pack src/Starling.Rendering.Vello -c Release -p:Version=$version -o "$feed"
```

The Vello package includes native libraries for the build machine. To include other builds, pass
`-p:VelloRuntimeAssets=/absolute/path/to/assets` to the second command. Place both native libraries for each
additional runtime under its identifier, for example `assets/osx-arm64/` or `assets/win-x64/`.
A supplied pair replaces the local pair for that runtime. See [MetalHost](../MetalHost/README.md)
for macOS and [PackageChecks](../VelloGpu/README.md#build-and-consume-windows-x64-assets) for Windows.

## Run outside the repository

Copy `samples/VelloHost` and the repository `nuget.config` to an empty directory. In that configuration, add
`<add key="local" value="/absolute/path/to/feed" />` under `packageSources` and
`<packageSource key="local"><package pattern="Starling.*" /></packageSource>` under `packageSourceMapping`.
Keep the Six Labors feed for the Fonts preview. From the new directory, run:

```sh
dotnet build VelloHost -c Release -p:StarlingVersion=0.1.0-vol188.3
app=VelloHost/bin/Release/net11.0/VelloHost.dll
dotnet "$app" --window
```

Use an X11 display and a Vulkan 1.3 graphics and compute queue that can present to it.
Press Escape to close the 640 × 480 window.

| Argument | Result |
| --- | --- |
| None | Draw 120 offscreen frames. Change both pages halfway through. Reject a target write while a reader holds the previous frame. |
| `--verify` | Also reject multisample metadata and explicitly export both versions to check color and transparency. |
| `--record cube.rgba` | Copy each composed frame to a raw RGBA8 file for playback at 30 frames per second. |
| `--cpu` | Render the face with Vello CPU and check its color without opening Vulkan. |

## Use your own Vulkan resources

Both pages use the host’s device and queue. The host keeps the cube page and draws the controls into a separate image.
Wait for the frame fence before releasing either reader. See [device and image requirements](../../docs/packages/Starling.Rendering.Vello.md).
