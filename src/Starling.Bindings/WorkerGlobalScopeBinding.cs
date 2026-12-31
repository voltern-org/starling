// SPDX-License-Identifier: Apache-2.0
using System.Runtime.ExceptionServices;
using Starling.Bindings.Backend;
using Starling.Common;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Bytecode;
using Starling.Js.Hosting;
using Starling.Js.Hosting.Caches;
using Starling.Js.Hosting.IndexedDb;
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
internal sealed class SharedWorkerGlobalScopeHost : WorkerGlobalScopeHost;

/// <summary>What the page decided when it created a worker (HTML §10.2.6.3
/// <c>new Worker()</c> steps): the parsed URL, the options and the client
/// URL and origin that the worker's same-origin fetch compares with.</summary>
internal sealed record WorkerStart(StarlingUrl ScriptUrl, FetchClient Creator, string Name, bool IsModule, WorkerNavigator Navigator)
{
    public required RequestCredentials ModuleCredentials { get; init; }
    public required IndexedDbStorage IndexedDb { get; init; }
    public required BroadcastChannelHub BroadcastChannels { get; init; }
    public required WorkerQuota Quota { get; init; }

    /// <summary>The entry a <c>blob:</c> script URL resolved to when the
    /// constructor parsed it, so revoking the URL afterwards does not stop the worker.</summary>
    public BlobUrlEntry? ScriptBlob { get; init; }

    /// <summary>[HTML] Whether the worker is a secure context: a dedicated
    /// worker is one exactly when its creator is.</summary>
    public required bool IsSecureContext { get; init; }

    /// <summary>The cache of the window that creates the worker.</summary>
    public required ParsedSourceCache SourceCache { get; init; }

    /// <summary>The service workers that see the worker's requests, or null when the
    /// creating window has no service worker container.</summary>
    public required DedicatedWorkerServiceWorkers? ServiceWorkers { get; init; }
}

/// <summary>
/// One dedicated or shared worker's realm. Every member runs on the worker thread.
/// </summary>
internal sealed class WorkerScope
{
    private readonly JsRuntime _runtime;
    private IdbFactory? _indexedDb;
    private IDisposable? _canvasFonts;
    private readonly WorkerThread _thread;
    private readonly IWorkerOwner _owner;

    // [HTML] "run a worker": the outside port's message queue is enabled once
    // the worker's script has run. Until then a module worker keeps the
    // messages that arrive here, and the page stays busy.
    private List<Action>? _heldMessages;
    private IDisposable? _bootHold;
    private readonly WorkerStart _start;
    private readonly WorkerGlobalScopeHost _host;
    private readonly Document _clientDocument = new();
    private readonly StarlingModuleHost _moduleHost;
    private readonly ModuleLoader _modules;
    private readonly Origin _origin;
    private StarlingUrl _url;
    private WorkerLocation _location;
    private readonly TrustedTypePolicyFactory _trustedTypes;

