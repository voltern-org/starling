# Contributing

This project accepts human and AI-assisted contributions. The contributor is
responsible for the change either way.

Follow the [development instructions](docs/development.md) to build Starling. Include reproduction steps, expected behavior and checks run in your pull request. Maintainers keep the test suite, conformance runners and benchmarks in a private repository. Do not attach private code, fixtures or results to public issues or pull requests.

## Contributor License Agreement

Contributions require a signed Contributor License Agreement. See [`CLA.md`](CLA.md).

The [CLA workflow](.github/workflows/cla.yml) checks pull requests and asks contributors to sign when needed. It uses the agreements and signature record in [starling-cla](https://github.com/voltern-org/starling-cla).

Contributors need a CLA on file before their work lands. Bots should be listed in the CLA Assistant allowlist.

## AI-Assisted Work

AI-assisted contributions are allowed when the contributor has reviewed,
understood, tested, and can explain the change.

By submitting AI-assisted code, you certify that:

- you did not knowingly copy code from an incompatible source
- you reviewed the output for license, security, and correctness issues
- you are responsible for the contribution under the CLA
- generated ports, translated code, parser tables, large generated files, and
  copied algorithms are disclosed in the PR

Small autocomplete-style suggestions do not need a disclosure.

## License And Notices

Owned Starling source code is licensed under Apache-2.0. Third-party code, data,
fonts, and fixtures may use different licenses. See `THIRD_PARTY_NOTICES.md`.

Add an SPDX header to new owned C# files:

```csharp
// SPDX-License-Identifier: Apache-2.0
```

Do not add Starling SPDX headers to vendored data, generated files, submodules,
or third-party assets unless that upstream source already uses the same header.

## Trademarks

The Starling name, logo, icons, and branding are not licensed with the source
code. See `TRADEMARKS.md`.
