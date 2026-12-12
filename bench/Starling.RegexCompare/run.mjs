// SPDX-License-Identifier: Apache-2.0
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { arch, cpus, platform } from 'node:os';
import { join } from 'node:path';

function fixture() {
    const fill = 'x'.repeat(4096);
    const prose = 'the quick brown fox jumps over the lazy dog. '.repeat(200);
    const cases = [];
    function add(name, re, input, index, ...groups) {
        cases.push({name, pattern: re.source, flags: re.flags, input, index, groups});
    }
    add('literal-early', /needle/, 'needle' + fill, 0, 'needle');
    add('literal-late', /needle/, fill + 'needle', 4096, 'needle');
    add('literal-miss', /needle/, fill, -1);
    add('identifier', /^[a-z][a-zA-Z0-9]*$/, 'dataId42', 0, 'dataId42');
    add('identifier-miss', /^[a-z][a-zA-Z0-9]*$/, 'data-id', -1);
    add('date-captures', /(\d{4})-(\d{2})-(\d{2})/, 'on 2026-12-11', 3, '2026-12-11', '2026', '12', '11');
    add('boundary', /\bword\b/, 'sword word', 6, 'word');
    add('lookahead', /foo(?=bar)/, 'xxfoobarxx', 2, 'foo');
    add('backreference', /(.)(\1)/, 'aabbcc', 0, 'aa', 'a', 'a');
    add('email', /^[^\s@]+@[^\s@]+\.[^\s@]+$/, 'someone@example.com', 0, 'someone@example.com');
    add('unicode-dot', /^.$/u, '😀', 0, '😀');
    add('property', /\p{L}+/u, '12 héllo wörld', 3, 'héllo');
    add('set-subtraction', /[\p{L}--[a-z]]+/v, 'abcÀÉÎdef', 3, 'ÀÉÎ');
    add('ignore-case', /café/i, 'A CAFÉ', 2, 'CAFÉ');
    add('phone-miss', /\d{3}-\d{4}/, prose, -1);
    add('alternation-late', /\b(?:red|green|blue)\b/, prose + 'blue', prose.length, 'blue');
    for (const size of [12, 16]) add(`nested-miss-${size}`, /(a+)+b/, 'a'.repeat(size), -1);

    // Vary candidate density and run length without changing the patterns.
    add('phone-digits', /\d{3}-\d{4}/, '123456789'.repeat(1000), -1);
    add('phone-separators', /\d{3}-\d{4}/, '-'.repeat(9000), -1);
    add('phone-near-miss', /\d{3}-\d{4}/, '123-456!'.repeat(1125), -1);
    add('date-retries', /(\d{4})-(\d{2})-(\d{2})/, '2020-03-0!'.repeat(900) + '2026-12-11', 9000,
        '2026-12-11', '2026', '12', '11');
    const letters = 'é𐐀a'.repeat(1000);
    add('letters-long', /\p{L}+/u, letters, 0, letters);
    add('letters-miss', /\p{L}+/u, '🍋1'.repeat(1000), -1);
    const identifier = 'aBC123'.repeat(1000);
    add('id-long', /^[a-z][a-zA-Z0-9]*$/, identifier, 0, identifier);
    add('literal-prefixes', /needle/, 'needlx'.repeat(1000), -1);
    add('boundary-long', /\bword\b/, 'sword '.repeat(1000) + 'word', 6000, 'word');

    // Only the parent creates the fixture. Never construct a timed RegExp to get its source.
    const families = [];
    const sources = new Set();
    function family(name, variant) {
        families.push(Array.from({length: 512 * 10}, (_, i) => {
            const [pattern, input, index, ...groups] = variant(10000 + i);
            assert(!sources.has(pattern), pattern);
            sources.add(pattern);
            return {name, pattern, flags: '', input, index, groups};
        }));
    }
    family('id', n => [`^id${n}-[0-9]+$`, `id${n}-42`, 0, `id${n}-42`]);
    family('literal', n => [`item${n}`, `see item${n}`, 4, `item${n}`]);
    family('date', n => [String.raw`(${n})-(\d{2})-(\d{2})`, `on ${n}-12-11`, 3, `${n}-12-11`, `${n}`, '12', '11']);
    family('backref', n => [String.raw`${n}:(.)(\1)`, `xx${n}:aa`, 2, `${n}:aa`, 'a', 'a']);
    family('choice', n => [String.raw`\b(?:red|green|blue${n})\b`, `a blue${n}`, 2, `blue${n}`]);
    const long = 'x'.repeat(1000);
    family('long-miss', n => [String.raw`\d{3}-${n}`, long, -1]);
    return {families, cases};
}

