# GregsEx as a Starling regex backend

[GregsEx](https://github.com/sebastienros/GregsEx) 0.7.0 matches faster than the .NET BCL and the Pike VM on most NativeAOT rows. It also passes the whole Test262 RegExp slice by itself. Starling should not adopt it yet. Each new pattern allocates a fixed workspace of about 295 KB, so first use of a pattern costs about 5× the current default in time and 44× in bytes. A pathological pattern also takes about 8 ms to exhaust the GregsEx work budget before the Pike VM gives the answer.

If GregsEx gave a small workspace that grows on demand, it could replace both current backends. Without that change, it cannot replace either.

## GregsEx matches faster once a pattern is warm

NativeAOT, median ns per operation, median of three process medians. `Default` is the current selector: the BCL for patterns it can translate, the Pike VM for the rest. A row where `Default` and `Pike` are equal runs on the Pike VM under the default selector. I infer that from the equal timings.

### Patterns the default selector sends to the BCL

| Operation | Default | Pike | GregsEx |
|---|---:|---:|---:|
| Matcher only, literal at 0 | 43 | 107 | 46 |
| Matcher only, literal at 4,096 | 448 | 532 | **253** |
| Matcher only, 4,096 chars, no match | 417 | 417 | **250** |
| Matcher only, three captures | 205 | 555 | **65** |
| `exec` literal, early / late / absent | 422 / 833 / 771 | 484 / 909 / 765 | 424 / **632** / **594** |
| Identifier `test` | 484 | 585 | 488 |
| Three captures, read groups | 758 | 1,119 | **621** |
| Global literal replace, 32 matches | **2,389** | 6,094 | 2,575 |
| `split`, 33 fields | **2,708** | 3,504 | 2,797 |
| `matchAll`, 32 results | 15,221 | 18,702 | 15,215 |
| 9 KB scan, no match | **698** | 123,532 | 713 |
| E-mail `test` | **519** | 753 | 640 |

### Patterns the default selector sends to the Pike VM

| Operation | Default (Pike) | GregsEx |
|---|---:|---:|
| `\b` word `exec` | 597 | **398** |
| `/^.$/u` test | **485** | 547 |
| Empty `u` global replace | 952 | 907 |
| `\p{L}+` `exec` | 651 | **450** |
| `v` set difference `exec` | 601 | **455** |
| Non-ASCII `i` `exec` | 529 | 508 |
| `s` flag `test` | 502 | 490 |
| `\p{Emoji_Presentation}` global count | 5,768 | **3,964** |
| `\b(?:fox\|dog\|cat\|owl)\b` count over 9 KB | 286,445 | **108,241** |
| HTML tag replace, 48 tags | 28,915 | **19,875** |

The JS loop costs about 160 ns per operation on NativeAOT, so JS-level rows understate matcher differences. The matcher-only rows run the C# matcher in a loop.

## First use of a pattern costs much more

| Operation | Default | Pike | GregsEx |
|---|---:|---:|---:|
| Construct new source and `test`, ns | 2,268 | **1,497** | 11,789 |
| Same, bytes allocated | 6,945 | **4,833** | 305,401 |
| Construct cached source and `test`, ns | **648** | 777 | 659 |

The GregsEx column includes the Pike VM compile, which Starling always runs first for early errors and capture metadata.

CoreCLR BenchmarkDotNet, short job:

| Pattern | BCL construct + match | Pike compile + exec | GregsEx parse | GregsEx parse + first search |
|---|---:|---:|---:|---:|
| `foo` | 262 ns, 1.9 KB | 265 ns, 2.0 KB | 680 ns, 2.5 KB | 22,087 ns, 292 KB |
| `^[a-z][a-zA-Z0-9]*$` | 618 ns, 2.6 KB | 622 ns, 3.3 KB | 1,619 ns, 4.1 KB | 23,122 ns, 293 KB |
| `\d{4}-\d{2}-\d{2}` | 1,048 ns, 3.6 KB | 1,115 ns, 4.1 KB | 1,711 ns, 5.7 KB | 22,836 ns, 295 KB |
| `^https?://[^\s/$.?#].[^\s]*$` | 881 ns, 3.3 KB | 988 ns, 5.9 KB | 3,841 ns, 9.8 KB | 26,083 ns, 299 KB |
| `(?<year>\d{4})-(?<month>\d{2})` | 1,302 ns, 4.6 KB | 2,099 ns, 7.0 KB | 2,040 ns, 5.1 KB | 53,225 ns, 487 KB |

- Every GregsEx workspace needs 24,612 or more state slots and 49,152 scratch slots, whatever the pattern and the operation. Patterns with captures add about 49,000 capture slots. `RegexWorkspaceOptions(allowGrowth: true)` grows to the same size on the first search.
- 295 KB is over the 85 KB large-object threshold. Each new workspace is a large-object heap allocation. The benchmark recorded about 91 Gen2 collections per 1,000 first searches.
- A workspace belongs to one pattern. The runtime's 64-entry matcher cache could retain about 19 MB of workspaces per runtime.

## Backtracking stays bounded but costs about 8 ms

| Case | V8 | Default | Pike | GregsEx |
|---|---:|---:|---:|---:|
| `/(a+)+b/` on 20 `a`, ms per `test` | 9.3 | 104.9 | **0.003** | 8.4 |
| `/(a+)+$/` on 3,000 `a` + `!` ([roz fixture](../../testdata/sites/roz/regex-redos/index.html)), ms | not run | no result in 30 s | 0.46 | **0.03** |

- On `/(a+)+b/`, GregsEx used its default 10,000,000-unit work budget and returned `LimitExceeded`. The adapter then reran the search on the Pike VM. That happened in 72 of 72 searches. No search returned another failure status.
- The current default backend does not finish the roz fixture. With 24 `a`, it took 1.68 s. This is a separate finding about the current default backend.

## Conformance is complete with Unicode 17 data

The Test262 slice was `built-ins/RegExp`, the `String.prototype` match, matchAll, replace, replaceAll, search and split methods, `annexB/built-ins/RegExp` and `language/literals/regexp`. Every backend passed 5,044 of 5,044 scenarios. GregsEx passed again with `STARLING_GREGSEX_STRICT=1`, which makes every Pike VM fallback an error.

With the GregsEx default Unicode 16.0 data, 150 scenarios failed, all for Unicode 17 property and emoji data. The adapter selects `UnicodeVersion.Unicode17_0`.

`GregsExParityTests` compares every span of a global or sticky drain with the Pike VM, over the existing parity cases and 14 more `u`, `v`, lookbehind, duplicate-name and line-terminator cases. All pass.

## Other costs

- The NativeAOT harness executable grew from 7,418,920 to 8,642,248 bytes, +1.2 MB or 16.5%.
- On CoreCLR, GregsEx was slower than the BCL in most rows, for example 433 ns against 248 ns for the matcher-only capture row. The harness runs few batches per process. The BCL ships precompiled in the framework and GregsEx does not, so I infer that these rows measure a partly tiered GregsEx. NativeAOT does not tier, and `Starling.Gui` publishes with NativeAOT.
- On CoreCLR, `RegexExecutionMode.Auto` was slower than interpreted mode in most rows, but 2.8× faster on the HTML tag replace. NativeAOT cannot use compiled kernels.
- The adapter has no literal-replace fast path. The BCL backend has one and wins the global literal replace row by 8%.

## What would change the verdict

1. GregsEx: a workspace that starts at a size proportional to the pattern and grows on demand, or a workspace that several patterns can share.
2. GregsEx or Starling: a much smaller per-search work budget before the Pike VM fallback, or a Pike VM first rule for nested quantifiers.
3. Starling: a literal-replace fast path in the adapter.

GregsEx `main` has unreleased commits after 0.7.0, including an x64-only ECMAScript scan change. This profile did not measure them.

## Reproduce

Branch `perf/gregsex-regex-profile`. Apple M3 Max, macOS, .NET SDK 11.0.100, Node 26.14.0, GregsEx 0.7.0 from NuGet.

```bash
p=bench/Starling.RegexBaseline
dotnet build "$p" -c Release
dotnet publish "$p" -c Release -r osx-arm64 -p:PublishAot=true
node "$p/run.mjs" workload.js > bench/results/gregsex-workload.json
node "$p/run.mjs" gregsex-extra.js > bench/results/gregsex-extra.json
dotnet run -c Release --project bench/Starling.RegExp.Benchmarks -- --filter '*GregsExCompile*' --job short
```

`STARLING_REGEX_ENGINE=gregsex` selects interpreted GregsEx and `gregsex-auto` selects automatic acceleration. The runner prints the GregsEx fallback counts to stderr. The roz row was a single timed `test` per backend, run outside `run.mjs`, because neither V8 nor the default backend finishes it.
