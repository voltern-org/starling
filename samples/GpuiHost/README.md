# Display a web page in a Rust app

Use Starling to draw a web page inside a [gpui](https://crates.io/crates/gpui) window.

## Build on macOS arm64

The sample uses gpui 0.2.2 and calls Starling through the C interface in [starling.h](../../src/Starling.Native/starling.h).

Run these from the repository root. You need the .NET SDK, Rust and Xcode.

```bash
dotnet publish src/Starling.Native -c Release -r osx-arm64 -o samples/GpuiHost/lib
```

```bash
cargo build --release --manifest-path samples/GpuiHost/Cargo.toml
```

The build links `samples/GpuiHost/lib/libStarling.Native.dylib`. Set `STARLING_LIB_DIR` to link a library in another folder. `libwasmtime.dylib` must sit in the same folder.

## Run

```bash
samples/GpuiHost/target/release/gpui-host https://example.com/
```

The URL is optional and defaults to `https://example.com/`. It accepts `http`, `https` and `file` URLs.