function runV8({families, cases}) {
    const score = m => m === null ? -1 : (m.index << 16) | m[0].length;
    function check({name, index, groups}, match) {
        assert.equal(match?.index ?? -1, index, name);
        assert.deepEqual(Array.from(match ?? []), groups, name);
    }
    function measure(name, operation, expected) {
        let count = 1;
        const samples = [];
        for (let round = 0; round < 10; round++) {
            let sum = 0;
            const start = performance.now();
            for (let i = 0; i < count; i++) sum += operation();
            const elapsed = performance.now() - start;
            assert.equal(sum, expected * count, name);
            if (round < 3 && elapsed < 8) {
                count *= 2;
                round--;
            } else if (round >= 3) {
                samples.push({ns: elapsed * 1e6 / count});
            }
        }
        console.log(JSON.stringify({name, count, samples}));
    }
    for (const family of families) {
        const count = family.length / 10;
        const {name} = family[0];
        const first = {name: name + '/first', count, samples: []};
        const second = {name: name + '/second', count, samples: []};
        const regexes = new Array(count);
        const matches = new Array(count);
        for (let round = 0; round < 10; round++) {
            const batch = family.slice(round * count, (round + 1) * count);
            for (const phase of [first, second]) {
                const start = performance.now();
                for (let i = 0; i < count; i++) {
                    if (phase === first) regexes[i] = new RegExp(batch[i].pattern);
                    matches[i] = regexes[i].exec(batch[i].input);
                }
                const elapsed = performance.now() - start;
                if (round >= 3) phase.samples.push({ns: elapsed * 1e6 / count});
                for (let i = 0; i < count; i++) check(batch[i], matches[i]);
            }
        }
        console.log(JSON.stringify(first));
        console.log(JSON.stringify(second));
        const {input, pattern} = family.at(-count);
        const expected = score(matches[0]);
        measure(name + '/warm', () => score(regexes[0].exec(input)), expected);
        if (name === 'id') measure('id/reconstruct', () => score(new RegExp(pattern).exec(input)), expected);
    }
    for (const test of cases) {
        const {name, pattern, flags, input} = test;
        const re = new RegExp(pattern, flags);
        const match = re.exec(input);
        check(test, match);
        measure(name, () => score(re.exec(input)), score(match));
    }
}

