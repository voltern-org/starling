// SPDX-License-Identifier: Apache-2.0
using System.Runtime.ExceptionServices;
using Starling.Bindings.Backend;
using Starling.Common;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Bytecode;
using Starling.Js.Hosting;
using Starling.Js.Hosting.Caches;
using Starling.Js.Hosting.Workers;
using Starling.Js.Modules;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Url;
using ConsoleLevel = Starling.Js.Runtime.ConsoleLevel;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Bindings;

/// <summary>Host <see cref="EventTarget"/> behind a worker's global object.</summary>
internal abstract class WorkerGlobalScopeHost : EventTarget;

/// <summary>Host <see cref="EventTarget"/> behind a dedicated worker's global object.</summary>
internal sealed class DedicatedWorkerGlobalScopeHost : WorkerGlobalScopeHost;

/// <summary>What the page decided when it created a worker (HTML §10.2.6.3
/// <c>new Worker()</c> steps): the parsed URL, the options and the client
/// URL and origin that the worker's same-origin fetch compares with.</summary>
internal sealed record WorkerStart(StarlingUrl ScriptUrl, FetchClient Creator, string Name, bool IsModule, WorkerNavigator Navigator)
{
    /// <summary>The entry a <c>blob:</c> script URL resolved to when the
    /// constructor parsed it, so revoking the URL afterwards does not stop the worker.</summary>
    public BlobUrlEntry? ScriptBlob { get; init; }

    /// <summary>[HTML] Whether the worker is a secure context: a dedicated
    /// worker is one exactly when its creator is.</summary>
    public required bool IsSecureContext { get; init; }

    /// <summary>The cache of the window that creates the worker.</summary>
    public required ParsedSourceCache SourceCache { get; init; }

    /// <summary>The Cache API map the worker shares with the window that creates it.
    /// Null when the worker has no storage key: a <c>data:</c> worker, or a creator without one.</summary>
    public required CacheNameMap? Caches { get; init; }
}

/// <summary>
/// One dedicated worker's realm (HTML §10.2): a <c>DedicatedWorkerGlobalScope</c>
/// with the realm-only web APIs and no DOM. Every member runs on the worker's
/// thread. The page reaches it only through <see cref="DedicatedWorkerHandle"/>,
/// which posts tasks and serialized messages.
/// </summary>
internal sealed class DedicatedWorkerScope
{
    private readonly JsRuntime _runtime;
    private readonly WorkerThread _thread;
    private readonly DedicatedWorkerHandle _owner;

    // [HTML] "run a worker": the outside port's message queue is enabled once
    // the worker's script has run. Until then a module worker keeps the
    // messages that arrive here, and the page stays busy.
    private List<SerializedMessage>? _heldMessages;
    private IDisposable? _bootHold;
    private readonly WorkerStart _start;
    private readonly DedicatedWorkerGlobalScopeHost _host = new();
    private readonly Document _clientDocument = new();
    private readonly StarlingModuleHost _moduleHost;
    private readonly ModuleLoader _modules;
    private readonly Origin _origin;
    private StarlingUrl _url;
    private WorkerLocation _location;
    private readonly TrustedTypePolicyFactory _trustedTypes;

