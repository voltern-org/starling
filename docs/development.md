# Build and check Starling

Use the SDK selected by [global.json](../global.json). Projects target .NET 10 or .NET 11 through [Directory.Build.props](../Directory.Build.props). RegExp is included in the source tree.

## Build and test

Run from the repository root:

```bash
dotnet restore
dotnet build -c Debug
dotnet test -c Debug
```

Debug builds do not need a Six Labors license. Release builds need a valid license through `SIXLABORS_LICENSE_KEY`, a repo-local `sixlabors.lic`, or the optional shared `Starling.Org.props` configuration. Do not commit license credentials.

If a sandbox prevents apphost replacement, add `-p:UseAppHost=false`. Linux image decoding needs libpng, libjpeg and libwebp at runtime. Build and runtime prerequisites are different.

Tests use MSTest on Microsoft Testing Platform. See [tests](../tests/README.md) for targeted runs and optional corpora, and [benchmarks](../bench/README.md) for performance checks. Missing upstream corpora can produce inconclusive tests, so a passing run does not establish full coverage.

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

The Starling JS engine is the only JavaScript backend. GPU paint is frozen and is not a supported validation path.

## Inspect runtime telemetry

While AppHost is running, use its dashboard or the Aspire MCP tools in [.mcp.json](../.mcp.json). Start with the trace list, then inspect structured logs for the selected trace. The CLI provides the same view:

```bash
aspire otel traces --format Json
aspire otel traces -t <trace-id> --format Json
aspire otel logs headless --format Json
```

For direct Headless runs, see the [MCP telemetry setup](mcp.md). The [telemetry daemon](../src/Starling.Telemetry.Daemon/README.md) provides a separate receiver and analysis endpoints.
