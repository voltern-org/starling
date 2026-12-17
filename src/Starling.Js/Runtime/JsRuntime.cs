using System.Diagnostics;
using Starling.Js.Intrinsics;

namespace Starling.Js.Runtime;

/// <summary>
/// Host-facing entry point for the Starling JS engine. Owns one
/// <see cref="JsRealm"/> and exposes helpers for host globals, native
/// functions, and microtask pumping.
/// </summary>
/// <remarks>
/// Browser page execution is driven through <c>IScriptSession</c> and
/// <c>WindowBinding</c>. Tests and low-level hosts can still use this type
/// directly with a custom host surface.
/// </remarks>
public sealed partial class JsRuntime
{
    // Shared ActivitySource with the rest of the engine subsystems
    // (StarlingTelemetry.SourceName = "Starling.Engine"). Telemetry listeners
    // pick spans up by name match — duplicating the constant here avoids a
    // Starling.Common reference from Starling.Js just for the name.
    private static readonly ActivitySource RuntimeActivitySource = new("Starling.Engine");

    public JsRealm Realm { get; }
    public JsObject Global => Realm.GlobalObject;
    internal JsRuntimeDiagnostics Diagnostics { get; } = new();

    /// <summary>When true, top-level uncaught throws are swallowed and logged
    /// rather than propagated to the host. Path-A behavior so the engine can
    /// run inline scripts that reference missing globals without aborting the
    /// page render.</summary>
    public bool IgnoreUncaught { get; set; }

    /// <summary>Cancellation token observed by the VM dispatch loop so a host's
    /// Stop signal can interrupt a long-running synchronous script
    /// (<c>while(true)</c> hangs, expensive layouts driven from JS, etc.) without
    /// waiting for it to return. Checked at a low frequency (every few thousand
    /// bytecode steps) so the overhead stays under one branch per opcode on the
    /// hot path. The VM throws <see cref="OperationCanceledException"/> when
    /// cancellation is observed; the engine's navigation catch unwraps it.</summary>
    public CancellationToken AbortToken { get; set; }

    /// <summary>The cache that this runtime's script and module loads parse
    /// through. By default a partition of <see cref="Parse.ParsedSourceCache.Shared"/>
    /// that no other runtime uses. A host gives runtimes one partition only
    /// when they belong to the same site, because a fast load shows that
    /// another runtime in the partition parsed the same text.</summary>
    public Parse.ParsedSourceCache SourceCache { get; set; } = Parse.ParsedSourceCache.Shared.NewPartition();

    /// <summary>The cache that this runtime's regex literals and <c>RegExp</c>
    /// constructions compile through. Each runtime has its own 64-entry cache
    /// by default. A host may give one cache to runtimes of one origin, such
    /// as successive loads of a site. Do not share a cache across origins:
    /// a script can time a pattern's first use to learn whether another
    /// runtime used that pattern.</summary>
    public Regex.RegexMatcherCache RegexCache
    {
        get => Realm.RegexMatcherCache;
        set => Realm.RegexMatcherCache = value;
    }

