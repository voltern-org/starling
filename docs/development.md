# Build and check Starling

Use the SDK selected by [global.json](../global.json). All projects target .NET 11 through [Directory.Build.props](../Directory.Build.props). RegExp is included in the source tree.

## Build and test

Install stable Rust with Cargo and a C compiler for libwebp. The `Starling.Paint` build compiles `starling_vello` from [the locked Rust crate](../src/Starling.Paint/Native/Cargo.toml). Deploy the native library with the app. SixLabors.Fonts still shapes text and supplies glyph outlines. Vello CPU rasterizes paths, including glyphs, to coverage masks. Starling composites the masks into straight-alpha RGBA frames.

Run the non-E2E tests from the repository root. The default `FastTests` configuration keeps Debug checks and optimizes the code.

```bash
dotnet test tests/NonE2E.proj
```

Add `--no-build` to repeat the run without source changes. To reuse a full Debug build instead, specify `-c Debug`:

```bash
dotnet build -c Debug
dotnet test tests/NonE2E.proj -c Debug --no-build
```

`dotnet test -c Debug` on the solution also runs the end-to-end tests in `Starling.E2E`.

Release builds validate the Six Labors license in [sixlabors.lic](../sixlabors.lic). Debug builds skip the check.

The key is an assembly-scoped community key, which Six Labors permits in a public repository. It covers two assemblies, `Starling.Paint` and `Starling.Package`, and expires on 2028-03-01. A Release build fails for any other project that references a Six Labors package directly, and for either project if its assembly name changes. Adding an assembly needs a new key from [Six Labors licensing](https://licensing.sixlabors.com/). Do not commit an unrestricted or commercial key.

If a sandbox prevents apphost replacement, add `-p:UseAppHost=false`.

Starling.Paint uses the Rust `image` crate for GIF, PNG, JPEG, WebP and most BMP images. Starling handles OS/2 2.x headers, run-length encoding, bitfield masks and extended 32-bit uncompressed BMPs. For ICO and CUR, Starling selects the best entry. The Rust decoder handles PNG entries. Starling decodes bitmap entries. For uncompressed icon entries, it uses the stored alpha values when available and otherwise applies the transparency mask.

When an image needs a smaller output buffer, macOS uses ImageIO to scale PNG, JPEG and WebP. Windows uses Windows Imaging Component for PNG and JPEG. Windows WebP and Linux PNG, JPEG and WebP use the Rust decoder up to 256 MiB of full-size RGBA pixels. Above that limit, Windows WebP requires an installed decoder. Linux can decode JPEG with `libturbojpeg.so.0` and rejects PNG and WebP.

AVIF uses the platform decoder. macOS 13 and later include AVIF support. Windows requires an installed AVIF decoder. On Linux, install `libavif.so.16` for AVIF. On Ubuntu 24.04 the packages for oversized JPEG and AVIF are `libturbojpeg` and `libavif16`.

On first use, `ImageDecodeSupport` checks for a registered AVIF decoder on macOS. If it cannot confirm support there, or runs on another platform, it decodes an AVIF sample. Image requests use the supported formats in the `Accept` header. The same check controls AVIF source selection in `<picture>`.

Tests use MSTest on Microsoft Testing Platform. See [tests](../tests/README.md) for targeted runs and optional corpora, and [benchmarks](../bench/README.md) for performance checks. Missing upstream corpora can produce inconclusive tests, so a passing run does not establish full coverage.

## Check CI time budgets

The [macOS CI job](../.github/workflows/ci.yml) builds Release once. It times restore, compilation, non-E2E tests, E2E tests and the golden-image rerun separately. The non-E2E step reuses the Release binaries with the [suite settings](../tests/NonE2E.runsettings).

The first 10 successful `main` pushes with all five timings calibrate the check. Pull requests use the same history but do not contribute samples. During calibration, timing overruns only warn. After calibration:

- A stage fails the job if it exceeds its [committed budget](../tools/ci_timing.py).
- A stage warns at 90% of its budget or 15% above its median for the previous 10 successful runs.
- Adding tests does not raise a budget. Lower budgets after sustained improvements. Increases require explicit review.

Open the Actions summary for project durations, test counts and the 20 slowest tests. The golden-image rerun does not count tests twice. Overlapping Engine hosts count once for wall time.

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

The engine package depends on the Six Labors preview of `SixLabors.Fonts` for variable-weight composite glyphs. To restore an engine package built from this checkout in another project, add the `sixlabors` source and its package mapping from [nuget.config](../nuget.config) to that project’s NuGet configuration.

By default a local pack includes `starling_vello` for the build machine only. To pack prebuilt libraries, pass `-p:StarlingVelloNativeRoot=/absolute/path` with one file per `runtimes/<rid>/native/` directory under that path. Set `-p:StarlingVelloRequireAllRuntimeIdentifiers=true` to check the release set. The [release workflow](../.github/workflows/pack.yml) collects these files before packing. Package consumers need no Rust compiler.

| Package | Project | Contents |
|---|---|---|
| `Starling.Engine` | [Starling.Package](../src/Starling.Package/Starling.Package.csproj) | Engine assemblies for embedding, with XML docs. The engine modules, including RegExp, are bundled in one package. |
| `Starling` | [Starling.Headless](../src/Starling.Headless/Starling.Headless.csproj) | The `starling` .NET tool. It is a pointer package that names one package per platform. |
| `Starling.linux-x64`, `Starling.linux-arm64`, `Starling.osx-arm64`, `Starling.win-x64` | Starling.Headless | The native `starling` executable for one platform. |
| `Starling.any` | Starling.Headless | The framework-dependent tool. It needs .NET 11 and a bundled native library for the host platform. |

```bash
dotnet pack src/Starling.Package -c Release -o artifacts/packages
dotnet pack src/Starling.Headless -c Release -o artifacts/packages
dotnet pack src/Starling.Headless -c Release -r any -p:PublishAot=false -o artifacts/packages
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

Pushing a `v*` tag, such as `v0.1.0`, runs the [pack workflow](../.github/workflows/pack.yml). It packs every package with the tag's version, one job per platform, and publishes them to nuget.org. It pushes the pointer package last, because an install fails when the pointer names a package that is not published yet.

After the push to nuget.org, the workflow creates a GitHub Release for the tag and attaches each platform's native build as `starling-<version>-<platform>.tar.gz`, or `.zip` for Windows. The archive holds the executable, its native libraries and the license notices. The release also carries `starling-<version>-SHA256SUMS.txt` with the SHA-256 checksum of each archive. A tag with a prerelease suffix makes a prerelease.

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
STARLING_PAINT_BACKEND=vello-cpu \
  dotnet run --project src/Starling.Headless -- render https://example.com -o example.png
```

The Starling JS engine is the only JavaScript backend. [The JavaScript engine page](javascript.md) lists its features and host responsibilities. Vello CPU is the default renderer. Remove old `imagesharp` and `imagesharp-webgpu` settings. Starling rejects those values.

## Inspect runtime telemetry

While AppHost is running, use its dashboard or the Aspire MCP tools in [.mcp.json](../.mcp.json). Start with the trace list, then inspect structured logs for the selected trace. The CLI provides the same view:

```bash
aspire otel traces --format Json
aspire otel traces -t <trace-id> --format Json
aspire otel logs headless --format Json
```

For direct Headless runs, see the [MCP telemetry setup](mcp.md). The [telemetry daemon](../src/Starling.Telemetry.Daemon/README.md) provides a separate receiver and analysis endpoints.