    private WorkerScope(WorkerThread thread, IWorkerOwner owner, WorkerStart start)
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
        if (owner is DedicatedWorkerHandle dedicated)
        {
            _host = new DedicatedWorkerGlobalScopeHost();
            AgentClusters.JoinOwner(Realm, dedicated.AgentCluster);
        }
        else
        {
            _host = new SharedWorkerGlobalScopeHost();
            AgentClusters.StartSharedWorkerCluster(Realm);
        }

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
        var kind = (start.IsModule, owner is DedicatedWorkerHandle) switch
        {
            (true, true) => WorkerScriptKind.ModuleWorker,
            (true, false) => WorkerScriptKind.ModuleSharedWorker,
            (false, true) => WorkerScriptKind.ClassicWorker,
            (false, false) => WorkerScriptKind.ClassicSharedWorker,
        };
        _scriptFetch = WorkerScriptFetch.FetchAsync(owner.Http, start.ScriptUrl, start.ScriptBlob, start.Creator, kind, start.ModuleCredentials, RequestCache.Default, thread.Termination);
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
        ServiceWorker = _start.ServiceWorkers is { } serviceWorkers ? serviceWorkers.Subresource : null,
    };

    private LocalFileGuard LocalFiles => DocumentLocalFiles.For(_clientDocument) ?? throw new InvalidOperationException("The worker has no local file guard.");

    /// <summary>Runs first on the worker thread: create the realm and return
    /// the steps of the worker's event loop.</summary>
    public static (WorkerScope Scope, WorkerThreadSteps Steps) Create(WorkerThread thread, IWorkerOwner owner, WorkerStart start)
    {
        var scope = new WorkerScope(thread, owner, start);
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

        // The main script's fetch decided the worker's controller.
        if (_start.ServiceWorkers is { Container: { } container } serviceWorkers)
        {
            container.ControllerRecord = serviceWorkers.Controller;
        }

        if (_start.IsModule)
        {
            RunModule(script);
        }
        else
        {
            Chunk chunk;
            try
            {
                var pending = _scriptCompile.GetAwaiter().GetResult();
                chunk = pending?.Take() ?? JsCompiler.Compile(_runtime.SourceCache.ParseScript(script.Source), _url.ToString());
            }
            catch (JsParseException)
            {
                _owner.FireFetchError();
                _thread.Close();
                return;
            }

            WorkerRealms.RunCompiled(_runtime, chunk);
            _start.ServiceWorkers?.Container?.StartMessages();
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
        _indexedDb?.Discard();
        WorkerBinding.Shutdown(_runtime);
        BroadcastChannelBinding.Shutdown(_runtime);
        _bootHold?.Dispose();
        _bootHold = null;
        if (_start.ServiceWorkers is { } serviceWorkers)
        {
            serviceWorkers.Jobs.RemoveWorkerClient(serviceWorkers);
            serviceWorkers.Container?.Close();
        }

        ScriptFetchStops.CancelAll(_runtime);
        WebSocketBinding.Shutdown(_runtime);
        FileApiBinding.Shutdown(_runtime);
        MediaSourceBindings.ShutdownDedicatedWorker(Realm);
        CanvasBindings.EndRealm(Realm);
        _canvasFonts?.Dispose();
    }

    /// <summary>A message from the page: fire <c>message</c> at the global.</summary>
    public void Receive(SerializedMessage message)
    {
        if (_heldMessages is { } held)
        {
            held.Add(() => Receive(message));
            return;
        }

        MessagingBinding.DispatchSerialized(Realm, _host, message, "", JsValue.Null);
    }

    public void Connect(MessagePortHost port)
    {
        if (_heldMessages is { } held)
        {
            held.Add(() => Connect(port));
            return;
        }

        MessagingBinding.DispatchConnect(Realm, _host, port);
    }

    private void Install()
    {
        WorkerRealms.Install(new WorkerRealmSetup
        {
            Runtime = _runtime,
            Thread = _thread,
            Http = _owner.Http,
            ClientDocument = _clientDocument,
            Origin = _origin,
            BroadcastChannels = _start.BroadcastChannels,
            Url = _url.ToString(),
            IsSecureContext = _start.IsSecureContext,
            Policies = () => Policies,
            TrustedTypes = _trustedTypes,
            Console = _owner.Console,
            ForwardError = _owner.ForwardError,
            HoldOwner = _owner.HoldPage,
        });
        var canvas = (_owner as DedicatedWorkerHandle)?.CanvasHost;
        if (canvas?.CreateWorkerRasterizer?.Invoke(_clientDocument) is { } worker)
        {
            _canvasFonts = worker.Lifetime;
            canvas = canvas with
            {
                Rasterizer = worker.Rasterizer,
                StyleOf = null,
                LengthUnitOf = null,
                ResolveImage = static _ => new CanvasImageState.Broken(),
            };
        }
        CanvasBindings.InstallWorker(Realm, canvas);
        WebGLBindings.Install(Realm);
        WebGLBindings.InstallPresentation(Realm, _thread.Loop);
        InstallGlobalScope();
        _indexedDb = IndexedDbBinding.Install(_runtime, _start.IndexedDb, _start.Navigator.Storage.Shelf?.Key, task => _thread.Post(task, null));
        WorkerBinding.Install(_runtime, _owner.Http, _clientDocument, _start.IndexedDb, _start);
        XhrBinding.Install(_runtime, _owner.Http, _clientDocument);
        if (_owner is DedicatedWorkerHandle)
        {
            MediaSourceBindings.InstallDedicatedWorker(Realm, task => _thread.Post(task, _owner.HoldPage()));
        }

        WorkerRealms.RemoveWindowOnlyInterfaces(Realm);
        Generated.DeclarativeMembersGenerated.InstallDedicatedWorker(Realm);
        if (_host is SharedWorkerGlobalScopeHost)
        {
            Realm.GlobalObject.Delete("onmessage");
            Realm.GlobalObject.Delete("onmessageerror");
            EventTargetBinding.DefineEventHandlerAccessor(Realm, Realm.GlobalObject, "connect", reflectWindow: false);
        }

        if (_start.ServiceWorkers is { } serviceWorkers)
        {
            ServiceWorkerFetch.AddWorker(Realm, serviceWorkers);
            serviceWorkers.Container = ServiceWorkerBinding.InstallWorker(Realm, serviceWorkers, _origin, () => Policies, () => _url,
                task => _thread.Post(task, null));
            serviceWorkers.Jobs.AddWorkerClient(serviceWorkers);
        }
    }

    private void InstallGlobalScope()
    {
        var realm = Realm;
        var global = realm.GlobalObject;
        var scopeProto = IdlInterfaces.Define<WorkerGlobalScopeHost>(realm, "WorkerGlobalScope", "EventTarget");
        var prototype = _host is DedicatedWorkerGlobalScopeHost
            ? IdlInterfaces.Define<DedicatedWorkerGlobalScopeHost>(realm, "DedicatedWorkerGlobalScope", "WorkerGlobalScope")
            : IdlInterfaces.Define<SharedWorkerGlobalScopeHost>(realm, "SharedWorkerGlobalScope", "WorkerGlobalScope");
        global.SetPrototypeOf(prototype);
        EventTargetBinding.BindWrapper(global, _host);
        WorkerRealms.DefineScopeMembers(realm, scopeProto, () => _location, _start.Navigator, _start.IsSecureContext, _trustedTypes, _start.Navigator.Storage.Shelf?.Caches,
            ImportScripts);

        // Both scopes are [Global], so their members are on the global object.
        var name = _start.Name;
        IdlInterfaces.ReplaceableGetter(realm, global, "name", thisValue =>
        {
            WorkerRealms.RequireGlobal(realm, thisValue, "name");
            return JsValue.String(name);
        });
        if (_owner is DedicatedWorkerHandle dedicated)
        {
            IdlInterfaces.Operation(realm, global, "postMessage", 1, (thisValue, args) =>
            {
                WorkerRealms.RequireGlobal(realm, thisValue, "postMessage");
                IdlMarshal.RequireArguments(realm, args, 1, "DedicatedWorkerGlobalScope", "postMessage");
                dedicated.PostToPage(MessagingBinding.Serialize(realm, args[0], MessagingBinding.ReadTransfer(realm, IdlMarshal.Argument(args, 1)), source: null, sameAgentCluster: true));
                return JsValue.Undefined;
            });
        }

        IdlInterfaces.Operation(realm, global, "close", 0, (thisValue, _) =>
        {
            WorkerRealms.RequireGlobal(realm, thisValue, "close");
            // Broadcast eligibility ends at the closing flag, even while
            // the worker continues its current script.
            BroadcastChannelBinding.Shutdown(_runtime);
            _thread.Close();
            return JsValue.Undefined;
        });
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
            var fetched = WorkerScriptFetch.FetchAsync(_owner.Http, url, blob, WorkerClient(), WorkerScriptKind.ImportedScript, RequestCredentials.SameOrigin, RequestCache.Default, _thread.Termination)
                .GetAwaiter().GetResult();
            if (fetched.IsErr)
            {
                throw DomExceptionBinding.Throw(realm, "NetworkError", $"Failed to execute 'importScripts': {fetched.Error}");
            }

            try
            {
                WorkerRealms.RunClassic(_runtime, fetched.Value.Source, fetched.Value.Url.ToString(), rethrow: true);
            }
            catch (JsThrow) when (fetched.Value.MutedErrors)
            {
                throw DomExceptionBinding.Throw(realm, "NetworkError", "The imported script failed.");
            }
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
        catch (JsParseException)
        {
            _owner.FireFetchError();
            _thread.Close();
        }

        EndBoot();
    }

    // Enables the message queues: each held message becomes a task, and the
    // page is released after them.
    private void EndBoot()
    {
        _start.ServiceWorkers?.Container?.StartMessages();
        var held = _heldMessages ?? [];
        _heldMessages = null;
        foreach (var message in held)
        {
            _thread.Post(message, null);
        }

        var hold = _bootHold;
        _bootHold = null;
        _thread.Post(static () => { }, hold);
    }

    private async Task<string?> FetchModule(StarlingUrl url, ModuleType type, CancellationToken ct)
    {
        // [HTML] "module type allowed": a CSS module script needs a window.
        if (type == ModuleType.Css)
        {
            return null;
        }

        var kind = type switch
        {
            ModuleType.Json => WorkerScriptKind.ImportedJsonModule,
            ModuleType.Text => WorkerScriptKind.ImportedTextModule,
            _ => WorkerScriptKind.ImportedModule,
        };

        var blob = url.IsBlob ? FileApiBinding.ResolveSameOrigin(Realm, url) : null;
        var fetched = await WorkerScriptFetch.FetchAsync(_owner.Http, url, blob, WorkerClient(), kind, _start.ModuleCredentials, RequestCache.Default, ct).ConfigureAwait(false);
        return fetched.IsOk ? fetched.Value.Source : null;
    }
}

