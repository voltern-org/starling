# Build and check Starling

Use the SDK selected by [global.json](../global.json). Projects target .NET 10 or .NET 11 through [Directory.Build.props](../Directory.Build.props). RegExp is included in the source tree.

## Build and test

Run from the repository root:

```bash
dotnet restore
dotnet build -c Debug
dotnet test -c Debug
```

Release builds validate the Six Labors license in [sixlabors.lic](../sixlabors.lic). Debug builds skip the check.

The key is an assembly-scoped community key, which Six Labors permits in a public repository. It covers two assemblies, `Starling.Paint` and `Starling.Package`, and expires on 2028-03-01. A Release build fails for any other project that references a Six Labors package directly, and for either project if its assembly name changes. Adding an assembly needs a new key from [Six Labors licensing](https://licensing.sixlabors.com/). Do not commit an unrestricted or commercial key.

If a sandbox prevents apphost replacement, add `-p:UseAppHost=false`. Linux image decoding needs libpng, libjpeg and libwebp at runtime. Build and runtime prerequisites are different.

Tests use MSTest on Microsoft Testing Platform. See [tests](../tests/README.md) for targeted runs and optional corpora, and [benchmarks](../bench/README.md) for performance checks. Missing upstream corpora can produce inconclusive tests, so a passing run does not establish full coverage.

## Pack the NuGet packages

Two projects produce the published packages. They share the version in [Directory.Build.props](../Directory.Build.props).

| Package | Project | Contents |
|---|---|---|
| `Starling.Engine` | [Starling.Package](../src/Starling.Package/Starling.Package.csproj) | Engine assemblies for embedding, with XML docs. The engine modules, including RegExp, are bundled in one package. |
| `Starling` | [Starling.Headless](../src/Starling.Headless/Starling.Headless.csproj) | The `starling` .NET tool. It contains all of its dependencies. |

```bash
dotnet pack src/Starling.Package -c Release -o artifacts/packages
dotnet pack src/Starling.Headless -c Release -o artifacts/packages
```

Packing builds in Release and uses the Six Labors license described above. Consumers need no key: the package dependencies exclude the Six Labors build-time license check.

`Starling.Engine` also produces a `.snupkg` symbol package. Its PDBs link to the sources on GitHub at the built commit, so pack from a commit that is pushed. The tool package keeps its PDBs inside the package.

`Starling.Engine` lists the package dependencies of the bundled modules itself. When a module adds or removes a package reference, update the same list in `Starling.Package.csproj`. The tool package drops Android, iOS, tvOS, Mac Catalyst and browser native runtimes, because a .NET tool cannot run there.

Check a package from a local feed before you publish it:

```bash
dotnet tool install Starling --version 0.1.0 --tool-path /tmp/starling-tool --add-source artifacts/packages
/tmp/starling-tool/starling render https://example.com -o example.png
```

Pushing a `v*` tag, such as `v0.1.0`, runs the [pack workflow](../.github/workflows/pack.yml). It packs both packages with the tag's version, uploads them as a run artifact and publishes them to nuget.org.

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

The Starling JS engine is the only JavaScript backend. [The JavaScript engine page](javascript.md) lists its features, its host responsibilities and the `STARLING_REGEX_ENGINE` switch. GPU paint is frozen and is not a supported validation path.

## Inspect runtime telemetry

While AppHost is running, use its dashboard or the Aspire MCP tools in [.mcp.json](../.mcp.json). Start with the trace list, then inspect structured logs for the selected trace. The CLI provides the same view:

```bash
aspire otel traces --format Json
aspire otel traces -t <trace-id> --format Json
aspire otel logs headless --format Json
```

For direct Headless runs, see the [MCP telemetry setup](mcp.md). The [telemetry daemon](../src/Starling.Telemetry.Daemon/README.md) provides a separate receiver and analysis endpoints.
