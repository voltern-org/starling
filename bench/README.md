# Benchmarks

Run from the repo root with the SDK in [global.json](../global.json). Use
Release builds.

## Microbenchmarks

```bash
dotnet run -c Release --project bench/Starling.Bench -- --list flat
dotnet run -c Release --project bench/Starling.Bench -- --filter '*PaintBench*'
dotnet run -c Release --project bench/Starling.Bench -- --filter '*InteractionRestyleBench*'
dotnet run -c Release --project bench/Starling.JsEngineBench -- --filter '*'
dotnet run -c Release --project bench/Starling.JsEngineBench -- --filter '*JsLoopBench*'
dotnet run -c Release --project bench/Starling.JsEngineBench -- --filter '*JsCallBench*'
```

`JsCallBench` runs seven call-heavy scripts on a fresh runtime per invocation:
`calls`, `challenge`, `closures`, `fib`, `objects`, `sieve` and `trycatch`,
a hot loop that calls a function containing `try`/`catch`. Three loop scripts
time other opcodes in compiled code: `forof` iterates an array with for-of,
`globals` calls a function that reads global variables, and `literals` builds
object and array literals. `Jit=False` runs each script in the interpreter
only. Each run fails unless the script returns the value that Node.js returns.

To compare `JsCallBench` with V8, export the Starling times as JSON, then run
the Node.js script. It needs `node` on the path.

```bash
dotnet run -c Release --project bench/Starling.JsEngineBench -- --filter '*JsCallBench*' --job short --exporters json
node bench/v8-compare/compare.cjs
```

The script reads the scripts and their expected results from `JsCallBench.cs`.
It runs them under `node` and under `node --jitless`, which is the V8
interpreter alone, and fails when a result differs. It prints the four times
per script, the Starling time relative to each V8 time, and the geometric mean
of each ratio. The V8 time is the median of the later half of 25 runs in one
global, so V8 has compiled the script. The Starling time includes a new runtime
for each run. `--runs` sets the run count. `--starling` names another
BenchmarkDotNet JSON report. Without a report the script prints the V8 times
only. A short job has three iterations: use the default job to judge a
difference below 10%.

`Starling.NativeHeapProbe` times one property read with an inline shape check
on five object layouts. Two are managed objects that refer to a slot array, as
the JS engine's objects do, read with and without bounds checks. One is a
managed object that holds its slots. Two are objects in native memory, one with
16-byte tagged slots and one with 8-byte NaN-boxed slots. It prints the bytes
per object and the least time per read, for 4,096 objects read in order and for
524,288 objects read in a shuffled order. The first row is the loop with no
read. The project references no Starling project. Run it on CoreCLR, then as a
Native AOT executable for the runtime identifier of the machine:

```bash
dotnet run -c Release --project bench/Starling.NativeHeapProbe
dotnet publish bench/Starling.NativeHeapProbe -c Release -r osx-arm64 -p:PublishAot=true -o artifacts/native-heap-probe
artifacts/native-heap-probe/Starling.NativeHeapProbe
```

`KernelCallBench` runs the `JsCallBench` scripts on the interpreter of
`Starling.Js.Kernel`, with a new VM and heap for each run. The kernel runs only
the opcodes these scripts use, and no engine code uses it. `HostCallBench`
times a loop of 1,000,000 calls of a C# method and reads of a C# property on a
host object. `EngineTable` runs it on the Starling JS engine as the bindings
do: a plain wrapper, a native function on the prototype and a side table from
the wrapper to the C# object. `EngineSubclass` uses a `JsObject` subclass.
`Kernel` runs it on the kernel. `Jit` applies to the two engine cases.

```bash
dotnet run -c Release --project bench/Starling.JsEngineBench -- --filter '*KernelCallBench*'
dotnet run -c Release --project bench/Starling.JsEngineBench -- --filter '*HostCallBench*'
```

