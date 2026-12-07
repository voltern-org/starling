# Build and check Starling

Use the SDK selected by [global.json](../global.json). All projects target .NET 11 through [Directory.Build.props](../Directory.Build.props). RegExp is included in the source tree.

## Build and test

Run from the repository root:

```bash
dotnet restore
dotnet build -c Debug
dotnet test -c Debug
```

Release builds validate the Six Labors license in [sixlabors.lic](../sixlabors.lic). Debug builds skip the check.

The key is an assembly-scoped community key, which Six Labors permits in a public repository. It covers two assemblies, `Starling.Paint` and `Starling.Package`, and expires on 2028-03-01. A Release build fails for any other project that references a Six Labors package directly, and for either project if its assembly name changes. Adding an assembly needs a new key from [Six Labors licensing](https://licensing.sixlabors.com/). Do not commit an unrestricted or commercial key.

If a sandbox prevents apphost replacement, add `-p:UseAppHost=false`.

Starling decodes GIF, BMP, ICO and CUR in managed code on every OS. PNG, JPEG, WebP and AVIF use the platform codec:

| OS | Codec | AVIF |
|---|---|---|
| macOS | ImageIO | macOS 13 and later |
| Windows | Windows Imaging Component | With the AV1 Video Extension from the Microsoft Store |
| Linux | One shared library per format | With `libavif16` |

Linux loads each library on first use: `libpng16.so.16`, `libturbojpeg.so.0`, `libwebp.so.7` and `libavif.so.16`. On Debian 13, install `libpng16-16t64`, `libturbojpeg0`, `libwebp7` and `libavif16`. Ubuntu 24.04 names the JPEG package `libturbojpeg` and the AVIF package `libavif16`. A system that has only `libjpeg.so` cannot decode JPEG images. The build needs none of these libraries.

On first use, `ImageDecodeSupport` reads the registered ImageIO decoders on macOS. It checks each remaining platform format by decoding a sample. Windows and Linux use the sample check for all platform formats. Image requests name supported formats in `Accept`, and `<picture>` skips a `<source type>` the host cannot decode. Codec tests for a format the host lacks report inconclusive.

Tests use MSTest on Microsoft Testing Platform. See [tests](../tests/README.md) for targeted runs and optional corpora, and [benchmarks](../bench/README.md) for performance checks. Missing upstream corpora can produce inconclusive tests, so a passing run does not establish full coverage.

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

Two projects produce the published packages. They share the version in [Directory.Build.props](../Directory.Build.props).

| Package | Project | Contents |
|---|---|---|
| `Starling.Engine` | [Starling.Package](../src/Starling.Package/Starling.Package.csproj) | Engine assemblies for embedding, with XML docs. The engine modules, including RegExp, are bundled in one package. |
| `Starling` | [Starling.Headless](../src/Starling.Headless/Starling.Headless.csproj) | The `starling` .NET tool. It is a pointer package that names one package per platform. |
| `Starling.linux-x64`, `Starling.linux-arm64`, `Starling.osx-arm64`, `Starling.win-x64` | Starling.Headless | The native `starling` executable for one platform. |
| `Starling.any` | Starling.Headless | The framework-dependent tool for every other platform. It needs the .NET 11 runtime. |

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

After the push to nuget.org, the workflow creates a GitHub Release for the tag and attaches each platform's native build as `starling-<version>-<platform>.tar.gz`, or `.zip` for Windows. The archive holds the executable, its native libraries and the license notices. A tag with a prerelease suffix makes a prerelease.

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

## Select the parser and paint backend

CPU paint and the Starling HTML parser are defaults. AngleSharp is an optional reference parser:

```bash
aspire run -- --anglesharp-html
```

AppHost selection flags become environment variables for Headless. Direct CLI commands use environment variables instead:

```bash
STARLING_HTML_PARSER=anglesharp STARLING_PAINT_BACKEND=imagesharp \
  dotnet run --project src/Starling.Headless -- render https://example.com -o example.png
```

The Starling JS engine is the only JavaScript backend. [The JavaScript engine page](javascript.md) lists its features, its host responsibilities and the `STARLING_REGEX_ENGINE` switch. CPU paint is the supported path. The ImageSharp WebGPU rasterizer is an opt-in backend (`STARLING_PAINT_BACKEND=imagesharp-webgpu`) and is not a supported validation path. Starling has no layered GPU compositor.

## Inspect runtime telemetry

While AppHost is running, use its dashboard or the Aspire MCP tools in [.mcp.json](../.mcp.json). Start with the trace list, then inspect structured logs for the selected trace. The CLI provides the same view:

```bash
aspire otel traces --format Json
aspire otel traces -t <trace-id> --format Json
aspire otel logs headless --format Json
```

For direct Headless runs, see the [MCP telemetry setup](mcp.md). The [telemetry daemon](../src/Starling.Telemetry.Daemon/README.md) provides a separate receiver and analysis endpoints.
