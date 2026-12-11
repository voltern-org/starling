// SPDX-License-Identifier: Apache-2.0
// Hosts provide a monotonic millisecond clock and an output sink.
(function () {
    function measure(name, count, expected, batch) {
        const samples = [], bytes = [];
        const trackBytes = typeof allocatedBytes === 'function';
        for (let round = 0; round < 9; round++) {
            const before = trackBytes ? allocatedBytes() : 0;
            const start = clockMs();
            const checksum = batch(count, round);
            const elapsed = clockMs() - start;
            const allocated = trackBytes ? allocatedBytes() - before : 0;
            if (checksum !== expected) {
                throw new Error(name + ': expected ' + expected + ', got ' + checksum);
            }
            if (round >= 2) {
                samples.push(elapsed * 1e6 / count);
                if (trackBytes) bytes.push(allocated / count);
            }
        }
        writeRow(JSON.stringify({name, count, checksum: expected, nsPerOp: samples, bytesPerOp: bytes}));
    }

    function repeated(name, count, expected, operation) {
        measure(name, count, expected * count, function (n) {
            let sum = 0;
            for (let i = 0; i < n; i++) sum += operation(i);
            return sum;
        });
    }

    // Keep all patterns the same width and never reuse a source across rounds.
    const patterns = [], subjects = [];
    for (let i = 0; i < 9 * 512; i++) {
        const id = String(10000 + i);
        patterns.push('^id' + id + '-[0-9]+$');
        subjects.push('id' + id + '-42');
    }
    measure('construct-distinct-test', 512, 512, function (n, round) {
        let sum = 0;
        for (let i = round * n; i < (round + 1) * n; i++) {
            sum += new RegExp(patterns[i]).test(subjects[i]);
        }
        return sum;
    });
    repeated('construct-same-test', 4096, 1, () => new RegExp(patterns[0]).test(subjects[0]));

    const fill = 'x'.repeat(4096), token = 'needle';
    repeated('loop-control', 32768, 1.5, i => (i & 1) + 1);
    for (const [name, subject, index] of [
        ['early', token + fill, 0], ['late', fill + token, 4096], ['absent', fill, -1]
    ]) {
        const re = /needle/;
        repeated('literal-exec-' + name, 8192, index, () => {
            const m = re.exec(subject);
            return m === null ? -1 : m.index;
        });
        if (typeof prepareMatcher === 'function') {
            prepareMatcher('needle', subject);
            measure('matcher-spans-' + name, 8192, index * 8192, n => matchBatch(n));
        }
    }

    // From the checked-in GitHub React bundle; inputs are synthetic.
    const identifier = /^[a-z][a-zA-Z0-9]*$/, ids = ['dataId42', 'data-id'];
    repeated('site-identifier-test', 16384, 0.5, i => +identifier.test(ids[i & 1]));
    const captured = /(\d{4})-(\d{2})-(\d{2})/;
    repeated('capture-exec', 8192, 10, () => {
        const m = captured.exec('on 2026-12-11');
        return m.index + m[1].length + m[2].length + (m[3] === '11' ? 1 : 0);
    });
    if (typeof prepareMatcher === 'function') {
        prepareMatcher(captured.source, 'on 2026-12-11');
        measure('matcher-spans-capture', 8192, 3 * 8192, n => matchBatch(n));
    }
    const word = /\bword\b/, text = 'sword word';
    repeated('boundary-exec', 8192, 6, () => word.exec(text).index);
    const emoji = /^.$/u, chars = ['😀', 'ab'];
    repeated('unicode-dot-test', 8192, 0.5, i => +emoji.test(chars[i & 1]));

    const words = 'ab12,'.repeat(32), digits = /\d+/g, delimiter = /,/;
    repeated('global-replace', 1024, 128, () => words.replace(digits, '#').length);
    const empty = /(?:)/gu;
    repeated('unicode-empty-replace', 2048, 4, () => '😀'.replace(empty, '-').length);
    repeated('split', 512, 33, () => words.split(delimiter).length);
    repeated('matchAll', 512, 64, () => {
        let chars = 0;
        for (const m of words.matchAll(digits)) chars += m[0].length;
        return chars;
    });
})();
