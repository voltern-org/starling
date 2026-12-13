# Telemetry daemon

Find out which operations took the most time when a page slowed down.
The daemon matches each operation with CPU and memory use in the same process.
It runs independently and receives traces over the OpenTelemetry Protocol (OTLP).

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

Every request on every port needs a bearer token, sent as
`Authorization: Bearer <token>`. The daemon reads the token from
`STARLING_DAEMON_TOKEN`. When that variable is empty or not set, the daemon
makes a token and shows it on the banner's `Token` line. The daemon never
prints a token from the variable. An invalid token stops the daemon.

Point the headless renderer at the receiver:

```bash
STARLING_TELEMETRY_DAEMON=http://localhost:4318 \
STARLING_TELEMETRY_DAEMON_TOKEN=$STARLING_DAEMON_TOKEN \
  dotnet run --project src/Starling.Headless -- render https://example.com/ -o out.png
```

This sets `OTEL_EXPORTER_OTLP_ENDPOINT`, selects `http/protobuf`, and sends the
token in `OTEL_EXPORTER_OTLP_HEADERS`. Explicit `OTEL_EXPORTER_OTLP_*` values
win. For gRPC, set `STARLING_TELEMETRY_DAEMON=http://localhost:4317` and
`OTEL_EXPORTER_OTLP_PROTOCOL=grpc`. With the standard variables alone, set
`OTEL_EXPORTER_OTLP_HEADERS=Authorization=Bearer <token>`. An exporter without
the token gets 401, and the daemon keeps none of its data.

## Query

```bash
auth="Authorization: Bearer $STARLING_DAEMON_TOKEN"
curl -H "$auth" localhost:4318/api/summary
curl -H "$auth" localhost:4318/api/top-offenders
curl -H "$auth" localhost:4318/api/frames
curl -H "$auth" localhost:4318/api/resources
curl -H "$auth" 'localhost:4318/api/correlate?span=paint.raster.command_record'
curl -H "$auth" localhost:4318/healthz
```

The `/api/` routes accept `window=<seconds>`. Span rankings and correlations
use the CPU and memory samples received during each span.

The MCP endpoint defaults to `http://127.0.0.1:4319/mcp` and needs the same
token. It exposes the raw
`browser_telemetry_traces`, `browser_telemetry_logs`, `browser_telemetry_metrics`,
and `browser_telemetry_describe` tools, plus `telemetry://` resources. Analysis
tools are `lag_overview`, `lag_top_offenders`, `lag_frames`, `lag_resources`,
and `lag_correlate_span`. See [MCP setup](../../docs/mcp.md).

## Signal limits

Frame reports read `gui.frame.time_ms`, or fall back to durations from
`gui.frame`, `shell.frame`, and `shell.present.frame` spans. No current host
emits those signals.
[PageSession](../../docs/page-session.md) has no frame loop.

Process correlations need `process.*` gauges from the host's
`ProcessResourceSampler`.
