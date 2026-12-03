# JavaScript engine

`Starling.Js` is Starling's own JavaScript engine: a parser, a bytecode compiler and a virtual machine. `Starling.RegExp` is its regular expression engine. The engine targets the current ECMAScript and ECMA-402 (Intl) drafts, including the stage 3 proposals listed below. Decorators are a partial exception: a decorator runs, but it must return `undefined`.

Conformance is measured with the official Test262 suite. [The Test262 runner](../tests/Starling.Js.Test262.Tests/README.md) owns the scope, the skipped feature tags and the floors. A pass rate over Test262 does not establish compatibility with a whole browser.

## Features after ES2024

| Feature | Current behavior | Limits |
|---|---|---|
| Temporal | `Instant`, `ZonedDateTime`, `PlainDate`, `PlainTime`, `PlainDateTime`, `PlainYearMonth`, `PlainMonthDay`, `Duration` and `Temporal.Now`. Calendars: `iso8601`, `gregory`, `japanese`, `buddhist`, `roc`, `coptic`, `ethiopic`, `ethioaa`, `indian`, `persian`, `islamic-civil`, `islamic-tbla`, `islamic-umalqura`, `hebrew`, `chinese` and `dangi`. Time zones: `UTC`, fixed offsets and IANA zones. `Intl.DateTimeFormat`, `Intl.DurationFormat` and `toLocaleString` format Temporal values. | IANA zones come from the host through `TimeZoneInfo`. On Linux and macOS, offsets with seconds come from the TZif files in `/usr/share/zoneinfo`, or in `$TZDIR` when it is set. `Temporal.Now` uses the system clock and `TimeZoneInfo.Local`. `chinese` and `dangi` use ICU4X's tables for related ISO years 1900 to 2102. Outside that range they use a mean new moon and mean solar term rule, which approximates the astronomical calendar, so those dates can differ from other implementations. |
| ShadowRealm | `ShadowRealm.prototype.evaluate` and `importValue`. Each realm has its own global object and intrinsics. Values cross the boundary only as primitives or wrapped callables. | `importValue` loads modules through the module host of the realm that created the ShadowRealm. |
| Explicit resource management | `using` and `await using` declarations, `DisposableStack`, `AsyncDisposableStack`, `SuppressedError`, `Symbol.dispose` and `Symbol.asyncDispose`. | None known. |
| Module types | Import attributes with `type: "json"`, `"text"` or `"bytes"`. A bytes module exports an immutable `Uint8Array`. Another attribute key is a `SyntaxError`, and another type is a `TypeError`. | Bytes modules need `IModuleHost.FetchBytes`. Page sessions read the raw bytes of `file:`, `data:` and HTTP(S) module URLs. |
| Deferred and source-phase imports | `import defer * as ns from "m"` and `import.defer()` load the module graph and evaluate the deferred module when its namespace is first used. `import source` and `import.source()` parse. | No module type has a source-phase form yet, so a source-phase import throws a `SyntaxError`. |
| Proper tail calls | In strict functions, a call in a `return` statement replaces the caller's frame (ECMAScript §15.10) when the callee is an ordinary, non-class bytecode function of the same realm. | The caller's frame stays for async functions and generators, for bound, native, Proxy and cross-realm callees, and while a `catch` or `finally` of the caller is still pending. |
| Set methods | `Set.prototype` `union`, `intersection`, `difference`, `symmetricDifference`, `isSubsetOf`, `isSupersetOf` and `isDisjointFrom`. | None known. |
| Float16 | `Float16Array`, `Math.f16round`, `DataView.prototype.getFloat16` and `setFloat16`. | None known. |
| Base64 and hex | `Uint8Array.fromBase64`, `fromHex`, and the prototype methods `toBase64`, `toHex`, `setFromBase64` and `setFromHex`. | None known. |
| RegExp | Flags `dgimsuvy`, modifier groups such as `(?i:…)` and `(?-m:…)`, and `RegExp.escape`. | See [RegExp backends](#regexp-backends). |
| Atomics and SharedArrayBuffer | Growable `SharedArrayBuffer`, the `Atomics` operations, `Atomics.wait`, `Atomics.waitAsync`, `Atomics.notify` and `Atomics.pause`. | `Atomics.wait` throws a `TypeError` unless the host sets `JsRuntime.CanBlock`. When the stored value matches, `Atomics.waitAsync` with a timeout of 0 returns `"timed-out"` at once. A positive finite timeout fires only when the host sets `JsRuntime.EnqueueTimeoutJob`; without it, the wait ends only on `Atomics.notify`. |
| Decorators | Class, method, getter, setter, field and `accessor` decorators run. They apply in the proposal's order: static methods, instance methods, static fields, instance fields, then the class. Each decorator receives the decorated value (`undefined` for a field) and a context. A class decorator's context has `kind` and `name`; an element decorator's context also has `static` and `private`. All decorator expressions are evaluated in source order. Class decorator expressions are evaluated outside the class's private environment, and element decorator expressions inside it. A member decorator such as `@obj.dec`, `@(obj?.dec)` or `@(super.dec)` is called with its base as `this`. | A decorator that returns a value other than `undefined`, and a call to `context.addInitializer`, throw a `TypeError` ([#138](https://github.com/voltern-org/starling/issues/138)). The context has no `access` or `metadata`. Known order and optional-chain gaps: [#303](https://github.com/voltern-org/starling/issues/303), [#304](https://github.com/voltern-org/starling/issues/304) and [#305](https://github.com/voltern-org/starling/issues/305). |

Other recent library additions are present: `Array.fromAsync`, the iterator helpers with `Iterator.concat` and `Iterator.zip`, `Math.sumPrecise`, `JSON.rawJSON`, `Error.isError`, `Promise.try`, `Map` and `WeakMap` `getOrInsert`, and `ArrayBuffer` `transfer`, `resize` and `sliceToImmutable`.

## RegExp backends

`Starling.RegExp` compiles a pattern to a Pike virtual machine, which defines the JavaScript semantics. By default the engine runs a pattern on `System.Text.RegularExpressions` when it can translate the pattern with the same semantics, and runs it on the Pike virtual machine when it cannot. Set `STARLING_REGEX_ENGINE=starling` to run every pattern on the Pike virtual machine.

## Host responsibilities

- Implement `IModuleHost` to resolve and fetch modules. Implement `FetchBytes` to allow bytes modules.
- Set `CanBlock` only for an agent that may block its thread, such as a worker. A page's main agent must not block.
- Set `EnqueueTimeoutJob` to run positive finite `Atomics.waitAsync` timeouts on the host's event loop.
- Supply the IANA time zone data that `TimeZoneInfo` reads. Temporal sees only the zones that the host has.

## Next work

- Complete decorators ([#138](https://github.com/voltern-org/starling/issues/138)): replacement values, `addInitializer`, `context.access` and `context.metadata`.
- Add a module type with a source-phase form, such as WebAssembly.
