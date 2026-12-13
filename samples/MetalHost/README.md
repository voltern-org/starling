# Compose Starling pages with Metal

This offscreen Apple silicon sample consumes `Starling.Rendering.Vello` through NuGet.
The host creates a Metal device and queue. Starling renders one page to a retained frame
and a transparent overlay directly into a host texture. A Metal compute shader samples both
textures into a third texture. The default run changes both pages without reading pixels back.

## Build outside the repository

Use an arm64 .NET 11 SDK and Xcode Command Line Tools on macOS.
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
The host compiles its Metal shader at startup. No window or display surface is required.

## Verify GPU output and ownership

Both modes hold `MetalContext.QueueLock` during host submission and wait for command buffer completion
before releasing readers. A target reader prevents an overlay update. The host retries after release.
An asynchronous host must keep both leases until its GPU work completes.

`--verify` rejects a texture one pixel too wide and a view of a retained frame. It reads the composed image to check
the orange page and green overlay, then the blue page and yellow overlay. After disposing the outputs,
target and renderer, it samples the retained orange page with the updated yellow overlay.
It also exports the overlay to check transparency. The host outlives every lease.
Success prints `Metal: verified composition, import, readers and lifetime`.
