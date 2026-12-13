# Starling

Starling is a web browser engine written in .NET. It has its own HTML parser, DOM, CSS, layout, paint, and JavaScript engine. There is no Chromium, Gecko, or WebKit inside. It is experimental.

Use it from a .NET app or the command line:

- **Embed it** with [page sessions](docs/page-session.md) for navigation, input, queries, and CPU frames. Install the `Starling.Engine` NuGet package.
- **Browse pages in the terminal**, or render them to PNG, with the `starling` command-line tool. Install the `Starling` .NET tool.

Both packages are previews. The engine package needs .NET 11. Installing the tool needs the .NET SDK, version 10 or later. Each [GitHub release](https://github.com/voltern-org/starling/releases) also has a [standalone `starling` build](docs/packages/Starling.md#install-without-net) that needs no .NET.

```bash
dotnet add package Starling.Engine
dotnet tool install --global Starling
starling browse https://example.com
```

The [Model Context Protocol (MCP) server](docs/mcp.md) lets an agent drive a page that any host embeds, and exposes telemetry. A .NET app gets it from the `Starling.Mcp.Browser` NuGet package. A Chrome DevTools Protocol (CDP) server is planned.

## Quick start

Install the SDK selected by [global.json](global.json).

```bash
dotnet restore
dotnet build
dotnet run --project src/Starling.Headless -- render https://example.com -o example.png
```

The repo includes the Six Labors license key that Release builds need. See [build instructions](docs/development.md).

## Docs

- [Page sessions for embedding](docs/page-session.md)
- [Browser textures for MonoGame, Godot .NET and Stride](docs/browser-textures.md)
- [MAUI browser sample](samples/MauiBrowser/README.md)
- [Uno Platform browser sample](samples/UnoBrowser/README.md)
- [Goo browser sample](samples/GooBrowser/README.md)
- [Avalonia browser sample](samples/AvaloniaBrowser/README.md)
- [Blazor component](docs/packages/Starling.Blazor.md) and [Server and WebAssembly samples](samples/BlazorBrowser/README.md)
- [MCP server](docs/mcp.md)
- [JavaScript engine](docs/javascript.md)
- [Roadmap](docs/roadmap.md)

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md). Contributions need a signed [Contributor License Agreement](CLA.md).

## License

Starling source code is licensed under [Apache-2.0](LICENSE). Copyright 2026 Cody Mullins.

Third-party code, data, fonts, and fixtures may use other licenses. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

The Starling name, logo, and branding are not licensed with the code. See [TRADEMARKS.md](TRADEMARKS.md).
