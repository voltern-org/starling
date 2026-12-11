# Starling versus V8 regex baseline

Repeated construction from the same source has the largest relative gap on Linux x64. Iterating 32 `matchAll` results has the largest time difference per operation. Start by measuring reuse of the compiled plan in `new RegExp`, then profile match-result construction. This is a diagnostic corpus, not a site-weighted speed score.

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

- The constructor calls uncached `RegexBackendSelector.Compile`. Repeated-source construction plus first use allocated about 7 KB per operation on both Starling builds. V8's repeated-source row took 102 ns versus 5,207 ns for distinct sources. Reuse the compiled plan experimentally while keeping a fresh JavaScript object; measure cold misses and retained memory before adopting a cache.
- On the early literal, Starling's direct `ExecSpans` took **168 ns on CoreCLR and 58 ns on NativeAOT**. It allocated less than one byte per operation on both. The public `exec` workload allocated 440 and 704 bytes respectively. The two rows have different result contracts: the difference includes the JS loop, call, match object and index access. It is not a profile of any one of them.
- `matchAll` allocated about **25.9 KB per 32-match iteration** on both builds. This measures iterator creation, construction of its matcher, consumption and result access together. Compare a single-match iteration with a long iteration to separate setup from per-match cost.
- Forcing Pike on NativeAOT changed the 32-match replacement from 3.71 µs to 9.37 µs. Keep the current .NET fast path as a comparator. No single backend won every row. The no-regex loop control itself took 5.3 ns on V8, 43.2 ns on CoreCLR and 247.5 ns on NativeAOT; do not attribute the entire public-operation gap to the regex matcher.

## Reproduce the comparison

Measured on an Intel Xeon 2.60 GHz Linux x64 orb, with .NET SDK 11.0.100, runtime 11.0.0, Node 26.13.1 and V8 14.6.202.34-node.40. The engine revision was [3926a773](https://github.com/voltern-org/starling/commit/3926a7730e5aa1a23329d87eeb1c68e14e2c95d1) on `main`, without the `regex-dotnet-compiled` changes. The stripped NativeAOT benchmark executable was 7,793,864 bytes. ARM64 and browser page loads were not measured.

Run from the repository root with NativeAOT build prerequisites installed. Replace `linux-x64` with the local platform identifier for another host.

```bash
p=bench/Starling.RegexBaseline
dotnet build "$p" -c Release
dotnet publish "$p" -c Release -r linux-x64 -p:PublishAot=true
mkdir -p bench/results
node "$p/run.mjs" > bench/results/regex-baseline.json
```

The runner prints median ns/op to stderr and writes all samples, checksums, environment versions and the fixture hash to JSON. It runs three fresh processes per configuration, sequentially, rotating configuration order. Each process runs two warm-up batches and seven measured batches per case. Each table entry is the median of the three process medians. Startup and fixture preparation are outside the timer. Distinct construction uses a new prebuilt pattern string on every iteration, including warm-up; it measures first use of a pattern in a warmed process.

The six configurations are stock V8, V8 with `--regexp-interpret-all` (its JS JIT remains on), and each Starling build with default selection and forced Pike. All use [the same JavaScript fixture](workload.js) and verify each batch against an independent expected checksum. Starling additionally records current-thread managed allocations per operation, including amortized host measurement overhead. These are allocated bytes, not retained heap. The `matcher-spans-*` diagnostics run the inner loop in C# with one compiled matcher and a reused span buffer. There is no V8-internal equivalent in this comparison.

The identifier pattern comes from the [checked-in GitHub React bundle](../../testdata/sites/github/assets/react-core-4a56f172fcdec649.js). Inputs and operation counts are synthetic. No production frequency weights, whole-engine conformance claim or cross-machine threshold follow from these timings.
