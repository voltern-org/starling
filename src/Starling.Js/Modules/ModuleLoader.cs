using Starling.Js.Bytecode;
using Starling.Js.Intrinsics;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.Js.Modules;

/// <summary>
/// ES2024 §16.2.1 module loader: resolves specifiers, fetches + compiles source
/// text, links the dependency graph depth-first (with cycle handling), and
/// evaluates modules in dependency order.
/// </summary>
/// <remarks>
/// <para>
/// A loader belongs to the thread that owns its runtime. Loading a graph
/// follows ECMA-262 LoadRequestedModules and HTML "fetch the descendants of a
/// module script": the host fetch of each statically imported module starts as
/// soon as its importer is parsed, and the fetches run on other threads. A
/// finished fetch waits until the host's event loop calls
/// <see cref="RunCompletedFetches"/>, which parses the module and starts the
/// fetches it needs. Once nothing in a graph is left to fetch, the same task
/// links and evaluates it, so a dynamic <c>import()</c> settles from that task.
/// <see cref="LoadAndEvaluate"/> instead drives the loads on its own thread,
/// for a host that pumps no event loop.
/// </para>
/// <para>
/// The loader is host-agnostic: a <see cref="IModuleHost"/> supplies specifier
/// resolution and source fetching, so the engine can plug in its file:// + http
/// fetch mechanism while tests use an in-memory map.
/// </para>
/// <para>
/// Live bindings are realised by sharing <see cref="Cell"/>s between modules
/// (see <see cref="ModuleRecord"/>). Linking allocates one cell per local
/// binding of each module; an imported name reuses the exporting module's cell.
/// </para>
/// <para>
/// <b>Top-level await.</b> A module whose body uses top-level
/// <c>await</c> (or that imports such a module) evaluates asynchronously: its
/// body is an <see cref="JsFunctionKind.Async"/> function that suspends on each
/// <c>await</c> and returns a Promise. <see cref="Evaluate"/> waits for a
/// module's async dependencies before running its body and propagates rejections
/// as <see cref="ModuleRecord.EvaluationError"/>. <see cref="LoadAndEvaluate"/>
/// drives <see cref="MicrotaskQueue.DrainAll"/> to quiescence so the root settles
/// synchronously from the host's perspective. Non-TLA graphs keep the
/// synchronous fast path unchanged. <see cref="EvaluateToPromise"/> is the
/// reusable "evaluate to a Promise" entry that dynamic <c>import()</c>
/// builds on. <c>import.meta</c> is populated by the loader on demand.
/// </para>
/// </remarks>
public sealed partial class ModuleLoader
{
    private readonly JsRuntime _runtime;
    private readonly IModuleHost _host;
    private readonly Dictionary<ModuleKey, ModuleRecord> _registry = new();

    internal IModuleHost Host => _host;

    /// <summary>True when every <c>import()</c> rejects with <c>TypeError</c>, as [HTML]
    /// HostLoadImportedModule requires in a service worker. Static imports still load.</summary>
    public bool RejectsDynamicImport { get; init; }

