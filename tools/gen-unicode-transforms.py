#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
"""Build CSS Text and MathML character mappings from Unicode 17.0.0.

python3 tools/gen-unicode-transforms.py UCD > src/Starling.Dom/TextTransformData.g.cs
"""

import hashlib
from pathlib import Path
import sys

digests = {
    "UnicodeData.txt": "2e1efc1dcb59c575eedf5ccae60f95229f706ee6d031835247d843c11d96470c",
    "SpecialCasing.txt": "efc25faf19de21b92c1194c111c932e03d2a5eaf18194e33f1156e96de4c9588",
    "DerivedCoreProperties.txt": "24c7fed1195c482faaefd5c1e7eb821c5ee1fb6de07ecdbaa64b56a99da22c08",
    "PropList.txt": "130dcddcaadaf071008bdfce1e7743e04fdfbc910886f017d9f9ac931d8c64dd",
    "Scripts.txt": "9f5e50d3abaee7d6ce09480f325c706f485ae3240912527e651954d2d6b035bf",
    "EastAsianWidth.txt": "ea7ce50f3444a050333448dffef1cadd9325af55cbb764b4a2280faf52170a33",
}


def rows(name):
    data = (Path(sys.argv[1]) / name).read_bytes()
    if hashlib.sha256(data).hexdigest() != digests[name]:
        raise ValueError(f"Expected Unicode 17.0.0 {name}")
    for line in data.decode().splitlines():
        line = line.partition("#")[0].strip()
        if line:
            yield [field.strip() for field in line.split(";")]


data = {int(row[0], 16): row for row in rows("UnicodeData.txt")}
names = {row[1]: cp for cp, row in data.items()}
flags = bytearray(0x110000)
mappings = {}


def assign(kind, cp, *values):
    key = (kind << 21) + cp
    if values == (cp,):
        mappings.pop(key, None)
    else:
        mappings[key] = values


for cp, row in data.items():
    name, category, combining = row[1], row[2], int(row[3])
    if name.endswith(", First>"):
        start = cp
    if category[0] in "LN" or category == "Pc":
        first = start if name.endswith(", Last>") else cp
        flags[first:cp + 1] = bytes([32]) * (cp - first + 1)
    if category[0] in "PZ" or cp in (9, 10, 13):
        flags[cp] |= 64
    if combining:
        flags[cp] |= 24 if combining == 230 else 16
    for kind, target in enumerate((row[12], row[13], row[14] or row[12]), 1):
        if target:
            assign(kind, cp, int(target, 16))
    decomposition = row[5].split()
    if decomposition[:1] == ["<wide>"]:
        assign(4, int(decomposition[1], 16), cp)
        assign(7, cp, int(decomposition[1], 16))
    if decomposition[:1] == ["<narrow>"]:
        assign(4, cp, int(decomposition[1], 16))
        assign(7, int(decomposition[1], 16), cp)
    if name.startswith(("HIRAGANA LETTER SMALL ", "KATAKANA LETTER SMALL ", "HALFWIDTH KATAKANA LETTER SMALL ")):
        assign(5, cp, names[name.replace(" SMALL ", " ")])
    if name.startswith("MATHEMATICAL ITALIC ") or cp == 0x210E:
        assign(6, int(decomposition[1], 16), cp)
    # In Greek running text, uppercase removes accents but keeps diaeresis.
    if name.startswith("GREEK ") and category in ("Ll", "Lu", "Lt") and decomposition:
        base = cp
        marks = set()
        while parts := data[base][5].split():
            if parts[0].startswith("<"):
                break
            marks.update(int(v, 16) for v in parts[1:])
            base = int(parts[0], 16)
        if marks and base in range(0x391, 0x3CA):
            capital = int(data[base][12], 16) if data[base][12] else base
            if 0x308 in marks:
                capital = {0x399: 0x3AA, 0x3A5: 0x3AB}.get(capital, capital)
            if 0x345 in marks:
                assign(8, cp, capital, 0x399)
            else:
                assign(8, cp, capital)

for row in rows("SpecialCasing.txt"):
    if not row[4]:
        for kind, target in enumerate((row[3], row[1], row[2]), 1):
            assign(kind, int(row[0], 16), *(int(cp, 16) for cp in target.split()))

for filename in ("DerivedCoreProperties.txt", "PropList.txt"):
    for span, prop, *_ in rows(filename):
        bit = {"Cased": 1, "Case_Ignorable": 2, "Soft_Dotted": 4}.get(prop)
        if bit:
            codes = [int(cp, 16) for cp in span.split("..")]
            for cp in range(codes[0], codes[-1] + 1):
                flags[cp] |= bit

# A segment break between wide, fullwidth or halfwidth characters
# disappears unless either neighbor is Hangul.
for span, width in rows("EastAsianWidth.txt"):
    if width in ("W", "F", "H"):
        codes = [int(cp, 16) for cp in span.split("..")]
        for cp in range(codes[0], codes[-1] + 1):
            flags[cp] |= 128
for span, script in rows("Scripts.txt"):
    if script == "Hangul":
        codes = [int(cp, 16) for cp in span.split("..")]
        for cp in range(codes[0], codes[-1] + 1):
            flags[cp] &= 127

# Consecutive code points that map to consecutive results share a triple.
# A negative result locates a sequence of two or three scalars.
sequences = []
triples = []
for key, values in sorted(mappings.items()):
    if len(values) == 1:
        dest = values[0]
        if triples and key == triples[-2] + 1 and triples[-1] > 0 and dest == triples[-1] + key - triples[-3]:
            triples[-2] = key
            continue
    else:
        assert 2 <= len(values) <= 3
        dest = -len(sequences) - 1
        sequences.extend((*values, *([0] * (3 - len(values)))))
    triples.extend((key, key, dest))

changes = [(cp << 8) | value for cp, value in enumerate(flags) if not cp or value != flags[cp - 1]]
assert sum(key >> 21 == 5 for key in mappings) == 58
assert sum(key >> 21 == 6 for key in mappings) == 112
print("""// <auto-generated/>
// Generated by tools/gen-unicode-transforms.py from Unicode 17.0.0.
// Copyright © 2025 Unicode, Inc. See THIRD_PARTY_NOTICES.md for Unicode-3.0.
namespace Starling.Dom;

internal static class TextTransformData
{""")
for name, numbers in (("Mapping", triples), ("Sequences", sequences), ("Properties", changes)):
    print(f"    internal static ReadOnlySpan<int> {name} => s_{name[0].lower() + name[1:]};")
    print(f"    private static readonly int[] s_{name[0].lower() + name[1:]} =")
    print("    [")
    for i in range(0, len(numbers), 12):
        print("        " + ", ".join(str(n) for n in numbers[i:i + 12]) + ",")
    print("    ];" if name == "Properties" else "    ];\n")
print("}")
