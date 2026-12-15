# Web IDL binding generator

Use `Starling.IdlGen` to expose page objects and their properties to JavaScript.
It generates the DOM bindings from the pinned Web
Interface Definition Language (Web IDL) files in `testdata/webref/idl/`.
Bind every new interface and member through its data files. Write code in
`Starling.Bindings` only for an escape hatch that `emit` asks for.

`emit` reads the IDL and `Data/`, then writes three outputs:

| Output | Emitter | Content |
| --- | --- | --- |
| `src/Starling.Bindings/Generated/DeclarativeMembers.g.cs` | `Emit/DeclarativeMembersEmitter.cs` | Constants, event handlers, reflected attributes and HTML tag rows for every interface exposed on `Window` |
| `src/Starling.Bindings/Generated/{Name}Bindings.g.cs` | `Emit/InterfaceBindingsEmitter.cs` | One class for each group file in `Data/interface-bindings/` |
| `testdata/webref/core-dom-surface.json` | `Emit/SurfaceManifestEmitter.cs` | The property shapes of eleven core DOM interfaces |

## Run the generator

Run from the repo root:

```bash
dotnet run --project tools/Starling.IdlGen -- parse
dotnet run --project tools/Starling.IdlGen -- model
dotnet run --project tools/Starling.IdlGen -- emit
dotnet run --project tools/Starling.IdlGen -- manifest
```

- `parse` checks each input file and prints a summary. It takes an optional
  directory, such as a webref checkout.
- `model` merges partial interfaces and mixins, then lists unresolved includes.
- `emit` writes all three outputs. For each output file it prints how many
  members fall in each kind.
- `manifest` writes only `testdata/webref/core-dom-surface.json`.

`emit` fails with a message that names the member when the data and the IDL
disagree. Fix the data file. Do not edit a `.g.cs` file.

## Regenerate and check

After any change to `Data/` or to the IDL, run:

```bash
dotnet run --project tools/Starling.IdlGen -- emit
dotnet build src/Starling.Bindings/Starling.Bindings.csproj
```

Commit the data change and the regenerated files together. A second `emit`
must leave `git diff` clean. The build of `Starling.Bindings` checks every
generated call against the implementation types. A missing C# member or a
wrong parameter type fails that build.

`emit` deletes each `*Bindings.g.cs` file in `Generated/` that no group
produces, such as the file of a removed or renamed group.

## Add an interface

