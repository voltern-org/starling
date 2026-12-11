// SPDX-License-Identifier: Apache-2.0
// Splits workload.js's matchAll row into setup, first and terminal next(), and per-match cost.
(function () {
    // The first pass of the suite warms every path; only the second records.
    let recording = false;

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
        if (recording) writeRow(JSON.stringify({name, count, checksum: expected, nsPerOp: samples, bytesPerOp: bytes}));
    }

    function repeated(name, count, expected, operation) {
        measure(name, count, expected * count, function (n) {
            let sum = 0;
            for (let i = 0; i < n; i++) sum += operation(i);
            return sum;
        });
    }

    function suite() {
        // Every subject has 64 five-character slots, so the matcher scans 320
        // characters per drained iterator whatever the match count. Slot k holds
        // a match ('ab12,') for k < matches and none ('abxy,') otherwise.
        const slots = 64, sizes = [0, 1, 2, 4, 8, 16, 32, 64];
        const subject = matches => 'ab12,'.repeat(matches) + 'abxy,'.repeat(slots - matches);
        const subjects = {};
        for (const n of sizes) subjects[n] = subject(n);
        const digits = /\d+/g;
        const ops = 2048;

        // The unchanged workload.js row, as a same-process anchor.
        const words = 'ab12,'.repeat(32);
        repeated('matchAll-original-32', 512, 64, () => {
            let chars = 0;
            for (const m of words.matchAll(digits)) chars += m[0].length;
            return chars;
        });

        // Setup: what matchAll does before the first next(). Creation reads
        // flags and species-constructs a new RegExp from the receiver.
        repeated('flags-read', ops, 1, () => digits.flags.length);
        repeated('regexp-from-regexp', ops, 1, () => +(new RegExp(digits, 'g').lastIndex === 0));
        repeated('matchAll-create', ops, 1, () => +(typeof subjects[64].matchAll(digits) === 'object'));

        // First next() that yields a match, and first next() that ends the
        // iterator after scanning all 320 characters.
        repeated('matchAll-create-next-hit', ops, 2, () => subjects[64].matchAll(digits).next().value[0].length);
        repeated('matchAll-create-next-done', ops, 1, () => +subjects[0].matchAll(digits).next().done);
        repeated('matchAll-create-next-done-done', ops, 1, () => {
            const it = subjects[0].matchAll(digits);
            it.next();
            return +it.next().done;
        });

        // Incremental: drain with for-of. The slope across sizes is the cost of
        // one more match; the intercept is setup plus the terminal next().
        for (const n of sizes) {
            const s = subjects[n];
            repeated('matchAll-forof-n' + n, ops, 2 * n, () => {
                let chars = 0;
                for (const m of s.matchAll(digits)) chars += m[0].length;
                return chars;
            });
        }

        // Controls at the same sizes. exec-loop runs the same matches on one
        // reused global RegExp without an iterator or species construction.
        // array-forof iterates prebuilt match-shaped arrays without a regex.
        for (const n of sizes) {
            const s = subjects[n], re = /\d+/g;
            repeated('exec-loop-n' + n, ops, 2 * n, () => {
                let chars = 0, m;
                re.lastIndex = 0;
                while ((m = re.exec(s)) !== null) chars += m[0].length;
                return chars;
            });
        }
        for (const n of sizes) {
            const items = [];
            for (let i = 0; i < n; i++) items.push(['12']);
            repeated('array-forof-n' + n, ops, 2 * n, () => {
                let chars = 0;
                for (const m of items) chars += m[0].length;
                return chars;
            });
        }
    }

    suite();
    recording = true;
    suite();
})();