    private DedicatedWorkerScope(WorkerThread thread, DedicatedWorkerHandle owner, WorkerStart start)
    {
        _thread = thread;
        _owner = owner;
        _start = start;
        _url = start.ScriptUrl;
        _location = new WorkerLocation(_url);

        // [HTML] "run a worker": a data: worker has a new opaque origin. A
        // blob: worker takes its entry's origin, as the blob URL's origin.
        _origin = start.ScriptUrl.IsData ? Origin.NewOpaque() : start.ScriptBlob?.Origin ?? Origin.Of(start.ScriptUrl);
        _runtime = new JsRuntime { AbortToken = thread.Termination, SourceCache = start.SourceCache };
        Realm = _runtime.Realm;
        DocumentLocalFiles.Set(_clientDocument, start.Creator.LocalFiles.ForNested(start.ScriptUrl, sandboxedOrigin: false));
        _moduleHost = new StarlingModuleHost(() => _url, FetchModule, owner.Http, WorkerClient);
        _modules = new ModuleLoader(_runtime, _moduleHost)
        {
            // A worker has no window event loop, so the take-up runs as a job, which wakes its thread.
            FetchCompleted = () => WindowEventLoop.Post(Realm, () => _runtime.WithActiveVm(() => _modules!.RunCompletedFetches())),
        };
        // Violation events fire only in windows.
        _trustedTypes = new TrustedTypePolicyFactory(() => Policies, static _ => { });

        // The fetch and the compile run while the thread installs the realm.
        // Neither reads the realm.
        var kind = start.IsModule ? WorkerScriptKind.ModuleWorker : WorkerScriptKind.ClassicWorker;
        _scriptFetch = WorkerScriptFetch.FetchAsync(owner.Http, start.ScriptUrl, start.ScriptBlob, start.Creator, kind, thread.Termination);
        _scriptCompile = _scriptFetch.ContinueWith(
            fetched => CompileFetched(fetched, start, thread.Termination),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private readonly Task<Result<WorkerScript, string>> _scriptFetch;

    /// <summary>The worker script's compile, or null for a module worker or a failed fetch.</summary>
    private readonly Task<PendingCompile<Chunk>?> _scriptCompile;

    private static PendingCompile<Chunk>? CompileFetched(Task<Result<WorkerScript, string>> fetched, WorkerStart start, CancellationToken termination)
    {
        if (!fetched.IsCompletedSuccessfully || fetched.Result is not { IsOk: true } ok)
        {
            return null;
        }

        if (start.IsModule)
        {
            BackgroundCompile.ParseModule(start.SourceCache, ok.Value.Source, termination);
            return null;
        }

        return BackgroundCompile.Script(start.SourceCache, ok.Value.Source, ok.Value.Url.ToString(), termination);
    }

    public JsRealm Realm { get; }

    // Boot sets the worker's own list before any of its scripts run.
    private CspList Policies => DocumentCsp.For(_clientDocument) ?? _start.Creator.Csp;

    private FetchClient WorkerClient() => new(_url, _origin, Policies, LocalFiles, new LiveReferrerPolicy(ReferrerPolicy.Unset))
    {
        EmbedderPolicy = DocumentEmbedderPolicies.Of(_clientDocument),
    };

    private LocalFileGuard LocalFiles => DocumentLocalFiles.For(_clientDocument) ?? throw new InvalidOperationException("The worker has no local file guard.");

    /// <summary>Runs first on the worker thread: create the realm and return
    /// the steps of the worker's event loop.</summary>
    public static (DedicatedWorkerScope Scope, WorkerThreadSteps Steps) Create(WorkerThread thread, DedicatedWorkerHandle owner, WorkerStart start)
    {
        var scope = new DedicatedWorkerScope(thread, owner, start);
        scope.Install();
        var realm = scope.Realm;
        var runtime = scope._runtime;
        return (scope, new WorkerThreadSteps(
            RunTask: task => runtime.WithActiveVm(() => scope.Guard(task)),
            HasPendingJobs: () => realm.Microtasks.PendingCount > 0 || MessagingBinding.HasPendingTasks(realm),
            RunPendingJobs: () =>
            {
                runtime.WithActiveVm(static () => { });
                MessagingBinding.RunPendingTasks(runtime);
            }));
    }

    /// <summary>HTML "run a worker" steps 12 to 24: fetch the script, then run
    /// it. A fetch failure fires <c>error</c> at the <c>Worker</c> object and
    /// ends the worker.</summary>
    public void Boot()
    {
        var fetched = _scriptFetch.GetAwaiter().GetResult();
        if (fetched.IsErr)
        {
            // The local file guard has already logged its own refusal.
            if (!_start.ScriptUrl.IsFile)
            {
                _owner.Console(ConsoleLevel.Error, $"Worker script failed to load: {fetched.Error}");
            }

            _owner.FireFetchError();
            _thread.Close();
            return;
        }

        var script = fetched.Value;
        _url = script.Url;
        WindowBinding.SetParsedDocumentUrl(_clientDocument, _url.ToString());

        // HTML "run a worker": a worker from a local scheme copies its
        // creator's policy container; any other worker takes its response's policies.
        var local = _start.ScriptUrl.IsData || _start.ScriptUrl.IsBlob;
        var policy = local ? _start.Creator.EmbedderPolicy
            : _start.IsSecureContext ? script.EmbedderPolicy : EmbedderPolicy.UnsafeNone;
        if (_start.Creator.EmbedderPolicy != EmbedderPolicy.UnsafeNone && policy == EmbedderPolicy.UnsafeNone)
        {
            _owner.FireFetchError();
            _thread.Close();
            return;
        }

        DocumentEmbedderPolicies.Open(_clientDocument, policy);
        DocumentCsp.Set(_clientDocument, local
            ? _start.Creator.Csp.Clone()
            : new CspList(CspSelfOrigin.Of(_origin, _url), script.Policies));
        _location = new WorkerLocation(_url);
        if (_start.IsModule)
        {
            RunModule(script);
        }
        else
        {
            RunClassic(script.Source, _url.ToString(), rethrow: false, _scriptCompile.GetAwaiter().GetResult());
        }
    }

    // A task's own errors are reported where they happen. One that still
    // escapes is reported here, so it cannot end the worker's thread.
    private void Guard(Action task)
    {
        try
        {
            task();
        }
        catch (JsThrow ex)
        {
            ErrorReporting.Report(Realm, ex.Value, ex, "Uncaught");
        }
    }

    /// <summary>Worker thread, after its last task: end the worker's in-flight
    /// fetches and response bodies, and revoke the blob URLs that the worker
    /// created (File API §8.3, the worker's environment is gone).</summary>
    public void Exit()
    {
        _bootHold?.Dispose();
        _bootHold = null;
        WebSocketBinding.Shutdown(_runtime);
        FileApiBinding.Shutdown(_runtime);
    }

    /// <summary>A message from the page: fire <c>message</c> at the global.</summary>
    public void Receive(SerializedMessage message)
    {
        if (_heldMessages is { } held)
        {
            held.Add(message);
            return;
        }

        MessagingBinding.DispatchSerialized(Realm, _host, message);
    }

    private void Install()
    {
        var realm = Realm;
        EnvironmentOrigins.SetSecureContext(realm, _start.IsSecureContext);
        WindowBinding.RegisterRuntime(_runtime);
        realm.Microtasks.Enqueued = _thread.Wake;
        var uncaught = realm.Microtasks.UncaughtHandler;
        realm.Microtasks.UncaughtHandler = ex =>
        {
            // Termination must leave the microtask drain and end the thread.
            if (ex is OperationCanceledException)
            {
                ExceptionDispatchInfo.Throw(ex);
            }

            uncaught(ex);
        };
        realm.ConsoleSink = _owner.Console;
        ErrorReporting.ForwardUnhandledErrors(realm, _owner.ForwardError);
        WindowBinding.SetParsedDocumentUrl(_clientDocument, _url.ToString());
        EnvironmentOrigins.Set(_clientDocument, _origin);

        EventTargetBinding.Install(realm);
        DomExceptionBinding.Install(realm);
        CoreWebApiBinding.Install(_runtime);
        FetchBinding.Install(_runtime, _owner.Http, _clientDocument);
        TimersBinding.Install(_runtime, _thread.Loop, "WorkerGlobalScope");
        MessagingBinding.InstallChannel(_runtime);
        PerformanceBinding.InstallWorker(_runtime,
            () => (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalMilliseconds, () => _thread.NowMilliseconds, _url.ToString());
        CryptoBinding.Install(_runtime);
        FileApiBinding.UseBlobUrls(realm, _owner.Http.BlobUrls, () => _origin);
        WebAssemblyBinding.Install(_runtime);
        WebAssemblyBinding.HoldOwnerWhileBusy(realm, _owner.HoldPage);
        // Violation events fire only in windows.
        StringCompilation.Install(realm, () => Policies, static _ => { });
        TrustedTypesBindings.Install(realm);
        TrustedTypeSinks.Install(realm, _trustedTypes);
        GeometryBindings.Install(realm);
        WebGpuBindings.InstallWithNamespaces(realm);

        InstallGlobalScope();
        RemoveWindowOnlyInterfaces();
        Generated.DeclarativeMembersGenerated.InstallDedicatedWorker(realm);
    }

    private void InstallGlobalScope()
    {
        var realm = Realm;
        var global = realm.GlobalObject;
        var scopeProto = IdlInterfaces.Define<WorkerGlobalScopeHost>(realm, "WorkerGlobalScope", "EventTarget");
        var dedicatedProto = IdlInterfaces.Define<DedicatedWorkerGlobalScopeHost>(realm, "DedicatedWorkerGlobalScope", "WorkerGlobalScope");
        global.SetPrototypeOf(dedicatedProto);
        EventTargetBinding.BindWrapper(global, _host);
        WorkerScopeBindings.Install(realm);
        MediaCapabilitiesBindings.Install(realm);
        IdlInterfaces.Getter(realm, scopeProto, "trustedTypes", _ => IdlInterfaces.Wrap(realm, _trustedTypes));
        CachesBindings.Install(realm);
        if (IdlInterfaces.IsSecureContext(realm))
        {
            var caches = IdlInterfaces.Wrap(realm, new CacheStorage(_start.Caches));
            IdlInterfaces.Getter(realm, scopeProto, "caches", thisValue =>
            {
                RequireGlobal(thisValue, "caches");
                return caches;
            });
        }


        // WorkerGlobalScope is not [Global], so its members are on its prototype.
        IdlInterfaces.Getter(realm, scopeProto, "self", thisValue => RequireGlobal(thisValue, "self"));
        IdlInterfaces.Getter(realm, scopeProto, "location", thisValue =>
        {
            RequireGlobal(thisValue, "location");
            return IdlInterfaces.Wrap(realm, _location);
        });
        var navigator = IdlInterfaces.Wrap(realm, _start.Navigator);
        IdlInterfaces.Getter(realm, scopeProto, "navigator", thisValue =>
        {
            RequireGlobal(thisValue, "navigator");
            return navigator;
        });
        var isSecureContext = JsValue.Boolean(_start.IsSecureContext);
        IdlInterfaces.Getter(realm, scopeProto, "isSecureContext", thisValue =>
        {
            RequireGlobal(thisValue, "isSecureContext");
            return isSecureContext;
        });
        IdlInterfaces.Operation(realm, scopeProto, "importScripts", 0, (thisValue, args) =>
        {
            RequireGlobal(thisValue, "importScripts");
            ImportScripts(args);
            return JsValue.Undefined;
        });

        // DedicatedWorkerGlobalScope is [Global], so its members are on the global object.
        var name = _start.Name;
        IdlInterfaces.ReplaceableGetter(realm, global, "name", thisValue =>
        {
            RequireGlobal(thisValue, "name");
            return JsValue.String(name);
        });
        IdlInterfaces.Operation(realm, global, "postMessage", 1, (thisValue, args) =>
        {
            RequireGlobal(thisValue, "postMessage");
            IdlMarshal.RequireArguments(realm, args, 1, "DedicatedWorkerGlobalScope", "postMessage");
            _owner.PostToPage(MessagingBinding.Serialize(realm, args[0], MessagingBinding.ReadTransfer(realm, IdlMarshal.Argument(args, 1)), source: null));
            return JsValue.Undefined;
        });
        IdlInterfaces.Operation(realm, global, "close", 0, (thisValue, _) =>
        {
            RequireGlobal(thisValue, "close");
            _thread.Close();
            return JsValue.Undefined;
        });

        // HTML §8.1.4.6 reportError(e).
        EventTargetBinding.DefineMethod(realm, global, "reportError", (_, args) =>
        {
            IdlMarshal.RequireArguments(realm, args, 1, null, "reportError");
            ErrorReporting.Report(realm, args[0], thrown: null, "Uncaught");
            return JsValue.Undefined;
        }, length: 1);
    }

    // Web IDL "this" rule for a global's members: undefined or null means the
    // global object itself.
    private JsValue RequireGlobal(JsValue thisValue, string member)
    {
        if (thisValue.IsNullish || (thisValue.IsObject && ReferenceEquals(thisValue.AsObject, Realm.GlobalObject)))
        {
            return JsValue.Object(Realm.GlobalObject);
        }

        throw new JsThrow(Realm.NewTypeError($"Illegal invocation: '{member}' called on an object that is not the worker global scope."));
    }

    // The bindings above share installers with the page. A worker exposes only
    // what Web IDL exposes in it, so the Window-only interfaces go.
    private void RemoveWindowOnlyInterfaces()
    {
        var global = Realm.GlobalObject;
        foreach (var name in Generated.DeclarativeMembersGenerated.WindowOnlyNames)
        {
            if (global.GetOwnPropertyDescriptor(name) is not null)
            {
                global.Delete(name);
            }
        }
    }

    /// <summary>HTML §10.3.1 <c>importScripts(...urls)</c>.</summary>
    private void ImportScripts(JsValue[] args)
    {
        var realm = Realm;
        if (_start.IsModule)
        {
            throw new JsThrow(realm.NewTypeError("importScripts() is not available in module workers."));
        }

        // Trusted Types: every URL passes the TrustedScriptURL check before any is parsed.
        var texts = new string[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            texts[i] = TrustedTypeSinks.ScriptUrl(realm, args[i], "WorkerGlobalScope importScripts");
        }

        var urls = new List<(StarlingUrl Url, BlobUrlEntry? Blob)>(args.Length);
        foreach (var text in texts)
        {
            var parsed = UrlParser.Parse(text, _url);
            if (parsed.IsErr)
            {
                throw DomExceptionBinding.Throw(realm, "SyntaxError", $"Failed to execute 'importScripts': The URL '{text}' is invalid.");
            }

            urls.Add((parsed.Value, parsed.Value.IsBlob ? FileApiBinding.Resolve(realm, parsed.Value) : null));
        }

        foreach (var (url, blob) in urls)
        {
            var fetched = WorkerScriptFetch.FetchAsync(_owner.Http, url, blob, WorkerClient(), WorkerScriptKind.ImportedScript, _thread.Termination)
                .GetAwaiter().GetResult();
            if (fetched.IsErr)
            {
                throw DomExceptionBinding.Throw(realm, "NetworkError", $"Failed to execute 'importScripts': {fetched.Error}");
            }

            RunClassic(fetched.Value.Source, fetched.Value.Url.ToString(), rethrow: true);
        }
    }

    /// <summary>HTML "run a classic script". With <paramref name="rethrow"/>,
    /// an exception propagates to the caller; otherwise it is reported.</summary>
    private void RunClassic(string source, string label, bool rethrow, PendingCompile<Chunk>? compile = null)
    {
        var realm = Realm;
        Chunk chunk;
        try
        {
            chunk = compile is not null && string.Equals(compile.Source, source, StringComparison.Ordinal)
                ? compile.Take()
                : JsCompiler.Compile(_runtime.SourceCache.ParseScript(source), label);
        }
        catch (JsParseException ex)
        {
            var error = realm.NewSyntaxError(ex.Message);
            if (rethrow)
            {
                throw new JsThrow(error);
            }

            ErrorReporting.ReportParseError(realm, ex, label);
            return;
        }

        if (rethrow)
        {
            // importScripts() runs inside the caller's script, so the
            // microtask checkpoint waits until that script ends.
            new JsVm(_runtime).RunEval(chunk);
            return;
        }

        try
        {
            new JsVm(_runtime).Run(chunk);
        }
        catch (JsThrow ex)
        {
            ErrorReporting.Report(realm, ex.Value, ex, "Uncaught");
        }
    }

    // The graph's fetches finish as tasks of the worker's event loop, which
    // runs the script once the graph has loaded.
    private void RunModule(WorkerScript script)
    {
        _heldMessages = [];
        _bootHold = _owner.HoldPage();
        _moduleHost.PrimeSource(script.Url.ToString(), script.Source);
        var graph = _modules.FetchScriptGraph(script.Url.ToString(), hostDefined: null);
        graph.Loaded.ContinueWith(_ => _thread.Post(() => RunModuleGraph(graph), null),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void RunModuleGraph(ModuleScriptGraph graph)
    {
        if (!graph.Fetched)
        {
            // [HTML] "run a worker": a graph that failed to fetch fires error at the Worker.
            _owner.FireFetchError();
            _thread.Close();
            EndBoot();
            return;
        }

        try
        {
            _modules.EvaluateScriptGraph(graph);
        }
        catch (JsThrow ex)
        {
            ErrorReporting.Report(Realm, ex.Value, ex, "Uncaught");
        }
        catch (JsParseException ex)
        {
            ErrorReporting.ReportParseError(Realm, ex, _url.ToString());
        }

        EndBoot();
    }

    // Enables the message queue: each held message becomes a task, and the
    // page is released after them.
    private void EndBoot()
    {
        var held = _heldMessages ?? [];
        _heldMessages = null;
        foreach (var message in held)
        {
            _thread.Post(() => Receive(message), null);
        }

        var hold = _bootHold;
        _bootHold = null;
        _thread.Post(static () => { }, hold);
    }

    // A module that a module worker imports is fetched in CORS mode. Its
    // response must have the MIME type of its module type.
    private async Task<string?> FetchModule(StarlingUrl url, ModuleType type, CancellationToken ct)
    {
        // [HTML] "module type allowed": a CSS module script needs a window.
        if (type == ModuleType.Css)
        {
            return null;
        }

        var kind = type == ModuleType.Json ? WorkerScriptKind.ImportedJsonModule : WorkerScriptKind.ImportedModule;

        var blob = url.IsBlob ? FileApiBinding.ResolveSameOrigin(Realm, url) : null;
        var fetched = await WorkerScriptFetch.FetchAsync(_owner.Http, url, blob, WorkerClient(), kind, ct).ConfigureAwait(false);
        return fetched.IsOk ? fetched.Value.Source : null;
    }
}