1. Pick a group file in `Data/interface-bindings/`, or add one. The
   [group list](#group-files) says what each covers.
2. Add `{ "name": "Foo", "implementation": "FooImpl" }` to `interfaces`.
   Put a parent before its children. A parent in another group must have its
   installer run first.
3. Add the namespace of `FooImpl` to the group's `namespaces`, or to the shared
   `Data/interface-bindings.json` if many groups use it.
4. Run `emit`. Each member must convert, or `emit` fails. Add the member to
   `escapeHatches` or `notImplemented` only when `emit` asks.
5. Write the behavior as C# members of `FooImpl` in the engine module that owns
   it. Write each escape hatch as a `partial` method of `{Name}Bindings` in
   `src/Starling.Bindings`, such as `src/Starling.Bindings/RangeBindings.cs`.
6. Call `{Name}Bindings.Install(realm)` from the installer that sets up the
   realm, such as `WindowBinding.cs`. A second call in the same realm returns
   at once.

For a group named `Range`, `emit` writes `RangeBindings` to
`Generated/RangeBindings.g.cs`. Two groups cannot share a name or define the
same interface. `emit` reads the group files in file name order.

For each member, the generated code checks the receiver, converts the
arguments, then calls the C# member with the Pascal-case name. For example,
`Range.setStart(node, offset)` calls `DomRange.SetStart(Node, int)`. A dashed
name such as `font-family` calls `FontFamily`. `implementedAs` maps a member
to another C# identifier, such as `Node.insertBefore` to `PreInsert`.

Put API behavior outside `Starling.Bindings`. Use a member of the
implementation type, or a C# `extension` member in a module that the type
cannot reference. For example, `Range.createContextualFragment` needs the HTML
parser, so it is an extension on `DomRange` in `Starling.Html`.

## Add a member to an existing interface

Use `extensions` when another installer already defines the interface object:

```json
{ "interface": "HTMLDialogElement", "members": ["returnValue", "show", "showModal"] }
```

Where the member lands:

| Data | Property location |
| --- | --- |
| Member of an `interfaces` entry | `Interface.prototype` |
| `[LegacyUnforgeable]` member of an `interfaces` or `extensions` entry | An own property of each instance, made non-configurable. Not on a `[Global]` interface. |
| Static operation of an `interfaces` entry | The interface object |
| `extensions` entry | The existing `Interface.prototype` |
| `extensions` entry with `"target": "Element"` | `Element.prototype`. The IDL of `interface` sets the conversions. |
| `extensions` entry for a `[Global]` interface, such as `Window` | The global object. `[LegacyUnforgeable]` does not apply. |
| `"static.name"` in an extension's `members` | The interface object |
| `instanceMembers` entry | The object passed to the generated `Install{Interface}(realm, prototype, implementation)`, with a captured receiver |

An extension member on an HTML or MathML element interface checks the
receiver's brand. These elements share the `Element` implementation type, so
the receiver check asks whether the element implements that interface. An
extension with a `target` does not check the brand. Its receiver only needs
the target's implementation type.

A group binds for `Window` and for dedicated workers. When an interface is
exposed in both, a member that `[Exposed]` limits to one of them is installed
only there. `emit` fails for a member of an exposed interface that is exposed
in neither.

`[SecureContext]` works the same way. A group does not install an interface
marked `[SecureContext]` in a non-secure realm. A member marked directly, or
through its partial definition or an included mixin, is installed only when
`IdlInterfaces.IsSecureContext(realm)` is true. The generated code checks both
guards when the group installs, so one group serves every realm.

Static operations must be escape hatches. Static attributes are not
supported.

`Window` has no implementation type. Its extension operations must be escape
hatches. `instanceMembers` can bind `Window` members to a host object, such as
`WindowViewport`. `getterOnly` there makes a selected attribute read-only.

## Members never written in Starling.Bindings

`DeclarativeMembersEmitter` generates these members for every interface the
IDL exposes on `Window`. Do not bind them in a group file or in a bridge.

- constants,
- event handler attributes,
- attributes that reflect a content attribute (`[Reflect]` and its variants),
- enumerated attributes listed in `Data/html-enumerated.json`,
- `ARIAMixin` attributes on `ElementInternals`,
- the `@@unscopables` object of an interface with `[Unscopable]` members,
- the HTML element interfaces, with their parents and their tag names.

A declarative member is defined only in a secure context when its interface,
the member, its partial definition or its mixin has `[SecureContext]`.

`src/Starling.Bindings/DeclarativeMembers.cs` defines them at run time. It
skips an interface that Starling does not expose. It does not replace a
property that another installer already defined.

The emitter also writes `InstallDedicatedWorker` for the surface of a
dedicated worker's global, and `WindowOnlyNames` for the names that `Window`
exposes but a dedicated worker does not.

Rules for each kind:

- Tag names come from `testdata/webref/elements/html.json`. Obsolete tags are
  not in that file. Their rows are in `Data/html-obsolete-elements.json`.
- The value rules of reflected attributes are in
  `src/Starling.Dom/ReflectedAttributes.cs`.
- A `WindowEventHandlers` accessor on `body` or `frameset` uses the active
  document's Window. The [six Window-reflecting handlers](https://html.spec.whatwg.org/multipage/webappapis.html#window-reflecting-body-element-event-handler-set)
  on `HTMLElement.prototype` use the same rule for those two receivers only.
- `HTMLElement.hidden` and `tabIndex` have their own runtime calls. `hidden`
  has a union type and the Hidden Until Found state. The `tabIndex` default
  depends on the element.
- `OwnCall` in the emitter gives these attributes a runtime call of their own:
  - the URL members of `a` and `area` (`HyperlinkElementUtils`, and `href`
    with its stringifier),
  - `nonce`, which uses an internal slot,
  - `form.action`, `formAction` and `base.href`, which fall back to the
    document's URL,
  - the `meter` values, `option.label` and `option.value`, and `autocomplete`
    on input, select and textarea,
  - `width` and `height` of `img`, `input` and `canvas`, and `input.size`,
  - `iframe.srcdoc` and `script.src`, which pass the Trusted Types sink check
    before the attribute changes,
  - `popoverTargetElement` on button and input, which reflects
    `popovertarget`,
  - `commandForElement` on button, which reflects `commandfor`,
  - the legacy colors of `Document`, which reflect the body element.
- `ElementInternals` attributes from `ARIAMixin` have no content attribute.
  They read and write state on the `ElementInternals` object. The
  `ElementInternals` group lists them under `notImplemented` so that this
  path supplies them.
- `[LegacyNullToEmptyString]` string attributes write the empty string for null.
- An enumerated row can name a `[ReflectSetter]` attribute. The row then
  supplies the getter.
- Not generated: other attributes with `[ReflectSetter]`, enumerated attributes
  without a row, reflected types without a rule, reflected Trusted Types unions
  without an own call, and the four legacy touch handlers. A user agent
  without touch input does not expose those handlers.

### Add an enumerated attribute

Add a row to `Data/html-enumerated.json`:

```json
{ "interface": "HTMLImageElement", "attribute": "loading", "contentAttribute": "loading",
  "keywords": ["lazy", "eager"], "missing": "eager", "invalid": "eager" }
```

- `interface` must inherit from `Element`. `attribute` must be a writable
  `DOMString` attribute in the IDL.
- `missing` is the missing value default. `null` marks a nullable attribute.
  `emit` checks that against the IDL.
- `invalid` is the invalid value default. `empty` names the keyword for the
  empty string, when it differs from `invalid`.
- Keywords must be ASCII and distinct without regard to case. Each non-empty
  default must be one of the keywords.
- `emit` fails when a row names an attribute that is not on the `Window`
  surface.

Starling chooses `metadata` for both implementation-defined `preload`
defaults.

## Escape hatches

An escape hatch is a `partial` method in `src/Starling.Bindings` that binds one
member by hand. Use one only when the generator cannot convert the member, or
when the member needs the realm, the wrapper object or raw script values.
`emit` names the member and the list to use when it cannot convert it.

The generator writes the property, the receiver check and the required
argument count check. The escape hatch gets the converted arguments when the
operation has one overload and every argument converts. Otherwise it gets the
raw `JsValue[]` and converts the arguments itself.

On an `eventTargets` interface, the argument count error names only the
member. This holds for typed members and raw-argument escape hatches alike.

| Key in `escapeHatches` | Partial method to write |
| --- | --- |
| `Foo.bar` (operation, converted arguments) | `JsValue FooBar(JsRealm realm, FooImpl self, JsObject wrapper, …)` |
| `Foo.bar` (operation, raw arguments) | `JsValue FooBar(JsRealm realm, FooImpl self, JsValue[] args)` |
| `Foo.static.bar` | `JsValue FooStaticBar(JsRealm realm, …)`, with no receiver |
| `Foo.bar` (read-only attribute) | `JsValue FooBar(JsRealm realm, FooImpl self, JsObject wrapper)` |
| `Foo.bar` (writable attribute) | `GetFooBar(realm, self, wrapper)` and `SetFooBar(realm, self, wrapper, value)` |
| `Foo.constructor` | `Func<FooImpl> ConstructFoo(JsRealm realm, JsValue[] args)` |
| `Foo.iterable` | `void InstallFooIterable(JsRealm realm, JsObject prototype)` |
| `Foo.setlike` | `void InstallFooSetlike(JsRealm realm, JsObject prototype)` |
| `Foo.indexedGetter` | `JsValue FooIndexedGetter(JsRealm realm, FooImpl self, int index)` |
| `Foo.indexedSetter` | `void FooIndexedSetter(JsRealm realm, FooImpl self, JsValue value, int index)` |

- A raw-argument escape hatch gets `wrapper` only in `instanceMembers`.
- An `extensions` entry selects a static operation as `"static.bar"`. Its
  escape-hatch key is `Foo.static.bar`.
- A constructor escape hatch handles every overload. The function `length` is
  the required argument count of the shortest overload.
- A constructor with an argument of a type in `callbacks` gets that argument
  as its adapter. An optional dictionary argument that defaults to `{}` stays a
  `JsValue`.
- `emit` fails when a list names a member that no interface or extension in
  the group has.

### Promise-returning operations

A member that returns a non-nullable `Promise<T>` turns every exception into a
rejected promise. This holds for typed members and escape hatches alike.

| IDL | Registration | Return value |
| --- | --- | --- |
| `[NewObject] Promise<T>` | `IdlInterfaces.PromiseOperation` | The C# result, or the escape hatch's value, resolves a new promise |
| `Promise<T>` without `[NewObject]` | `IdlInterfaces.RejectingOperation` | The escape hatch returns the promise it holds |

A typed member of the second kind has no conversion. Bind it as an escape
hatch.

### Constructors

`IdlInterfaces.DefineConstructible` calls a preparation step that converts the
arguments and returns a `Func<T>` factory. The runtime reads
`new.target.prototype` after conversion and before it calls the factory. Keep
API validation and initialization in the factory. Calls without `new` fail
before conversion.

- A typed constructor calls `new FooImpl(…)`. Each interface in
  `associatedDocumentConstructors` gets the associated `Document` of the global
  object as its first argument.
- Two IDL constructors with the same signature count as one.
- Overloaded constructors need a `Foo.constructor` escape hatch.
- Constructors written outside the generator call `IdlInterfaces.RequireNew`
  and `IdlInterfaces.NewTargetPrototype`, which apply the same rules.

## Omit a member with notImplemented

`notImplemented` tells the group not to emit an attribute or a named
operation. The generator writes nothing for it and counts it as
`NotImplemented`. Another installer can supply it, such as the declarative
`ElementInternals` ARIA members. Otherwise the member is absent from script.

Use the runtime surface check, not the `NotImplemented` count, to measure
missing APIs. Constructors, iterables, setlikes and maplikes cannot be listed
here.

## Core DOM manifest

The manifest records each member's name, kind, type, nullability, argument
counts and property descriptor. Operations are writable, enumerable and
configurable. Attributes are enumerable, configurable accessors. Constants are
enumerable, non-writable and non-configurable. A read-only `[PutForwards]`
attribute records its target in `putForwards`. A member is `required` when it
is a constant, is listed in `Data/core-dom-required.json`, or is in an
extension of the `DomTree` group. `emit` fails when a required name is not in
the merged IDL. The runtime tests compare the descriptors of required members
in a script session with the manifest.

See the [snapshot notes](../../testdata/webref/README.md) to refresh the inputs.

## Reference

### Group file keys

| Key | Required | Meaning |
| --- | --- | --- |
| `name` | Yes | The class is `{name}Bindings` |
| `interfaces` | Yes | Interfaces the group defines in full: `name`, `implementation`, optional `parent` and `allowMissingParent` |
| `extensions` | Yes | Members added to an interface another installer defines: `interface`, `members`, optional `target` |
| `associatedDocumentConstructors` | Yes | Constructors that get the associated `Document` first |
| `escapeHatches` | Yes | Members bound by a `partial` method |
| `notImplemented` | Yes | Members the group omits |
| `rawArguments` | No | Escape-hatch operations that get the raw `JsValue[]` even when every argument converts, such as `Document.execCommand`, whose `insertHTML` value is a Trusted Types sink |
| `instanceMembers` | No | Own members on an existing object: `interface`, `implementation`, `members`, optional `getterOnly` |
| `exotics` | No | Indexed and named property objects. See [exotic objects](#exotic-objects). |
| `callbacks` | No | Callback types the group converts |
| `implementedAs` | No | Map from `Interface.member` to a C# identifier. An expression is rejected. |
| `namespaces` | No | `using` directives added to the shared list |

- `parent` keeps an existing prototype chain when an intermediate interface
  is absent.
- `allowMissingParent` lets an external parent be absent. The interface then
  keeps the `Object.prototype` fallback. The parent must be in
  `eventTargets` or `externalInterfaces`.
- A subclass of an implementation type gets the prototype of its nearest bound
  base type.

`Data/interface-bindings.json` holds what every group shares:

| Key | Meaning |
| --- | --- |
| `namespaces` | Namespaces of the implementation types and their extension members |
| `eventTargets` | Interfaces that `DomWrappers` wraps, with their implementation types |
| `externalInterfaces` | Other interfaces with known implementation types, such as `Event` |

An HTML element interface without its own entry uses the `Element`
implementation type.

### Exotic objects

An `exotics` entry gives an interface a legacy platform object with indexed or
named properties. The generator reads the getter, setter and deleter
signatures and `[LegacyUnenumerableNamedProperties]` from the IDL.

| Key | Meaning |
| --- | --- |
| `interface`, `implementation` | The IDL interface and its C# type |
| `indexedGetter` | The C# method behind an anonymous indexed getter |
| `indexedSetter` | The C# method behind an anonymous indexed setter. It receives the converted value, then the index. |
| `supportedNames` | The C# member that lists supported names. Required with a named getter. |
| `namedGetter` | A C# method for exact-name lookup, when the prototype method folds case |

Two shapes are supported:

- Indexed: an `unsigned long` getter, with an optional named getter and an
  optional indexed setter.
- Mutable named: a `DOMString` getter, setter and deleter with no indexed
  getter, as in `Storage`.

An indexed getter with a non-nullable result supports the indices below
`length`. An indexed getter with a non-nullable result and no conversion needs a
`Foo.indexedGetter` escape hatch. An indexed setter whose value has no
conversion needs `Foo.indexedSetter`. The indexed setter receives every array
index. The implementation decides whether a new index is allowed.

`emit` rejects other special operations, `[Global]` and
`[LegacyOverrideBuiltIns]` interfaces, and named properties on a derived
interface. Named special operations, such as `getNamedItem`, also become
prototype methods.

An interface with an indexed getter and no iterable declaration gets
`%Array.prototype.values%` as its `Symbol.iterator`.

### Iterable, setlike and maplike declarations

| Declaration | Binding |
| --- | --- |
| `iterable<K, V>` with string keys and values (`ByteString`, `USVString`) | Generated from the implementation's `Entries` |
| `iterable<V>` on an interface with an indexed getter | Generated. `entries`, `keys`, `values`, `forEach` and `Symbol.iterator` are the `%Array.prototype%` functions. |
| Any other `iterable` or `async iterable` | `Foo.iterable` escape hatch |
| `setlike` | `Foo.setlike` escape hatch |
| `maplike` | Not supported. `emit` fails. |

### Type conversions

Arguments and attribute setters:

| IDL type | Conversion |
| --- | --- |
| `any` | Passes through as `JsValue` |
| `boolean` | `bool` |
| `long` | `int` |
| `unsigned short`, `[Clamp] unsigned short` | `int` |
| `unsigned long`, `[EnforceRange] unsigned long` | `int`. A required argument on an `eventTargets` interface is `uint`. |
| `double` | Rejects non-finite values |
| `unrestricted double` | Accepts any number |
| `float` | Rejects values that are not finite as a `float` |
| `unrestricted float` | Accepts any number |
| `DOMString`, `CSSOMString`, `ByteString`, `USVString` | `string`. `[LegacyNullToEmptyString]` turns null into the empty string. |
| Nullable `DOMString`, `CSSOMString`, `USVString`, `long`, `unsigned long`, `unsigned short`, `double`, `float` and their unrestricted forms | `null` for null or undefined. `float` binds as `float?`. |
| An interface with an implementation type | The unwrapped object. An `HTML…` or `MathMLElement` type checks the element's brand. |
| A dictionary with no parent whose members are required, or are booleans that default to `false` | A generated reader that reads members in lexicographic order |
| A callback type in `callbacks` | `{Name}Adapter` |
| `AllowSharedBufferSource`, `[AllowShared] Uint8Array` | `ReadOnlySpan<byte>`, `Span<byte>` |
| Variadic `DOMString` | `string[]` |
| Variadic `(Node or DOMString)` on an `eventTargets` interface | `List<Node>` |
| A non-nullable union: `TrustedHTML` with `DOMString` or `[LegacyNullToEmptyString] DOMString`, `TrustedScript` with `DOMString`, or `TrustedScriptURL` with `USVString` | `TrustedTypeSinks.Html`, `HtmlNullAsEmpty`, `Script` or `ScriptUrl`, with the sink name `"{Interface} {member}"`. The result is the trusted value's own data, or the string after the Trusted Types check. |
| Any other union with a Trusted Type | No conversion. `emit` asks for an escape hatch. |

Results and attribute getters:

| IDL type | Result |
| --- | --- |
| `boolean`, `short`, `unsigned short`, `long`, `unsigned long`, `long long`, `unsigned long long`, `float`, `double` and their unrestricted forms | A boolean or number |
| Strings, nullable strings, nullable numbers | A string or number, or null |
| An enumeration | The keyword string |
| An interface | Its wrapper |
| A union of element interfaces | The element wrapper |
| `HTMLCollection` | A live collection |
| `NodeList` from an operation | A static snapshot |
| `sequence` of strings | An array of strings |
| `sequence` of a `Node` interface, such as `sequence<Node>` | An array of node wrappers |
| `Uint8Array`, `ArrayBuffer` | A new buffer |
| A dictionary whose members are all `unsigned long long` | A plain object, members in lexicographic order |

Optional arguments that are `undefined` take their IDL default. With no
default, the implementation gets `null`, and a numeric parameter such as
`float` becomes nullable (`float?`). An enumeration attribute maps to a C#
enum with Pascal-case values. Its setter ignores unknown strings. Enumeration
arguments have no conversion.

Union types lose each member interface that has no implementation type. A
union with one member left becomes that member. Trusted Types unions do not
use this rule. A setter typed `(TrustedHTML or DOMString)` takes a C# `string`
that passed the sink check. That string is a `TrustedHTML` value's own data,
never its script `toString`, or the string the check returned. When the check
refuses a string, it throws `TypeError` before the setter runs.

Overloads register one operation with the shortest required argument count.
One overload shape is generated, as in `FormData.append`. A two-argument
string form and a three-argument form with an interface second argument are
told apart by the brand of the second argument and by the argument count.
Other overload sets need an escape hatch.

Callbacks in `callbacks` must be a callback function that returns `undefined`
or a callback interface with one operation. Their arguments must be fixed and
required. A callback function argument that is a `sequence` of an interface
becomes an array created in the callback's realm.

### Extended attributes

| Extended attribute | Effect |
| --- | --- |
| `[Exposed]` | Selects the `Window` and dedicated worker surfaces. A group member exposed in only one of them is installed only there. |
| `[Global]` | Extension members and declarative members go on the global object |
| `[LegacyNoInterfaceObject]` | `IdlInterfaces.DefineWithoutInterfaceObject` defines the prototype only: no global property and no `constructor`. Script reaches it through wrappers, such as WebGL extension objects. `emit` rejects a constructor on such an interface. |
| `[LegacyUnforgeable]` | Own property of each instance, except on a `[Global]` interface. `WindowBinding.cs` defines `window`, `document`, `location` and `top` as own non-configurable accessors of the global object. |
| `[SecureContext]` | On an interface: not installed in a non-secure realm. On a member, its partial or an included mixin: installed only when `IdlInterfaces.IsSecureContext(realm)` is true. Declarative members follow the same rule. |
| `[Replaceable]` | Assignment to the read-only attribute defines an own data property on the receiver. Applies to escape-hatch attributes too. |
| `[PutForwards]` | Assignment sets the named attribute of the current value. Applies to escape-hatch attributes too. |
| `[SameObject]` | The getter returns its first value for each receiver on every later read |
| `[LegacyLenientSetter]` | The setter checks the receiver, then ignores the value |
| `[Unscopable]` | The member name goes into the prototype's `@@unscopables` object |
| `[NewObject]` on a promise operation | Selects `PromiseOperation` |
| `[LegacyUnenumerableNamedProperties]` | Named properties are not enumerable |
| `[LegacyOverrideBuiltIns]` | `emit` rejects an exotic entry for the interface |
| `[Clamp]`, `[EnforceRange]` | Integer conversion for `unsigned short` and `unsigned long` |
| `[AllowShared]` | Shared buffers for `Uint8Array` |
| `[LegacyNullToEmptyString]` | Null converts to the empty string |
| `[Reflect…]`, `[ReflectSetter]` | Declarative reflection, as above |

The generator ignores `[CEReactions]`, `[LegacyFactoryFunction]` and
`[LegacyWindowAlias]`.

Every generated operation is writable, enumerable and configurable, as Web IDL
§3.7.7 requires. When two IDL fragments define the same attribute, the first
definition wins.

### Group files

Each file in `Data/interface-bindings/` is one group:

| File | Class | Covers |
| --- | --- | --- |
| `animation.json` | `AnimationBindings` | Web Animations: timelines, effects, `Animation` and CSS animations |
| `broadcast-channel.json` | `BroadcastChannelBindings` | `BroadcastChannel` |
| `caches.json` | `CachesBindings` | `Cache`, `CacheStorage` and `window.caches` |
| `canvas.json` | `CanvasBindings` | The 2D context, `ImageData`, `Path2D`, `ImageBitmap` and `OffscreenCanvas` |
| `collections.json` | `CollectionsBindings` | `NamedNodeMap`, `DOMTokenList`, and the exotic objects of `NodeList` and `HTMLCollection` |
| `command.json` | `CommandBindings` | `command` and `type` on `HTMLButtonElement` |
| `credential-management.json` | `CredentialManagementBindings` | `Credential` and `CredentialsContainer`, with the WebAuthn `create` and `get` paths |
| `cssom.json` | `CssomBindings` | Style sheets, CSS rules and `CSSStyleDeclaration` |
| `dialog.json` | `DialogBindings` | `HTMLDialogElement` members |
| `dom-parsing.json` | `DomParsingBindings` | `DOMParser`, `XMLSerializer`, `document.write` and `getHTML` |
| `dom-string-list.json` | `DomStringListBindings` | `DOMStringList` |
| `dom-tree.json` | `DomTreeBindings` | Node, element, document and character data members |
| `element-internals.json` | `ElementInternalsBindings` | `ElementInternals`, `CustomStateSet` and `attachInternals` |
| `encrypted-media.json` | `EncryptedMediaBindings` | The Encrypted Media Extensions members of `HTMLMediaElement` |
| `events.json` | `EventsBindings` | `Event` members, the UI, pointer, keyboard, touch, page and progress events, and `SecurityPolicyViolationEvent` |
| `file-api.json` | `FileApiBindings` | `FileList`, `FileReader`, drag and drop, and the clipboard |
| `fonts.json` | `FontFaceBindings` | `FontFace`, `FontFaceSet` and `document.fonts` |
| `form-data-event.json` | `FormDataEventBindings` | `FormDataEvent` |
| `fullscreen.json` | `FullscreenBindings` | Fullscreen members of `Element`, `Document` and `ShadowRoot` |
| `geometry.json` | `GeometryBindings` | `DOMPoint`, `DOMRect`, `DOMQuad` and `DOMMatrix` |
| `headers.json` | `HeadersBindings` | `Headers` |
| `history.json` | `HistoryBindings` | `History` |
| `html-dom.json` | `HtmlDomBindings` | Document, element and form control members, `ValidityState` and `DOMImplementation` |
| `html-members.json` | `HtmlMembersBindings` | Table, slot, script, title, anchor and map members |
| `idle-callback.json` | `IdleCallbackBindings` | `IdleDeadline` and `requestIdleCallback` |
| `indexed-db.json` | `IndexedDbBindings` | IndexedDB and `window.indexedDB` |
| `intersection-observer.json` | `IntersectionObservationBindings` | `IntersectionObserver` |
| `media-capabilities.json` | `MediaCapabilitiesBindings` | `MediaCapabilities` |
| `media-capture.json` | `MediaCaptureBindings` | `MediaStream`, `MediaStreamTrack`, canvas capture, `ImageCapture`, `navigator.mediaDevices` and `srcObject` |
| `media-source.json` | `MediaSourceBindings` | `MediaSource`, `SourceBuffer` and `SourceBufferList` |
| `mutation-observer.json` | `MutationObservationBindings` | `MutationObserver` and `MutationRecord` |
| `navigation.json` | `NavigationBindings` | The Navigation API and `window.navigation` |
| `performance-timeline.json` | `PerformanceTimelineBindings` | `Performance`, its entries and `PerformanceObserver` |
| `pointer-capture.json` | `PointerCaptureBindings` | Pointer capture on `Element` |
| `popover.json` | `PopoverBindings` | The popover members of `HTMLElement` |
| `range.json` | `RangeBindings` | `Range`, `StaticRange` and `createRange` |
| `resize-observer.json` | `ResizeObservationBindings` | `ResizeObserver` |
| `selection.json` | `SelectionBindings` | `Selection` and `getSelection` |
| `server-sent-events.json` | `ServerSentEventsBindings` | `EventSource` |
| `service-workers.json` | `ServiceWorkersBindings` | `ServiceWorker`, `ServiceWorkerRegistration` and `ServiceWorkerContainer` |
| `storage-manager.json` | `StorageManagerBindings` | `StorageManager` |
| `storage.json` | `StorageBindings` | `Storage` |
| `streams.json` | `StreamsBindings` | Readable, writable and transform streams, strategies and text codec streams |
| `svg.json` | `SvgBindings` | SVG 2 DOM interfaces |
| `text-codec.json` | `TextCodecBindings` | `TextEncoder` and `TextDecoder` |
| `traversal.json` | `TraversalBindings` | `TreeWalker`, `NodeIterator` and `NodeFilter` |
| `trusted-types.json` | `TrustedTypesBindings` | Trusted Types values and policies |
| `typed-om.json` | `TypedOmBindings` | CSS Typed OM values and style property maps |
| `url-search-params.json` | `UrlSearchParamsBindings` | `URLSearchParams` |
| `web-crypto.json` | `WebCryptoBindings` | `Crypto`, `SubtleCrypto` and `CryptoKey` |
| `web-data.json` | `WebDataBindings` | `Blob`, `File` and `FormData` |
| `web-fetch.json` | `WebFetchBindings` | `Request` and `Response` |
| `web-locks.json` | `WebLocksBindings` | `LockManager` and `Lock` |
| `web-sockets.json` | `WebSocketsBindings` | `WebSocket` and `CloseEvent` |
| `web-url.json` | `WebUrlBindings` | `URL` |
| `web-xhr.json` | `WebXhrBindings` | `XMLHttpRequest` and its upload target |
| `webauthn.json` | `WebAuthnBindings` | The static members of `PublicKeyCredential`. See [Web Authentication](../../docs/web-authentication.md). |
| `window-services.json` | `WindowServicesBindings` | `Navigator`, `Location`, `Screen`, `VisualViewport`, `MediaQueryList` and `Window` members |
| `worker-scope.json` | `WorkerScopeBindings` | `WorkerLocation` and `WorkerNavigator` |
| `workers.json` | `WorkersBindings` | `Worker` |
| `xpath.json` | `XPathBindings` | XPath evaluation and results |

Notes on some groups:

- `Headers` and `URLSearchParams` each use one constructor escape hatch to read
  the initializer. Their other members are typed. Their string-pair iterables
  bind the implementation's `Entries` property.
- `Storage` binds its members to `WindowStorage` in `Starling.Js.Hosting`, one
  window's view of a shared `StorageArea`.
  `implementedAs` maps `length`, `key`, `setItem` and `removeItem`. Its
  `exotics` entry supplies the named properties.
- `History` binds `length` and `scrollRestoration` to `SessionHistory`. Its
  six other members are escape hatches for structured cloning, state identity
  and `popstate` delivery.
- `Element.setAttribute` and `setAttributeNS` are raw-argument escape hatches.
  Their Trusted Types check depends on the attribute name.
  `Node.nodeValue`, `Node.textContent`, `Attr.value`, `HTMLScriptElement.text`,
  `setAttributeNode`, `setAttributeNodeNS`, `setNamedItem` and `setNamedItemNS`
  are escape hatches for the same check.
- `IdleDeadline` binds to `IdleDeadline` in `Starling.Common`. The two `Window`
  operations are escape hatches that reach the session's event loop.
