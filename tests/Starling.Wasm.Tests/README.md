# Starling.Wasm tests

These tests run the WebAssembly core specification tests against `Starling.Wasm`. The fixtures are in [`testdata/spec/wasm`](../../testdata/spec/wasm/README.md).

```bash
dotnet test tests/Starling.Wasm.Tests
dotnet test tests/Starling.Wasm.Tests --filter "TestCategory=Core30"
dotnet test tests/Starling.Wasm.Tests --filter "TestCategory=Harness"
```

Each edition has a folder with its own runner, because the command format and the value model differ between editions. A script is one test. It runs in a new store, its commands run in order, and it stops at its first failure. The failure names the source file, line and command.

| Edition | Category | Script tests | Harness tests | Binary assertions | Text assertions not run |
|---|---|---:|---:|---:|---:|
| Core 1.0 | `Core10` | 71 | 13 | 18,008 | 430 |
| Core 2.0 | `Core20` | 146 | 19 | 51,139 | 1,091 |
| Core 3.0 | `Core30` | 256 | 27 | 61,313 | 1,229 |

`Starling.Wasm` has no text-format parser, so the runners count the malformed-text assertions and do not run them. Two scripts in each edition hold only text cases and have no script test.

The harness tests check the runner itself with a recording store: archive hash, command order, value and NaN comparison, and failure reports.

Other tests cover what the specification tests do not:

- `Host` checks host functions, exported memory and export lookup with `host-interface.wasm`. Build it from the `.wat` file beside it with `wasm-tools parse`.
- `Plugins` runs the two sample plugins in [`testdata/wasm-plugins`](../../testdata/wasm-plugins/README.md) with test host functions.
- `CallDepthTests` checks that deep recursion returns.
