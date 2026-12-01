# Web IDL binding generator

Generates Starling DOM bindings from the pinned Web Interface Definition
Language (Web IDL) files in `testdata/webref/idl/`.

Run from the repo root:

```bash
dotnet run --project tools/Starling.IdlGen -- parse
dotnet run --project tools/Starling.IdlGen -- model
dotnet run --project tools/Starling.IdlGen -- coverage --notes
dotnet run --project tools/Starling.IdlGen -- emit
```

- `parse` checks each input file and prints a summary.
- `model` merges partial interfaces and mixins, then lists unresolved includes.
- `coverage` reports generated members and gaps. `--notes` lists gap members.
  It exits non-zero if the configured per-interface minimums are not met.
- `emit` writes binding installers, unions, dictionaries, enums, and callbacks
  to `src/Starling.Bindings/Generated/`. It also writes the surface manifest to
  `testdata/webref/core-dom-surface.json`.
- `manifest` writes only the surface manifest. It records member names,
  argument counts, nullability, and property descriptors for binding tests.

The generator maps IDL members to C# members in `Starling.Dom`.
`Overrides/overrides.json` contains entries for members that need custom binding code. The generator currently looks for lowercase `overrides/`, so it misses this file on case-sensitive filesystems. Do not use that output to replace checked-in bindings without resolving the path mismatch. Review generated diffs after `emit`.

```bash
dotnet build src/Starling.Bindings/Starling.Bindings.csproj
dotnet test tests/Starling.IdlGen.Tests
dotnet test tests/Starling.Bindings.Tests
dotnet test tests/Starling.BindingSurface.Tests
```

See the [snapshot notes](../../testdata/webref/README.md) to refresh the inputs.
