# Telemetry daemon

A standalone OpenTelemetry Protocol (OTLP) receiver and lag analyzer. It ranks
spans by time and joins them to process CPU and memory samples. It does not
need the Aspire AppHost.

## Run

From the repo root:

```bash
dotnet run --project src/Starling.Telemetry.Daemon
```

| Default port | Protocol | Override |
|---|---|---|
| 4317 | OTLP/gRPC | `STARLING_DAEMON_GRPC_PORT` |
| 4318 | OTLP/HTTP-protobuf and REST queries | `STARLING_DAEMON_HTTP_PORT` |
| 4319 | Model Context Protocol (MCP), loopback | `STARLING_DAEMON_MCP_URL` |

Point the headless renderer at the receiver:

```bash
STARLING_TELEMETRY_DAEMON=http://localhost:4318 \
  dotnet run --project src/Starling.Headless -- render https://example.com/ -o out.png
```

This sets `OTEL_EXPORTER_OTLP_ENDPOINT` and selects `http/protobuf`. For gRPC,
set `OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317` and
`OTEL_EXPORTER_OTLP_PROTOCOL=grpc` instead.

## Query

```bash
curl localhost:4318/api/summary
curl localhost:4318/api/top-offenders
curl localhost:4318/api/frames
curl localhost:4318/api/resources
curl 'localhost:4318/api/correlate?span=paint.raster.command_record'
curl localhost:4318/healthz
```

The `/api/` routes accept `window=<seconds>`. Span rankings and correlations
use the CPU and memory samples received during each span.

The MCP endpoint defaults to `http://127.0.0.1:4319/mcp`. It exposes the raw
`browser_telemetry_traces`, `browser_telemetry_logs`, `browser_telemetry_metrics`,
and `browser_telemetry_describe` tools, plus `telemetry://` resources. Analysis
tools are `lag_overview`, `lag_top_offenders`, `lag_frames`, `lag_resources`,
and `lag_correlate_span`. See [MCP setup](../../docs/mcp.md).

## Signal limits

Frame reports read `gui.frame.time_ms`, or fall back to durations from
`gui.frame`, `shell.frame`, and `shell.present.frame` spans. No current host
emits those signals.
[PageSession](../../docs/page-session.md) has no frame loop.

Compositor reports use `paint.composite`, `paint.layertree.build`, and
`paint.tile.*` metrics. GPU paint is frozen, so these reports are not a check
of the CPU renderer. Process correlations need `process.*` gauges from the
host's `ProcessResourceSampler`.