if (process.argv[2] === 'v8') {
    runV8(JSON.parse(readFileSync(0, 'utf8')));
} else {
    const here = import.meta.dirname;
    const bin = join(here, 'bin/Release/net11.0');
    const rid = `${({darwin: 'osx', win32: 'win'})[platform()] ?? platform()}-${arch()}`;
    const configs = [['V8', [process.execPath, import.meta.filename, 'v8']]];
    const packages = {};
    const builds = [bin];
    const pike = readFileSync(join(bin, 'Starling.RegExp.dll'));
    if (process.argv.includes('--baseline')) builds.push(join(here, 'bin/baseline'));
    for (const build of builds) {
        assert(pike.equals(readFileSync(join(build, 'Starling.RegExp.dll'))), 'Pike builds differ');
        const {libraries} = JSON.parse(readFileSync(join(build, 'Starling.RegexCompare.deps.json')));
        const pkg = Object.keys(libraries).find(k => k.startsWith('GregsEx/'));
        assert(pkg && !packages[pkg], `Expected distinct GregsEx builds: ${pkg}`);
        packages[pkg] = libraries[pkg];
        const version = pkg.split('/')[1];
        const hosts = [['CoreCLR', ['dotnet', join(build, 'Starling.RegexCompare.dll')]]];
        if (process.argv.includes('--aot')) {
            hosts.push(['NativeAOT', [join(build, rid, 'publish', 'Starling.RegexCompare' + (platform() === 'win32' ? '.exe' : ''))]]);
        }
        for (const [runtime, command] of hosts) {
            if (build === bin) configs.push([runtime + '-Pike', [...command, 'Starling', version]]);
            configs.push([runtime + '-' + pkg, [...command, 'GregsEx', version]]);
        }
    }
    const workload = fixture();
    // Isolate generated code and cache pressure from other families and from the warm controls.
    const inputs = workload.families.map(family => JSON.stringify({families: [family], cases: []}));
    inputs.push(JSON.stringify({families: [], cases: workload.cases}));
    const names = workload.families.flatMap(([test]) => ['first', 'second', 'warm'].map(p => `${test.name}/${p}`));
    names.push(...workload.cases.map(c => c.name));
    const runs = {};
    const reconstruct = [];
    for (let pass = 0; pass < 5; pass++) {
        for (let i = 0; i < configs.length; i++) {
            const [name, [command, ...args]] = configs[(i + 2 * pass) % configs.length];
            const env = {...process.env, DOTNET_TieredCompilation: '0'};
            const results = inputs.flatMap(input => {
                const lines = execFileSync(command, args, {input, encoding: 'utf8', env, timeout: 120000});
                return lines.trim().split('\n').map(line => JSON.parse(line));
            });
            if (name === 'V8') {
                const control = results.find(row => row.name === 'id/reconstruct');
                assert.equal(control.samples.length, 7);
                reconstruct.push(control);
            }
            const rows = results.filter(row => row.name !== 'id/reconstruct');
            assert.deepEqual(rows.map(r => r.name), names, name);
            for (const row of rows) {
                if (row.error) console.error(`${name} ${row.name}: ${row.error} (${row.workConsumed} units)`);
                else assert.equal(row.samples.length, 7, row.name);
            }
            (runs[name] ??= []).push(rows);
            console.error(`Pass ${pass + 1}: ${name}`);
        }
    }
    const median = values => values.toSorted((a, b) => a - b)[Math.floor(values.length / 2)];
    const medianNsPerOp = {};
    console.error(['ns/op', ...Object.keys(runs)].join('\t'));
    for (const [i, name] of names.entries()) {
        const row = medianNsPerOp[name] = {};
        for (const [config, passes] of Object.entries(runs)) {
            row[config] = passes.some(rows => rows[i].error) ? null
                : median(passes.map(rows => median(rows[i].samples.map(s => s.ns))));
        }
        console.error([name, ...Object.values(row).map(n => n?.toFixed(1) ?? 'limit')].join('\t'));
    }
    const provenance = {
        commit: execFileSync('git', ['rev-parse', 'HEAD'], {cwd: here, encoding: 'utf8'}).trim(),
        pikeDllSha256: createHash('sha256').update(pike).digest('hex'),
        fixtureSha256: createHash('sha256').update(JSON.stringify(workload)).digest('hex'),
        node: process.version, v8: process.versions.v8, rid, cpu: cpus()[0].model,
        dotnet: execFileSync('dotnet', ['--version'], {encoding: 'utf8'}).trim(), tieredCompilation: false,
        packages
    };
    const v8Reconstruct = {medianNsPerOp: median(reconstruct.map(r => median(r.samples.map(s => s.ns)))), runs: reconstruct};
    console.error(`V8 id/reconstruct: ${v8Reconstruct.medianNsPerOp.toFixed(1)} ns/op`);
    console.log(JSON.stringify({provenance, medianNsPerOp, runs, v8Reconstruct}));
}
