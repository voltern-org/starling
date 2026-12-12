# Regex matcher comparison

Starling Pike took less time than GregsEx 0.7.2 on **all six first uses** on NativeAOT and CoreCLR. GregsEx led on the second and warm ID and date searches. First use includes pattern construction and the first search. It excludes process startup. The [JavaScript baseline](../Starling.RegexBaseline/README.md) measures Starling's JavaScript interface separately.

GregsEx 0.7.2 reduced first-use time versus 0.7.0 by 8.6% on NativeAOT and 10.9% on CoreCLR. These are geometric means of the six time ratios with equal weight. The run used Linux x64, Intel Xeon 2.60 GHz, .NET SDK 11.0.100 and Node 26.13.1 (V8 14.6.202.34-node.40).

| ID search, median ns/op | Starling Pike (NativeAOT) | GregsEx 0.7.0 (NativeAOT) | GregsEx 0.7.2 (NativeAOT) | V8 |
|---|---:|---:|---:|---:|
| First | 3,815 | 9,905 | 8,838 | 5,654 |
| Second | 550 | 299 | 267 | 4,729 |
| Warm | 315 | 80.6 | 67.7 | 35.0 |

Both GregsEx releases reached the 10,000,000-unit work limit on `(a+)+b` against 16 `a` characters. None of the 20 attempts returned a result. The other 26 warm controls and all six families agreed with the fixture.

## Compare both GregsEx releases

Run from the repository root. Omit the two `baseline` builds and `--baseline` to test only the pinned package. Omit both publish commands and `--aot` to run without a native toolchain.

```bash
p=bench/Starling.RegexCompare
dotnet build "$p" -c Release -p:UseAppHost=false -p:GregsExVersion=0.7.0 -o "$p/bin/baseline"
dotnet publish "$p" -c Release -r linux-x64 -p:PublishAot=true -p:GregsExVersion=0.7.0 -o "$p/bin/baseline/linux-x64/publish"
dotnet build "$p" -c Release -p:UseAppHost=false
dotnet publish "$p" -c Release -r linux-x64 -p:PublishAot=true
mkdir -p bench/results
node "$p/run.mjs" --aot --baseline > bench/results/regex-compare.json
```

The [runner](run.mjs) rotates configurations across five sequential passes. Each pattern family gets a fresh process per configuration and pass. The 27 warm controls share a separate process. Each result is the median of five process medians. Each process measures seven batches after three warm-ups. JSON includes individual samples, current-thread .NET allocations, package versions and hashes of the fixture and Pike assembly.

## Second use can include compilation

Each family varies a five-digit literal. For example, `^id14608-[0-9]+$` matches `id14608-42`. The date pattern captures a fixed five-digit field and two two-digit fields. These patterns differ from the identifier and date controls.

| Phase | Timed work | Checks outside the timer |
|---|---|---|
| First | Construct and search 512 distinct prebuilt sources per batch. No source repeats, even during warm-up. | Match index, length and capture text for every search. |
| Second | Search the same input once more with each of those 512 matchers. | Same checks as first use. |
| Warm | Repeat one matcher and input from the last batch. | Sum of match starts and lengths for each batch. |

Warm batches double in size until three warm-ups each take at least 8 ms. The second and warm phases also differ in memory locality. The runner measures construction from a warmed ID source separately because V8 [shares compiled data by pattern and flags](https://github.com/nodejs/node/blob/v26.13.1/deps/v8/src/regexp/regexp.cc#L213-L231).

The [.NET host](Program.cs) uses Pike `ExecSpans` and GregsEx `RegexPattern.Parse`, `EcmaScriptMatcher.Bind` and `Exec` with Unicode 17. GregsEx uses 16 frames throughout the three phases and the default capacity for the controls. Timings exclude disposal and .NET capture buffer setup. V8 uses `RegExp.exec`, which returns a match array. Each time includes the loop and each API's result handling. CoreCLR tiered compilation and dynamic profile-guided optimization are off. V8 uses its defaults.

## Compare the defaults separately from explicit modes

The default GregsEx mode changed from [Interpreted in 0.7.0](https://github.com/sebastienros/gregsex/blob/3b68aea371cf32f4c164093a7d6a4f2f6ac33e79/src/GregsEx/Public/RegexOptions.cs#L83-L85) to [Auto in 0.7.2](https://github.com/sebastienros/gregsex/blob/4b9e60d840c4b966b61d68f7660dcf3bc719a419/src/GregsEx/Public/RegexOptions.cs#L83-L85). The runner uses each release's default. A separate CoreCLR experiment forced `Auto` on both versions with `RegexCompileOptions`. Alternation first use fell from 346 to 13.5 µs. Only 0.7.0 reported `Compiled` after parsing. This measures setup and the first search through the [ECMAScript executor](https://github.com/sebastienros/gregsex/blob/4b9e60d840c4b966b61d68f7660dcf3bc719a419/src/GregsEx/Public/EcmaScript/EcmaScriptFactory.cs#L29-L39). It does not measure compiled code throughput.

In a separate Node 26.13.1 probe, V8 used bytecode for the first short ID search and native code for the second. The long miss used native code immediately at [1,000 UTF-16 units](https://github.com/nodejs/node/blob/v26.13.1/deps/v8/src/objects/js-regexp.h#L138), versus bytecode at 999. Starling's [JavaScript matcher cache](../../src/Starling.Js/Runtime/Regex/RegexMatcherCache.cs) sits above this benchmark. Use page traces of cache misses, reuse counts and input lengths to weight the phases for a browser.
