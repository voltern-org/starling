// SPDX-License-Identifier: Apache-2.0
// Usage: node matchall-summary.mjs results.json
// Derives matchAll stage costs from a run.mjs result for matchall-profile.js.
import { readFileSync } from 'node:fs';

const { medianNsPerOp: ns, runs } = JSON.parse(readFileSync(process.argv[2], 'utf8'));
const median = values => values.toSorted((a, b) => a - b)[Math.floor(values.length / 2)];
const configs = Object.keys(runs);
const sizes = [0, 1, 2, 4, 8, 16, 32, 64];

// Median of process medians, as run.mjs computes for time.
const bytes = (config, row) => {
    const perPass = runs[config].map(rows => rows.find(r => r.name === row).bytesPerOp);
    return perPass[0].length === 0 ? NaN : median(perPass.map(median));
};

// Least-squares line through (n, value) for the eight sizes.
const fit = values => {
    const mx = sizes.reduce((a, b) => a + b) / sizes.length;
    const my = values.reduce((a, b) => a + b) / values.length;
    let sxy = 0, sxx = 0;
    sizes.forEach((x, i) => { sxy += (x - mx) * (values[i] - my); sxx += (x - mx) ** 2; });
    const slope = sxy / sxx;
    return { slope, intercept: my - slope * mx };
};

const rows = [];
const add = (label, value) => rows.push([label, ...configs.map(c => value(c))]);
const time = row => c => ns[row][c];
const alloc = row => c => bytes(c, row);
const slope = (prefix, of) => c => fit(sizes.map(n => of(prefix + n)(c))).slope;
const intercept = (prefix, of) => c => fit(sizes.map(n => of(prefix + n)(c))).intercept;

add('ns  flags read', time('flags-read'));
add('ns  new RegExp(re, "g")', time('regexp-from-regexp'));
add('ns  matchAll creation', time('matchAll-create'));
add('ns  first next(), hit', c => ns['matchAll-create-next-hit'][c] - ns['matchAll-create'][c]);
add('ns  first next(), terminal', c => ns['matchAll-create-next-done'][c] - ns['matchAll-create'][c]);
add('ns  next() after done', c => ns['matchAll-create-next-done-done'][c] - ns['matchAll-create-next-done'][c]);
add('ns  matchAll fit intercept', intercept('matchAll-forof-n', time));
add('ns  matchAll per match', slope('matchAll-forof-n', time));
add('ns  exec loop per match', slope('exec-loop-n', time));
add('ns  array for-of per item', slope('array-forof-n', time));
add('B   new RegExp(re, "g")', alloc('regexp-from-regexp'));
add('B   matchAll creation', alloc('matchAll-create'));
add('B   first next(), hit', c => bytes(c, 'matchAll-create-next-hit') - bytes(c, 'matchAll-create'));
add('B   first next(), terminal', c => bytes(c, 'matchAll-create-next-done') - bytes(c, 'matchAll-create'));
add('B   matchAll fit intercept', intercept('matchAll-forof-n', alloc));
add('B   matchAll per match', slope('matchAll-forof-n', alloc));
add('B   exec loop per match', slope('exec-loop-n', alloc));
add('B   array for-of per item', slope('array-forof-n', alloc));

console.log(['stage', ...configs].join('\t'));
for (const [label, ...values] of rows) {
    console.log([label, ...values.map(v => Number.isNaN(v) ? '-' : v.toFixed(1))].join('\t'));
}
