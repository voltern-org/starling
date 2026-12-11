// SPDX-License-Identifier: Apache-2.0
// Patterns the default selector sends to the Pike VM, plus long scans.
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

    const letters = /\p{L}+/u, mixed = '12 héllo wörld';
    repeated('pike-property-exec', 8192, 8, () => {
        const m = letters.exec(mixed);
        return m.index + m[0].length;
    });
    const sets = /[\p{L}--[a-z]]+/v, upper = 'abcÀÉÎdef';
    repeated('pike-unicode-sets-exec', 8192, 6, () => {
        const m = sets.exec(upper);
        return m.index + m[0].length;
    });
    const cafe = /café/i, shout = 'A CAFÉ';
    repeated('pike-nonascii-ignorecase-exec', 8192, 2, () => cafe.exec(shout).index);
    const dotAll = /a.c/s, lines = ['a\nc', 'abd'];
    repeated('pike-dotall-test', 16384, 0.5, i => +dotAll.test(lines[i & 1]));
    const emojiWords = /\p{Emoji_Presentation}/gu, chat = 'ok 😀 then 🎉 and 🚀 done '.repeat(8);
    repeated('pike-global-emoji-count', 512, 24, () => chat.match(emojiWords).length);

    const prose = 'the quick brown fox jumps over the lazy dog. '.repeat(200);
    const phone = /\d{3}-\d{4}/;
    repeated('scan-absent-9k', 512, -1, () => {
        const m = phone.exec(prose);
        return m === null ? -1 : m.index;
    });
    const keywords = /\b(?:fox|dog|cat|owl)\b/g;
    repeated('scan-keyword-count-9k', 128, 400, () => prose.match(keywords).length);
    const email = /^[^\s@]+@[^\s@]+\.[^\s@]+$/, addresses = ['someone@example.com', 'not an address'];
    repeated('email-test', 16384, 0.5, i => +email.test(addresses[i & 1]));
    const tag = /<([a-z]+)([^>]*)>/gi, html = '<div class="a"><span id=b>x</span><P>y</P></div>'.repeat(16);
    repeated('html-tag-replace', 512, 528, () => html.replace(tag, '<$1>').length);

    const nested = /(a+)+b/, as = 'a'.repeat(20);
    repeated('redos-nested-20', 8, 0, () => +nested.test(as));
})();
