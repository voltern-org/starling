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
