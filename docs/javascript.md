# JavaScript engine

Starling runs the scripts that respond to clicks, update page content and load more data. `Starling.Js` parses each script, compiles it to bytecode and runs it. `Starling.RegExp` handles regular expressions.

The engine targets the current ECMAScript and ECMA-402 (Intl) drafts and the stage 3 proposals below. Decorators must return `undefined`. Test262 measures conformance to JavaScript language standards. Check web APIs and rendering separately.

Page scripts throw a `ReferenceError` when they read an unbound identifier. To check for a missing global, use `typeof missingName` or `window.missingName`. They return the string `"undefined"` and the value `undefined`, respectively.

## Features after ES2024

| Feature | Current behavior | Limits |
|---|---|---|
| Temporal | `Instant`, `ZonedDateTime`, `PlainDate`, `PlainTime`, `PlainDateTime`, `PlainYearMonth`, `PlainMonthDay`, `Duration` and `Temporal.Now`. Calendars: `iso8601`, `gregory`, `japanese`, `buddhist`, `roc`, `coptic`, `ethiopic`, `ethioaa`, `indian`, `persian`, `islamic-civil`, `islamic-tbla`, `islamic-umalqura`, `hebrew`, `chinese` and `dangi`. Time zones: `UTC`, fixed offsets and IANA zones. `Intl.DateTimeFormat`, `Intl.DurationFormat` and `toLocaleString` format Temporal values. | IANA zones come from the host through `TimeZoneInfo`. On Linux and macOS, offsets with seconds come from the TZif files in `/usr/share/zoneinfo`, or in `$TZDIR` when it is set. `Temporal.Now` uses the system clock and `TimeZoneInfo.Local`. `chinese` and `dangi` use ICU4X's tables for related ISO years 1900 to 2102. Outside that range they use a mean new moon and mean solar term rule, which approximates the astronomical calendar, so those dates can differ from other implementations. |
| ShadowRealm | `ShadowRealm.prototype.evaluate` and `importValue`. Each realm has its own global object and intrinsics. Values cross the boundary only as primitives or wrapped callables. | `importValue` loads modules through the module host of the realm that created the ShadowRealm. |
| Explicit resource management | `using` and `await using` declarations, `DisposableStack`, `AsyncDisposableStack`, `SuppressedError`, `Symbol.dispose` and `Symbol.asyncDispose`. | None known. |
| Classic script decoding | External classic scripts use the first available encoding from the byte order mark, HTTP charset, script `charset` and document encoding. | Each script captures its fallback at preparation, even when scripts share a response. |
| Module decoding | Page sessions decode JavaScript, JSON, CSS and text modules as UTF-8. They remove a leading UTF-8 byte order mark and ignore the HTTP charset. | Bytes modules keep the original bytes. |
| Module types | Import attributes with `type: "json"`, `"text"`, `"bytes"` or `"css"`. A bytes module exports an immutable `Uint8Array`. A CSS module exports a constructed `CSSStyleSheet` without its `@import` rules. Another attribute key is a `SyntaxError`, and another type is a `TypeError`. | Bytes modules need `IModuleHost.FetchBytesAsync`. Page sessions read the raw bytes of `data:` and HTTP(S) module URLs in CORS mode and follow redirects. CSS modules need `ModuleLoader.CssModuleFactory`, which page sessions set; elsewhere `"css"` is a `TypeError`. In a page session, a JSON module fetches with destination `json`, so `connect-src` governs it, and its response needs a JSON MIME type. A CSS module fetches with destination `style`, so `style-src` governs it, and its response needs `text/css`. Another MIME type is a `TypeError`. A JavaScript module, whether a page, frame or inserted `<script type=module>`, a `modulepreload` or an `import()`, needs a JavaScript MIME type, or its script fires `error` and its import rejects. A `file:` module takes its type from its extension. A module worker imports JavaScript and JSON modules with the same rules; a CSS module there is a `TypeError`. |
| Deferred and source-phase imports | `import defer * as ns from "m"` and `import.defer()` load the module graph and evaluate the deferred module when its namespace is first used. `import source` and `import.source()` parse. | No module type has a source-phase form yet, so a source-phase import throws a `SyntaxError`. |
| Proper tail calls | In strict functions, a call in a `return` statement replaces the caller's frame (ECMAScript §15.10) when the callee is an ordinary, non-class bytecode function of the same realm. | The caller's frame stays for async functions and generators, for bound, native, Proxy and cross-realm callees, and while a `catch` or `finally` of the caller is still pending. |
| Set methods | `Set.prototype` `union`, `intersection`, `difference`, `symmetricDifference`, `isSubsetOf`, `isSupersetOf` and `isDisjointFrom`. | None known. |
| Float16 | `Float16Array`, `Math.f16round`, `DataView.prototype.getFloat16` and `setFloat16`. | None known. |
| Base64 and hex | `Uint8Array.fromBase64`, `fromHex`, and the prototype methods `toBase64`, `toHex`, `setFromBase64` and `setFromHex`. | None known. |
| RegExp | Flags `dgimsuvy`, modifier groups such as `(?i:…)` and `(?-m:…)`, and `RegExp.escape`. | See [RegExp execution](#regexp-execution). |
| Atomics and SharedArrayBuffer | Growable `SharedArrayBuffer`, the `Atomics` operations, `Atomics.wait`, `Atomics.waitAsync`, `Atomics.notify` and `Atomics.pause`. | `Atomics.wait` throws a `TypeError` unless the host sets `JsRuntime.CanBlock`. Page and worker event loops cancel finite `Atomics.waitAsync` timeouts on notification. Standalone hosts must set `JsRuntime.ScheduleTimeoutJob` or, without cancellation, `JsRuntime.EnqueueTimeoutJob` for positive finite timeouts. |
| Decorators | Class, method, getter, setter, field and `accessor` decorators run. They apply in the proposal's order: static methods, instance methods, static fields, instance fields, then the class. Each decorator receives the decorated value (`undefined` for a field) and a context. A class decorator's context has `kind` and `name`; an element decorator's context also has `static` and `private`. All decorator expressions are evaluated in source order. Class decorator expressions are evaluated outside the class's private environment, and element decorator expressions inside it. A member decorator such as `@obj.dec`, `@(obj?.dec)` or `@(super.dec)` is called with its base as `this`. | A decorator that returns a value other than `undefined`, and a call to `context.addInitializer`, throw a `TypeError` ([#138](https://github.com/voltern-org/starling/issues/138)). The context has no `access` or `metadata`. Known order gaps: [#304](https://github.com/voltern-org/starling/issues/304) and [#305](https://github.com/voltern-org/starling/issues/305). |

Other recent library additions are present: `Array.fromAsync`, the iterator helpers with `Iterator.concat` and `Iterator.zip`, `Math.sumPrecise`, `JSON.rawJSON`, `Error.isError`, `Promise.try`, `Map` and `WeakMap` `getOrInsert`, and `ArrayBuffer` `transfer`, `resize` and `sliceToImmutable`.

`Intl.Segmenter` splits text into grapheme clusters, words and sentences by the default Unicode 17 rules of Unicode Standard Annex (UAX) #29. It applies no locale tailoring, so `"Mr. "` ends a sentence and each Han ideograph is its own word. A word segment is word-like when it holds a letter, an ideograph, kana or a decimal or letter number. The DOM uses the same segmentation for word and sentence caret movement.

## Function compilation

The compiler emits a script or module without compiling most nested function bodies. A function body compiles to bytecode at the function's first call. A function that never runs is never compiled.

- **Early errors stay early.** Compiling a script or module reports every early error in it, including one inside a function that never runs. The parser reports most of them. A scan of each nested function covers the errors that only the compiler detects, such as a `break` with no target.
- **Some functions compile with their enclosing code.** These are a function whose source is 16,384 characters or longer, a function that the scan cannot clear, a class constructor, a class field initializer and a class static block.
- **A function that has not run keeps its syntax tree.** It holds its own syntax tree node and a record of the enclosing bindings it captures. The first call replaces both with bytecode. The enclosing code keeps no syntax tree once it has compiled, but the [parsed-source cache](#parsed-source-cache) can.
- **A first call needs native stack.** A first call that arrives with too little native stack left throws a `RangeError`, as a call that is nested too deeply does.
- **One body compiles once.** When two threads make the first call of the same code together, one compiles and the other waits.

### Pre-parsing

Script and module loads of 1,024 characters or more through the [parsed-source cache](#parsed-source-cache) pre-parse function bodies. A shorter source is parsed again at every load, so a pre-parse would only parse its called functions twice. A parser created with `PreParseFunctions` does the same. A pre-parsed body is parsed in full, then its statements are dropped. The tree keeps a record of the body's source span, its strictness and the facts the compiler needs: its free names, whether it calls `eval`, and the private names it uses. The body is parsed again from the source at the function's first call, then compiled.

- **Early errors stay early.** The pre-parse is the ordinary parse, so it reports every early error the eager parse reports, at the same position. A body that fails the compiler's early-error scan keeps its statements.
- **A cached tree keeps the bodies parsed again.** The statements that a first call parses are kept in the cached tree and added to its entry's cost, so a later load of the same source, in any page or thread, parses that body neither time. Two threads that parse one body together keep one result. A body that does not fit the budget, or whose tree has been evicted, is not kept and is parsed again at each load.
- **The second parse gives the same tree.** It starts at the body's `{` with the parser state of the first parse. Bodies nested in it that the first parse pre-parsed are skipped. A second parse that fails or ends at a different place is an engine bug and throws `InvalidOperationException`.
- **Some bodies keep their statements.** These are the bodies of functions expected to run during the load: functions in top-level code that are called where they are defined, such as `(function () {…})()`, `!function () {…}()` and `(() => {…})()`, functions passed as arguments of a call in code that runs during the load, functions of 16,384 characters or longer, and class constructors.
- **Semantics do not change.** `Function.prototype.toString`, `name`, `length`, error positions, captures, `eval` and `new Function` behave as with an eager parse.

## Frame agents

In a page session, same-origin windows share the `Symbol.for()` registry. Each frame keeps its own global object. A different origin or a dedicated worker gets a separate registry.

An iframe script can replace `window.parent` with a local value. This leaves the frame hierarchy and `window.top` unchanged.

An iframe can use `frame-sizing` to fit one axis to its content. The child must set `<meta name="responsive-embedded-sizing" content="allow-origins='self'">` before the parser starts the body. Use an explicit list of parent origins to allow other sites.

Starling measures the child at `DOMContentLoaded` and `load`. The child can call `window.requestResize()` after later changes. The call throws `NotAllowedError` if the document lacks permission. CSS `zoom` scales the frame on screen. The child still measures its viewport in its own CSS pixels.

## Parsed-source cache

Script and module loads parse through a `ParsedSourceCache`. Loading a source text that is still in the cache skips the parse. Each load still compiles and runs its own bytecode.

- **Key:** the partition, the source text, found by its hash and confirmed by comparing the text, and the goal, script or module. The URL and the source name are not part of the key, because a syntax tree holds neither.
- **Partitions:** a load finds only the trees that loads through the same partition parsed. A page can time a parse, so a shared tree would show one site which scripts another site ran. A window parses in the partition of its top-level site and its own site, as the Fetch Standard's network partition key and Chrome's HTTP cache are keyed. A site is the scheme and the registrable domain, or the host when it has none. The `file:` documents of one host are one site, as Chrome gives a `file:` URL the origin (file, host). An opaque origin is a site of its own. A dedicated worker parses in its owner's partition. A `JsRuntime` that a host creates has a partition of its own unless the host sets `SourceCache`.
- **Scope:** one store per process, `ParsedSourceCache.Shared`, whose partitions every engine, window, frame and worker parses through. A host sets its size with `ParsedSourceCache.Shared.BudgetBytes`, which all partitions share. A syntax tree is immutable and holds no realm object, so windows and threads of one partition share it safely.
- **Budget:** a number of bytes, 256 MiB by default. An entry counts the bytes its parse allocated, less those of the [pre-parsed](#pre-parsing) bodies it dropped, plus the source text. That is about 3 bytes per source character for the generated bundle of `BundleStartupBench`. When the entries pass the budget, the trees unused for longest leave first. A source shorter than 1,024 characters, or whose entry alone passes the budget, is parsed on every load.
- **One parse at a time:** a thread that asks for a source another thread is parsing waits for that parse.
- **Not cached:** bytecode, direct and indirect `eval` code, `Function` constructor bodies, and sources that fail to parse.
- **Memory:** a cached tree stays alive until it is evicted, including the nodes of functions that have already compiled and the bodies kept after a first call.
- **Compile facts:** the first compile of a tree records the free names of each nested function and whether the function can compile at its first call. A later compile of the same tree reuses them, so it walks only the code it emits.

Bytecode is not shared between loads. A `Chunk` holds inline caches that point at one realm's objects and are written without synchronization, and its constant pool holds function templates that are JavaScript objects.

## Background compilation

`BackgroundCompile.Script` and `BackgroundCompile.Module` return a `PendingCompile`. Its `Take` gives the bytecode to the one runtime that runs it. If the background thread has not started, `Take` compiles on the calling thread. If it is compiling, `Take` waits for that result.

On multicore hosts with just-in-time compilation, Starling queues the first short script on the .NET thread pool if it is the first compile request. This lets the parser and compiler initialize while Starling creates the page's JavaScript environment. Later sources shorter than 2,048 UTF-16 code units compile in `Take`. Browser WebAssembly always compiles in `Take`.

- **Errors:** `Take` throws the `JsParseException` that a parse on the calling thread throws, with the same message and position. Source nested too deeply for the background thread parses again on the calling thread.
- **Threads:** longer sources use up to four dedicated threads, one fewer than the processor count with a minimum of one. Each has a 16 MiB stack. Background work reads no realm.
- **Cancellation:** a cancelled token stops work that has not started, and `Take` then throws `OperationCanceledException`. A compile that has started finishes, and its result is dropped if no one takes it.
- **Modules:** the module loader compiles each fetched JavaScript module in the background while it fetches the rest of the graph. `BackgroundCompile.ParseModule` parses module text into a cache ahead of its load, so the loader finds the tree.
- **One caller:** a second `Take` throws `InvalidOperationException`.

## RegExp execution

`Starling.RegExp` compiles every JavaScript pattern for the Pike virtual machine. The VM scans some literals, character runs and fixed-width sequences directly. It uses its own backtracking matcher for backreferences, lookarounds and counted loops. A runtime can share a compiled pattern across literals and constructors. Each `RegExp` object keeps its own `lastIndex`.

## Loop JIT

The virtual machine interprets bytecode. When a loop's back-edge has run 1,000 times, a baseline JIT compiles the loop to .NET IL and the interpreter enters the compiled code at the back-edge. Number arithmetic, comparisons, local, closure and global variables, property access and calls to native and script functions can run in compiled code. An unsupported instruction returns control to the interpreter, which continues from that instruction. After eight entries in a row that return before the next back-edge, the interpreter stops entering the loop's compiled code.

The interpreter can read dense array elements, string code units and cached object fields directly from local variables. An array hole still triggers a property lookup because a prototype can supply the value. Both the interpreter and compiled loops read the current array length on each access.

A loop can inline one small global function that returns a numeric expression. The JIT checks the function and reads its numeric globals at loop entry. It repeats these checks after operations that can run JavaScript. A different function, a getter or a nonnumeric argument returns control to the interpreter.

Compiled loops and functions can keep an object literal’s fields in local variables when only its own fields are read. The JIT reconstructs the object if the interpreter needs it. Objects passed to other functions retain their identity. For constructors that only copy arguments to fields in order, the JIT can initialize those fields together when the cached property additions still apply.

For `p = p.add(v.scale(k))`, the JIT can keep the intermediate result in numeric locals. Both methods must construct the same class using only numeric operations and field reads. If a check fails at the call site, the interpreter resumes at the inner call.

If the loop only uses `p` for this update and a numeric method such as `p.dot(v)`, the JIT can keep both objects’ fields in locals across iterations. It checks the methods, constructor, field layouts and numbers at loop entry. This requires a loop with no other operations that can run script. On exit, the JIT creates a fresh object for the last update and leaves the original object unchanged.

For `f(...items)` and `obj.f(...items)`, a compiled loop can copy a dense array directly into the call arguments. If the array has holes or a custom iterator, the interpreter runs the iteration instead. A strict function with simple parameters that only reads `arguments.length` can use the argument count without creating an `arguments` object. Captures and direct `eval` keep the object.

A sync generator body compiles once loops have resumed it 500 times, or at its first resume after a `yield` with `STARLING_JS_JIT=eager`. A `for…of` loop, spread, destructuring or a call of the original `next()` then runs the compiled body from one `yield` to the next without a native barrier. When a compiled loop stores the result of such a `next()` call in a variable and only reads its `done` and `value`, the loop does not create the result object. It creates the object only when control returns to the interpreter. A `return`, `try`, `yield*` or other instruction the compiler does not support finishes that step in the interpreter. A generator parked inside a `try` statement always resumes in the interpreter.

Compiled code keeps a function's plain local variables, and the global variables that are writable data properties of the global object, in registers. A variable that holds an integer when the loop compiles is kept as a 32-bit integer. When a value no longer fits, such as an integer that overflows or a result of `-0`, the code returns to the interpreter and the loop compiles again with wider representations. Compiled code writes global variables back before it calls anything that can run script, and reads them again afterwards.

The JIT needs dynamic code, so NativeAOT builds such as `Starling.Native` only interpret. Set `STARLING_JS_JIT=off` to interpret everywhere, or `STARLING_JS_JIT=eager` to compile each loop at its first back-edge, which tests use to exercise compiled code.

## Host responsibilities

- Implement `IModuleHost` to resolve and fetch modules. Implement `FetchBytesAsync` to allow bytes modules.
- Return a task from `FetchSourceAsync` and `FetchBytesAsync` that completes without the runtime's thread. The loader starts the fetch of each statically imported module as soon as it has parsed the importer, so the fetches of a graph overlap. Each module parses and compiles in the background as soon as its fetch finishes.
- A host with an event loop calls `ModuleLoader.RunCompletedFetches` as a task. `FetchCompleted` runs on the fetching thread when a fetch finishes, so the host can queue that task. The task parses the finished modules and starts the fetches they need. When nothing in a graph is left to fetch, the same task links and evaluates it. A dynamic `import()` returns its promise at once and settles from that task, so timers and other tasks run while its graph loads. `FetchScriptGraph` starts the graph of a module script, and `EvaluateScriptGraph` runs it once `ModuleScriptGraph.Loaded` completes. Linking and evaluation stay on the runtime's thread.
- `LoadAndEvaluate` instead waits on the runtime's thread for each fetch, for a host without an event loop. It returns once the graph's jobs and the `import()` calls they make have settled.
- A null fetch result is a `TypeError` for that import. The loader reports the first failed import in source order, and it does not remember a failed fetch. When one import fails, the loader may already have fetched other modules of the graph. It keeps those that loaded, and a later import uses them without a second fetch.
- Honor the fetch `CancellationToken`. It fires when `JsRuntime.AbortToken` does, and the load then throws `OperationCanceledException`.
- Apply specifier rules in `IModuleHost.Resolve`; the engine has none of its own. A null result is a `TypeError`. Page sessions resolve through the document's import maps, which inline `<script type="importmap">` elements supply. There, a bare specifier that no rule maps is a `TypeError` and is not fetched.
- `import.meta.resolve(specifier)` uses the same resolver and import maps as `import()`. It resolves relative paths against the defining module and returns the absolute URL without fetching it. If resolution fails, it throws `TypeError` synchronously.
- Use each `JsRuntime` on one thread at a time. Separate runtimes can run on separate threads, as page workers do. Cancel `AbortToken` from any thread to stop running script.
- The thread may change between calls, but not during one. `WithActiveVm` throws `InvalidOperationException` when a thread enters while another thread is inside the same runtime, or inside a runtime that shares its event loop through `JoinEventLoop`. Work that finishes on another thread must queue a job with `Realm.Microtasks.Enqueue`, which any thread may call, and let the runtime's thread run it. Hold `EnterScriptThread()` across a host pump that waits on other threads. `RunOnDedicatedThread` runs code on a thread with a larger stack in place of the waiting caller. Script the caller is running stays running on that thread, with the same running realm and execution context stack.
- Set `CanBlock` only for an agent that may block its thread, such as a worker. A page's main agent must not block. Page workers leave it unset, so `Atomics.wait` throws there too.
- Set `EnqueueTimeoutJob` to run positive finite `Atomics.waitAsync` timeouts on the host's event loop.
- Supply the IANA time zone data that `TimeZoneInfo` reads. Temporal sees only the zones that the host has.
- Call `DisableInlineCache` in the constructor of a `JsObject` subclass that overrides string-keyed property lookup (`GetOwnPropertyDescriptor`, `Get` or `HasOwn`). Named reads otherwise use the object's stored properties and skip the override. A subclass whose override only adds names, and never a name that a stored or inherited property has, can call `ExposeOnlyUnshadowedNames` instead and keep cached reads.

## Next work

- Complete decorators ([#138](https://github.com/voltern-org/starling/issues/138)): replacement values, `addInitializer`, `context.access` and `context.metadata`.
- Add a module type with a source-phase form, such as WebAssembly.
