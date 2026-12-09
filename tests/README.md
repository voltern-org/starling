# Tests

Test projects follow the engine modules under `src/`. Run a project from the
repo root, for example:

```bash
dotnet test tests/Starling.Layout.Tests
dotnet test tests/Starling.Css.Spec.Tests --filter "TestCategory~Spec:css-color-5"
```

See [development](../docs/development.md) for build setup and the full test run.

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
