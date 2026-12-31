# Starling

Starling is an experimental web engine you can embed in your software. The goal is to put web content wherever you need it, from games to hardware displays.

Starling reads HTML and CSS, runs JavaScript and draws the page. You decide how people interact with it and where it appears.

## Choose how to use Starling

- [Display a live score or controls in a game](docs/browser-textures.md).
- [Load a page in your app](docs/page-session.md) or [call Starling from C](samples/NativeHost/README.md).
- [Let an agent read a page, click and type](docs/mcp.md).
- [Browse in the terminal or save a page as a PNG](docs/packages/Starling.md).

## Install the engine or command-line tool

Both packages are previews. The engine package targets .NET 11. Install the tool with the .NET SDK, version 10 or later, or [download a standalone build](docs/packages/Starling.md#install-without-net).

```bash
dotnet add package Starling.Engine
dotnet tool install --global Starling
starling browse https://example.com
```

## Build from source

Install the SDK selected by [global.json](global.json). Text requires the native `starling_fonts` library. [Install Blood 0.0.25 or supply the library](docs/development.md#build-the-font-library).

```bash
dotnet restore
dotnet build
dotnet run --project src/Starling.Headless -- render https://example.com -o example.png
```

The repo includes the Six Labors license key that Release builds need. See [build instructions](docs/development.md).

## Docs

- [MAUI browser sample](samples/MauiBrowser/README.md)
- [Uno Platform browser sample](samples/UnoBrowser/README.md)
- [Rune host for iOS and macOS](samples/RuneHost/README.md)
- [Goo browser sample](samples/GooBrowser/README.md)
- [Kotlin host for Android](samples/AndroidHost/README.md)
- [Avalonia browser sample](samples/AvaloniaBrowser/README.md)
- [Blazor component](docs/packages/Starling.Blazor.md) and [Server and WebAssembly samples](samples/BlazorBrowser/README.md)
- [Isolated page processes and site handoffs](docs/isolated-page-session.md)
- [JavaScript engine](docs/javascript.md)
- [Service workers](docs/service-workers.md) and [Cache Storage](docs/cache-storage.md)
- [Web Authentication with a host authenticator](docs/web-authentication.md)
- [WebRTC data channels](docs/webrtc.md)
- [Audio and video elements](docs/media.md) and [media capabilities](docs/media-capabilities.md)
- [Video decoding](docs/video.md) and [text tracks](docs/text-tracks.md)
- [Media Source Extensions](docs/media-source.md)
- [Media capture](docs/media-capture.md)
- [Encrypted media](docs/encrypted-media.md)
- [Permissions Policy for frames](docs/permissions-policy.md)
- [WebGL 1 on the CPU](docs/webgl.md) and [WebGPU feature detection](docs/webgpu.md)
- [Roadmap](docs/roadmap.md)

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md). Contributions need a signed [Contributor License Agreement](CLA.md).

## License

Starling source code is licensed under [Apache-2.0](LICENSE). Copyright 2026 Cody Mullins.

Third-party code, data, fonts, and fixtures may use other licenses. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

The Starling name, logo, and branding are not licensed with the code. See [TRADEMARKS.md](TRADEMARKS.md).
