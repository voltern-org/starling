# Regenerate the browser quad shaders

Edit `generate.py`, not the generated files. Run it from the repository root
on Linux x64 with Python 3, the repository's .NET SDK, Wine and Xvfb.
Use MonoGame's MGFXC Wine prefix with `C:\fxccs.dll`, SharpDX, the Windows
x64 .NET 8 runtime and `d3dcompiler_47`. Set `MGFXC_WINE_PATH` to its absolute path.

```sh
dotnet tool install dotnet-mgfxc --version 3.8.6.1 --tool-path tools/GpuShaders/obj/tools
export MGFXC="$PWD/tools/GpuShaders/obj/tools/mgfxc"
export MGFXC_WINE_PATH=/absolute/path/to/mgfxc-prefix
xvfb-run -a python3 tools/GpuShaders/generate.py
```

The generator stages source files under `obj` with relative names because
the compilers embed them. It writes the following resources under `src`:

* `Starling.Engine/BrowserGpuShaders.cs` contains GLSL 450 for device compilation.
* `Starling.Hosting.MonoGame/quad.mgfxo` targets DesktopGL (`/Profile:OpenGL`).
* `Starling.Hosting.Stride` contains one `.bin` per pipeline and `linear.bin` for Vulkan, profile 11.0.
  Only the offline tool needs Stride's shader compiler. It inherits the
  repository's central transitive package pins.

`generate.py` defines pipeline order for the generated `BrowserGpuPipeline` enum,
GLSL sources, MonoGame techniques and Stride resources. The Quad, Composite,
Tile, Path and Plane programs each fit a separate shader model 3 program.
Each uses two sampled textures and eight `float4` values. `P0` is the target-local
draw rectangle. Starling packs the other values for the selected program.
Change the compiler and shader expressions together and regenerate all formats.

Use UNorm targets for CSS playback in both Stride modes.
`linear.bin` is a full-screen output conversion with blending disabled. It
samples the completed UNorm texture, removes premultiplication, decodes sRGB
and premultiplies again. Hardware encodes the result into the sRGB target.
