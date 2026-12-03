# Web IDL binding generator

Generates Starling DOM bindings from the pinned Web Interface Definition
Language (Web IDL) files in `testdata/webref/idl/`.

Run from the repo root:

```bash
dotnet run --project tools/Starling.IdlGen -- parse
dotnet run --project tools/Starling.IdlGen -- model
dotnet run --project tools/Starling.IdlGen -- emit
```

- `parse` checks each input file and prints a summary. It takes an optional
  directory, such as a webref checkout.
- `model` merges partial interfaces and mixins, then lists unresolved includes.
- `emit` writes to `src/Starling.Bindings/Generated/`: the declarative members
  to `DeclarativeMembers.g.cs` and one `{Name}Bindings.g.cs` file for each group
  of interface bindings. It also writes the surface manifest to
  `testdata/webref/core-dom-surface.json`.
- `manifest` writes only the surface manifest. It records member names,
  argument counts, nullability, and property descriptors for binding tests.

The core DOM manifest derives descriptors from the merged IDL for eleven
interfaces. The runtime harness checks the shape of the constants, the
`DomTree` extension members and the hand-written members in
`Data/core-dom-required.json`. The [whole-surface baseline](#whole-surface-baseline)
checks coverage independently of which installer supplies a member.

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
- `extensions`: attributes and operations that the generator adds to an interface that a
  hand-written installer defines. `Window` has no implementation type, so its
  operations are escape hatches.
- `implementedAs`: an optional map from `Interface.member` to a single C#
  identifier. For example, `Node.insertBefore` calls `Node.PreInsert`, which
  checks hierarchy constraints before inserting the node. An entry cannot
  contain a C# expression.
- `associatedDocumentConstructors`: interfaces whose constructor gets the
  associated `Document` of the global object as its first argument.

`Data/interface-bindings.json` holds what every group shares:

- `eventTargets`: interfaces that a hand-written installer defines, with their
  implementation types. A generated member can take or return them.
- `namespaces`: the namespaces of the implementation types and of their
  extension members.

The generator converts these types: `boolean`, `unsigned short`,
`unsigned long`, `short` (as a result), `DOMString`, an interface with an
implementation type, and dictionaries with required members or boolean members
that default to false. Writable attributes use the IDL conversion for setters.
The DOM tree group also uses nullable strings, live `HTMLCollection` results,
node and string arrays, and variadic `(Node or DOMString)` arguments. Selector
operations call extension members in `Starling.Css.Selectors`. The element's
`attributes` and `classList` getters cache script wrappers. Its `setAttribute`
escape hatch notifies the realm after writing a `src` attribute.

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
