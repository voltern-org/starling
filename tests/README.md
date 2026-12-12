# Tests

Run all `Starling.*.Tests` projects without `Starling.E2E` from the repository root:

```bash
dotnet test tests/NonE2E.proj
```

The runner builds optimized binaries under `bin/FastTests` with `DEBUG` defined.
Use `--no-build` to rerun them. The [suite settings](NonE2E.runsettings) disable
dynamic profile-guided optimization and background garbage collection in test hosts.
Use `-c Debug` for unoptimized binaries without these settings.

`MemoryIntensive` Engine tests run one at a time in a separate process.
Other Engine tests can run while those tests measure heap growth.
With `--filter`, the runner uses one process per project and passes the filter
through unchanged.

To run one project or a spec category:

```bash
dotnet test tests/Starling.Layout.Tests
dotnet test tests/Starling.Css.Spec.Tests --filter "TestCategory~Spec:css-color-5"
```

See [development](../docs/development.md) for build setup and solution-wide checks.

- Layout tests check box sizes and positions. Paint tests check display lists
  and rendered images. CPU paint uses ImageSharp. The ImageSharp WebGPU
  rasterizer is opt-in and is not a supported backend check.
- HTML tests use the vendored html5lib tokenizer and tree-construction fixtures
  in `testdata/spec/html5lib-tests/`. Fixture READMEs describe their formats.
- [WebAssembly tests](Starling.Wasm.Tests/README.md) run the core specification
  tests for editions 1.0, 2.0 and 3.0 from `testdata/spec/wasm/`.
- `Starling.Native.Tests` calls the functions that `starling.h` declares. It
  loads the sample plugins in `testdata/wasm-plugins/`.
- CSS parsing, cascade, and selector spec tests live in
  `Starling.Css.Spec.Tests`. Layout and paint spec tests stay with those modules.
  [Spec attributes and assertions](Starling.Spec.Common/README.md) are the
  source of truth for coverage.
- [Test262](Starling.Js.Test262.Tests/README.md) and
  [Web Platform Tests](Starling.Wpt.Tests/README.md) have separate corpus fetch
  steps. They skip or report inconclusive when the corpus is absent.

Golden image fixtures live in [`testdata/golden/`](../testdata/golden/README.md).
Each test sets its own tolerance.
