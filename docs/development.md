# Build and check Starling

Build Starling from source, then render a page to check the result. Use the SDK selected by [global.json](../global.json). [Directory.Build.props](../Directory.Build.props) sets the target to .NET 11.

## Build the font library

Starling needs `starling_fonts` to shape text and draw glyphs. There is no managed fallback. `Unicode.Bidi` orders mixed left-to-right and right-to-left text.

On Linux x64 or arm64 and macOS on Apple silicon, install Git and [Blood 0.0.25](https://github.com/anomalyco/blood/releases/tag/v0.0.25). Put `blood` on `PATH`. Use Clang 19 on Linux or Xcode Command Line Tools on macOS. Set `BLOOD_CC` to the compiler path if needed.

`dotnet build` runs the [font build script](../src/Starling.Paint/BloodFonts/build.sh). It fetches pinned revisions of Fibrin and blood-font-raster, applies the local patches and checks `package.lock`. It builds in `src/Starling.Paint/obj` and copies the library beside the app. A fresh build needs network access.

For offline builds, other hosts or cross-compilation, supply a library built from the same sources for the target. Set `StarlingFontLibrary` to its absolute path in the environment or pass it to each build, publish and pack command:

```bash
dotnet build -p:StarlingFontLibrary=/opt/starling/libstarling_fonts.so
```

Use `libstarling_fonts.dylib` on macOS and `starling_fonts.dll` on Windows. Keep the file beside the published app. The browser WebAssembly builds have no native font library and cannot render text.

## Build the public solution

```bash
dotnet restore --locked-mode
dotnet build -c Debug
dotnet format --verify-no-changes
```

The public solution builds without private access. Maintainers with access to the private suite can run `git submodule update --init verification`. Follow the instructions in `verification/README.md` with `..` as the engine checkout. The setup script uses the engine's committed revision. Keep test code, inputs and results in the private submodule.

A passing build and the relevant passing tests in the orb satisfy verification for both repositories. Private GitHub CI is disabled. GitHub availability and billing do not gate verification. Shipping still requires owner authorization.

Release builds validate the Six Labors license in [sixlabors.lic](../sixlabors.lic). Debug builds skip the check.

The key is an assembly-scoped community key, which Six Labors permits in a public repository. It covers two assemblies, `Starling.Paint` and `Starling.Package`, and expires on 2028-03-01. A Release build fails for any other project that references a Six Labors package directly, and for either project if its assembly name changes. Adding an assembly needs a new key from [Six Labors licensing](https://licensing.sixlabors.com/). Do not commit an unrestricted or commercial key.

If a sandbox prevents apphost replacement, add `-p:UseAppHost=false`.

Starling.Paint uses ImageSharp for GIF, PNG, JPEG, WebP and most BMP images. Starling handles OS/2 2.x headers, run-length encoding, bitfield masks and extended 32-bit uncompressed BMPs. For ICO and CUR, Starling selects the best entry. ImageSharp decodes a selected PNG. Starling decodes a selected bitmap. For uncompressed icon entries, it uses the stored alpha values when available and otherwise applies the transparency mask.

When an image needs a smaller output buffer, macOS uses ImageIO to scale PNG, JPEG and WebP. Windows uses Windows Imaging Component for PNG and JPEG. Windows WebP and Linux PNG, JPEG and WebP use ImageSharp up to 256 MiB of full-size RGBA pixels. Above that limit, Windows WebP requires an installed decoder. Linux can decode JPEG with `libturbojpeg.so.0` and rejects PNG and WebP.

AVIF uses the platform decoder. macOS 13 and later include AVIF support. Windows requires an installed AVIF decoder. On Linux, install `libavif.so.16` for AVIF. On Ubuntu 24.04 the packages for oversized JPEG and AVIF are `libturbojpeg` and `libavif16`.

On first use, `ImageDecodeSupport` checks for a registered AVIF decoder on macOS. If it cannot confirm support there, or runs on another platform, it decodes an AVIF sample. Image requests use the supported formats in the `Accept` header. The same check controls AVIF source selection in `<picture>`.

## Build the Blood engine library

Local Linux and macOS builds use [Blood 0.0.28](https://github.com/anomalyco/blood/releases/tag/v0.0.28)
when the compiler is at `$HOME/.blood/toolchains/v0.0.28/blood`.
The build compiles the [engine package](../src/Starling.Codecs/Blood/package.blood)
for the host. It copies the library and its license to the build and publish directories.
The app does not need the compiler at runtime.

Use the same settings for restore, build and publish.

| Build option | Effect |
| --- | --- |
| `-p:StarlingBloodCompiler=/absolute/path/to/blood` | Use a different installation of Blood 0.0.28. |
| `-p:StarlingBloodEngine=true` | Fail the build if the compiler or a required target library is missing. |
| `-p:StarlingBloodEngineLibrary=/absolute/path/to/libstarling_engine.so` | Use an existing library for the target. Use `libstarling_engine.dylib` on macOS. |
| `-p:StarlingBloodEngine=false` | Build only the managed implementations of the engine functions. |

Without a compiler or a target library, the default build uses the managed implementations.
Cross builds require a target library to use Blood. [Image resampling and blur](rendering.md#build-with-blood-resampling-and-blur-on-linux-x64)
use a separate library.

## Publish a native CLI

A publish with a runtime identifier compiles `starling` ahead of time (AOT) into a native executable. The target needs no .NET runtime. For macOS on Apple silicon:

```bash
dotnet publish src/Starling.Headless -c Release -r osx-arm64 -o artifacts/headless
artifacts/headless/starling render https://example.com -o example.png
```

Publish on the target operating system, because the native compiler does not cross operating systems. Linux needs `clang`. Keep the native libraries in the output folder beside the executable. The output has no debug symbols.

To publish a framework-dependent build, turn AOT off. A Release publish then uses ReadyToRun precompilation to reduce first-render just-in-time (JIT) compilation, and the target needs .NET 11:

```bash
dotnet publish src/Starling.Headless -c Release -r linux-x64 -p:PublishAot=false --self-contained false -p:UseAppHost=false -o artifacts/headless
dotnet artifacts/headless/starling.dll render https://example.com -o example.png
```

ReadyToRun retains intermediate language (IL) and JIT fallback. Add `-p:PublishReadyToRun=false` when smaller output matters more than startup time.

## Pack the NuGet packages

By default, `Starling.Engine` packs the font library for the build target only. NuGet places native files under `runtimes/<rid>/native`, where `<rid>` is the runtime identifier. The release workflow combines the libraries from all four native builds. `Starling.Blazor` and `Starling.Mcp.Browser` get those files through their `Starling.Engine` dependency. ImageSharp.Drawing still brings in `SixLabors.Fonts` from nuget.org.

To pack all four targets locally, set `StarlingFontAssets` to an absolute directory with these files:

```text
linux-arm64/libstarling_fonts.so
linux-x64/libstarling_fonts.so
osx-arm64/libstarling_fonts.dylib
win-x64/starling_fonts.dll
```

Set `StarlingFontLibrary` to the file for the build host. Pack `Starling.Engine` first. For `Starling.any`, add `-p:RestoreAdditionalProjectSources="$PWD/artifacts/packages"` to the command below. The tool takes only native assets from that engine package. Use a fresh version so NuGet does not reuse a cached package.

The packages share the version in [Directory.Build.props](../Directory.Build.props).

| Package | Project | Contents |
|---|---|---|
| `Starling.Engine` | [Starling.Package](../src/Starling.Package/Starling.Package.csproj) | Engine assemblies for embedding, with XML docs. The engine modules, including RegExp, are bundled in one package. |
| `Starling.Blazor` | [Starling.Blazor](../src/Starling.Blazor/Starling.Blazor.csproj) | [Blazor Server and WebAssembly component](packages/Starling.Blazor.md). Depends on `Starling.Engine`. |
| `Starling` | [Starling.Headless](../src/Starling.Headless/Starling.Headless.csproj) | The `starling` .NET tool. It is a pointer package that names one package per platform. |
| `Starling.linux-x64`, `Starling.linux-arm64`, `Starling.osx-arm64`, `Starling.win-x64` | Starling.Headless | The native `starling` executable for one platform. |
| `Starling.any` | Starling.Headless | The framework-dependent tool. It needs .NET 11 and a matching font library outside the four release targets. |

```bash
dotnet pack src/Starling.Package -c Release -o artifacts/packages
dotnet pack src/Starling.Headless -c Release -o artifacts/packages
dotnet pack src/Starling.Headless -c Release -r any -p:PublishAot=false -o artifacts/packages
dotnet pack src/Starling.Blazor -c Release -o artifacts/packages
```

The second command makes the pointer package and the native package for the machine that runs it. A native package for another platform must be packed on that operating system. `ToolPackageRuntimeIdentifiers` in the project file lists the platforms.

Packing builds in Release and uses the Six Labors license described above. Consumers need no key: the package dependencies exclude the Six Labors build-time license check.

`Starling.Engine` also produces a `.snupkg` symbol package. Its PDBs link to the sources on GitHub at the built commit, so pack from a commit that is pushed. `Starling.any` keeps its PDBs inside the package. The native packages have no debug symbols.

`Starling.Engine` lists the package dependencies of the bundled modules itself. When a module adds or removes a package reference, update the same list in `Starling.Package.csproj`. `Starling.any` drops Android, iOS, tvOS, Mac Catalyst and browser native runtimes, because a .NET tool cannot run there.

Check a package from a local feed before you publish it. Use a version that is not on nuget.org, or the install can resolve to the published package:

```bash
dotnet pack src/Starling.Headless -c Release -o artifacts/packages -p:Version=0.0.0-local.1
dotnet tool install Starling --version 0.0.0-local.1 --tool-path /tmp/starling-tool --add-source artifacts/packages
/tmp/starling-tool/starling render https://example.com -o example.png
```

To check `Starling.Blazor`, pack it and `Starling.Package` at the same unused version. Run `tools/check-blazor-package.sh artifacts/packages <version>` to render a page on the server and build a standalone WebAssembly consumer.

Pushing a `v*` tag, such as `v0.1.0`, runs the [pack workflow](../.github/workflows/pack.yml). It packs every package with the tag's version, one job per platform, and publishes them to nuget.org. It publishes the platform packages before the pointer and the engine before its integrations.

After the push to nuget.org, the workflow creates a GitHub Release for the tag and attaches each platform's native build as `starling-<version>-<platform>.tar.gz`, or `.zip` for Windows. The archive holds the executable, its native libraries and the license notices.

The workflow also attaches the [Starling.Native](../src/Starling.Native/Starling.Native.csproj) shared library for each platform as `starling-native-<version>-<platform>.tar.gz`, or `.zip` for Windows. That archive holds the library, the C header `starling.h`, the native libraries and the license notices. A host in any language loads the library from that folder. The library loads `libwasmtime` from its own folder, so keep the files together. Before it archives the library, each platform job runs `tools/check-native-library.py <folder>`, which loads a page and paints a frame through the C interface.

The release also carries `starling-<version>-SHA256SUMS.txt` with the SHA-256 checksum of each archive. A tag with a prerelease suffix makes a prerelease.

`dotnet nuget push` uploads a `.snupkg` that sits next to its `.nupkg`. On the nuget.org upload page, upload the symbol package separately.

## Run a demo through HTTP

Install the Aspire CLI and start a Docker-compatible container runtime. From the repository root:

```bash
aspire run
```

AppHost starts `headless` with the hello fixture and serves `testdata/sites/` through the `sites` container on port 8088. In another terminal:

```bash
dotnet run --project src/Starling.Headless -- render http://localhost:8088/todo/ -o todo.png
```

Use this serving path for demo checks. Reading the demo files directly skips resource and serving behavior. The container copies fixtures at startup, so restart `sites` after edits. If a page fails, check `docker info`, the resource status in Aspire and `curl http://localhost:8088/todo/`.

## Open a page in the terminal

```bash
tools/run-browse.sh https://example.com
```

The script runs `starling browse` with a URL or file path. Add `--allow-local-files` to let a `file:` page load files from its own folder.

The first run publishes a self-contained Release build to `artifacts/browse`. Later runs reuse it until the sources or build inputs change. Composite ReadyToRun precompiles Starling and its dependencies together for the local CPU. This takes longer to publish and uses more disk space, but reduces startup time and keeps the CoreCLR JIT. Delete `artifacts/browse` before reusing the checkout on a different CPU.

In picture view, Starling shows the first layout when the engine supplies one during loading. Scripts and images can change the picture before the page accepts input. Stop and Escape still cancel the load. Other input waits until loading ends.

Picture view runs animation frames while you browse or type. CSS transitions and `requestAnimationFrame` callbacks continue when the pointer stops. Starling skips missed frames when painting or terminal output takes longer than the frame interval. Hover needs terminal motion tracking (mode 1003). Terminals that support [Kitty pointer shapes](https://sw.kovidgoyal.net/kitty/pointer-shapes/) (OSC 22) also change the mouse cursor.

Starling skips identical pictures. For small, opaque changes, it sends only the affected band of terminal rows through the [Kitty graphics protocol](https://sw.kovidgoyal.net/kitty/graphics-protocol/#display-images-on-screen). Shared memory transfers still use the full picture.

Use `starling browse --touch <url-or-file>` to send one touch contact instead of mouse input. A tap activates the target unless the page cancels the touch. Swipe horizontally or vertically to scroll. The scroll starts in the innermost container that can move and chains to the page. Cancelling `touchstart` or the first `touchmove` prevents scrolling. Terminal reports identify cells, not fingers.

## Select the paint backend

CPU paint is the default. AppHost selection flags become environment variables for Headless. Direct CLI commands use environment variables instead:

```bash
STARLING_PAINT_BACKEND=imagesharp \
  dotnet run --project src/Starling.Headless -- render https://example.com -o example.png
```

The Starling JS engine is the only JavaScript backend. [The JavaScript engine page](javascript.md) lists its features and host responsibilities. CPU paint is the supported path. The ImageSharp WebGPU rasterizer is an opt-in backend (`STARLING_PAINT_BACKEND=imagesharp-webgpu`) and is not a supported validation path. Starling has no layered GPU compositor.

## Inspect runtime telemetry

While AppHost is running, use its dashboard or the Aspire MCP tools in [.mcp.json](../.mcp.json). Start with the trace list, then inspect structured logs for the selected trace. The CLI provides the same view:

```bash
aspire otel traces --format Json
aspire otel traces -t <trace-id> --format Json
aspire otel logs headless --format Json
```

For direct Headless runs, see the [MCP telemetry setup](mcp.md). The [telemetry daemon](../src/Starling.Telemetry.Daemon/README.md) provides a separate receiver and analysis endpoints.
