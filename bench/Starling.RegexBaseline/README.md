# Starling versus V8 regex baseline

Repeated construction from the same source has the largest relative gap on Linux x64. Iterating 32 `matchAll` results has the largest time difference per operation. The table measures revision 3926a773. Since then, each runtime reuses compiled matchers, which cut repeated construction on NativeAOT to about a third. [The matchAll profile](#matchall-spends-most-time-per-match) splits the other large gap. This is a diagnostic corpus, not a site-weighted speed score.

## Construction and match results both cost time

Median nanoseconds per **JavaScript operation**, rounded. Both Starling columns use the default regex selector. A ratio greater than one means Starling took longer. `early` starts at offset 0; `late` starts at 4,096; `absent` searches 4,096 characters without a match.

| Operation | V8 | CoreCLR | NativeAOT | CoreCLR / V8 | NativeAOT / V8 |
|---|---:|---:|---:|---:|---:|
| Construct distinct source and test | 5,207 | 14,983 | 7,248 | 2.9× | 1.4× |
| Construct same source and test | 102 | 18,737 | 4,463 | 184.5× | 44.0× |
| Reused literal `exec`, early | 53 | 2,793 | 892 | 52.7× | 16.8× |
| Reused literal `exec`, late | 88 | 2,350 | 1,440 | 26.8× | 16.4× |
| Reused literal `exec`, absent | 60 | 1,282 | 1,123 | 21.6× | 18.9× |
| Identifier `test`, half succeed | 26 | 1,572 | 931 | 60.1× | 35.6× |
| Three captures, read index and groups | 86 | 1,715 | 1,476 | 19.9× | 17.1× |
| Word boundary `exec` | 38 | 2,046 | 1,151 | 54.2× | 30.5× |
| Unicode dot `test`, half succeed | 20 | 884 | 908 | 44.1× | 45.3× |
| Global literal replacement, 32 matches | 763 | 8,299 | 3,710 | 10.9× | 4.9× |
| Empty Unicode global replacement, one emoji | 60 | 2,477 | 1,617 | 41.0× | 26.8× |
| `split`, 33 fields | 869 | 9,529 | 4,571 | 11.0× | 5.3× |
| `matchAll`, consume 32 results | 1,563 | 64,699 | 36,678 | 41.4× | 23.5× |

- At 3926a773 the constructor compiled every pattern again. Repeated-source construction plus first use allocated about 7 KB per operation on both Starling builds. V8's repeated-source row took 102 ns versus 5,207 ns for distinct sources. Regex literals and `RegExp` constructions now share a 64-entry matcher cache per runtime (`JsRuntime.RegexCache`). In an interleaved NativeAOT comparison with seven processes per build, repeated construction went from 3,530 to 1,075 ns and from 7,272 to 840 bytes per operation, `matchAll` went from 29,273 to 27,865 ns, and distinct sources went from 5,896 to 6,151 ns.
- On the early literal, Starling's direct `ExecSpans` took **168 ns on CoreCLR and 58 ns on NativeAOT**. It allocated less than one byte per operation on both. The public `exec` workload allocated 440 and 704 bytes respectively. The two rows have different result contracts: the difference includes the JS loop, call, match object and index access. It is not a profile of any one of them.
- `matchAll` allocated about **25.9 KB per 32-match iteration** on both builds. This measures iterator creation, construction of its matcher, consumption and result access together. [The matchAll profile](#matchall-spends-most-time-per-match) separates them.
- Forcing Pike on NativeAOT changed the 32-match replacement from 3.71 µs to 9.37 µs. Keep the current .NET fast path as a comparator. No single backend won every row. The no-regex loop control itself took 5.3 ns on V8, 43.2 ns on CoreCLR and 247.5 ns on NativeAOT; do not attribute the entire public-operation gap to the regex matcher.

## matchAll spends most time per match

On both Starling builds, about **four fifths of a 32-match `matchAll` is per-match cost**. Setup is the rest. When profiled, creation recompiled the pattern, because `@@matchAll` species-constructs a new RegExp from the receiver. The matcher cache now reuses that compile. Each match then costs about 220 to 340 ns and 184 bytes more than a reused global `exec` loop.

[The profile fixture](matchall-profile.js) drains `/\d+/g` over 320-character subjects with 0 to 64 matches. Every subject scans the same characters, so the line fitted across match counts separates per-match cost (slope) from setup plus the terminal `next()` (intercept). Single-step rows subtract creation from creation plus one `next()`. Median of three process medians on the orb described below:

| Stage | V8 ns | CoreCLR ns | NativeAOT ns | CoreCLR bytes | NativeAOT bytes |
|---|---:|---:|---:|---:|---:|
| `re.flags` read | 17 | 753 | 1,107 | 112 | 376 |
| `new RegExp(re, 'g')` | 87 | 2,180 | 3,054 | 4,016 | 4,320 |
| `matchAll` creation | 89 | 4,988 | 6,006 | 4,448 | 4,752 |
| First `next()`, match | 62 | 395 | 1,572 | 1,456 | 1,456 |
| First `next()`, terminal after 320-character scan | 49 | 133 | 949 | 968 | 968 |
| `next()` after done | 2 | 166 | 302 | 136 | 136 |
| Fit intercept: creation, for-of, terminal `next()` | 182 | 6,720 | 7,914 | 6,125 | 6,165 |
| Fit slope: `matchAll` per match | 55 | 882 | 1,181 | 616 | 616 |
| Control: global `exec` loop per match | 46 | 543 | 958 | 432 | 432 |
| Control: array for-of per item | 1 | 166 | 142 | 0 | 0 |

- Creation reads `flags` twice: `String.prototype.matchAll` checks for `g`, then `@@matchAll` reads it again for the species constructor. With the compile in `new RegExp`, these account for about 5.3 of 6.0 µs on NativeAOT. The compile alone allocates 4,320 of creation's 4,752 bytes.
- The first matching `next()` allocates 840 bytes more than a later match on both builds, and takes about 390 ns more on NativeAOT. These rows do not show the cause.
- The intercept plus 32 slopes reproduces the measured 32-match profile row within 0.2% on both builds. It is within 1.5% of the same-process copy of the `workload.js` row.
- V8 rows under 200 ns varied by up to 90% between processes. Use them for order of magnitude only. Starling process medians agreed within 4% on NativeAOT and 40% on CoreCLR creation rows.

### CoreCLR results depend on warm-up

The profile runs its whole suite once unrecorded and records only the second pass. Without that pass, CoreCLR measured creation at 25.5 µs, slower than the later creation-plus-`next()` row at 8.8 µs. NativeAOT does not tier, and its rows changed by at most 3%.

The same effect is in the unchanged `workload.js` rows. Its CoreCLR `matchAll` row took 57.7 µs; the warmed profile's identical row took 35.5 µs. In single-process runs with `DOTNET_TieredCompilation=0`, which also disables dynamic profile-guided optimization, both fixtures took about 53 µs. In the same runs, `construct-same-test` took 29.2 µs with tiering and 8.5 µs without. I infer that the baseline's CoreCLR rows measure a partly tiered state. Compare CoreCLR results only between runs with the same execution history.

### This orb ran slower than the original baseline

A rerun of the unchanged `workload.js` on this orb measured NativeAOT `matchAll` at 45.7 µs instead of 36.7 µs, and the loop control at 334.5 ns instead of 247.5 ns. Compare profile numbers with a `workload.js` run from the same machine and session, not with the original table.

## Reproduce the comparison

Measured on an Intel Xeon 2.60 GHz Linux x64 orb, with .NET SDK 11.0.100, runtime 11.0.0, Node 26.13.1 and V8 14.6.202.34-node.40. The engine revision was [3926a773](https://github.com/voltern-org/starling/commit/3926a7730e5aa1a23329d87eeb1c68e14e2c95d1) on `main`, without the `regex-dotnet-compiled` changes. The stripped NativeAOT benchmark executable was 7,793,864 bytes. ARM64 and browser page loads were not measured.

Run from the repository root with NativeAOT build prerequisites installed. Replace `linux-x64` with the local platform identifier for another host.

```bash
p=bench/Starling.RegexBaseline
dotnet build "$p" -c Release
dotnet publish "$p" -c Release -r linux-x64 -p:PublishAot=true
mkdir -p bench/results
node "$p/run.mjs" > bench/results/regex-baseline.json
node "$p/run.mjs" matchall-profile.js V8,CoreCLR,NativeAOT > bench/results/regex-matchall-profile.json
node "$p/matchall-summary.mjs" bench/results/regex-matchall-profile.json
```

`run.mjs` takes an optional fixture name in its directory and a comma-separated list of configurations, which must include `V8`. Without arguments, it runs `workload.js` on all six configurations. `matchall-summary.mjs` prints the stage table above from a profile result.

The runner prints median ns/op to stderr and writes all samples, checksums, environment versions and the fixture hash to JSON. It runs three fresh processes per configuration, sequentially, rotating configuration order. Each process runs two warm-up batches and seven measured batches per case. Each table entry is the median of the three process medians. Startup and fixture preparation are outside the timer. Distinct construction uses a new prebuilt pattern string on every iteration, including warm-up; it measures first use of a pattern in a warmed process.

The six configurations are stock V8, V8 with `--regexp-interpret-all` (its JS JIT remains on), and each Starling build with default selection and forced Pike. All use [the same JavaScript fixture](workload.js) and verify each batch against an independent expected checksum. Starling additionally records current-thread managed allocations per operation, including amortized host measurement overhead. These are allocated bytes, not retained heap. The `matcher-spans-*` diagnostics run the inner loop in C# with one compiled matcher and a reused span buffer. There is no V8-internal equivalent in this comparison.

The identifier pattern comes from the [checked-in GitHub React bundle](../../testdata/sites/github/assets/react-core-4a56f172fcdec649.js). Inputs and operation counts are synthetic. No production frequency weights, whole-engine conformance claim or cross-machine threshold follow from these timings.
