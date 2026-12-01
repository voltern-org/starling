# Starling

Starling is a web browser engine written in .NET. It has its own HTML parser, DOM, CSS, layout, paint, and JavaScript engine. There is no Chromium, Gecko, or WebKit inside. It is experimental.

You can use it in three ways:

- **Embed it in a .NET app**, such as an email client that shows HTML mail.
- **Drive it from an agent or a script** through the `starling` command-line tool and a Model Context Protocol (MCP) server.
- **Connect through the Chrome DevTools Protocol (CDP).** This is planned.

## Quick start

You need the [.NET SDK](https://dotnet.microsoft.com/) 10 or newer. Fetch the submodules first, or the build fails:

```bash
git submodule update --init --recursive
dotnet restore
dotnet build
dotnet test
```

In a sandbox, if the build cannot delete apphost files, add `-p:UseAppHost=false`.

Render a page to a PNG:

```bash
dotnet run --project src/Starling.Headless -- render https://example.com -o example.png
```

### Six Labors license

Paint uses ImageSharp, which Six Labors licenses. Debug builds work without a key and print a "No Six Labors license found" warning. Release builds need a key: save it as `sixlabors.lic` in the repo root, or set the `SIXLABORS_LICENSE_KEY` secret in CI. A free community license is at <https://licensing.sixlabors.com/>.

## Docs

- [Page sessions for embedding](docs/page-session.md)
- [MCP server](docs/mcp.md)
- [Roadmap and current focus](browser-plan/13_MILESTONES.md)
- [Design docs](browser-plan/00_INDEX.md)
- [Benchmarks](bench/README.md)

## Contributing

Read [AGENTS.md](AGENTS.md) and [CONTRIBUTING.md](CONTRIBUTING.md). Contributions need a signed [Contributor License Agreement](CLA.md).

## License

Starling source code is licensed under [Apache-2.0](LICENSE). Copyright 2026 Cody Mullins.

Third-party code, data, fonts, and fixtures may use other licenses. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

The Starling name, logo, and branding are not licensed with the code. See [TRADEMARKS.md](TRADEMARKS.md).
