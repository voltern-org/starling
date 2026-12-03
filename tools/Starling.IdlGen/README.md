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
  `src/Starling.Bindings/Generated/CoreDomBindings.g.cs` and the declarative
  members to `src/Starling.Bindings/Generated/DeclarativeMembers.g.cs`. It also
  writes the surface manifest to `testdata/webref/core-dom-surface.json`.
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

## Declarative members

`Emit/DeclarativeMembersEmitter.cs` emits the members that Web IDL describes in
full, for every interface that the input exposes on `Window`:

- constants,
- event handler attributes,
- attributes that reflect a content attribute (`[Reflect]` and its variants),
- the HTML element interfaces, with their parents and their tag names.

These members need no code of their own. Do not write one by hand. `emit` prints
how many members of the surface are in each group.

- The tag names come from `testdata/webref/elements/html.json`. The tags that
  the HTML Standard lists as obsolete are not in that file. Their rows are in
  `Data/html-obsolete-elements.json`, from "Requirements for implementations"
  in the Obsolete features section of the standard.
- `src/Starling.Bindings/DeclarativeMembers.cs` defines the members at run time.
  It skips an interface that Starling does not expose, and it does not replace
  a member that a hand-written installer defined.
- The value rules of reflected attributes are in
  `src/Starling.Dom/ReflectedAttributes.cs`.
- Not generated: an attribute with `[ReflectSetter]`, an enumerated attribute,
  a handler on `body` or `frameset` that forwards to `Window`, and the four
  legacy touch handlers, which a user agent without touch input does not expose.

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
