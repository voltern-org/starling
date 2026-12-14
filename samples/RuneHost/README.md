# Run Starling in Rune

This sample opens one Starling page in a native [Rune](https://github.com/anomalyco/rune) window. Use trusted pages only. Starling runs page scripts in the app process.

Use an Apple silicon Mac with Xcode, Rust and the [.NET SDK for this repository](../../global.json). The iOS build also needs Python 3 and the iOS SDK. Run these commands from the repository root.

## Run in the iOS Simulator

Start an iPhone simulator in Xcode. Then build, install and open the app.

```sh
rustup target add aarch64-apple-ios-sim
python3 samples/RuneHost/ios/build.py sim
xcrun simctl install booted artifacts/rune-ios/sim/RuneHost.app
xcrun simctl launch booted dev.starling.RuneHost
```

The page at `https://example.com/` opens above the navigation bar. Drag the page to scroll. Enter a second URL and press Return. Tap Back to return to the first page.

## Build for an iPhone

```sh
rustup target add aarch64-apple-ios
python3 samples/RuneHost/ios/build.py device
```

This creates an unsigned release app at `artifacts/rune-ios/device/RuneHost.app`. To install it, build with a signing identity, bundle ID, provisioning profile and entitlements for your development team. Replace the example values.

```sh
python3 samples/RuneHost/ios/build.py device \
  --bundle-id com.example.RuneHost \
  --sign "Apple Development: Your Name (TEAMID)" \
  --provisioning-profile path/to/profile.mobileprovision \
  --entitlements path/to/entitlements.plist
```

Install the signed app from Xcode's Devices and Simulators window.

## Run on macOS

```sh
dotnet publish src/Starling.Native -c Release -r osx-arm64 -o artifacts/rune-host/lib
cargo run --locked --manifest-path samples/RuneHost/Cargo.toml -- https://example.com/
```

The URL is optional. Press Command-L to edit the address, Command-R to reload, and Command-[ or Command-] to move through history.

## How the host works

A worker thread calls the [Starling C API](../../src/Starling.Native/starling.h). It advances the page up to 30 times per second. Rune displays the latest changed RGBA frame and sends input in CSS pixels. The iOS build embeds the Native AOT library in `StarlingNative.framework`.

The address field uses Rune's text editor. Page controls accept hardware keys. They do not open the iOS software keyboard or expose page content to VoiceOver. See [WebAssembly](../../docs/page-session.md#webassembly) for runtime selection and limits.
