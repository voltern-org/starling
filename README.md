# Starling

Starling is a web browser engine written in .NET. It has its own HTML parser, DOM, CSS, layout, paint, and JavaScript engine. There is no Chromium, Gecko, or WebKit inside. It is experimental.

Use it from a .NET app or the command line:

- **Embed it** with [page sessions](docs/page-session.md) for navigation, input, queries, and CPU frames. Install the `Voltern.Starling` NuGet package.
- **Render pages from a script** with the `starling` command-line tool. Install the `Voltern.Starling.Tool` .NET tool.

Both packages are version 0.1 previews and need .NET 11.

```bash
dotnet add package Voltern.Starling
dotnet tool install --global Voltern.Starling.Tool
starling render https://example.com -o example.png
```

The [Model Context Protocol (MCP) server](docs/mcp.md) exposes telemetry. Browser-control integration and a Chrome DevTools Protocol (CDP) server are planned.

## Quick start

Install the SDK selected by [global.json](global.json).

```bash
dotnet restore
dotnet build
dotnet run --project src/Starling.Headless -- render https://example.com -o example.png
```

Debug builds work without a Six Labors license key. Release builds require one. See [build and test instructions](docs/development.md) and [Six Labors licensing](https://licensing.sixlabors.com/).

## Docs

- [Page sessions for embedding](docs/page-session.md)
- [MCP server](docs/mcp.md)
- [Roadmap](docs/roadmap.md)
- [Tests](tests/README.md)
- [Benchmarks](bench/README.md)

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md). Contributions need a signed [Contributor License Agreement](CLA.md).

## License

Starling source code is licensed under [Apache-2.0](LICENSE). Copyright 2026 Cody Mullins.

Third-party code, data, fonts, and fixtures may use other licenses. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

The Starling name, logo, and branding are not licensed with the code. See [TRADEMARKS.md](TRADEMARKS.md).
