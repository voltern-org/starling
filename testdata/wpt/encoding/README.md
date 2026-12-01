# Encoding fixtures

These fixtures cover a subset of the upstream
[Web Platform Tests encoding suite](https://github.com/web-platform-tests/wpt/tree/master/encoding).
`tests/Starling.Engine.Tests/EngineEncodingTests.cs` uses them to check HTTP
response decoding.

Upstream Web Platform Tests material is BSD-3-Clause. The JSON corpora derive
from the [WHATWG Encoding Standard](https://encoding.spec.whatwg.org/) indexes,
snapshot 2026-04-22. The standard text and indexes have their own terms.

## Format

- `encodings.json` maps labels to canonical names. It mirrors the shape of
  WPT's `encoding/resources/encodings.js`.
- `decode-fixtures.json` stores byte sequences and expected strings by
  encoding. Each fixture's `source` field names the WPT page it comes from.

The WPT HTML harnesses are not included. These tests decode buffered response
bodies, not streaming input, form submissions, or the `TextDecoder` API.

## Corpus limits

The corpus omits `replacement`, `x-user-defined`, `iso-8859-10`,
`iso-8859-14`, and `iso-8859-16` decoder cases. It also omits byte `0xB5` for
`windows-1250`, where .NET and WHATWG decoding differ. These exclusions limit
what this fixture set checks. They are not a feature-support list.
