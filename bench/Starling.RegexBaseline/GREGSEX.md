# GregsEx as a Starling regex backend

[GregsEx](https://github.com/sebastienros/GregsEx) 0.7.0 can serve as one backend in place of both the .NET BCL path and the Pike VM, if Starling drives it through typed `EcmaScriptMatcher` sessions. On NativeAOT it beat the current default in 14 of 27 rows, tied 5 and lost 8. It beat the Pike VM in 22 of 27. It passed the whole Test262 RegExp slice without a Pike VM fallback, and it finished the ReDoS fixture that the current default cannot finish.

The costs are first use of a new pattern (2.0× the default's time, 1.7× its bytes), 12% to 29% slower rows on e-mail validation, `split`, global literal replacement and `/^.$/u`, and +1.2 MB of NativeAOT code. Do not use the generic `RegexWorkspace`: it reserves about 295 KB per pattern.

## The typed session avoids a 295 KB workspace

A generic `RegexWorkspace` reserves 4,096 backtrack frames before its first search, whatever the pattern. That is about 295 KB, or 490 KB with captures, above the 85 KB large-object threshold. `EcmaScriptMatcher.Bind(pattern, frameCapacity: n)` reserves only `n` frames. It does not grow by itself: a search that needs more returns `LimitExceeded` with `WorkspaceCapacityExceeded`. The adapter starts at 16 frames, grows 8× up to 4,096 on that failure, and searches again. Across both fixtures, one pattern grew once.

A typed session reads its start position from `LastIndex`, so the adapter adds the `g` flag to non-sticky patterns.

| First use of a new pattern, NativeAOT | Default | Pike | GregsEx typed | GregsEx workspace |
|---|---:|---:|---:|---:|
| Construct new source and `test`, ns | 2,268 | **1,519** | 4,449 | 14,892 |
| Same, bytes | 6,945 | **4,833** | 11,652 | 305,419 |
| Construct cached source and `test`, ns | **642** | 769 | **642** | 652 |

Both GregsEx columns include the Pike VM compile. Starling still runs it first for early errors and capture metadata.

CoreCLR BenchmarkDotNet, short job, compile plus one search:

| Pattern | BCL | Pike | GregsEx typed | GregsEx workspace |
|---|---:|---:|---:|---:|
| `foo` | 275 ns, 1.9 KB | 276 ns, 2.0 KB | 858 ns, 4.3 KB | 24,190 ns, 292 KB |
| `^[a-z][a-zA-Z0-9]*$` | 644 ns, 2.6 KB | 646 ns, 3.3 KB | 1,781 ns, 5.8 KB | 25,234 ns, 293 KB |
| `\d{4}-\d{2}-\d{2}` | 1,080 ns, 3.6 KB | 1,158 ns, 4.1 KB | 1,892 ns, 7.5 KB | 24,985 ns, 295 KB |
| `^https?://[^\s/$.?#].[^\s]*$` | 923 ns, 3.3 KB | 1,021 ns, 5.9 KB | 4,125 ns, 11.6 KB | 28,480 ns, 299 KB |
| `(?<year>\d{4})-(?<month>\d{2})` | 1,345 ns, 4.6 KB | 2,144 ns, 7.0 KB | 2,179 ns, 7.7 KB | 47,620 ns, 487 KB |

GregsEx parsing alone took 1.6× to 4.3× the BCL's construct-and-match. Parsing is the remaining first-use cost.

## GregsEx matches faster once a pattern is warm

NativeAOT, median ns per operation, median of three process medians. `Default` is the current selector. The default backend of each pattern was checked by matcher type. Ties are within 5%.

### Patterns the default selector sends to the BCL

| Operation | Default | Pike | GregsEx |
|---|---:|---:|---:|
| Matcher only, literal at 0 | **41** | 103 | 49 |
| Matcher only, literal at 4,096 | 334 | 411 | **254** |
| Matcher only, 4,096 chars, no match | 298 | 303 | **253** |
| Matcher only, three captures | 205 | 576 | **65** |
| `exec` literal, early | **404** | 469 | 429 |
| `exec` literal, late | 703 | 773 | **633** |
| `exec` literal, absent | 630 | 663 | **595** |
| Identifier `test` | 476 | 593 | 487 |
| Three captures, read groups | 772 | 1,142 | **618** |
| Global literal replace, 32 matches | **2,361** | 6,062 | 2,645 |
| `split`, 33 fields | **2,506** | 3,492 | 2,802 |
| `matchAll`, 32 results | 14,880 | 18,463 | 15,084 |
| 9 KB scan, no match | **711** | 125,287 | 761 |
| E-mail `test` | **519** | 723 | 667 |

### Patterns the default selector sends to the Pike VM

| Operation | Default (Pike) | GregsEx |
|---|---:|---:|
| `\b` word `exec` | 597 | **404** |
| `/^.$/u` test | **477** | 541 |
| Empty `u` global replace | 926 | 899 |
| `\p{L}+` `exec` | 646 | **442** |
| `v` set difference `exec` | 598 | **434** |
| Non-ASCII `i` `exec` | 540 | **491** |
| `s` flag `test` | 503 | 493 |
| `\p{Emoji_Presentation}` global count | 5,873 | **4,211** |
| `\b(?:fox\|dog\|cat\|owl)\b` count over 9 KB | 295,843 | **115,416** |
| HTML tag replace, 48 tags | 30,374 | **21,002** |

The JS loop costs about 160 ns per operation on NativeAOT, so JS-level rows understate matcher differences. The matcher-only rows run the C# matcher in a loop.

### CoreCLR agrees once tiering is off

With default tiering, CoreCLR GregsEx lost most rows to the default, for example 57,188 against 30,445 ns on `matchAll`. With `DOTNET_TieredCompilation=0`, it won 20, tied 4 and lost 3 against the default; the capture row was 66 against 273 ns. The fixture runs few batches per process, and the BCL ships precompiled in the framework. I infer that the tiered rows measure GregsEx before tier-up. `Starling.Gui` publishes with NativeAOT.

`RegexExecutionMode.Auto` was slower than interpreted mode on CoreCLR in most rows of the first run. NativeAOT cannot use compiled kernels. This profile did not pursue it.

## A smaller work budget makes ReDoS fallback cheap

| Case | V8 | Default | Pike | GregsEx |
|---|---:|---:|---:|---:|
| `/(a+)+b/` on 20 `a`, ms per `test` | 9.9 | 108.3 | **0.003** | 8.8 |
| `/(a+)+$/` on 3,000 `a` + `!` ([roz fixture](../../testdata/sites/roz/regex-redos/index.html)), ms | no result in 60 s | no result in 30 s | 0.46 | **0.03** |

On `/(a+)+b/`, GregsEx spends its work budget, returns `LimitExceeded`, and the adapter reruns the search on the Pike VM. The time before fallback scales with the budget, which a caller can lower per search through `RegexMatchOptions.Limits` (`STARLING_GREGSEX_MAXWORK` in this branch):

| `maxWork` | ms per `test` | Fixture searches sent to the Pike VM |
|---:|---:|---|
| 10,000,000 (default) | 8.79 | the 72 ReDoS searches only |
| 1,000,000 | 0.91 | the 72 ReDoS searches only |
| 100,000 | 0.09 | the 72 ReDoS searches only |
| 10,000 | 0.01 | not checked |

The largest fixture input is 9 KB. A budget of 100,000 has not been tested against longer inputs, where a normal search does more work.

The current default backend does not finish the roz fixture. With 24 `a` it took 1.68 s.

## Conformance is complete with Unicode 17 data

The Test262 slice was `built-ins/RegExp`, the `String.prototype` match, matchAll, replace, replaceAll, search and split methods, `annexB/built-ins/RegExp` and `language/literals/regexp`. The default, Pike and both GregsEx paths passed 5,044 of 5,044 scenarios. Both GregsEx paths passed again with `STARLING_GREGSEX_STRICT=1`, which makes every Pike VM fallback except a spent work budget an error.

- With GregsEx's default Unicode 16.0 data, 150 scenarios failed, all for Unicode 17 property and emoji data. The adapter selects `UnicodeVersion.Unicode17_0`.
- Early errors were not tested on GregsEx: the Pike VM rejects an invalid pattern before GregsEx sees it.
- A typed session backs a `u` or `v` start inside a surrogate pair up to the pair's start, like V8. The Pike VM starts inside the pair. ECMA-262 2025 §22.2.7.2 RegExpBuiltinExec converts `lastIndex` to a code point index, which I read as backing up. That is a separate Pike VM finding.
- `GregsExParityTests` compares every span of a global or sticky drain with the Pike VM, over the existing parity cases and 14 more `u`, `v`, lookbehind, duplicate-name and line-terminator cases. All 107 tests in the two parity classes pass.

## Other costs

- The NativeAOT harness executable grew from 7,418,920 to 8,658,808 bytes, +1.2 MB or 16.7%.
- The adapter has no literal-replace fast path. The BCL path has one and wins the global literal replace row by 12%.
- GregsEx is MIT-licensed. Adoption needs a `THIRD_PARTY_NOTICES.md` entry.

## Next steps for a decision

1. Measure construction without the Pike VM compile. GregsEx would then have to supply the JS early errors, which Test262's early-error tests can check.
2. Choose a work budget against long real-site inputs, not only the 9 KB fixtures.
3. Add a literal-replace fast path, and profile e-mail validation and `/^.$/u`, the two GregsEx losses outside replace and `split`.

GregsEx `main` has unreleased commits after 0.7.0, including an x64-only ECMAScript scan change. This profile did not measure them.

## Reproduce

Branch `perf/gregsex-regex-profile`. Apple M3 Max, macOS, .NET SDK 11.0.100, Node 26.14.0, GregsEx 0.7.0 from NuGet. Raw results are in [gregsex-results](gregsex-results/).

```bash
p=bench/Starling.RegexBaseline
c=V8,CoreCLR,CoreCLR-GregsEx,CoreCLR-TC0,CoreCLR-GregsEx-TC0,NativeAOT,NativeAOT-Pike,NativeAOT-GregsEx,NativeAOT-GregsExWs
dotnet build "$p" -c Release
dotnet publish "$p" -c Release -r osx-arm64 -p:PublishAot=true
node "$p/run.mjs" workload.js "$c" > bench/results/gregsex2-workload.json
node "$p/run.mjs" gregsex-extra.js "$c" > bench/results/gregsex2-extra.json
dotnet run -c Release --project bench/Starling.RegExp.Benchmarks -- --filter '*GregsExCompile*' --job short
```

`STARLING_REGEX_ENGINE` selects `gregsex` (typed session), `gregsex-workspace` (generic workspace) or `gregsex-auto` (generic workspace, automatic acceleration). The runner prints GregsEx fallback and growth counts to stderr. The roz and work-budget rows were single processes run outside `run.mjs`, because neither V8 nor the default backend finishes the roz case.