    public ModuleLoader(JsRuntime runtime, IModuleHost host)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        // wp:M3-03c — publish ourselves on the realm so the VM's DynamicImport /
        // LoadImportMeta opcodes can reach the loader (specifier resolution +
        // module registry) without threading a reference through every frame.
        _runtime.Realm.ModuleLoader = this;
    }

    /// <summary>Resolve, load, link and evaluate the module at
    /// <paramref name="specifier"/> (resolved relative to
    /// <paramref name="referrer"/>). Returns the evaluated record. Re-entrant:
    /// an already-evaluated module is returned from the registry without
    /// re-running.</summary>
    /// <exception cref="OperationCanceledException">The runtime's abort token
    /// was cancelled while a fetch was in flight.</exception>
    public ModuleRecord LoadAndEvaluate(string specifier, string? referrer = null)
    {
        var loaded = false;
        var load = StartLoad(new ModuleKey(ResolveOrThrow(specifier, referrer), ModuleType.JavaScript),
            withDependencies: true, hostDefined: null, _ => loaded = true);
        DriveUntil(() => loaded);
        var record = Walk(load);
        Link(record);

        // Evaluate, then run jobs and the fetches of dynamic imports until
        // nothing is left, so an async root settles from the host's point of view.
        EvaluateToPromise(record);
        var microtasks = _runtime.Realm.Microtasks;
        DriveUntil(() =>
        {
            microtasks.DrainAll();
            return microtasks.PendingCount == 0 && _inFlight.Count == 0 && !HasCompletedFetches;
        });

        // Surface a top-level-await rejection / synchronous throw as the module
        // graph's evaluation error (matching the synchronous contract).
        if (record.EvaluationError is not null)
        {
            throw record.EvaluationError;
        }

        return record;
    }

    /// <summary>wp:M3-03b — reusable "evaluate this module to a Promise" entry.
    /// Links must have completed. Returns a <see cref="JsPromise"/> that settles
    /// when the module's whole subtree (dependencies + own body) has finished
    /// evaluating; rejection carries the evaluation error. Dynamic <c>import()</c>
    /// (wp:M3-03c) calls this to obtain the promise it resolves to the module's
    /// namespace. The returned promise is never null — a synchronous graph yields
    /// an already-settled promise.</summary>
    internal JsPromise EvaluateToPromise(ModuleRecord record)
    {
        var realm = _runtime.Realm;
        var promise = Evaluate(record);
        if (promise is not null)
        {
            return promise;
        }

        // Fully synchronous subtree: produce an already-settled promise so
        // callers (import()) get a uniform shape.
        var settled = new JsPromise(realm.PromisePrototype);
        if (record.EvaluationError is not null)
        {
            PromiseCtor.Reject(realm, settled, record.EvaluationError.Value);
        }
        else
        {
            PromiseCtor.Resolve(realm, settled, JsValue.Undefined);
        }

        return settled;
    }

    // -----------------------------------------------------------------------
    // wp:M3-03c — dynamic import() + import.meta
    // -----------------------------------------------------------------------

    /// <summary>wp:M3-03c — §13.3.10.2 HostLoadImportedModule + §16.2.1.8
    /// ContinueDynamicImport. Resolve <paramref name="specifierValue"/> (string-
    /// coerced) relative to <paramref name="referrer"/>, load + link the graph,
    /// evaluate it (waiting
    /// for any top-level await to settle), and return a <see cref="JsPromise"/>
    /// that fulfils with the module's namespace object or rejects with the first
    /// resolve/fetch/link/evaluation error. Never throws synchronously — every
    /// failure path becomes a rejected promise, matching the spec's
    /// "import() always returns a promise" contract.
    /// <para>The <c>with</c> object of <paramref name="options"/> gives the
    /// import attributes. The defer phase evaluates only the top-level-await
    /// modules of the graph and fulfils with the deferred namespace.</para></summary>
    internal JsPromise ImportDynamic(JsValue specifierValue, JsValue options, Ast.ImportPhase phase, string? referrer)
    {
        var realm = _runtime.Realm;
        var result = new JsPromise(realm.PromisePrototype);
        if (RejectsDynamicImport)
        {
            PromiseCtor.Reject(realm, result, realm.NewTypeError("import() is not allowed in this global."));
            return result;
        }

        ModuleKey key;
        try
        {
            // ToString(specifier) and the options checks reject the promise;
            // they never throw synchronously.
            var specifier = AbstractOperations.ToStringJs(realm.ActiveVm, specifierValue);
            var type = ReadImportAttributesType(options);
            key = new ModuleKey(ResolveOrThrow(specifier, referrer), type);
        }
        catch (JsThrow ex)
        {
            PromiseCtor.Reject(realm, result, ex.Value);
            return result;
        }

        // GetModuleSource runs before the module's dependencies load.
        StartLoad(key, withDependencies: phase != Ast.ImportPhase.Source, hostDefined: null, load =>
        {
            // A module body that imports a graph already in the map must not
            // evaluate it inside the evaluation walk that runs that body: the
            // walk has not reached those modules yet. A host finishes loading
            // later, so continue after the walk.
            if (_evaluationDepth > 0)
            {
                realm.Microtasks.Enqueue(() => ContinueDynamicImport(load, phase, result));
            }
            else
            {
                ContinueDynamicImport(load, phase, result);
            }
        });
        return result;
    }

    /// <summary>§16.2.1.9 ContinueDynamicImport, once nothing in the graph is
    /// left to fetch: link and evaluate it, then settle <paramref name="result"/>
    /// with its namespace or the first error in import order.</summary>
    private void ContinueDynamicImport(GraphLoad load, Ast.ImportPhase phase, JsPromise result)
    {
        var realm = _runtime.Realm;
        ModuleRecord record;
        JsPromise evalPromise;
        try
        {
            if (phase == Ast.ImportPhase.Source)
            {
                var source = SourceCell(LoadFromGraph(load, load.Root));
                PromiseCtor.Resolve(realm, result, source.Value);
                return;
            }

            record = Walk(load);
            Link(record);
            evalPromise = phase == Ast.ImportPhase.Defer
                ? EvaluateAsynchronousDependencies(record)
                : EvaluateToPromise(record);
        }
        catch (JsThrow ex)
        {
            PromiseCtor.Reject(realm, result, ex.Value);
            return;
        }
        catch (Parse.JsParseException ex)
        {
            // A target module that fails to parse (including module-goal early
            // errors, §16.2.1.6) rejects the import() promise with a SyntaxError.
            PromiseCtor.Reject(realm, result, realm.NewSyntaxError(ex.Message));
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // HTML: a module the host failed to fetch rejects with a TypeError.
            PromiseCtor.Reject(realm, result, realm.NewTypeError($"Failed to fetch module: {ex.Message}"));
            return;
        }

        // Fulfil with the namespace once the subtree (incl. any top-level
        // await) settles; reject with its error.
        var onFulfill = new JsNativeFunction("", (_, _) =>
        {
            try
            {
                var ns = phase == Ast.ImportPhase.Defer
                    ? GetOrBuildDeferredNamespace(record)
                    : GetOrBuildNamespace(record);
                PromiseCtor.Resolve(realm, result, JsValue.Object(ns));
            }
            catch (JsThrow ex)
            {
                PromiseCtor.Reject(realm, result, ex.Value);
            }
            return JsValue.Undefined;
        }, isConstructor: false);
        var onReject = new JsNativeFunction("", (_, args) =>
        {
            PromiseCtor.Reject(realm, result, args.Length > 0 ? args[0] : JsValue.Undefined);
            return JsValue.Undefined;
        }, isConstructor: false);
        // PerformPromiseThen, so a replaced Promise.prototype.then is never called.
        PromiseCtor.PerformPromiseThen(realm, evalPromise, JsValue.Object(onFulfill), JsValue.Object(onReject),
            PromiseCtor.NewPromiseCapability(realm));
    }

    /// <summary>The evaluation that <c>import.defer()</c> waits for: only the
    /// top-level-await modules of the graph, all at once.</summary>
    private JsPromise EvaluateAsynchronousDependencies(ModuleRecord record)
    {
        var realm = _runtime.Realm;
        var promises = new List<JsPromise>();
        foreach (var m in GatherAsynchronousTransitiveDependencies(record, new HashSet<ModuleRecord>()))
        {
            // Evaluate returns a rejected promise rather than throwing, so a
            // failed branch does not stop the later ones from starting.
            try
            {
                promises.Add(EvaluateToPromise(m));
            }
            catch (JsThrow ex)
            {
                var rejected = new JsPromise(realm.PromisePrototype);
                PromiseCtor.Reject(realm, rejected, ex.Value);
                promises.Add(rejected);
            }
        }

        var all = new JsPromise(realm.PromisePrototype);
        WhenAll(promises,
            onFulfilled: () => PromiseCtor.Resolve(realm, all, JsValue.Undefined),
            onRejected: reason => PromiseCtor.Reject(realm, all, reason));
        return all;
    }

    /// <summary>wp:M3-03c — return the running module's <c>import.meta</c> object
    /// given its resolved URL (the chunk name the VM carries). Looks the record
    /// up in the registry; returns null when no module is registered under that
    /// URL (i.e. the code is a classic script, where <c>import.meta</c> is a
    /// SyntaxError — the VM surfaces that).</summary>
    internal JsObject? ResolveMetaForUrl(string? url)
    {
        if (url is null)
        {
            return null;
        }

        return _registry.TryGetValue(new ModuleKey(url, ModuleType.JavaScript), out var record)
            ? GetOrBuildMeta(record)
            : null;
    }

    // HTML HostGetImportMetaProperties: a detached resolve function still uses
    // its defining module, even if script replaces import.meta.url.
    private JsObject GetOrBuildMeta(ModuleRecord record)
    {
        if (record.Meta is not null)
        {
            return record.Meta;
        }

        var realm = _runtime.Realm;
        var meta = realm.NewOrdinaryObject();
        meta.Set("url", JsValue.String(record.Url));
        meta.Set("resolve", JsValue.Object(new JsNativeFunction(realm, "resolve", 1, (_, args) =>
        {
            var specifier = AbstractOperations.ToStringJs(realm.ActiveVm, args.Length == 0 ? JsValue.Undefined : args[0]);
            return JsValue.String(ResolveOrThrow(specifier, record.Url));
        }, isConstructor: false)));
        record.Meta = meta;
        return meta;
    }

    // -----------------------------------------------------------------------
    // Phase 1 — load + parse + compile the whole graph (§16.2.1.5.1 step graph)
    // -----------------------------------------------------------------------

    /// <summary>The root of a load whose fetches have all finished, after
    /// visiting every module it depends on. Throws the failure of the first
    /// module in import order that could not be fetched, parsed or resolved.</summary>
    private ModuleRecord Walk(GraphLoad load)
    {
        var record = LoadFromGraph(load, load.Root);
        LoadDependencies(load, record, new HashSet<ModuleRecord>());
        return record;
    }

    /// <summary>Visit every module that <paramref name="record"/> depends on,
    /// transitively. A module that has started linking already has its whole
    /// graph loaded. An unlinked module in the registry may have been loaded
    /// without its dependencies (a source phase import), so the walk continues
    /// through it.</summary>
    private void LoadDependencies(GraphLoad load, ModuleRecord record, HashSet<ModuleRecord> visited)
    {
        if (record.Status != ModuleStatus.Unlinked || !visited.Add(record))
        {
            return;
        }

        foreach (var dep in record.RequestedModules)
        {
            var module = LoadFromGraph(load, new ModuleKey(ResolveOrThrow(dep.Specifier, record.Url), ModuleTypeFor(dep.Attributes)));

            // A source phase import needs the module itself, not its graph.
            if (dep.Phase != Ast.ImportPhase.Source)
            {
                LoadDependencies(load, module, visited);
            }
        }
    }

    private ModuleRecord LoadFromGraph(GraphLoad load, ModuleKey key)
    {
        if (_registry.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (load.Failures.TryGetValue(key, out var failure))
        {
            failure.Throw();
        }

        throw FetchFailed(key.Url);
    }

    /// <summary>Fetches, parses and registers the JavaScript module at the
    /// absolute <paramref name="url"/> without its dependencies, and does not
    /// link or evaluate it, so a later import reuses the record (HTML
    /// §8.1.4.2 "fetch a modulepreload module script graph"). The URL bypasses
    /// the import map. Returns false when the fetch or the parse fails; a
    /// failed parse is not registered. The host should serve the module at
    /// once, such as from a source it primed. Otherwise this returns false
    /// without waiting, and the module registers when
    /// <see cref="RunCompletedFetches"/> takes up its fetch.</summary>
    public bool Preload(string url) => Preload(url, ModuleType.JavaScript);

    /// <summary>Preload a module using the same URL and type key as a later
    /// import. Returns false if its source is unavailable, the type is not
    /// supported by the host, or parsing fails.</summary>
    public bool Preload(string url, ModuleType type)
    {
        if (type == ModuleType.Css && CssModuleFactory is null)
        {
            return false;
        }

        var loaded = false;
        var load = StartLoad(new ModuleKey(url, type), withDependencies: false, hostDefined: null, _ => loaded = true);
        if (!loaded)
        {
            // A fetch that finished at once waits to be taken up.
            RunCompletedFetches();
        }

        if (!loaded)
        {
            return false;
        }

        try
        {
            LoadFromGraph(load, load.Root);
            return true;
        }
        catch (Exception ex) when (ex is JsThrow or Parse.JsParseException)
        {
            return false;
        }
    }

    /// <summary>Builds the unregistered record of <paramref name="key"/> from
    /// what the host returned. Content that is unavailable, or not of the
    /// kind the module type needs, is a failed fetch.</summary>
    private ModuleRecord CreateModule(ModuleKey key, ModuleContent content) => (key.Type, content) switch
    {
        (ModuleType.JavaScript, ModuleContent.HostSource source) => CreateHostSourceModule(key.Url, source.ClassName),
        (ModuleType.JavaScript, ModuleContent.Script script) => CreateSourceTextModule(key.Url, TakeCompiled(key.Url, script.Compile)),
        (ModuleType.Json, ModuleContent.Text text) => CreateDefaultExportModule(key.Url, JsonObj.ParseText(_runtime.Realm, text.Source)),
        (ModuleType.Text, ModuleContent.Text text) => CreateDefaultExportModule(key.Url, JsValue.String(text.Source)),
        (ModuleType.Bytes, ModuleContent.Bytes bytes) => CreateDefaultExportModule(key.Url, JsValue.Object(
            Uint8ArrayBase64.CreateImmutable(_runtime.Realm, bytes.Data))),
        (ModuleType.Css, ModuleContent.Text text) => CreateDefaultExportModule(key.Url, CssModuleFactory!(text.Source)),
        _ => throw FetchFailed(key.Url),
    };

    /// <summary>A module record from code that <see cref="BackgroundCompile.Module"/>
    /// parsed under the Module goal (§16.2.1.6): module code is strict and an
    /// implicit [+Await] context at top level, and the Module-specific early
    /// errors (duplicate exports, escaped reserved words in import/export,
    /// unresolvable exports, top-level new.target/super, …) ran there.</summary>
    /// <exception cref="Parse.JsParseException">The module does not parse;
    /// <see cref="Parse.JsParseException.SourceUrl"/> names it.</exception>
    private static ModuleCompilation TakeCompiled(string url, PendingCompile<ModuleCompilation> compile)
    {
        try
        {
            return compile.Take();
        }
        catch (Parse.JsParseException ex) when (ex.SourceUrl is null)
        {
            throw new Parse.JsParseException(ex.Reason, ex.Position)
            {
                IsNestingLimit = ex.IsNestingLimit,
                SourceUrl = url,
            };
        }
    }

    private ModuleRecord CreateSourceTextModule(string url, ModuleCompilation compiled)
    {
        var record = new ModuleRecord(
            url, compiled.Chunk, compiled.Imports, compiled.Exports, compiled.RequestedModules)
        {
            HasTopLevelAwait = compiled.HasTopLevelAwait,
        };
        // Stash the binding order on the record via a side table so Link can
        // wire upvalue cells in slot order.
        _bindingOrders[record] = compiled.BindingOrder;
        _initializers[record] = compiled;
        return record;
    }

    private JsThrow FetchFailed(string url)
        => new(_runtime.Realm.NewError(_runtime.Realm.TypeErrorPrototype, $"Failed to fetch module: {url}"));

    private ModuleRecord CreateHostSourceModule(string url, string className)
    {
        var compiled = JsCompiler.CompileModule(new JsParser("").ParseModule(), url);
        var record = new ModuleRecord(url, compiled.Chunk, compiled.Imports, compiled.Exports, compiled.RequestedModules)
        {
            ModuleSource = new Cell(JsValue.Object(AbstractModuleSource.CreateSource(_runtime.Realm, className))),
        };
        _bindingOrders[record] = compiled.BindingOrder;
        return record;
    }

    /// <summary>CreateDefaultExportSyntheticModule: a module whose only export
    /// is <c>default</c>, bound to <paramref name="value"/>. JSON, text and
    /// bytes modules are built this way.</summary>
    private ModuleRecord CreateDefaultExportModule(string url, JsValue value)
    {
        var compiled = JsCompiler.CompileModule(new JsParser("").ParseModule(), url);
        var record = new ModuleRecord(url, compiled.Chunk, Array.Empty<ModuleImportEntry>(),
            new[] { new ModuleExportEntry("default", null, null, JsCompiler.DefaultBindingName) },
            Array.Empty<ModuleRequest>());
        record.LocalBindings[JsCompiler.DefaultBindingName] = new Cell(value);
        _bindingOrders[record] = new[] { new ModuleBindingSlot(JsCompiler.DefaultBindingName, false, null) };
        return record;
    }

    private readonly Dictionary<ModuleRecord, IReadOnlyList<ModuleBindingSlot>> _bindingOrders = new();

    /// <summary>The compiled function-declaration initializer of each source
    /// text module, until <see cref="Link"/> runs it.</summary>
    private readonly Dictionary<ModuleRecord, ModuleCompilation> _initializers = new();

    // -----------------------------------------------------------------------
    // Phase 2 — link (§16.2.1.5.2 Link): allocate cells, resolve imports,
    // instantiate closures. Depth-first with cycle handling via [[Status]].
    // -----------------------------------------------------------------------

    private void Link(ModuleRecord record)
    {
        var stack = new List<ModuleRecord>();
        try
        {
            InnerModuleLinking(record, stack);
        }
        catch (JsThrow)
        {
            // A failed Link returns every module it left in Linking to Unlinked
            // (§16.2.1.5.1 Link step 4), so a later import links again and
            // throws the same error instead of evaluating a half-linked body.
            foreach (var m in stack)
            {
                if (m.Status == ModuleStatus.Linking)
                {
                    m.Status = ModuleStatus.Unlinked;
                }
            }

            throw;
        }
    }

    private void InnerModuleLinking(ModuleRecord record, List<ModuleRecord> stack)
    {
        if (record.Status is ModuleStatus.Linked or ModuleStatus.Evaluating or ModuleStatus.Evaluated)
        {
            return;
        }

        if (record.Status == ModuleStatus.Linking)
        {
            return; // already on the stack (cycle) — its cells exist; defer wiring is done below
        }

        record.Status = ModuleStatus.Linking;
        stack.Add(record);

        // Allocate one live-binding cell per local declaration so importers can
        // alias them even while a cycle is mid-link.
        EnsureLocalCells(record);

        // Link dependencies first (depth-first) so their export cells exist.
        foreach (var dep in record.RequestedModules)
        {
            if (dep.Phase != Ast.ImportPhase.Source)
            {
                InnerModuleLinking(Resolve(dep, record.Url), stack);
            }
        }

        // Build the upvalue table for the body in BindingOrder slot order.
        var order = _bindingOrders[record];
        var upvalues = new JsValue[order.Count];
        for (var i = 0; i < order.Count; i++)
        {
            var slot = order[i];
            Cell cell = slot.IsImport
                ? ResolveImportCell(record, slot.Import!)
                : record.LocalBindings[slot.Name];
            upvalues[i] = JsValue.Object(cell);
        }

        record.Instance = new JsFunction(record.Url, record.Body, arityDeclared: 0, upvalues)
        {
            // wp:M3-03b — a top-level-await module body is, runtime-wise, an async
            // function body: invoking it routes through StartAsyncBody, suspends
            // at each await, and returns a Promise. Non-TLA modules stay Normal
            // and keep the synchronous evaluation contract.
            Kind = record.HasTopLevelAwait ? JsFunctionKind.Async : JsFunctionKind.Normal,
        };

        // §16.2.1.5.2 Link step 9 — after wiring, every name the module exports
        // must resolve unambiguously (ResolveExport ≠ null / ≠ "ambiguous").
        // This catches re-export errors (`export { x } from` a module that does
        // not export x, a `default` requested through `export *`, and circular
        // indirect re-exports) at link time as a SyntaxError, BEFORE evaluation.
        ValidateModuleExports(record);

        if (_initializers.Remove(record, out var compiled))
        {
            var bindings = new JsValue[compiled.InitializerBindings.Count];
            for (var i = 0; i < bindings.Length; i++)
            {
                bindings[i] = upvalues[compiled.InitializerBindings[i]];
            }

            var initializer = new JsFunction(record.Url, compiled.Initializer, arityDeclared: 0, bindings);
            (_runtime.Realm.ActiveVm ?? new JsVm(_runtime)).CallFunction(initializer, JsValue.Undefined, Array.Empty<JsValue>());
        }

        record.Status = ModuleStatus.Linked;
    }

    /// <summary>§16.2.1.5.3 — distinguished result for a name reachable through
    /// two star edges bound to different cells. Callers treat it as a link-time
    /// SyntaxError at the site that REQUESTS the name (a bare `export *`
    /// carrying an ambiguity is legal until someone asks for it).</summary>
    private static readonly Cell AmbiguousExport = new(JsValue.Undefined);

    /// <summary>§16.2.1.5.2 Link — validate that each name this module exports
    /// (excluding pure local declarations, which trivially resolve) resolves to a
    /// binding. An unresolvable re-export is a link-time SyntaxError.</summary>
    private void ValidateModuleExports(ModuleRecord record)
    {
        foreach (var e in record.ExportEntries)
        {
            // Only indirect (`export { x } from`) and named-star
            // (`export * as ns`) entries can fail to resolve; a local export or a
            // bare `export *` either has a cell or contributes no single name.
            if (e.IsLocal || e.ModuleRequest?.Phase == Ast.ImportPhase.Source)
            {
                continue;
            }

            if (e.IsStar && e.ExportName is null)
            {
                continue; // bare `export *` — per-name checked lazily
            }

            // Indirect re-export: the imported name must resolve in the target.
            if (!e.IsStar && e.ImportName is not null && e.ModuleRequest is not null)
            {
                var dep = Resolve(e.ModuleRequest, record.Url);
                var cell = ResolveExportCell(dep, e.ImportName, new HashSet<string>(StringComparer.Ordinal));
                if (cell is null)
                {
                    throw new JsThrow(_runtime.Realm.NewSyntaxError(
                        $"The requested module '{e.ModuleRequest.Specifier}' does not provide an export named '{e.ImportName}'"));
                }

                if (ReferenceEquals(cell, AmbiguousExport))
                {
                    throw new JsThrow(_runtime.Realm.NewSyntaxError(
                        $"The export '{e.ImportName}' from '{e.ModuleRequest.Specifier}' is ambiguous (multiple star re-exports provide it)"));
                }
            }
        }
    }

    private Cell SourceCell(ModuleRecord module) => module.ModuleSource
        ?? throw new JsThrow(_runtime.Realm.NewSyntaxError($"Module '{module.Url}' has no source phase representation"));

    /// <summary>§16.2.1.5.3-style ResolveExport, reduced to cell resolution: find
    /// the <see cref="Cell"/> that backs <paramref name="entry"/>'s imported name
    /// in the exporting module (following indirect/star re-exports).</summary>
    private Cell ResolveImportCell(ModuleRecord importer, ModuleImportEntry entry)
    {
        var target = Resolve(entry.ModuleRequest, importer.Url);
        if (entry.ModuleRequest.Phase == Ast.ImportPhase.Source)
        {
            return SourceCell(target);
        }

        // Ensure the target's cells exist (it may be later in link order under a
        // cycle); allocating here is idempotent with EnsureLocalCells.
        EnsureLocalCells(target);

        if (entry.IsNamespace)
        {
            return entry.ModuleRequest.Phase == Ast.ImportPhase.Defer
                ? DeferredNamespaceCell(target)
                : NamespaceCell(target);
        }

        var cell = ResolveExportCell(target, entry.ImportName, new HashSet<string>(StringComparer.Ordinal));
        if (cell is not null && ReferenceEquals(cell, AmbiguousExport))
        {
            throw new JsThrow(_runtime.Realm.NewSyntaxError(
                $"The export '{entry.ImportName}' from '{entry.ModuleRequest.Specifier}' is ambiguous (multiple star re-exports provide it)"));
        }

        return cell ?? throw new JsThrow(_runtime.Realm.NewSyntaxError(
            $"The requested module '{entry.ModuleRequest.Specifier}' does not provide an export named '{entry.ImportName}'"));
    }

    /// <summary>Resolve the cell backing exported <paramref name="exportName"/> in
    /// <paramref name="module"/>, following indirect and star re-exports.</summary>
    private Cell? ResolveExportCell(ModuleRecord module, string exportName, HashSet<string> seen)
    {
        if (!seen.Add(module.Url + "\0" + exportName))
        {
            return null; // cycle in re-exports
        }

        // 1) Local export (export const/function/class, export { x }).
        foreach (var e in module.ExportEntries)
        {
            if (e.IsLocal && e.ExportName == exportName && e.LocalName is not null)
            {
                EnsureLocalCells(module);
                if (module.LocalBindings.TryGetValue(e.LocalName, out var local))
                {
                    return local;
                }
            }
        }

        // 2) Indirect re-export (export { x } from "..."; export { x as y } from).
        foreach (var e in module.ExportEntries)
        {
            if (e.IsStar && e.ExportName == exportName && e.ModuleRequest is not null)
            {
                // `export { ns }` of `import defer * as ns` keeps the defer phase.
                var target = Resolve(e.ModuleRequest, module.Url);
                return e.ModuleRequest.Phase == Ast.ImportPhase.Defer
                    ? DeferredNamespaceCell(target)
                    : NamespaceCell(target);
            }

            if (!e.IsLocal && !e.IsStar && e.ExportName == exportName && e.ImportName is not null)
            {
                var dep = Resolve(e.ModuleRequest!, module.Url);
                if (e.ModuleRequest!.Phase == Ast.ImportPhase.Source)
                {
                    return SourceCell(dep);
                }

                var c = ResolveExportCell(dep, e.ImportName, seen);
                if (c is not null)
                {
                    return c;
                }
            }
        }

        // 3) Star re-export (export * from "..."). Search each star target for
        //    the name (named star re-exports — export * as ns — bind a namespace
        //    and are handled as a local export above once built). §16.2.1.5.3 —
        //    `export *` never re-exports the `default` name, so a request for
        //    `default` must NOT be satisfied through a star edge; and two star
        //    edges resolving the SAME name to DIFFERENT bindings make the
        //    export AMBIGUOUS (a link-time SyntaxError at the requesting site).
        if (exportName != "default")
        {
            Cell? found = null;
            foreach (var e in module.ExportEntries)
            {
                if (!e.IsLocal && e.IsStar && e.ExportName is null)
                {
                    var dep = Resolve(e.ModuleRequest!, module.Url);
                    var c = ResolveExportCell(dep, exportName, seen);
                    if (c is null)
                    {
                        continue;
                    }

                    if (ReferenceEquals(c, AmbiguousExport))
                    {
                        return AmbiguousExport;
                    }

                    if (found is not null && !ReferenceEquals(found, c))
                    {
                        return AmbiguousExport;
                    }

                    found = c;
                }
            }

            return found;
        }

        return null;
    }

    // -----------------------------------------------------------------------
    // Phase 3 — evaluate (§16.2.1.5.4): depth-first, idempotent, cycle-safe.
    // -----------------------------------------------------------------------

    /// <summary>§16.2.1.5.4 Evaluate, extended for async (top-level-await)
    /// modules (wp:M3-03b) and async <em>cycles</em> (wp:M3-03d). Returns
    /// <c>null</c> when the module's whole subtree evaluated synchronously (no
    /// async settling needed — the historical contract for non-TLA graphs).
    /// Returns a <see cref="JsPromise"/> when the module (or a dependency, or its
    /// strongly connected component) is async: that promise settles once the
    /// body — and, for an async cycle, the cycle root — has finished, and is
    /// stored on <see cref="ModuleRecord.EvaluationPromise"/> so the result is
    /// idempotent and importers can chain on it.</summary>
    /// <remarks>
    /// This is the public-facing idempotent entry. The real depth-first walk
    /// lives in <see cref="InnerEvaluate"/>.
    /// </remarks>
    private JsPromise? Evaluate(ModuleRecord record)
    {
        if (record.Status is ModuleStatus.Evaluating or ModuleStatus.Evaluated)
        {
            // Re-entrant (idempotent or cycle back-edge). For a synchronous
            // module that already errored, preserve the throwing contract.
            if (record.EvaluationError is not null && record.EvaluationPromise is null)
            {
                throw record.EvaluationError;
            }

            return record.EvaluationPromise;
        }

        // Drive the SCC-aware depth-first evaluation. A fresh stack per
        // top-level Evaluate call; the DFS counter only needs to be monotonic
        // within one walk.
        var stack = new List<ModuleRecord>();
        _evaluationDepth++;
        try
        {
            InnerEvaluate(record, stack);
        }
        catch (JsThrow ex)
        {
            // Evaluate step 10: every module still on the stack failed with
            // this error, including cycle members whose root never finished.
            foreach (var m in stack)
            {
                m.EvaluationError ??= ex;
                m.Status = ModuleStatus.Evaluated;
                m.OnEvalStack = false;
                _forwardDeps.Remove(m);
            }

            throw;
        }
        finally
        {
            _evaluationDepth--;
        }

        return record.EvaluationPromise;
    }

    /// <summary>Monotonic discovery counter for the evaluation DFS (§16.2.1.5.4
    /// <c>index</c>). Reset implicitly per top-level <see cref="Evaluate"/> walk
    /// is unnecessary — it only has to be strictly increasing within a walk.</summary>
    private int _dfsCounter;

    /// <summary>Transient per-module collection of <em>forward</em> async
    /// dependency promises discovered during the DFS: promises of already-settled-
    /// or-settling dependency SCCs that this module must wait on before its body
    /// runs, plus the promises of members of its own cycle that were already
    /// asynchronous when it reached them.</summary>
    private readonly Dictionary<ModuleRecord, List<JsPromise>> _forwardDeps = new();

    /// <summary>The number of <see cref="Evaluate"/> walks running on the
    /// stack.</summary>
    private int _evaluationDepth;

    /// <summary>§16.2.1.5.4 InnerModuleEvaluation — the SCC-aware DFS. Visits a
    /// module, recurses into dependencies maintaining Tarjan low-link indices,
    /// and when the module is the root of a strongly connected component
    /// (<c>DfsAncestorIndex == DfsIndex</c>) pops the whole component.
    /// </summary>
    private void InnerEvaluate(ModuleRecord module, List<ModuleRecord> stack)
    {
        module.Status = ModuleStatus.Evaluating;
        module.DfsIndex = module.DfsAncestorIndex = _dfsCounter++;
        module.OnEvalStack = true;
        stack.Add(module);
        _forwardDeps[module] = new List<JsPromise>();

        foreach (var depSpec in module.RequestedModules)
        {
            if (depSpec.Phase == Ast.ImportPhase.Source)
            {
                continue;
            }

            var required = Resolve(depSpec, module.Url);
            if (depSpec.Phase == Ast.ImportPhase.Defer)
            {
                // A deferred import runs only the asynchronous modules of its
                // graph now; the rest runs when the namespace is first used.
                foreach (var dep in GatherAsynchronousTransitiveDependencies(required, new HashSet<ModuleRecord>()))
                {
                    VisitEvaluationDependency(module, dep, stack);
                }
            }
            else
            {
                VisitEvaluationDependency(module, required, stack);
            }
        }

        // InnerModuleEvaluation steps 12-13: a module waits only for its own
        // asynchronous dependencies. Without any, a synchronous body runs now,
        // in DFS post-order, even inside a cycle whose other members await.
        var pending = _forwardDeps[module];
        _forwardDeps.Remove(module);
        if (pending.Count > 0 || module.HasTopLevelAwait)
        {
            var own = new JsPromise(_runtime.Realm.PromisePrototype);
            module.AsyncEvaluation = true;
            module.EvaluationPromise = own;
            WhenAll(pending,
                onFulfilled: () => ExecuteAsyncModule(module, own),
                onRejected: reason => FailAsyncModule(module, reason, own));
        }
        else
        {
            var vm = _runtime.Realm.ActiveVm ?? new JsVm(_runtime);
            vm.CallFunction(module.Instance!, JsValue.Undefined, Array.Empty<JsValue>());
        }

        // SCC root? Pop the component (everything pushed at or after this module).
        if (module.DfsAncestorIndex == module.DfsIndex)
        {
            // Steps 14-16: every member stays evaluating until the whole
            // component has run, so a deferred namespace of a member cannot
            // evaluate it early. The root depends on every member, so it is
            // asynchronous when any member is, and importers outside the
            // component wait for the root ([[CycleRoot]]).
            ModuleRecord popped;
            do
            {
                popped = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                popped.OnEvalStack = false;
                popped.Status = ModuleStatus.Evaluated;
                if (module.AsyncEvaluation)
                {
                    popped.EvaluationPromise = module.EvaluationPromise;
                }
            }
            while (!ReferenceEquals(popped, module));
        }
    }

    /// <summary>One required module of InnerModuleEvaluation: recurse into it,
    /// or record it as a finished component that <paramref name="module"/>
    /// waits on.</summary>
    private void VisitEvaluationDependency(ModuleRecord module, ModuleRecord dep, List<ModuleRecord> stack)
    {
        if (dep.Status is ModuleStatus.Linked or ModuleStatus.Linking)
        {
            // Tree edge — not yet visited in evaluation. Recurse, then take
            // the low-link of the subtree.
            try
            {
                InnerEvaluate(dep, stack);
            }
            catch (JsThrow ex)
            {
                // A synchronous dependency threw during its DFS. Mirror the
                // historical synchronous contract: adopt the error and rethrow
                // so an outer synchronous caller surfaces it immediately.
                module.EvaluationError = ex;
                module.Status = ModuleStatus.Evaluated;
                module.OnEvalStack = false;
                _forwardDeps.Remove(module);
                throw;
            }

            if (dep.OnEvalStack)
            {
                // The dependency is still on the stack: it belongs to the same
                // (not-yet-closed) strongly connected component as us. Merge
                // low-links so we share an SCC root.
                module.DfsAncestorIndex = Math.Min(module.DfsAncestorIndex, dep.DfsAncestorIndex);
                WaitForCycleMember(module, dep);
            }
            else
            {
                // The dependency's own SCC closed during the recursion — it is
                // a fully separate (forward) dependency component. If it is
                // still settling asynchronously, wait on its promise; if it
                // errored synchronously, propagate now.
                CollectForwardDep(module, dep);
            }
        }
        else if (dep.OnEvalStack)
        {
            // Back-edge into a module still on the DFS stack: a cycle. Pull
            // its discovery index into our low-link so we (and any enclosing
            // members) share an SCC root.
            module.DfsAncestorIndex = Math.Min(module.DfsAncestorIndex, dep.DfsIndex);
            WaitForCycleMember(module, dep);
        }
        else
        {
            // Forward / cross edge to an already-finished component (visited in
            // an earlier branch of this DFS, or in a prior Evaluate call).
            CollectForwardDep(module, dep);
        }
    }

    /// <summary>IsModuleSCCEvaluated. An async component is marked evaluated
    /// when it starts, so it counts as evaluated only once it settles.</summary>
    private static bool IsSccEvaluated(ModuleRecord module) =>
        module.Status == ModuleStatus.Evaluated
        && module.EvaluationPromise is not { State: PromiseState.Pending };

    /// <summary>GatherAsynchronousTransitiveDependencies: the unevaluated
    /// top-level-await modules that a deferred import of
    /// <paramref name="module"/> must evaluate first, in post-order.</summary>
    private List<ModuleRecord> GatherAsynchronousTransitiveDependencies(ModuleRecord module, HashSet<ModuleRecord> seen)
    {
        var result = new List<ModuleRecord>();
        if (!seen.Add(module) || module.Status == ModuleStatus.Evaluating || IsSccEvaluated(module))
        {
            return result;
        }

        if (module.HasTopLevelAwait)
        {
            result.Add(module);
            return result;
        }

        foreach (var request in module.RequestedModules)
        {
            if (request.Phase == Ast.ImportPhase.Source)
            {
                continue;
            }

            foreach (var m in GatherAsynchronousTransitiveDependencies(Resolve(request, module.Url), seen))
            {
                if (!result.Contains(m))
                {
                    result.Add(m);
                }
            }
        }

        return result;
    }

    /// <summary>ReadyForSyncExecution: whether <paramref name="module"/> and its
    /// graph can evaluate now without top-level await and without re-entering
    /// a module that is still evaluating.</summary>
    private bool ReadyForSyncExecution(ModuleRecord module, HashSet<ModuleRecord> seen)
    {
        if (!seen.Add(module) || IsSccEvaluated(module))
        {
            return true;
        }

        // Evaluated with a pending promise is the spec's evaluating-async.
        if (module.Status is ModuleStatus.Evaluating or ModuleStatus.Evaluated || module.HasTopLevelAwait)
        {
            return false;
        }

        foreach (var request in module.RequestedModules)
        {
            if (request.Phase != Ast.ImportPhase.Source && !ReadyForSyncExecution(Resolve(request, module.Url), seen))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>EvaluateModuleSync: evaluate the module of a deferred namespace
    /// on its first use, or throw its evaluation error again.</summary>
    private void EvaluateModuleSync(ModuleRecord module)
    {
        var realm = _runtime.Realm;
        if (!ReadyForSyncExecution(module, new HashSet<ModuleRecord>()))
        {
            throw new JsThrow(realm.NewTypeError(
                $"Module '{module.Url}' cannot be evaluated synchronously: it or a dependency is evaluating or uses top-level await"));
        }

        var promise = Evaluate(module);
        if (promise is { State: PromiseState.Rejected })
        {
            promise.IsHandled = true;
            throw new JsThrow(promise.Result);
        }
    }

    /// <summary>Record a dependency on a <em>closed</em> component (one that is no
    /// longer on the DFS stack) for <paramref name="module"/>. A component still
    /// settling asynchronously contributes its settlement promise to
    /// <paramref name="module"/>'s forward-dependency wait set; a component that
    /// errored synchronously is propagated immediately (mirroring the historical
    /// synchronous contract).</summary>
    private void CollectForwardDep(ModuleRecord module, ModuleRecord dep)
    {
        // A dependency that already failed, synchronously or by a settled
        // rejection, fails its importer now (InnerModuleEvaluation step 2).
        if (dep.EvaluationError is not null && dep.EvaluationPromise is null or { State: PromiseState.Rejected })
        {
            module.EvaluationError = dep.EvaluationError;
            module.Status = ModuleStatus.Evaluated;
            module.OnEvalStack = false;
            _forwardDeps.Remove(module);
            throw dep.EvaluationError;
        }
        // A component that already finished is evaluated, not a pending
        // asynchronous dependency.
        if (dep.EvaluationPromise is { State: not PromiseState.Fulfilled })
        {
            var list = _forwardDeps[module];
            if (!list.Contains(dep.EvaluationPromise))
            {
                list.Add(dep.EvaluationPromise);
            }
        }
    }

    /// <summary>InnerModuleEvaluation step 11.c.iv for a dependency in the
    /// same unfinished component: <paramref name="module"/> waits for it only
    /// when it is already asynchronous. An ancestor still visiting its own
    /// dependencies is not, so its importer runs first.</summary>
    private void WaitForCycleMember(ModuleRecord module, ModuleRecord dep)
    {
        if (dep.AsyncEvaluation && dep.EvaluationPromise is { } promise && !_forwardDeps[module].Contains(promise))
        {
            _forwardDeps[module].Add(promise);
        }
    }

    /// <summary>ExecuteAsyncModule, or the synchronous execution of a module
    /// whose asynchronous dependencies have all fulfilled: run the body, then
    /// settle <paramref name="own"/> when it, and any top-level await in it,
    /// completes.</summary>
    private void ExecuteAsyncModule(ModuleRecord module, JsPromise own)
    {
        var realm = _runtime.Realm;
        var vm = realm.ActiveVm ?? new JsVm(_runtime);
        JsValue result;
        try
        {
            result = vm.CallFunction(module.Instance!, JsValue.Undefined, Array.Empty<JsValue>());
        }
        catch (JsThrow ex)
        {
            FailAsyncModule(module, ex.Value, own);
            return;
        }

        if (result.IsObject && result.AsObject is JsPromise bodyPromise)
        {
            var onFulfill = new JsNativeFunction("", (_, _) =>
            {
                PromiseCtor.Resolve(realm, own, JsValue.Undefined);
                return JsValue.Undefined;
            }, isConstructor: false);
            var onReject = new JsNativeFunction("", (_, args) =>
            {
                FailAsyncModule(module, args.Length > 0 ? args[0] : JsValue.Undefined, own);
                return JsValue.Undefined;
            }, isConstructor: false);
            PromiseCtor.PerformPromiseThen(realm, bodyPromise, JsValue.Object(onFulfill), JsValue.Object(onReject),
                PromiseCtor.NewPromiseCapability(realm));
        }
        else
        {
            PromiseCtor.Resolve(realm, own, JsValue.Undefined);
        }
    }

    /// <summary>AsyncModuleExecutionRejected for one module: record the error
    /// and reject <paramref name="own"/>, which rejects every module waiting
    /// on it in turn.</summary>
    private void FailAsyncModule(ModuleRecord module, JsValue reason, JsPromise own)
    {
        module.EvaluationError ??= new JsThrow(reason);
        PromiseCtor.Reject(_runtime.Realm, own, reason);
    }

    /// <summary>Promise.all-style join over module evaluation promises. Invokes
    /// <paramref name="onFulfilled"/> once every promise has fulfilled, or
    /// <paramref name="onRejected"/> with the first rejection reason (short-circuit:
    /// later settlements are ignored). Empty list → fulfil synchronously. Built on
    /// the async-function-style <c>.then</c> wiring already used by the VM, so it
    /// rides the same microtask queue the loader drains.</summary>
    private void WhenAll(List<JsPromise> promises, Action onFulfilled, Action<JsValue> onRejected)
    {
        if (promises.Count == 0) { onFulfilled(); return; }

        var remaining = promises.Count;
        var done = false;

        foreach (var p in promises)
        {
            var onFulfill = new JsNativeFunction("", (_, _) =>
            {
                if (!done && --remaining == 0) { done = true; onFulfilled(); }
                return JsValue.Undefined;
            }, isConstructor: false);
            var onReject = new JsNativeFunction("", (_, args) =>
            {
                if (!done) { done = true; onRejected(args.Length > 0 ? args[0] : JsValue.Undefined); }
                return JsValue.Undefined;
            }, isConstructor: false);
            PromiseCtor.PerformPromiseThen(_runtime.Realm, p, JsValue.Object(onFulfill), JsValue.Object(onReject),
                PromiseCtor.NewPromiseCapability(_runtime.Realm));
        }
    }

    // -----------------------------------------------------------------------
    // Module Namespace Exotic Object (§10.4.6) — live-binding accessor view.
    // -----------------------------------------------------------------------

    /// <summary>Build (or return cached) the §10.4.6 Module Namespace Exotic
    /// Object for a module. Each resolved exported name is wired to the live
    /// backing <see cref="Cell"/> the exporting module writes, so reads through
    /// the namespace reflect later mutations of the binding. The returned object
    /// is a <see cref="JsModuleNamespace"/> whose internal methods implement the
    /// exotic behaviour (null prototype, non-extensible, read-only/immutable
    /// keys, code-unit-sorted [[OwnPropertyKeys]], <c>@@toStringTag</c> of
    /// <c>"Module"</c>).</summary>
    public JsObject GetOrBuildNamespace(ModuleRecord module)
    {
        if (module.Namespace is not null)
        {
            return module.Namespace;
        }

        // §10.4.6 / §16.2.1.10 ModuleNamespaceCreate: the [[Exports]] list is the
        // module's resolved export names (export * expanded, default excluded
        // from re-exported stars), each bound to its live cell. A name that fails
        // to resolve to a cell is dropped (it is not a usable binding).
        var exports = new Dictionary<string, Cell>(StringComparer.Ordinal);
        var ns = new JsModuleNamespace(exports, _runtime.Realm, evaluate: null);
        module.Namespace = ns;
        FillNamespace(module, ns, exports);
        return ns;
    }

    /// <summary>GetModuleNamespace with the defer phase: the same exports as
    /// <see cref="GetOrBuildNamespace"/>, behind a namespace that evaluates the
    /// module on first use.</summary>
    private JsObject GetOrBuildDeferredNamespace(ModuleRecord module)
    {
        if (module.DeferredNamespace is not null)
        {
            return module.DeferredNamespace;
        }

        var exports = new Dictionary<string, Cell>(StringComparer.Ordinal);
        var ns = new JsModuleNamespace(exports, _runtime.Realm, () => EvaluateModuleSync(module));
        module.DeferredNamespace = ns;
        FillNamespace(module, ns, exports);

        // A deferred namespace is never a thenable, so "then" is not one of
        // its exports.
        if (exports.Remove("then"))
        {
            ns.RefreshExportNames();
        }

        return ns;
    }

    private void FillNamespace(ModuleRecord module, JsModuleNamespace ns, Dictionary<string, Cell> exports)
    {
        foreach (var name in ExportedNames(module, new HashSet<string>(StringComparer.Ordinal)))
        {
            var cell = ResolveExportCell(module, name, new HashSet<string>(StringComparer.Ordinal));
            // An ambiguous star export is not in [[Exports]].
            if (cell is not null && !ReferenceEquals(cell, AmbiguousExport))
            {
                exports[name] = cell;
            }
        }

        ns.RefreshExportNames();
    }

    /// <summary>The one cell that holds a module's namespace object. Every
    /// namespace binding of the module shares it, so two star exports that
    /// reach the same namespace resolve to the same binding.</summary>
    private Cell NamespaceCell(ModuleRecord module)
    {
        if (!_namespaceCells.TryGetValue(module, out var cell))
        {
            cell = new Cell(JsValue.Object(GetOrBuildNamespace(module)));
            _namespaceCells[module] = cell;
        }

        return cell;
    }

    private readonly Dictionary<ModuleRecord, Cell> _namespaceCells = new();

    private Cell DeferredNamespaceCell(ModuleRecord module)
    {
        if (!_deferredNamespaceCells.TryGetValue(module, out var cell))
        {
            cell = new Cell(JsValue.Object(GetOrBuildDeferredNamespace(module)));
            _deferredNamespaceCells[module] = cell;
        }

        return cell;
    }

    private readonly Dictionary<ModuleRecord, Cell> _deferredNamespaceCells = new();

    /// <summary>Collect every name exported by a module, expanding
    /// <c>export *</c> re-exports (excluding <c>default</c>, per spec).</summary>
    private IEnumerable<string> ExportedNames(ModuleRecord module, HashSet<string> visited)
    {
        if (!visited.Add(module.Url))
        {
            yield break;
        }

        var names = new List<string>();
        void Add(string n) { if (!names.Contains(n)) { names.Add(n); } }

        foreach (var e in module.ExportEntries)
        {
            if (e.ExportName is not null && !e.IsStar)
            {
                Add(e.ExportName);
            }
            else if (e.IsStar && e.ExportName is not null)
            {
                Add(e.ExportName); // export * as ns
            }
        }
        foreach (var e in module.ExportEntries)
        {
            if (e.IsStar && e.ExportName is null)
            {
                var dep = Resolve(e.ModuleRequest!, module.Url);
                foreach (var n in ExportedNames(dep, visited))
                {
                    if (n != "default")
                    {
                        Add(n);
                    }
                }
            }
        }
        foreach (var n in names)
        {
            yield return n;
        }
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    /// <summary>Allocate a live-binding <see cref="Cell"/> for every local
    /// (non-imported) top-level binding of a module. Idempotent.</summary>
    private void EnsureLocalCells(ModuleRecord record)
    {
        foreach (var slot in _bindingOrders[record])
        {
            if (!slot.IsImport)
            {
                // §16.2.1.6.2 / §9.4.2 — a local lexical binding (let/const/class/
                // default) starts in the Temporal Dead Zone: its cell holds the TDZ
                // sentinel until the module body's initializer writes it, so a read
                // before then throws a ReferenceError (the body emits TDZ-checked
                // reads for these). A var/function binding starts as `undefined`
                // (var is pre-initialized; functions are hoisted into the cell).
                var initial = slot.IsLexical
                    ? JsValue.Object(_runtime.Realm.TdzSentinel)
                    : JsValue.Undefined;
                record.LocalBindings.TryAdd(slot.Name, new Cell(initial));
            }
        }
    }

    private ModuleRecord Resolve(ModuleRequest request, string referrer)
    {
        var url = ResolveOrThrow(request.Specifier, referrer);
        return _registry.TryGetValue(new ModuleKey(url, ModuleTypeFor(request.Attributes)), out var rec)
            ? rec
            : throw new JsThrow(_runtime.Realm.NewError(
                _runtime.Realm.TypeErrorPrototype, $"Module not loaded: {url}"));
    }

    private string ResolveOrThrow(string specifier, string? referrer) =>
        _host.Resolve(specifier, referrer)
        ?? throw new JsThrow(_runtime.Realm.NewError(
            _runtime.Realm.TypeErrorPrototype, $"Failed to resolve module specifier: {specifier}"));

    /// <summary>EvaluateImportCall steps for the options argument. Reads every
    /// enumerable own property of <c>options.with</c> before it checks any
    /// value, as EnumerableOwnProperties does. A non-string value is a
    /// TypeError, a key other than <c>type</c> a TypeError, and a type other
    /// than <c>json</c> a TypeError.</summary>
    private ModuleType ReadImportAttributesType(JsValue options)
    {
        var realm = _runtime.Realm;
        if (options.IsUndefined)
        {
            return ModuleType.JavaScript;
        }

        if (!options.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The second argument of import() must be an object"));
        }

        var vm = realm.ActiveVm;
        var attributes = AbstractOperations.Get(vm, options.AsObject, "with");
        if (attributes.IsUndefined)
        {
            return ModuleType.JavaScript;
        }

        if (!attributes.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The 'with' option of import() must be an object"));
        }

        var obj = attributes.AsObject;
        var entries = new List<(string Key, JsValue Value)>();
        foreach (var key in new List<JsPropertyKey>(obj.OwnPropertyKeys))
        {
            if (key.IsSymbol || obj.GetOwnPropertyDescriptor(key) is not { Enumerable: true })
            {
                continue;
            }

            entries.Add((key.AsString, AbstractOperations.Get(vm, obj, key)));
        }

        var strings = new List<Ast.ImportAttribute>(entries.Count);
        foreach (var (key, value) in entries)
        {
            if (!value.IsString)
            {
                throw new JsThrow(realm.NewTypeError($"Import attribute '{key}' must have a string value"));
            }

            strings.Add(new Ast.ImportAttribute(key, value.AsString));
        }

        // A dynamic import rejects an unsupported key with TypeError; only a
        // static import makes it a SyntaxError.
        foreach (var (key, _) in entries)
        {
            if (key != "type")
            {
                throw new JsThrow(realm.NewTypeError($"Unsupported import attribute '{key}'"));
            }
        }

        return ModuleTypeFor(strings);
    }

    /// <summary>The module type that a <c>with</c> clause asks for. A key other
    /// than <c>type</c> is a SyntaxError (the static import rule); a type other
    /// than <c>json</c>, <c>text</c> or <c>bytes</c> is a TypeError, and so is
    /// <c>css</c> without a <see cref="CssModuleFactory"/>.</summary>
    private ModuleType ModuleTypeFor(IReadOnlyList<Ast.ImportAttribute> attributes)
    {
        string? type = null;
        foreach (var attribute in attributes)
        {
            if (attribute.Key != "type")
            {
                throw new JsThrow(_runtime.Realm.NewSyntaxError($"Unsupported import attribute '{attribute.Key}'"));
            }

            type = attribute.Value;
        }

        return type switch
        {
            null => ModuleType.JavaScript,
            "json" => ModuleType.Json,
            "text" => ModuleType.Text,
            "bytes" => ModuleType.Bytes,
            "css" when CssModuleFactory is not null => ModuleType.Css,
            _ => throw new JsThrow(_runtime.Realm.NewTypeError($"Unsupported module type '{type}'")),
        };
    }
}

/// <summary>The kind of module record a request loads. The module map holds one
/// record for each (URL, type) pair. A host fetches each type with its own
/// request destination and MIME type rule.</summary>
public enum ModuleType
{
    /// <summary>No type; never requested.</summary>
    Unknown = 0,

    /// <summary>A source text module, the type of an import without <c>type</c>.</summary>
    JavaScript,

    /// <summary><c>type: "json"</c>: the default export is the parsed value.</summary>
    Json,

    /// <summary><c>type: "text"</c>: the default export is the source string.</summary>
    Text,

    /// <summary><c>type: "bytes"</c>: the default export is an immutable <c>Uint8Array</c>.</summary>
    Bytes,

    /// <summary>HTML CSS module script: the default export is a constructed style sheet.</summary>
    Css,
}

internal readonly record struct ModuleKey(string Url, ModuleType Type);

/// <summary>Host hook for specifier resolution and module fetching. Lets the
/// engine plug its file:// + http fetch path in while tests use an in-memory
/// map.</summary>
/// <remarks>
/// A <see cref="ModuleLoader"/> calls every member on the thread that owns its
/// runtime, so an implementation needs no locking for state that only these
/// calls touch. The loader starts the fetches of a module graph without
/// waiting for earlier ones, so several are pending at once. A fetch task must
/// complete without that thread, which may wait for it: it must not post its
/// continuation back to the caller's context.
/// </remarks>
public interface IModuleHost
{
    /// <summary>Resolve <paramref name="specifier"/> relative to
    /// <paramref name="referrer"/> (the absolute URL of the importing module, or
    /// null for the entry module) into an absolute module-map key. Return null on
    /// failure. The loader may ask for the same pair more than once.</summary>
    string? Resolve(string specifier, string? referrer);

    /// <summary>For a built-in module with a source object and no exports,
    /// return its source class name instead of fetching JavaScript. Return
    /// null for ordinary modules.</summary>
    string? GetModuleSourceClassName(string resolvedUrl) => null;

    /// <summary>Start fetching the source text of an already-resolved module
    /// URL. A null result means the module is unavailable, and the import
    /// fails with a <c>TypeError</c>. An exception from the task propagates
    /// out of the load that imports the module. The loader fetches a URL once
    /// for each module type it registers and does not remember a failure, so
    /// a later import asks again. <paramref name="cancellationToken"/> fires
    /// when the runtime's <see cref="Runtime.JsRuntime.AbortToken"/> does, or
    /// when the load ends before this fetch finished. <paramref name="type"/>
    /// is the module type the import asked for: <see cref="ModuleType.JavaScript"/>,
    /// <see cref="ModuleType.Json"/>, <see cref="ModuleType.Text"/> or
    /// <see cref="ModuleType.Css"/>. A host that checks the response's MIME type
    /// returns null when it does not fit the type.</summary>
    Task<string?> FetchSourceAsync(string resolvedUrl, ModuleType type, CancellationToken cancellationToken);

    /// <summary>Start fetching the raw, undecoded bytes of an already-resolved
    /// module URL, for a <c>bytes</c> module, under the rules of
    /// <see cref="FetchSourceAsync"/>. A host that serves only decoded text
    /// keeps the default, so a <c>bytes</c> import fails rather than receiving
    /// re-encoded bytes.</summary>
    Task<byte[]?> FetchBytesAsync(string resolvedUrl, CancellationToken cancellationToken) =>
        Task.FromResult<byte[]?>(null);
}