/// <summary>What <see cref="WorkerRealms.Install"/> needs to set up one worker realm.</summary>
internal sealed class WorkerRealmSetup
{
    public required JsRuntime Runtime { get; init; }

    public required WorkerThread Thread { get; init; }

    public required StarlingHttpClient Http { get; init; }

    /// <summary>The document that stands for the worker's environment settings
    /// object, for the bindings that read a document's URL, origin and policies.</summary>
    public required Document ClientDocument { get; init; }

    public required Origin Origin { get; init; }
    public required BroadcastChannelHub BroadcastChannels { get; init; }

    /// <summary>The worker's URL when the realm is created.</summary>
    public required string Url { get; init; }

    public required bool IsSecureContext { get; init; }

    public required Func<CspList> Policies { get; init; }

    public required TrustedTypePolicyFactory TrustedTypes { get; init; }

    /// <summary>Receives the worker's console lines, on the worker thread.</summary>
    public required ConsoleSink Console { get; init; }

    /// <summary>Receives an error that the worker's global did not handle, on the worker thread.</summary>
    public required Action<ErrorInfo> ForwardError { get; init; }

    /// <summary>Keeps the worker's owner busy until the returned hold is disposed.</summary>
    public required Func<IDisposable> HoldOwner { get; init; }
}

