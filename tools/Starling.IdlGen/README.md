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
- `emit` writes to `src/Starling.Bindings/Generated/`: the binding installers
  to `CoreDomBindings.g.cs`, the declarative members to
  `DeclarativeMembers.g.cs`, and one `{Name}Bindings.g.cs` file for each group
  of interface bindings. It also writes the surface manifest to
  `testdata/webref/core-dom-surface.json`.
- `manifest` writes only the surface manifest. It records member names,
  argument counts, nullability, and property descriptors for binding tests.

For `CoreDomBindings.g.cs`, the generator maps IDL members to C# members in
`Starling.Dom` by reflection. `Overrides/overrides.json` contains entries for members that need custom binding code. The generator fails if this file is missing. Review generated diffs after `emit`.

```bash
dotnet build src/Starling.Bindings/Starling.Bindings.csproj
dotnet test tests/Starling.IdlGen.Tests
dotnet test tests/Starling.Bindings.Tests
dotnet test tests/Starling.BindingSurface.Tests
```

## Declarative members

`Emit/DeclarativeMembersEmitter.cs` emits declarative members for every
interface that the input exposes on `Window`:

- constants,
- event handler attributes,
- attributes that reflect a content attribute (`[Reflect]` and its variants),
- enumerated attributes listed in `Data/html-enumerated.json`,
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
- Each enumerated row names one IDL attribute, its content attribute, its
  canonical keywords, and its missing and invalid defaults. `empty` names a
  canonical keyword when the empty string is an alias. A null missing default
  identifies a nullable attribute; the generator checks it against the IDL.
  Rows come from the pinned WPT `html/dom` reflection tables. The HTML Standard
  supplies the [form methods](https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#attr-fs-method)
  and [link destinations](https://html.spec.whatwg.org/multipage/semantics.html#attr-link-as).
  Starling chooses `metadata` for both implementation-defined `preload` defaults.
- A `WindowEventHandlers` accessor on `body` or `frameset` uses the active
  document's Window. The [six Window-reflecting handlers](https://html.spec.whatwg.org/multipage/webappapis.html#window-reflecting-body-element-event-handler-set)
  on `HTMLElement.prototype` use the same rule for those two receivers only.
- Not generated: attributes with `[ReflectSetter]`, enumerated attributes
  without data rows, and the four
  legacy touch handlers, which a user agent without touch input does not expose.

## Interface bindings

`Emit/InterfaceBindingsEmitter.cs` emits the complete binding of each interface
in a group: the interface object, the prototype chain, and each member on the
object that Web IDL names. Use this path to bind a new interface or to replace
a hand-written installer.

A group is one file in `Data/interface-bindings/`, such as `range.json`. For
the group named `Range`, `emit` writes the class `RangeBindings` to
`Generated/RangeBindings.g.cs`. A hand-written installer calls
`RangeBindings.Install(realm)`. Put interfaces in one group when one installer
call can define them together. A member of one group can take or return an
interface of another group. The installer of that other group must run first
when the interface is a parent.

For a member, the generated code converts the receiver and the arguments, then
calls the C# member with the Pascal-case name on the implementation type. For
example, `Range.setStart(node, offset)` calls `DomRange.SetStart(Node, int)`.
The C# compiler checks that call. A missing member or a wrong type fails the
build of `Starling.Bindings`.

Put the behavior of a member in the engine module that owns it:

- as a member of the implementation type, or
- as a C# `extension` member in a module that the type cannot reference. For
  example, `Range.createContextualFragment` needs the HTML parser, so it is an
  extension on `DomRange` in `Starling.Html`.

`Starling.Bindings` holds no behavior. It holds the generated code, the runtime
(`IdlInterfaces.cs` and `IdlMarshal.cs`) and the escape hatches.

`emit` gives each member one of three kinds and prints the counts:

| Kind | Meaning | Configuration |
| --- | --- | --- |
| `Typed` | The generated code calls the C# member | None |
| `EscapeHatch` | A hand-written `partial` method of the group class, such as `src/Starling.Bindings/SelectionBindings.cs`, binds the operation. Use it only when the member needs the realm or script values | `escapeHatches` |
| `NotImplemented` | Starling does not expose the member | `notImplemented` |

`emit` fails when it has no conversion for a member that neither list names,
and when a list names a member that does not exist.

The other keys of a group:

- `interfaces`: each generated interface and its implementation type. A parent
  in the same group comes before its children.
- `extensions`: operations that the generator adds to an interface that a
  hand-written installer defines. `Window` has no implementation type, so its
  operations are escape hatches.
- `associatedDocumentConstructors`: interfaces whose constructor gets the
  associated `Document` of the global object as its first argument.

`Data/interface-bindings.json` holds what every group shares:

- `eventTargets`: interfaces that a hand-written installer defines, with their
  implementation types. A generated member can take or return them.
- `namespaces`: the namespaces of the implementation types and of their
  extension members.

The generator converts these types: `boolean`, `unsigned short`,
`unsigned long`, `short` (as a result), `DOMString`, an interface with an
implementation type, and a dictionary whose members are all required. It has no
binding for a writable or static attribute, an overloaded, static or special
operation, a variadic argument, or an iterable.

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
