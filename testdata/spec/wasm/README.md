# WebAssembly specification tests

Converted core tests from [WebAssembly/spec](https://github.com/WebAssembly/spec), one folder for each edition. `tests/Starling.Wasm.Tests` runs them.

| Folder | Source | Scripts | Converted with |
|---|---|---:|---|
| `core-1.0` | [wg-1.0 `test/core`](https://github.com/WebAssembly/spec/tree/977f97014c962f7bd1291fcc6d28b41a924882bf/test/core) | 73 | WABT 1.0.42 `wast2json`, post-1.0 features off |
| `core-2.0` | [wg-2.0 `test/core`](https://github.com/WebAssembly/spec/tree/fffc6e12fa454e475455a7b58d3b5dc343980c10/test/core) | 148 | WABT 1.0.42 `wast2json`, post-2.0 features off |
| `core-3.0` | [wg-3.0 `test/core`](https://github.com/WebAssembly/spec/tree/9d36019973201a19f9c9ebb0f10828b2fe2374aa/test/core) | 258 | wasm-tools 1.264.0 `json-from-wast` |

Each archive holds the original `.wast` scripts under `original/`, the upstream `LICENSE` (Apache-2.0), one JSON command file for each script, and the binary and text modules the commands name. A harness test in each suite pins the archive's SHA-256, so replace an archive and its hash together.

`spectest.wasm` supplies the imports that the scripts expect from a module named `spectest`. `spectest.wat` is its source. `core-3.0/ScriptIndex.csv` lists each script with its assertion counts and source link.

In `core-1.0`, five scripts use the legacy NaN assertion syntax. The conversion wrote 1,894 of those assertions as `nan:canonical` or `nan:arithmetic` expectations. The originals are unchanged in the archive.
