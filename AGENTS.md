# Agent guidance

Starling is an embeddable .NET web engine. Use [the roadmap](docs/roadmap.md) for product scope and [development instructions](docs/development.md) for build and runtime checks.

## Scope and ownership

- Keep the engine independent of all host frameworks. Hosts use `PageSession` and own their event loops.
- Implement all browser behavior, render planning, rasterization and effects in shared Starling engine or renderer modules.
- Limit every framework adapter to bridging framework resources, synchronization, presentation, lifecycle and input. Never implement or extend framework-specific rasterizers or browser logic.
- Keep Six Labors API calls and package references in `Starling.Paint`. Other modules use Starling image types. The engine packager imports Paint’s dependency list.
- Use CPU paint, the supported path. The ImageSharp WebGPU rasterizer remains an opt-in backend through `STARLING_PAINT_BACKEND=imagesharp-webgpu`. Do not build new features on it. There is no layered GPU compositor.
- Keep parallel work on separate files. Do not change branches underneath another agent in a shared checkout.
- Follow [CONTRIBUTING.md](CONTRIBUTING.md) for the Contributor License Agreement, generated-code disclosure and third-party notices.
- Keep docs about current behavior and next steps. Git history holds past milestones and investigations.

## Verification

- Use the private repository `voltern-org/starling-verification` for verification of any kind: unit and integration tests, regression tests, benchmarks, conformance runners, fixtures and results. Never copy them into this checkout or public reports.
- Add or change the tests there in the same piece of work as the engine change. A bug fix needs a regression test there that fails before the fix and passes after it. Follow that repository's `README.md` to run its checks against an engine commit.
- Reproduce bugs before and after a fix. Without private access, use a local reproducer and state which checks remain unverified.
- Run targeted checks for local changes and broader checks for shared changes. Record failures and skipped corpora, not just a pass count.
- Count the whole scope in every coverage floor, pass-rate floor and baseline: all that the spec or corpus defines, including what Starling does not implement. A true low number is better than a high number over a partial scope. When a more complete input lowers a percentage, set the floor to the measured value in the same change and state the counts before and after. Do not trim the input, skip cases or narrow the scope to keep a number. A fall in the passing count is a regression: fix it, do not lower the floor.
- Test demo sites through Aspire's `sites` resource at `http://localhost:8088/`, never through on-disk files or a substitute server. Restart the resource after fixture edits. Check the container runtime, resource health and HTTP response if a page fails to load.
- Use Aspire traces and structured logs for runtime diagnosis rather than adding console output. The AppHost must be running to serve telemetry.

## Native dependencies

- Confine engine `[LibraryImport]` declarations to four places. `Starling.Codecs` owns platform image decoding. In `Starling.Paint`, `BloodFonts.cs` calls the required Blood font library. `BloodResampler.cs` calls only the optional Blood library for resampling and Gaussian blur. `WasmtimeNative.cs` in `Starling.Bindings` calls the libwasmtime C API for modules, instances, functions, tables, memories, tags and exceptions. Wasmtime.Dotnet's types for those abort the process on `exnref` and GC reference types, so Starling uses Wasmtime.Dotnet only for the engine, the store and one parameterless host function that takes a pending exception. Use `[LibraryImport]`, not `[DllImport]`.
- Keep other engine modules free of direct P/Invoke. `Starling.Net` uses .NET HTTP and crypto APIs, with server certificates validated with platform trust.
- Keep the Blood library free of calls to other programs and third-party native libraries. The opt-in ImageSharp WebGPU package loads wgpu-native. Neither path permits other native graphics calls.
- Keep the engine independent of Aspire and telemetry-daemon host plumbing.

## C# rules

- Use braces for every conditional and loop body.
- Add `// SPDX-License-Identifier: Apache-2.0` to new owned C# files, not third-party or generated files.
- Keep comments local. Explain a non-obvious decision, not the code's history or what the next line does.
- Follow the framework and language settings in `Directory.Build.props`. Respect the configured analyzers.
- Use allocation-conscious code in hot paths: spans instead of substrings, comparison modes instead of case conversion, and `TryGetValue`/`TryAdd` instead of repeated dictionary lookups.
- Use generated regexes and source-generated JSON for known types. Avoid repeated temporary arrays, LINQ chains and captured lambdas in tight loops.
- Use frozen collections for build-once lookups and `SearchValues<T>` for repeated delimiter searches. Use memory-based APIs for asynchronous buffers and pipelines for high-throughput stream parsing.
- Introduce pooling, ref returns, `stackalloc`, `ValueTask` or `CollectionsMarshal` only for a plausible hot path. Measure optimizations that make code harder to understand. Unsafe code remains subject to the interop limits above.
- Keep preview-feature experiments out of unrelated changes. Measure runtime-async changes before adopting them. Do not treat union types as a performance optimization.

## Documentation

- Use short sentences and precise terms. Define uncommon abbreviations on first use.
- Keep README focused on using Starling. Put commands and test details in the document that owns them.
- Verify claims against source and tests. Do not infer whole-browser compatibility from a subset pass rate.
- Update docs with behavior changes. Keep one source of truth rather than copying status tables across files.