/// <summary>The parts of a worker realm that every kind of worker shares
/// (HTML §10.2.1 <c>WorkerGlobalScope</c>). Every member runs on the worker's thread.</summary>
internal static class WorkerRealms
{
    /// <summary>Installs the realm-only web APIs of a worker, with no DOM.</summary>
    public static void Install(WorkerRealmSetup setup)
    {
        var runtime = setup.Runtime;
        var realm = runtime.Realm;
        var thread = setup.Thread;
        EnvironmentOrigins.SetSecureContext(realm, setup.IsSecureContext);
        WindowBinding.RegisterRuntime(runtime);
        realm.Microtasks.Enqueued = thread.Wake;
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
        realm.ConsoleSink = setup.Console;
        ErrorReporting.ForwardUnhandledErrors(realm, setup.ForwardError);
        WindowBinding.SetParsedDocumentUrl(setup.ClientDocument, setup.Url);
        EnvironmentOrigins.Set(setup.ClientDocument, setup.Origin);

        EventTargetBinding.Install(realm);
        DomExceptionBinding.Install(realm);
        DomStringListBindings.Install(realm);
        CoreWebApiBinding.Install(runtime);
        FetchBinding.Install(runtime, setup.Http, setup.ClientDocument);
        FontFaceBinding.Install(runtime, setup.ClientDocument, setup.Http, worker: true);
        TimersBinding.Install(runtime, thread.Loop, "WorkerGlobalScope");
        MessagingBinding.InstallChannel(runtime);
        BroadcastChannelBinding.Install(runtime, setup.BroadcastChannels, setup.Origin);
        PerformanceBinding.InstallWorker(runtime,
            () => (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalMilliseconds, () => thread.NowMilliseconds, setup.Url);
        WebSocketBinding.Install(runtime, setup.Http, setup.ClientDocument);
        CryptoBinding.Install(runtime);
        FileApiBinding.InstallWorker(realm, setup.Http.BlobUrls, setup.Origin, task => thread.Post(task, null));
        WebAssemblyBinding.Install(runtime);
        WebAssemblyBinding.HoldOwnerWhileBusy(realm, setup.HoldOwner);
        // Violation events fire only in windows.
        StringCompilation.Install(realm, setup.Policies, static _ => { });
        TrustedTypesBindings.Install(realm);
        TrustedTypeSinks.Install(realm, setup.TrustedTypes);
        GeometryBindings.Install(realm);
        WebGpuBindings.InstallWithNamespaces(realm);
    }

    /// <summary>Defines the members of <c>WorkerGlobalScope</c>, which is not
    /// [Global], on its prototype, and <c>reportError</c> on the global.
    /// <paramref name="caches"/> is the Cache API map of <c>caches</c>, or null
    /// when the worker has no storage key.</summary>
    public static void DefineScopeMembers(JsRealm realm, JsObject scopeProto, Func<WorkerLocation> location, WorkerNavigator navigator,
        bool isSecureContext, TrustedTypePolicyFactory trustedTypes, CacheNameMap? caches, Action<JsValue[]> importScripts)
    {
        WorkerScopeBindings.Install(realm);
        MediaCapabilitiesBindings.Install(realm);
        IdlInterfaces.Getter(realm, scopeProto, "trustedTypes", _ => IdlInterfaces.Wrap(realm, trustedTypes));
        CachesBindings.Install(realm);
        StorageManagerBindings.Install(realm);
        if (IdlInterfaces.IsSecureContext(realm))
        {
            var cacheStorage = IdlInterfaces.Wrap(realm, new CacheStorage(caches));
            IdlInterfaces.Getter(realm, scopeProto, "caches", thisValue =>
            {
                RequireGlobal(realm, thisValue, "caches");
                return cacheStorage;
            });
        }

        IdlInterfaces.Getter(realm, scopeProto, "self", thisValue => RequireGlobal(realm, thisValue, "self"));
        IdlInterfaces.Getter(realm, scopeProto, "fonts", thisValue =>
        {
            RequireGlobal(realm, thisValue, "fonts");
            return FontFaceBinding.WorkerFonts(realm);
        });
        IdlInterfaces.Getter(realm, scopeProto, "location", thisValue =>
        {
            RequireGlobal(realm, thisValue, "location");
            return IdlInterfaces.Wrap(realm, location());
        });
        var navigatorObject = IdlInterfaces.Wrap(realm, navigator);
        IdlInterfaces.Getter(realm, scopeProto, "navigator", thisValue =>
        {
            RequireGlobal(realm, thisValue, "navigator");
            return navigatorObject;
        });
        var secure = JsValue.Boolean(isSecureContext);
        IdlInterfaces.Getter(realm, scopeProto, "isSecureContext", thisValue =>
        {
            RequireGlobal(realm, thisValue, "isSecureContext");
            return secure;
        });
        IdlInterfaces.Operation(realm, scopeProto, "importScripts", 0, (thisValue, args) =>
        {
            RequireGlobal(realm, thisValue, "importScripts");
            importScripts(args);
            return JsValue.Undefined;
        });

        // HTML §8.1.4.6 reportError(e).
        EventTargetBinding.DefineMethod(realm, realm.GlobalObject, "reportError", (_, args) =>
        {
            IdlMarshal.RequireArguments(realm, args, 1, null, "reportError");
            ErrorReporting.Report(realm, args[0], thrown: null, "Uncaught");
            return JsValue.Undefined;
        }, length: 1);
    }

    // Web IDL "this" rule for a global's members: undefined or null means the
    // global object itself.
    public static JsValue RequireGlobal(JsRealm realm, JsValue thisValue, string member)
    {
        if (thisValue.IsNullish || (thisValue.IsObject && ReferenceEquals(thisValue.AsObject, realm.GlobalObject)))
        {
            return JsValue.Object(realm.GlobalObject);
        }

        throw new JsThrow(realm.NewTypeError($"Illegal invocation: '{member}' called on an object that is not the worker global scope."));
    }

    // The bindings above share installers with the page. A worker exposes only
    // what Web IDL exposes in it, so the Window-only interfaces go.
    public static void RemoveWindowOnlyInterfaces(JsRealm realm)
    {
        var global = realm.GlobalObject;
        foreach (var name in Generated.DeclarativeMembersGenerated.WindowOnlyNames)
        {
            if (global.GetOwnPropertyDescriptor(name) is not null)
            {
                global.Delete(name);
            }
        }
    }

    /// <summary>HTML "run a classic script". With <paramref name="rethrow"/>,
    /// an exception propagates to the caller; otherwise it is reported.
    /// Returns false when the script did not parse or threw.</summary>
    public static bool RunClassic(JsRuntime runtime, string source, string label, bool rethrow)
    {
        var realm = runtime.Realm;
        Chunk chunk;
        try
        {
            chunk = JsCompiler.Compile(runtime.SourceCache.ParseScript(source), label);
        }
        catch (JsParseException ex)
        {
            if (rethrow)
            {
                throw JsThrow.FromParseError(realm, ex, label);
            }

            ErrorReporting.ReportParseError(realm, ex, label);
            return false;
        }

        if (rethrow)
        {
            // importScripts() runs inside the caller's script, so the
            // microtask checkpoint waits until that script ends.
            new JsVm(runtime).RunEval(chunk);
            return true;
        }

        return RunCompiled(runtime, chunk);
    }

    public static bool RunCompiled(JsRuntime runtime, Chunk chunk)
    {
        try
        {
            new JsVm(runtime).Run(chunk);
            return true;
        }
        catch (JsThrow ex)
        {
            ErrorReporting.Report(runtime.Realm, ex.Value, ex, "Uncaught");
            return false;
        }
    }
}