`PaintBench` measures display-list build, not raster. `BackgroundPaintBench`
times CPU raster of one full-viewport background at a 2x device scale: a 20px
grid, a `cover` image, a repeating-linear stripe and a conic gradient, each
with a cold and a warm tile cache. `IncrementalFlexRootBench`
fails in setup when a deep text change makes half or more of the full build's
text measurements. The JS suite compares
cold runs with prepared scripts and with reloads, and times parse alone and
parse plus compile. A reload takes the syntax tree of a source that was loaded
before, then compiles and runs it.
Parse plus compile leaves out the function bodies that compile at their first
call. A cold run includes the bodies that the script calls. Its vendored workloads have
[source notes](Starling.JsEngineBench/Scripts/README.md). `ModuleCompileBench`
parses and compiles generated modules at two sizes. Linear front-end work takes
about four times as long at the larger size. `PrototypeChainReadBench` times
property reads that resolve four prototypes above the receiver.
`BundleStartupBench` generates a bundle shaped like a bundler's output and
times its parse, the compile of its top-level code from a tree compiled
before, and its run. Its `startup` mode prints the same in one process, where
the first pass is cold, and the size of the bundle's parsed-source cache entry.
`InteractionRestyleBench` brings every style of a generated list page up to
date after one change, at 1,000 and 10,000 items, through the retained cascade
cache a live page keeps. The changes are a hover move, a class toggle on one
item and on `<body>`, an attribute write that an attribute selector reads, one
inserted item, and a class change that a `:has()` argument reads.
`FirstCascade` styles the page from an empty cache.
The `firstcascade` mode styles a page from an empty cascade cache 15 times
and prints the median time, the allocation per cascade, and how many elements
cascaded or shared a style. Its pages are the same list at 1,000 and 10,000
items and the github, xcom-nasa and nginx.org snapshots. Pass a page name to
run one page, and `--types` to print the types the cascades allocate most.

```bash
dotnet run -c Release --project bench/Starling.Bench -- firstcascade
dotnet run -c Release --project bench/Starling.Bench -- firstcascade github --types
```

The `scriptread` mode times the reads a page script makes after it writes to
one element of the github snapshot: a `getComputedStyle` read of `opacity`, then
an `offsetWidth` read, and the `opacity` read alone. It loads the snapshot with
one script in place of the page's own, so the reads go through the layout host
of a page that still loads. A `style` write sets an inline opacity, a `class`
write toggles a class that a rule names, and a `child` write replaces an empty
child and sets an inline opacity. It prints the median, least and greatest time
of each step, its allocation, and how many script layouts it ran. With no
`--write` it measures each kind of write in turn. The load makes no network
request.

```bash
dotnet run -c Release --project bench/Starling.Bench -- scriptread
dotnet run -c Release --project bench/Starling.Bench -- scriptread --write child --target "main h1" --groups 12
```

`CustomPropertyAnimationBench` times one frame of 1,000 elements: tick, layout
and the retained display list, patched in place or built again from each box's
sampled style. `Tick`, `TickAndLayout` and `StaticDisplayList` time the parts,
so their differences give the clock, layout and paint shares. `Angle` animates a
registered `<angle>` that each element's `transform` reads, `InheritedColor`
animates a root `<color>` that every element reads through `color`, and
`Transform` animates `transform` itself as the reference.
`WindowGlobalReadBench` in `Starling.Bench` times reads on a Window global:
declared, inherited and named globals, `typeof` of a missing name, and the
unforgeable `window`, `document`, `location` and `top`.

## Page load

`Starling.PageLoadBench` writes pages that load generated multi-megabyte
bundles to a temporary folder, loads each through the engine from a `file:`
URL, and prints the time to first paint and to the end of the load. Pass 0 is
the first load in a fresh engine; later passes reload in the same engine.

```bash
dotnet run -c Release --project bench/Starling.PageLoadBench -- all 2097152 4
dotnet run -c Release --project bench/Starling.JsEngineBench -- startup 2097152 4
```

