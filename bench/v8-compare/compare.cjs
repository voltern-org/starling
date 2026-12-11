// SPDX-License-Identifier: Apache-2.0
// Times the JsCallBench scripts on V8, with and without its JIT compilers, and
// prints them beside the Starling times that BenchmarkDotNet exported.
//
// usage: node bench/v8-compare/compare.cjs [--runs N] [--starling <report.json>]
'use strict';
const fs = require('fs');
const path = require('path');
const vm = require('vm');
const { spawnSync } = require('child_process');

const repo = path.resolve(__dirname, '..', '..');
const benchSource = path.join(repo, 'bench/Starling.JsEngineBench/JsCallBench.cs');
const defaultReport = path.join(repo,
  'BenchmarkDotNet.Artifacts/results/Starling.JsEngineBench.JsCallBench-report-full-compressed.json');

function option(name, fallback) {
  const at = process.argv.indexOf(name);
  return at === -1 ? fallback : process.argv[at + 1];
}

// The scripts and their expected results are read from the C# benchmark, so
// both engines always run the same source.
function readScripts() {
  const cs = fs.readFileSync(benchSource, 'utf8');
  const scripts = [];
  const entry = /\["(\w+)"\] = new\("""\n([\s\S]*?)\n\s*""", (-?\d+)\)/g;
  for (let m; (m = entry.exec(cs));) {
    scripts.push({ name: m[1], source: m[2], expected: Number(m[3]) });
  }

  const params = /\[Params\(((?:"\w+"(?:, )?)+)\)\]\s+public string Name/.exec(cs);
  const names = params ? params[1].split(', ').map(s => s.slice(1, -1)) : [];
  const found = scripts.map(s => s.name).sort().join();
  if (names.length === 0 || found !== [...names].sort().join()) {
    throw new Error(`scripts parsed from JsCallBench.cs (${found}) do not match its Params (${names.join()})`);
  }

  return scripts;
}

// One engine process: runs every script `runs` times in the main global and
// prints one JSON line per script. vm.createContext is not used because the
// interceptors on its global object slow every global variable access.
function child(runs) {
  for (const s of readScripts()) {
    const script = new vm.Script(s.source);
    const times = [];
    for (let i = 0; i < runs; i++) {
      const start = performance.now();
      const result = script.runInThisContext();
      times.push(performance.now() - start);
      if (result !== s.expected) {
        throw new Error(`${s.name} returned ${result}, expected ${s.expected}`);
      }
    }

    // The later half of the runs: feedback is warm and optimized code is in place.
    const later = times.slice(Math.floor(runs / 2)).sort((a, b) => a - b);
    console.log(JSON.stringify({
      name: s.name,
      first: times[0],
      median: later[Math.floor(later.length / 2)],
    }));
  }
}

function runEngine(flags, runs) {
  const r = spawnSync(process.execPath, [...flags, __filename, '--child', String(runs)],
    { encoding: 'utf8', maxBuffer: 1 << 24 });
  if (r.status !== 0) {
    throw new Error(`node ${flags.join(' ')} failed:\n${r.stderr}`);
  }

  const rows = new Map();
  for (const line of r.stdout.trim().split('\n')) {
    const row = JSON.parse(line);
    rows.set(row.name, row);
  }

  return rows;
}

// Mean time in ms per (script, Jit) from a BenchmarkDotNet JSON report.
function readStarling(file) {
  if (!fs.existsSync(file)) {
    return null;
  }

  const report = JSON.parse(fs.readFileSync(file, 'utf8'));
  const times = new Map();
  for (const b of report.Benchmarks) {
    const p = Object.fromEntries(b.Parameters.split('&').map(kv => kv.split('=')));
    if (b.Statistics) {
      times.set(`${p.Name}/${p.Jit}`, b.Statistics.Mean / 1e6);
    }
  }

  return times;
}

function geomean(values) {
  return Math.exp(values.reduce((sum, v) => sum + Math.log(v), 0) / values.length);
}

function main() {
  const runs = Number(option('--runs', 25));
  const reportFile = path.resolve(option('--starling', defaultReport));
  const v8 = runEngine([], runs);
  const jitless = runEngine(['--jitless'], runs);
  const starling = readStarling(reportFile);
  const names = [...v8.keys()].sort();
  const ms = v => (v >= 100 ? v.toFixed(1) : v >= 10 ? v.toFixed(2) : v.toFixed(3));
  const x = v => (v >= 10 ? v.toFixed(1) : v.toFixed(2)) + 'x';

  console.log(`Node ${process.version}, V8 ${process.versions.v8}, ${process.arch}. ` +
    `V8 time: median of runs ${Math.floor(runs / 2) + 1} to ${runs} in one global. All times in ms.`);
  console.log();
  if (starling === null) {
    console.log(`No Starling report at ${path.relative(process.cwd(), reportFile)}.`);
    console.log();
    console.log('| script | V8 | V8 --jitless | V8 first run |');
    console.log('|---|--:|--:|--:|');
    for (const n of names) {
      console.log(`| ${n} | ${ms(v8.get(n).median)} | ${ms(jitless.get(n).median)} | ${ms(v8.get(n).first)} |`);
    }

    return;
  }

  console.log('Starling time: BenchmarkDotNet mean, a new runtime for each run.');
  console.log();
  console.log('| script | interpreter | JIT | V8 | V8 --jitless | interpreter / V8 | interpreter / jitless | JIT / V8 | JIT / jitless |');
  console.log('|---|--:|--:|--:|--:|--:|--:|--:|--:|');
  const ratios = [[], [], [], []];
  for (const n of names) {
    const interp = starling.get(`${n}/False`);
    const jit = starling.get(`${n}/True`);
    const a = v8.get(n).median;
    const b = jitless.get(n).median;
    if (interp === undefined || jit === undefined) {
      throw new Error(`the Starling report has no time for ${n}`);
    }

    const row = [interp / a, interp / b, jit / a, jit / b];
    row.forEach((r, i) => ratios[i].push(r));
    console.log(`| ${n} | ${ms(interp)} | ${ms(jit)} | ${ms(a)} | ${ms(b)} | ${row.map(x).join(' | ')} |`);
  }

  console.log(`| geometric mean | | | | | ${ratios.map(r => x(geomean(r))).join(' | ')} |`);
}

if (process.argv[2] === '--child') {
  child(Number(process.argv[3]));
} else {
  main();
}
