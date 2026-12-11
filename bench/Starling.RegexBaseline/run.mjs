// SPDX-License-Identifier: Apache-2.0
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { arch, cpus, platform } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = import.meta.dirname;
// Usage: node run.mjs [fixture.js] [comma-separated configurations]
if (process.argv[2] === 'v8') {
    globalThis.clockMs = () => performance.now();
    globalThis.writeRow = line => console.log(line);
    await import('./' + process.argv[3]);
} else {
    const fixtureName = process.argv[2] ?? 'workload.js';
    const fixture = join(here, fixtureName);
    const output = join(here, 'bin/Release/net11.0');
    const rid = `${({ darwin: 'osx', win32: 'win' })[platform()] ?? platform()}-${arch()}`;
    const native = join(output, rid, 'publish', 'Starling.RegexBaseline' + (platform() === 'win32' ? '.exe' : ''));
    const managed = ['dotnet', join(output, 'Starling.RegexBaseline.dll'), fixture];
    const self = fileURLToPath(import.meta.url);
    const allConfigs = [
        ['V8', [process.execPath, self, 'v8', fixtureName]],
        ['V8-interp-regex', [process.execPath, '--regexp-interpret-all', self, 'v8', fixtureName]],
        ['CoreCLR', managed, 'dotnet'], ['CoreCLR-Pike', managed, 'starling'],
        ['NativeAOT', [native, fixture], 'dotnet'], ['NativeAOT-Pike', [native, fixture], 'starling'],
        ['CoreCLR-GregsEx', managed, 'gregsex'], ['CoreCLR-GregsExAuto', managed, 'gregsex-auto'],
        ['NativeAOT-GregsEx', [native, fixture], 'gregsex'], ['NativeAOT-GregsExWs', [native, fixture], 'gregsex-workspace'],
        ['CoreCLR-TC0', managed, 'dotnet', {DOTNET_TieredCompilation: '0'}],
        ['CoreCLR-GregsEx-TC0', managed, 'gregsex', {DOTNET_TieredCompilation: '0'}]
    ];
    const selected = process.argv[3]?.split(',');
    const configs = selected ? allConfigs.filter(([name]) => selected.includes(name)) : allConfigs;
    if (selected && configs.length !== selected.length) throw Error('Unknown configuration in ' + process.argv[3]);
    const runs = {};
    const provenance = {
        commit: execFileSync('git', ['rev-parse', 'HEAD'], {cwd: here, encoding: 'utf8'}).trim(),
        fixture: fixtureName, fixtureSha256: createHash('sha256').update(readFileSync(fixture)).digest('hex'),
        node: process.version, v8: process.versions.v8, rid, cpu: cpus()[0].model,
        dotnet: execFileSync('dotnet', ['--info'], {encoding: 'utf8'})
    };
    for (let pass = 0; pass < 3; pass++) {
        for (let i = 0; i < configs.length; i++) {
            const [name, [command, ...args], backend, extraEnv] = configs[(i + 2 * pass) % configs.length];
            const env = {...process.env, STARLING_JS_JIT: 'tiered', STARLING_REGEX_ENGINE: backend ?? '', ...extraEnv};
            const lines = execFileSync(command, args, {encoding: 'utf8', env}).trim().split('\n');
            const counts = lines.filter(line => line.startsWith('#'));
            (runs[name] ??= []).push(lines.filter(line => !line.startsWith('#')).map(line => JSON.parse(line)));
            if (counts.length) (runs[name].fallbacks ??= []).push(...counts);
        }
    }
    const median = values => values.toSorted((a, b) => a - b)[Math.floor(values.length / 2)];
    const table = {};
    for (const [name, passes] of Object.entries(runs)) {
        const reference = runs.V8[0].map(r => r.name);
        if (name !== 'V8' && !name.startsWith('V8-')) console.error(name, 'fallbacks', passes.fallbacks ?? []);
        for (const rows of passes) {
            const shared = rows.filter(r => !r.name.startsWith('matcher-spans-'));
            if (shared.map(r => r.name).join() !== reference.join()) throw Error('Incomplete run: ' + name);
        }
        for (const {name: row} of passes[0]) {
            (table[row] ??= {})[name] = median(passes.map(rows => median(rows.find(r => r.name === row).nsPerOp)));
        }
    }
    console.error(['median ns/op', ...configs.map(c => c[0])].join('\t'));
    for (const [name, row] of Object.entries(table)) {
        console.error([name, ...configs.map(([c]) => row[c]?.toFixed(1) ?? '-')].join('\t'));
    }
    console.log(JSON.stringify({provenance, medianNsPerOp: table, runs}, null, 2));
}