Pages: `plain` (no script), `blocking`, `defer`, `module`, and `three`, which
has three blocking bundles. `fresh` loads a different bundle on each pass, so
every pass misses the parsed-source cache. `small` does the same with a script
of about 5 KB. Run each page in its own process to see its cold first load.
Each pass prints the bytes allocated and the garbage collection pause, and each
run ends with the peak working set.

`interaction` drives a `PageSession` over a list page of 1,000 and 10,000
items and renders a frame after each input. It prints the mean time and
allocation per input for a hover move, a class toggle on one item, a class
toggle on `<body>`, and a frame with no input, which is the paint share.

```bash
dotnet run -c Release --project bench/Starling.PageLoadBench -- interaction
```

Pass a size, a comma-separated list of actions and an input count to time
only those, for example under a profiler:

```bash
dotnet run -c Release --project bench/Starling.PageLoadBench -- interaction 10000 hover 300
```

`firstpaint` opens the github, xcom-nasa, nginx.org and words snapshots
from `file:` URLs and prints the time and allocation from the start of
navigation to the first frame. The first pass is cold; the warm figure is the
median of the later passes, each in a new `PageSession`. Run it from inside the
repository. Pass a page name and a pass count to run one page.

```bash
dotnet run -c Release --project bench/Starling.PageLoadBench -- firstpaint
dotnet run -c Release --project bench/Starling.PageLoadBench -- firstpaint nginx 21
```

`relayout` relays out a page of 250, 500, 1,000 and 2,000 direct `<body>`
children through `BrowserSession.RelayoutCurrent`. It prints the mean time per
relayout at a new viewport width, after removing or inserting one child, and
after replacing half the children, which shows whether many changes under one
parent cost time in proportion to the children.

```bash
dotnet run -c Release --project bench/Starling.PageLoadBench -- relayout
```

`pageopen` opens a small page through one `PageSession` again and again after
50 warm-up opens. It prints the median, 10th and 90th percentile time per open,
and the median and 10th percentile time to create the page's script session.
`plain` has no script and gets no session. `script` has one small inline
script. `upgraded` opens `plain` and then runs a host `javascript:` URL, which
creates the session late. Pass a count of opens and one case to run only that
case.

```bash
dotnet run -c Release --project bench/Starling.PageLoadBench -- pageopen 200
dotnet run -c Release --project bench/Starling.PageLoadBench -- pageopen 200 script
```

The benchmark programs always run in process, because BenchmarkDotNet 0.15 cannot build a separate process for .NET 11.

BenchmarkDotNet writes reports to `BenchmarkDotNet.Artifacts/` in the working
directory. A new run overwrites reports with the same name. Copy the baseline
aside before measuring a change. Add `--job dry` for a one-shot smoke run,
not a timing result.

`RasterBench`, `animtrace`, and replay raster mode use the opt-in ImageSharp
WebGPU rasterizer, which is not a supported check for the CPU renderer. Select
a benchmark class rather than running every class in `Starling.Bench`.

## Frame replay

Measure layout without GPU raster:

```bash
dotnet run -c Release --project bench/Starling.Bench -- replay flex-status --no-raster
```

Pages: `flex-status`, `list`, `nginx`, `spinner-status`. Use `--frames N` and
`--warmup N` to set run length. Layout defaults to incremental. Use `--full`
for a full rebuild, or `--incremental` to select the default explicitly.

Results go to `bench/results/<date>/<page>-<scope>-noraster.json`. Runs with
the same page and scope on the same day overwrite that file.

Compare two replay files for the same page and scope:

```bash
dotnet run -c Release --project bench/Starling.Bench -- \
  compare <baseline.json> <candidate.json> --threshold 0.10
```

The default threshold is ten percent. A regression exits non-zero.

To combine saved replay data and BenchmarkDotNet reports into a local report:

```bash
dotnet run -c Release --project bench/Starling.Bench -- report --out /tmp/starling-benchmarks.md
```

