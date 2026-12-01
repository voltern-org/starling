# Web Platform Tests runner

Runs a subset of [web-platform-tests](https://github.com/web-platform-tests/wpt)
against Starling using the official `testharness.js` harness.

## Run

From the repo root:

```bash
tools/fetch-wpt.sh
dotnet test tests/Starling.Wpt.Tests
```

The fetch script checks out a pinned commit into `testdata/wpt/suite/`, which
is gitignored. If the corpus is absent, the test reports inconclusive.

| Environment variable | Default | Meaning |
|---|---|---|
| `STARLING_WPT_DIRS` | `dom,css,url` | Comma-separated suite directories |
| `STARLING_WPT_FILTER` | — | Case-insensitive path substring |
| `STARLING_WPT_MAX` | `0` | File limit, or 0 for no limit |
| `STARLING_WPT_TIMEOUT_MS` | `10000` | Per-file timeout |
| `STARLING_WPT_FLOOR` | `0` | Required subtest pass percentage, or 0 for report only |

## Results and limits

Results go to `testdata/wpt/results/`, including `summary.txt`, `failures.txt`,
and `progress.txt`. The pass rate counts only subtests that produce results.
Files with no harness output are reported as `no-result` and excluded. Include
the selected scope and exclusions when sharing a result.

`WptFileServer` serves the corpus over loopback HTTP. It replaces
`/resources/testharnessreport.js` with a capture script that stores completion
results on `<html data-wpt-results>`. The runner reads that attribute after
navigation and event-loop processing. Dynamic WPT server handlers are not
supported.

`testdata/wpt/skip.txt` lists path substrings to exclude. Some tests can crash
the whole test host, such as through a stack overflow. The per-file timeout
does not protect against these crashes.
