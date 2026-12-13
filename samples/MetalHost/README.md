# Combine two web pages into one image on a Mac

One page fills the background. The other adds a square in the top left corner.
The app simulates clicks on both pages. The background changes from orange to blue, and the square changes from green to yellow.

## Build outside the repository

Use a Mac with Apple silicon, the arm64 .NET 11 SDK and Xcode Command Line Tools.
Start at the repository root. Set `feed` to the absolute path of a local NuGet feed.
Use the same fresh version for `Starling.Engine` and `Starling.Rendering.Vello`.
The latter must include the Metal interop API and both `osx-arm64` native libraries.

```sh
feed=/absolute/path/to/feed
version=0.1.0-metal.1
consumer=$(mktemp -d)
mkdir -p "$consumer/MetalHost/native"
cp samples/MetalHost/*.cs samples/MetalHost/*.csproj "$consumer/MetalHost/"
cp samples/MetalHost/native/host.m "$consumer/MetalHost/native/"
sed -e "/<clear \/>/a\\
    <add key=\"local\" value=\"$feed\" />
" -e '/<packageSourceMapping>/a\
    <packageSource key="local"><package pattern="Starling.*" /></packageSource>
' nuget.config > "$consumer/nuget.config"
cd "$consumer"
dotnet build MetalHost -c Release -p:StarlingVersion="$version"
app=MetalHost/bin/Release/net11.0/MetalHost.dll
dotnet "$app"
dotnet "$app" --verify
```

The build compiles `native/host.m` with `xcrun clang` and places `libmetalhost.dylib` beside the application.
The app runs offscreen. Use `--verify` to check the colors and transparency.

## Verify GPU output and ownership

The host creates a Metal device and queue. Starling retains the background frame and draws the square into a transparent host texture.
At startup, the host compiles a Metal shader that combines both textures into a third texture.

Both modes hold `MetalContext.QueueLock` during host submission and wait for command buffer completion
before releasing readers. A target reader prevents an overlay update. The host retries after release.
An asynchronous host must keep both leases until its GPU work completes.

`--verify` rejects a texture one pixel too wide and a view of a retained frame. It reads the composed image to check
the orange page and green overlay, then the blue page and yellow overlay. After disposing the outputs,
target and renderer, it samples the retained orange page with the updated yellow overlay.
It also exports the overlay to check transparency. The host outlives every lease.
Success prints `Metal: verified composition, import, readers and lifetime`.