Use fresh inputs and keep the run scope with any result you share.

## Replay a recorded page

`Starling.PageReplay` records the HTTP responses of one live page load. It then
loads the page again from the recording. The page keeps its real URLs, so its
origin, its other hosts and its CORS checks stay the same. A replay sends
nothing to the network.

Record a page once. The snapshot holds third-party bytes, so keep it in
`testdata/local-snapshots/`, which git ignores.

```bash
dotnet run -c Release --project bench/Starling.PageReplay -- \
  record testdata/local-snapshots/github.com-replay --url https://github.com/ \
  --seconds 90 --out /tmp/replay/record
```

The recorder loads the page in a `PageSession` with an empty cookie jar. It
draws frames by the wall clock for `--seconds` of page time. It sends GET and
HEAD requests and their CORS preflights. It answers every other request itself
with an empty 204, in a recording and in a replay. An analytics POST never
leaves the machine.

`manifest.json` holds the capture time and settings. For each response it holds
the URL, method, status, headers, content type, length and SHA-256. Bodies are
stored after content decoding, one file per hash, in `bodies/`.

```bash
dotnet run -c Release --project bench/Starling.PageReplay -- \
  verify testdata/local-snapshots/github.com-replay
dotnet run -c Release --project bench/Starling.PageReplay -- \
  replay testdata/local-snapshots/github.com-replay --mode frames --page-seconds 60 \
  --watch 129,113,1150,568 --shots 10,30,60 \
  --out /tmp/replay/frames-1 --csv /tmp/replay/summary.csv
```

`verify` checks each body against the manifest. `replay` does the same check
before it loads the page. Run each replay in a new process.

| Mode | What runs |
|---|---|
| `frames` | `NavigateAsync`, then `AdvanceAsync` and `RenderAsync` in a loop, as a host with a frame loop does. |
| `session` | `NavigateAsync`, then `WhenLoadedAsync`, then the same loop. |
| `engine` | One `StarlingEngine.LayoutPageAsync` call. Its `engine.prelayout_for_js` spans name the script read that forced each layout. A session's layouts after the first frame are `paint.layout.frame` spans with no such name. |

| Clock | Page time | Use |
|---|---|---|
| `wall` (default) | The wall-clock time since the first frame. | Times as a host sees them. A faster engine draws more frames in the same page time, so compare runs at a milestone, not over the whole run. |
| `fixed` | `--step-ms` more for each frame. The run also waits for the fetches in flight after each frame. | Every run draws the same number of frames, so whole-run totals compare. A page that waits on its timers needs more frames to start than in a host. |

`--watch left,top,right,bottom` names a region in frame pixels. The run reports
the first frame where any pixel there is not white, and the first frame where
5% of them are not. `--shots` saves a frame at each page time, in seconds.

Each run writes these files to `--out`. `--csv` adds one row for the run to a
shared file.

| File | Contents |
|---|---|
| `summary.json` | The milestones, span totals, request counts and processor time of the run. |
| `frames.csv` | The `AdvanceAsync` and `RenderAsync` time of each frame. |
| `requests.csv` | Each request and how it was answered. |
| `spans.jsonl` | Every engine span, one JSON object per line. |
| `console.txt` | The page's console. |

A replay exits with code 1 when the process made a DNS lookup or opened a
socket, or when the page asked for a URL that the snapshot does not hold. Such a
request fails as a network error, and `unrecorded.json` lists it. `fill` fetches
the listed GET and HEAD requests from the live site and adds them to the
snapshot.

```bash
dotnet run -c Release --project bench/Starling.PageReplay -- \
  fill testdata/local-snapshots/github.com-replay /tmp/replay/frames-1/unrecorded.json
```

A replay differs from a live load in these ways:

- Responses arrive with no network delay, and have no connection timing or certificate.
- Cookies, tokens and page content are the recorded ones.
- `Date.now()` is the real time, so a page can treat an old snapshot as stale.
- A WebSocket connection fails.