    /// <summary>Compatibility wrapper for <c>console.*</c> output. Prefer
    /// <see cref="JsRealm.ConsoleSink"/> for new host integrations.</summary>
    public Action<string, string> ConsoleSink
    {
        get => (level, message) => Realm.ConsoleSink(ParseLevel(level), message);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Realm.ConsoleSink = (level, message) => value(LevelName(level), message);
        }
    }

    /// <summary>The lazy-install thunk shared by the ArrayBuffer, DataView and
    /// typed array globals. Another global in that group must reserve with this
    /// same delegate, so the first touch of any name installs all of them.</summary>
    private Action InstallBufferCluster { get; set; } = null!;

    partial void InstallLaneA1();
    partial void InstallLaneA2();
    partial void InstallLaneB1();
    partial void InstallLaneB2();
    partial void InstallLaneC();
    partial void InstallLaneD1();
    partial void InstallLaneD2();
    partial void InstallLaneE1();
    partial void InstallLaneE2();
    partial void InstallLaneF1();
    partial void InstallLaneF2();
    partial void InstallLaneG();
    partial void InstallLaneH1();
    partial void InstallLaneH2();
    partial void InstallLaneI();
    partial void InstallLaneTA();
    partial void InstallLaneTB();
    partial void InstallLaneTC();
    partial void InstallLaneTD();
    partial void InstallLaneTE();

    public JsRuntime()
        : this(new Dictionary<string, JsSymbol>(StringComparer.Ordinal))
    {
    }

    /// <summary>Creates a runtime with a new realm in the same agent as this
    /// one: the two realms share the <c>Symbol.for</c> registry. Use it for
    /// realms a script can reach from this one, such as
    /// <c>$262.createRealm()</c>. The new runtime also takes this one's
    /// <see cref="SourceCache"/> and <see cref="RegexCache"/>. A runtime made
    /// with <c>new JsRuntime()</c> shares no registry and no regex cache.</summary>
    public JsRuntime CreateRuntimeInSameAgent() => new(Realm.SymbolRegistry) { SourceCache = SourceCache, RegexCache = RegexCache };

    /// <summary>For host-validated expressions that cannot observe built-ins, prototypes or globals
    /// other than those supplied by the host. Never use for unrestricted script.</summary>
    public static JsRuntime CreateForHostExpressions() => new(new JsRealm());

    private JsRuntime(JsRealm realm)
    {
        Realm = realm;
        realm.OwnerRuntime = this;
    }

    private JsRuntime(Dictionary<string, JsSymbol> symbolRegistry) : this(new JsRealm(symbolRegistry))
    {
        // Realm + intrinsic install is the heavyweight part of JS startup —
        // every realm constructed (per page, per worker) walks the same
        // installer list. A single span makes the cost visible alongside
        // engine.fetch_html / engine.parse_html in the trace timeline.
        using var realmActivity = RuntimeActivitySource.StartActivity(
            "js.realm.init", ActivityKind.Internal);
        ObjectCtor.Install(Realm);
        FunctionCtor.Install(Realm); // B2-2 — single-line region so the B3-4 merge stays trivial.
        ArrayCtor.Install(Realm);    // B2-4
        ErrorCtor.Install(Realm);
        StringCtor.Install(Realm);
        NumberCtor.Install(Realm);
        BooleanCtor.Install(Realm);
        SymbolCtor.Install(Realm);
        IteratorIntrinsics.Install(Realm); // B3-2 — depends on SymbolCtor for @@iterator.
        GeneratorIntrinsics.Install(Realm); // B1b-2c — depends on IteratorIntrinsics for %IteratorPrototype%.
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("Map", () => MapCtor.Install(Realm));            // B3-3 — depends on B3-2 iterator protocol (lazy).
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("Set", () => SetCtor.Install(Realm));
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("WeakMap", () => WeakMapCtor.Install(Realm));
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("WeakSet", () => WeakSetCtor.Install(Realm));
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("WeakRef", () => WeakRefCtor.Install(Realm));                          // B4-6 (lazy)
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("FinalizationRegistry", () => FinalizationRegistryCtor.Install(Realm, this)); // B4-6 — installer captures the runtime (lazy).
        Globals.Install(Realm);
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("Math", () => MathObj.Install(Realm));
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("JSON", () => JsonObj.Install(Realm));
        // ArrayBuffer / DataView / every typed array share ONE materialize thunk
        // (typed arrays need ArrayBuffer; DataView views a buffer). Reserving
        // every cluster name against the same delegate means touching any one
        // installs all three groups, and the cluster-sibling sweep in
        // JsGlobalObject.Materialize clears the rest from the registry.
        {
            var g = (JsGlobalObject)Realm.GlobalObject;
            Action installBuffers = InstallBufferCluster = () =>
            {
                ArrayBufferCtor.Install(Realm);
                DataViewCtor.Install(Realm);
                TypedArrayCtors.Install(Realm);
            };
            g.ReserveLazyGlobal("ArrayBuffer", installBuffers);
            g.ReserveLazyGlobal("DataView", installBuffers);
            g.ReserveLazyGlobal("Int8Array", installBuffers);
            g.ReserveLazyGlobal("Uint8Array", installBuffers);
            g.ReserveLazyGlobal("Uint8ClampedArray", installBuffers);
            g.ReserveLazyGlobal("Int16Array", installBuffers);
            g.ReserveLazyGlobal("Uint16Array", installBuffers);
            g.ReserveLazyGlobal("Int32Array", installBuffers);
            g.ReserveLazyGlobal("Uint32Array", installBuffers);
            g.ReserveLazyGlobal("Float32Array", installBuffers);
            g.ReserveLazyGlobal("Float64Array", installBuffers);
            g.ReserveLazyGlobal("BigInt64Array", installBuffers);
            g.ReserveLazyGlobal("BigUint64Array", installBuffers);
        }
        ConsoleObj.Install(Realm);
        PromiseCtor.Install(Realm); // B3-4 — depends on Object/Function/Error protos.
        RegExpCtor.Install(Realm);  // B4-1 — depends on Function/Error/Array protos.
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("Date", () => DateCtor.Install(Realm)); // B4-2 — depends on Function.prototype only (lazy).
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("Intl", () => IntlObj.Install(Realm)); // Intl-lite bundle compatibility surface (lazy).
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("Temporal", () => TemporalObj.Install(Realm)); // Temporal foundation slice (lazy).
        BigIntCtor.Install(Realm);  // B4-3 — depends on Function.prototype only.
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("Proxy", () => ProxyCtor.Install(Realm));   // B4-4 — depends on Function.prototype only (lazy).
        ((JsGlobalObject)Realm.GlobalObject).ReserveLazyGlobal("Reflect", () => ReflectObj.Install(Realm)); // B4-4 — depends on Symbol (for @@toStringTag) (lazy).
        // Partial install hooks run after every built-in above is installed or
        // reserved; an unimplemented hook compiles to nothing.
        InstallLaneA1();
        InstallLaneA2();
        InstallLaneB1();
        InstallLaneB2();
        InstallLaneC();
        InstallLaneD1();
        InstallLaneD2();
        InstallLaneE1();
        InstallLaneE2();
        InstallLaneF1();
        InstallLaneF2();
        InstallLaneG();
        InstallLaneH1();
        InstallLaneH2();
        InstallLaneI();
        InstallLaneTA();
        InstallLaneTB();
        InstallLaneTC();
        InstallLaneTD();
        InstallLaneTE();
        // §19.1 value properties of the global object. undefined/NaN/Infinity
        // are non-writable, non-enumerable, NON-configurable — which also makes
        // them "restricted global properties" (§9.1.1.4.14): a top-level
        // `let NaN` is a SyntaxError because the lexical can't shadow them.
        Global.DefineOwnProperty("globalThis",
            PropertyDescriptor.Data(JsValue.Object(Global), writable: true, enumerable: false, configurable: true));
        Global.DefineOwnProperty("undefined",
            PropertyDescriptor.Data(JsValue.Undefined, writable: false, enumerable: false, configurable: false));
        Global.DefineOwnProperty("NaN",
            PropertyDescriptor.Data(JsValue.NaN, writable: false, enumerable: false, configurable: false));
        Global.DefineOwnProperty("Infinity",
            PropertyDescriptor.Data(JsValue.Number(double.PositiveInfinity), writable: false, enumerable: false, configurable: false));

        // Route uncaught microtask exceptions through the console sink so
        // they don't crash the embedder. The full unhandledrejection event
        // pipe lands with B5-1.
        Realm.Microtasks.UncaughtHandler = ex =>
            Realm.ConsoleSink(ConsoleLevel.Error, $"Uncaught (in promise) {ex.Message}");

        // HostPromiseRejectionTracker (§27.2.1.9 / HTML §8.1.7.4): queue
        // rejections that have no handler; a late .then/.catch retracts the
        // entry; whatever is left when a microtask drain settles is reported
        // through the console sink. Without this, a page whose boot chain
        // dies inside a promise callback fails completely silently.
        Realm.OnUnhandledRejection = p => _pendingUnhandledRejections.Add(p);
        Realm.OnRejectionHandled = p =>
        {
            if (!_pendingUnhandledRejections.Remove(p))
            {
                Realm.NotifyRejectionHandled?.Invoke(p);
            }
        };
    }

    /// <summary>Rejected-without-handler promises awaiting the end-of-drain
    /// report. Entries retract on a late handler attach (the common
    /// reject-then-catch-in-the-same-turn pattern never reports).</summary>
    private readonly List<JsPromise> _pendingUnhandledRejections = new();

    /// <summary>Report (then forget) every still-unhandled rejected promise.
    /// Mirrors the browser behaviour of firing <c>unhandledrejection</c> at
    /// the end of the event-loop turn: the report includes the rejection
    /// value's <c>stack</c> when one exists, else its string form.</summary>
    private void ReportUnhandledRejections()
    {
        if (_pendingUnhandledRejections.Count == 0)
        {
            return;
        }
        // Swap-out before reporting: the sink may run JS-adjacent code; new
        // rejections recorded while reporting belong to the next flush.
        var batch = _pendingUnhandledRejections.FindAll(p => p.State == PromiseState.Rejected && !p.IsHandled);
        _pendingUnhandledRejections.Clear();
        if (batch.Count == 0)
        {
            return;
        }

        if (Realm.NotifyRejectedPromises is { } notify)
        {
            notify(batch);
            return;
        }

        foreach (var promise in batch)
        {
            Realm.ConsoleSink(ConsoleLevel.Error,
                $"Uncaught (in promise) {DescribeRejectionReason(promise.Result)}");
        }
    }

    /// <summary>Drain any queued microtasks against the realm. Called
    /// automatically at the bottom of every top-level
    /// <see cref="JsVm.Run(Starling.Js.Bytecode.Chunk)"/>; embedders running
    /// scripts via a custom path can invoke this explicitly. No-op when a
    /// host scheduler is installed — the host pumps its own loop.</summary>
    /// <remarks>
    /// B4-6: after the drain loop empties, we run a FinalizationRegistry
    /// cleanup pass against every live registry — collected targets schedule
    /// their cleanup callbacks via the microtask queue. We loop on the drain
    /// so callbacks enqueued by the cleanup pass also fire. Finally, the
    /// realm's WeakRef "kept alive" set is cleared so subsequent turns can
    /// observe target reclamation.
    /// </remarks>
    public void DrainMicrotasks()
    {
        // A checkpoint requested from inside a running one is the same
        // checkpoint: the outer drain runs the remaining jobs and the end steps.
        if (Realm.Microtasks.IsDraining)
        {
            return;
        }

        if (_eventLoop is { } loop)
        {
            loop.Checkpoint(this);
            return;
        }

        DrainOwnMicrotasks();
    }

    private void DrainOwnMicrotasks()
    {
        Realm.Microtasks.DrainAll();
        // B4-6: cleanup pass + secondary drain to flush callbacks the pass
        // enqueued. Bounded — only run a cleanup pass once per outer drain
        // because per-turn cadence is sufficient for any observable contract.
        // A drain stopped by its job limit leaves the pass to the next one.
        if (Realm.Microtasks.PendingCount == 0)
        {
            RunFinalizationCleanupPass();
            Realm.Microtasks.DrainAll();
        }

        Realm.KeptAlive.Clear();
        ReportUnhandledRejections();
    }

    /// <summary>Best human-readable form of a rejection value: the error's
    /// <c>stack</c> when present (attached during throw unwinding), else
    /// "name: message" for error-shaped objects (a constructed-but-never-thrown
    /// Error has no stack), else the value's string form.</summary>
    public static string DescribeRejectionReason(JsValue reason)
    {
        if (reason.IsObject)
        {
            var obj = reason.AsObject;
            if (obj.Get("stack") is { IsString: true } stack)
            {
                return stack.AsString;
            }

            var name = obj.Get("name");
            var message = obj.Get("message");
            if (name.IsString || message.IsString)
            {
                var n = name.IsUndefined ? "Error" : JsValue.ToStringValue(name);
                var m = message.IsUndefined ? "" : JsValue.ToStringValue(message);
                return m.Length == 0 ? n : $"{n}: {m}";
            }
        }
        return JsValue.ToStringValue(reason);
    }

    /// <summary>Walk every live <see cref="JsFinalizationRegistry"/> attached
    /// to the realm and schedule cleanup callbacks for collected targets.
    /// Prunes dead weak handles from <see cref="JsRealm.FinalizationRegistries"/>
    /// in the same pass so the list doesn't grow without bound.</summary>
    private void RunFinalizationCleanupPass()
    {
        var registries = Realm.FinalizationRegistries;
        if (registries.Count == 0)
        {
            return;
        }

        for (var i = registries.Count - 1; i >= 0; i--)
        {
            if (!registries[i].TryGetTarget(out var fr))
            {
                registries.RemoveAt(i);
                continue;
            }
            fr.RunCleanupPass();
        }
    }

    /// <summary>Lazily-allocated primary VM used by <see cref="WithActiveVm(Action)"/>
    /// when there's no script-driven VM on the stack. Held privately so it
    /// stays an implementation detail of the helper.</summary>
    private JsVm? _primaryVm;

    // Shared with the runtimes on the same event loop.
    private ScriptThread _scriptThread = new();

    private JsVm GetOrCreatePrimaryVm() => _primaryVm ??= new JsVm(this);

    /// <summary>The <see cref="System.Diagnostics.Stopwatch"/> timestamp at which host code last entered script
    /// through <see cref="WithActiveVm(Action)"/> with no script running, which starts a task. Shared by the
    /// runtimes on one event loop.</summary>
    public long TaskStartedAt => _scriptThread.TaskStartedAt;

    /// <summary>wp:M3-83 — establish a running execution context for this
    /// realm if none is active, run <paramref name="body"/>, and return its
    /// result. When <see cref="JsRealm.ActiveVm"/> is already set (the realm is
    /// mid-execution) it is reused as-is; otherwise the realm's lazily-created
    /// primary VM is published as <see cref="JsRealm.ActiveVm"/> for the
    /// duration and restored on exit (even when the body throws). Used by the
    /// global <c>eval</c> path so a <em>foreign</em> realm's <c>eval</c>, invoked
    /// from the host realm's VM, has its own realm's context to run against
    /// (cross-realm execution, §9.6 / §19.2.1).</summary>
    internal JsValue WithActiveVm(Func<JsVm, JsValue> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var thread = _scriptThread;
        thread.Enter();
        var previous = Realm.ActiveVm;
        var vm = previous ?? GetOrCreatePrimaryVm();
        Realm.ActiveVm = vm;
        try
        {
            return body(vm);
        }
        finally
        {
            Realm.ActiveVm = previous;
            thread.Exit();
        }
    }

    /// <summary>
    /// Run <paramref name="body"/> with <see cref="JsRealm.ActiveVm"/> set, then
    /// drain the microtask queue unless script is still running on this
    /// thread (<see cref="JsVm.IsExecutionContextStackEmpty"/>). Use when
    /// re-entering JS from host code (timers, fetch completions, event
    /// dispatch). Restores the previous <see cref="JsRealm.ActiveVm"/> on
    /// exit, even when the body throws.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another thread is running
    /// script on this runtime's event loop.</exception>
    public void WithActiveVm(Action body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var thread = _scriptThread;
        thread.Enter();
        var previous = Realm.ActiveVm;
        Realm.ActiveVm = previous ?? GetOrCreatePrimaryVm();
        if (JsVm.IsExecutionContextStackEmpty)
        {
            thread.TaskStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        try
        {
            body();
            if (JsVm.IsExecutionContextStackEmpty)
            {
                DrainMicrotasks();
            }
        }
        finally
        {
            Realm.ActiveVm = previous;
            thread.Exit();
        }
    }

    /// <summary>True when the calling thread is the one running this runtime's
    /// event loop, inside <see cref="WithActiveVm(Action)"/> or
    /// <see cref="EnterScriptThread"/>.</summary>
    public bool IsCurrentThreadRunningLoop => _scriptThread.IsCurrentThreadInside;

    /// <summary>Marks the calling thread as the one running this runtime's event
    /// loop until the scope is disposed, as <see cref="WithActiveVm(Action)"/>
    /// does. A host holds it across a pump that waits on other threads, so a
    /// completion that enters the runtime from one of them throws instead of
    /// running script beside the pump.</summary>
    /// <exception cref="InvalidOperationException">Another thread is running
    /// script on this runtime's event loop.</exception>
    public ScriptThreadScope EnterScriptThread()
    {
        var thread = _scriptThread;
        thread.Enter();
        return new ScriptThreadScope(thread);
    }

    /// <summary>Runs <paramref name="body"/> on a new thread with a stack of
    /// <paramref name="maxStackSize"/> bytes while the calling thread waits for
    /// it. The new thread may run script on this runtime's event loop in place
    /// of the caller. Script that the caller is running stays running there:
    /// the running realm, the execution context stack and the depth limits carry
    /// over, so no microtask checkpoint runs that would not run on the caller.</summary>
    public T RunOnDedicatedThread<T>(Func<T> body, int maxStackSize, string threadName)
    {
        ArgumentNullException.ThrowIfNull(body);
        var scriptThread = _scriptThread;
        var caller = Environment.CurrentManagedThreadId;
        var callerState = JsVm.CaptureThreadState();
        T result = default!;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            var took = scriptThread.TryTakeFrom(caller);
            JsVm.RestoreThreadState(callerState);
            try
            {
                result = body();
            }
            catch (Exception ex)
            {
                failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                JsVm.RestoreThreadState(default);
                if (took)
                {
                    scriptThread.ReturnTo(caller);
                }
            }
        }, maxStackSize)
        {
            Name = threadName,
        };

        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }

    /// <summary>Register a host-side function as a global named <paramref name="name"/>.
    /// Uses the realm-aware <see cref="JsNativeFunction"/> ctor so the function
    /// inherits from <c>Function.prototype</c> (call/apply/bind chain). The
    /// host doesn't tell us the declared arity, so <c>length</c> is set to the
    /// ECMAScript-default of <c>0</c>; callers needing a specific arity should
    /// either redefine the property or use the full (thisValue, args)
    /// overload paired with a manual <c>length</c> stamp.</summary>
    public void RegisterGlobal(string name, Func<JsValue[], JsValue> body)
        => Global.Set(name, JsValue.Object(new JsNativeFunction(Realm, name, length: 0, (_, a) => body(a), isConstructor: false)));

    /// <summary>Register a host-side function with full (thisValue, args) signature.
    /// As with the simpler overload, <c>length</c> defaults to <c>0</c>; the
    /// caller can override by editing the function's own <c>length</c>
    /// property after registration.</summary>
    public void RegisterGlobal(string name, Func<JsValue, JsValue[], JsValue> body)
        => Global.Set(name, JsValue.Object(new JsNativeFunction(Realm, name, length: 0, body, isConstructor: false)));

    /// <summary>Set or replace a global value (variable or object).</summary>
    public void SetGlobal(string name, JsValue value) => Global.Set(name, value);

    /// <summary>Bridge a host's microtask scheduler (e.g. the renderer's
    /// <c>WebEventLoop</c>) into the realm. Pass <c>null</c> to revert to the
    /// internal drain. Thin convenience wrapper around
    /// <see cref="MicrotaskQueue.SetHostScheduler"/> so hosts don't need to
    /// reach through the realm.</summary>
    public void SetMicrotaskScheduler(Action<Action>? scheduler)
        => Realm.Microtasks.SetHostScheduler(scheduler);

    /// <summary>ECMA-262 [[Get]] of <paramref name="name"/> on <paramref name="target"/>, as script reads it: an
    /// accessor anywhere on the prototype chain runs its getter with <paramref name="target"/> as <c>this</c>, with
    /// this runtime's realm running. <see cref="JsObject.Get(string)"/> reads data properties only, so an accessor
    /// such as a window's <c>parent</c> reads as Undefined there.</summary>
    /// <exception cref="JsThrow">The getter threw.</exception>
    /// <exception cref="InvalidOperationException">Another thread is running script on this runtime's event loop.</exception>
    public JsValue GetProperty(JsObject target, string name)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(name);
        return WithActiveVm(vm => AbstractOperations.Get(vm, target, name));
    }

    /// <summary>Look up a global. Checks the global lexical record first
    /// (§9.1.1.4.1 order — a top-level <c>let</c>/<c>const</c>/<c>class</c>
    /// shadows the global object), then the global object. Returns Undefined
    /// if absent or still in its TDZ.</summary>
    public JsValue GetGlobal(string name)
    {
        if (Realm.GlobalLexicals.TryGetValue(name, out var lex))
        {
            return lex.Initialized ? lex.Value : JsValue.Undefined;
        }

        return Global.Get(name);
    }

    private static string LevelName(ConsoleLevel level) => level switch
    {
        ConsoleLevel.Log => "log",
        ConsoleLevel.Info => "info",
        ConsoleLevel.Warn => "warn",
        ConsoleLevel.Error => "error",
        ConsoleLevel.Debug => "debug",
        ConsoleLevel.Dir => "dir",
        ConsoleLevel.Table => "table",
        ConsoleLevel.Trace => "trace",
        _ => "log",
    };

    private static ConsoleLevel ParseLevel(string level) => level switch
    {
        "info" => ConsoleLevel.Info,
        "warn" => ConsoleLevel.Warn,
        "error" => ConsoleLevel.Error,
        "debug" => ConsoleLevel.Debug,
        "dir" => ConsoleLevel.Dir,
        "table" => ConsoleLevel.Table,
        "trace" => ConsoleLevel.Trace,
        _ => ConsoleLevel.Log,
    };
}

internal sealed class JsRuntimeDiagnostics
{
    private int _continuationThreadStarts;

    internal int ContinuationThreadStarts => Volatile.Read(ref _continuationThreadStarts);

    internal void RecordContinuationThreadStart()
        => Interlocked.Increment(ref _continuationThreadStarts);
}

/// <summary>The span in which a thread runs a runtime's event loop. Dispose it
/// on the thread that entered.</summary>
public readonly ref struct ScriptThreadScope
{
    private readonly ScriptThread? _thread;

    internal ScriptThreadScope(ScriptThread thread) => _thread = thread;

    public void Dispose() => _thread?.Exit();
}
