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

- `parse` checks each input file and prints a summary. It takes an optional
  directory, such as a webref checkout.
- `model` merges partial interfaces and mixins, then lists unresolved includes.
- `coverage` reports generated members and gaps. `--notes` lists gap members.
  It exits non-zero if the configured per-interface minimums are not met.
- `emit` writes the binding installers to
  `src/Starling.Bindings/Generated/CoreDomBindings.g.cs`. It also writes the
  surface manifest to `testdata/webref/core-dom-surface.json`.
- `manifest` writes only the surface manifest. It records member names,
  argument counts, nullability, and property descriptors for binding tests.

The generator maps IDL members to C# members in `Starling.Dom`.
`Overrides/overrides.json` contains entries for members that need custom binding code. The generator fails if this file is missing. Review generated diffs after `emit`.

```bash
dotnet build src/Starling.Bindings/Starling.Bindings.csproj
dotnet test tests/Starling.IdlGen.Tests
dotnet test tests/Starling.Bindings.Tests
dotnet test tests/Starling.BindingSurface.Tests
```

## Whole-surface baseline

`Surface/WindowSurface.cs` lists every interface, namespace and member that the
input files expose on `Window`. `tests/Starling.BindingSurface.Tests` asks a
script session which of them exist and compares the answer with
`testdata/webref/window-surface-baseline.txt`. The check is presence only.

The test fails when a member is lost or added. After an intended change, write
the baseline again and commit it:

```bash
STARLING_UPDATE_SURFACE=1 dotnet test tests/Starling.BindingSurface.Tests
```

See the [snapshot notes](../../testdata/webref/README.md) to refresh the inputs.
