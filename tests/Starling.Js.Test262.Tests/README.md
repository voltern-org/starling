# Starling.Js.Test262.Tests

Runs the official JavaScript spec tests ([Test262](https://github.com/tc39/test262))
against the Starling JS engine.

## What it covers

The runner has one default scope plus one test per top-level bucket:

- `Conformance_default_scope` — `language/expressions` and
  `language/statements`, used as the fast path for zero-failure work.
- `Conformance_language` — parsing, scoping, classes, async and await,
  generators, completion values.
- `Conformance_built_ins` — the standard library (Object, Array, String,
  RegExp, Promise, TypedArrays, and so on).
- `Conformance_intl402` — ECMA-402 (Intl).
- `Conformance_annexB` — legacy web-compat semantics.
- `Conformance_staging` — staged proposal tests.

Each run writes a report to `testdata/test262/results/summary-<bucket>.txt` plus
a full failure dump in `failures-<bucket>.txt`. Bucket tests keep floors
in `Test262Tests.cs`, each set to the measured rate. A floor of 0 means report-only. Set
`STARLING_TEST262_ZERO=1` to fail on any failed or timed-out scenario.

The target is the whole pinned corpus, not one ECMAScript edition. Every
feature tag runs: ES2025 and later, Stage 3 proposals such as Temporal,
ShadowRealm and decorators, and ECMA-402. The skip set (`OutOfScopeFeatures` in
`Test262Runner.cs`) is empty. If a tag is added to it, each skipped file counts
one skipped scenario for each mode it would run in. The pass rate divides the
passing scenarios by every scenario in the scope, skipped ones included, so a
skip lowers the rate like a failure.

The parent test process runs files through child worker processes by default.
Set `STARLING_TEST262_WORKERS=0` for serial in-process debugging, or set a
positive number to choose the worker count.

A worker writes its results after each file. When a worker's output does not
grow for `2 × (timeout + 2 s) + 10 s`, the parent kills the worker. This covers
hangs that the per-scenario timeout cannot interrupt, such as a long garbage
collection. Each scenario of the file it was running counts as a timeout with
the detail `worker stalled; killed by watchdog`, and the rest of its files run
in a new worker. The default timeout is 5 s in a Release build and 20 s in a
Debug build, which runs engine code about four times slower. The watchdog limit
is then 24 s or 54 s. Serial mode
(`STARLING_TEST262_WORKERS=0`) has no watchdog.

## How to run

```bash
tools/fetch-test262.sh                       # downloads the test corpus
dotnet test tests/Starling.Js.Test262.Tests
```

If the corpus is missing the tests skip, so the build stays green.

Run one slice ad hoc with the custom-scope test:

```bash
STARLING_TEST262_DIRS=language/statements/for-of \
  dotnet test tests/Starling.Js.Test262.Tests --filter Conformance_custom_scope
```

`STARLING_TEST262_FILTER`, `STARLING_TEST262_MAX`, `STARLING_TEST262_TIMEOUT_MS`,
`STARLING_TEST262_FLOOR`, `STARLING_TEST262_WORKERS`, and
`STARLING_TEST262_ZERO` work on every run.

`STARLING_TEST262_UNSKIP` runs listed tags from the skip set anyway. A tag that
is not in the skip set fails the run.

## Reading results

Keep each run's summary and bucket scope with its results. A result for one
bucket is not a score for the full language or standard library.
