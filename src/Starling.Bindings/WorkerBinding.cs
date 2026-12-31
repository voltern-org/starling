// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting.IndexedDb;
using Starling.Js.Hosting.Workers;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Fetch;
using Starling.Url;
using ConsoleLevel = Starling.Js.Runtime.ConsoleLevel;

namespace Starling.Bindings;

// A nested constructor must not get a fresh thread allowance.
internal sealed class WorkerQuota
{
    private int _running;

    public T Launch<T>(JsRealm realm, Func<T> launch)
    {
        if (Interlocked.Increment(ref _running) > WorkerBinding.MaxRunningWorkers)
        {
            Release();
            throw DomExceptionBinding.Throw(realm, "QuotaExceededError", "Too many running workers.");
        }

        // Only a started thread releases its slot from the exit callback.
        try
        {
            return launch();
        }
        catch
        {
            Release();
            throw;
        }
    }

    public void Release() => Interlocked.Decrement(ref _running);
}

internal interface IWorkerOwner
{
    StarlingHttpClient Http { get; }
    IDisposable HoldPage();
    void Console(ConsoleLevel level, string text);
    void FireFetchError();
    void ForwardError(ErrorInfo info);
}

/// <summary>
/// The page's side of one dedicated worker: the implementation behind a
/// <c>Worker</c> object. Members marked "worker thread" are the only ones the
/// worker calls. Each turns into a task on the page's queue.
/// </summary>
internal sealed class DedicatedWorkerHandle : IWorkerOwner
{
    private readonly JsRealm _page;
    private readonly JsRuntime _pageRuntime;
    private readonly WorkerThread _thread;
    private readonly CancellationToken _pageLifetime;
    private WorkerScope? _scope;
    private volatile bool _terminated;

    private DedicatedWorkerHandle(JsRuntime pageRuntime, StarlingHttpClient http, CancellationToken pageLifetime, WorkerStart start)
    {
        _pageRuntime = pageRuntime;
        _page = pageRuntime.Realm;
        AgentCluster = AgentClusters.Of(_page);
        _pageLifetime = pageLifetime;
        Http = http;
        CanvasHost = CanvasBindings.HostForFrame(_page);
        _thread = new WorkerThread(thread =>
        {
            var (scope, steps) = WorkerScope.Create(thread, this, start);
            _scope = scope;
            return steps;
        }, Faulted, () =>
        {
            try
            {
                _scope?.Exit();
            }
            finally
            {
                start.Quota.Release();
            }
        }, pageLifetime);
    }

    public StarlingHttpClient Http { get; }

    /// <summary>The owner's agent cluster key, which the worker joins.</summary>
    public string AgentCluster { get; }

    /// <summary>The worker's canvas host: the page's, with a pixel scope of its
    /// own that ends with the worker. Null when the page has no canvas host.</summary>
    internal CanvasHost? CanvasHost { get; }

    /// <summary>True until the worker's thread has ended.</summary>
    public bool IsRunning => !_thread.Join(TimeSpan.Zero);

    /// <summary>Create the worker and start its thread. Its first task fetches
    /// and runs the script. The page stays busy until that task ends.</summary>
    public static DedicatedWorkerHandle Start(JsRuntime pageRuntime, StarlingHttpClient http, CancellationToken pageLifetime, WorkerStart start)
    {
        var handle = new DedicatedWorkerHandle(pageRuntime, http, pageLifetime, start);
        handle._thread.Post(() => handle._scope!.Boot(), FetchBinding.TrackFetch(pageRuntime));
        handle._thread.Start();
        return handle;
    }

    /// <summary>HTML <c>worker.terminate()</c>.</summary>
    public void Terminate()
    {
        _terminated = true;
        _thread.Terminate();
    }

    /// <summary>Wait for the worker's thread to end after
    /// <see cref="Terminate"/>. Returns false on timeout.</summary>
    public bool Join(TimeSpan timeout) => _thread.Join(timeout);

    /// <summary>Send a message to the worker. The page stays busy until the
    /// worker has handled it.</summary>
    public void PostMessage(SerializedMessage message)
    {
        if (_terminated)
        {
            return;
        }

        _thread.Post(() => _scope!.Receive(message), FetchBinding.TrackFetch(_pageRuntime));
    }

    /// <summary>Keeps the page busy until the returned hold is disposed.</summary>
    public IDisposable HoldPage() => FetchBinding.TrackFetch(_pageRuntime);

    /// <summary>Worker thread: fire <c>message</c> at the <c>Worker</c> object.</summary>
    public void PostToPage(SerializedMessage message) =>
        ToPage(() => MessagingBinding.DispatchSerialized(_page, Target(), message, "", JsValue.Null));

    /// <summary>Worker thread: the script could not be fetched. Fire a plain
    /// <c>error</c> event at the <c>Worker</c> object.</summary>
    public void FireFetchError() =>
        ToPage(() => ErrorReporting.RunWithVm(_page, () => WebSocketBinding.Fire(Target(), new Event("error"))));

    /// <summary>Worker thread: an error that the worker's global did not
    /// handle. Fire it at the <c>Worker</c> object, then report it at the
    /// page's global unless a handler canceled it (HTML §10.2.4 "run a
    /// worker", "report an exception" step 7).</summary>
    public void ForwardError(ErrorInfo info) =>
        ToPage(() =>
        {
            if (!ErrorReporting.DispatchError(_page, Target(), info))
            {
                ErrorReporting.ReportError(_page, info);
            }
        });

    /// <summary>Worker thread: a console line from the worker.</summary>
    public void Console(ConsoleLevel level, string text)
    {
        if (!_pageLifetime.IsCancellationRequested)
        {
            _page.Microtasks.Enqueue(() => _page.ConsoleSink(level, text));
        }
    }

    private void Faulted(Exception ex) => Console(ConsoleLevel.Error, $"Worker stopped: {ex.Message}");

    // After terminate() the page drops what the worker already sent.
    private void ToPage(Action task) =>
        MessagingBinding.PostTask(_page, from: null, () =>
        {
            if (!_terminated && !_pageLifetime.IsCancellationRequested)
            {
                task();
            }
        });

    private EventTarget Target() => WebSocketBinding.Target(_page, this);
}

/// <summary>Installs <c>Worker</c> on a page and stops its workers.</summary>
public static partial class WorkerBinding
{
    // Each worker is one thread, so a page that creates workers in a loop must
    // not create threads without bound.
    internal const int MaxRunningWorkers = 64;

    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(5);

    private sealed class PageWorkers(JsRuntime runtime, StarlingHttpClient http, Document document, IndexedDbStorage indexedDb, WorkerStart? owner)
    {
        public IndexedDbStorage IndexedDb { get; } = indexedDb;
        public WorkerNavigator? Navigator { get; } = owner?.Navigator;
        public WorkerQuota Quota { get; } = owner?.Quota ?? new WorkerQuota();
        public JsRuntime Runtime { get; } = runtime;
        public StarlingHttpClient Http { get; } = http;
        public Document Document { get; } = document;
        public CancellationTokenSource Lifetime { get; } = new();
        public List<DedicatedWorkerHandle> Workers { get; } = [];
        public HashSet<SharedRun> Shared { get; } = [];
    }

    private static readonly ConditionalWeakTable<JsRealm, PageWorkers> Pages = [];

    internal static void Install(JsRuntime runtime, StarlingHttpClient http, Document document, IndexedDbStorage indexedDb, WorkerStart? owner)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(document);

        var realm = runtime.Realm;
        if (Pages.TryGetValue(realm, out _))
        {
            return;
        }

        Pages.Add(realm, new PageWorkers(runtime, http, document, indexedDb, owner));
        WorkersBindings.Install(realm);
        Register<DedicatedWorkerHandle>();
        if (owner is null)
        {
            InstallSharedWorker(realm);
            Register<SharedConnection>();
        }

        void Register<T>() where T : class => IdlInterfaces.RegisterWrapper<T>(realm, (prototype, implementation) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, implementation);
            EventTargetBinding.BindWrapper(wrapper, new InMemoryEventTarget());
            return wrapper;
        });

        Generated.DeclarativeMembersGenerated.Install(realm, "Worker");

        // The generator leaves these to code because the names are also
        // Window-reflecting body handlers.
        var prototype = IdlInterfaces.ExistingPrototype(realm, "Worker");
        EventTargetBinding.DefineEventHandlerAccessor(realm, prototype, "message", reflectWindow: false);
        EventTargetBinding.DefineEventHandlerAccessor(realm, prototype, "messageerror", reflectWindow: false);
    }

    /// <summary>Terminate every worker of the runtime's page and wait for
    /// their threads to end. Script stuck in a loop is aborted.</summary>
    public static void Shutdown(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!Pages.TryGetValue(runtime.Realm, out var page))
        {
            return;
        }

        page.Lifetime.Cancel();
        ReleaseSharedWorkers(page);
        DedicatedWorkerHandle[] workers;
        lock (page.Workers)
        {
            workers = [.. page.Workers];
            page.Workers.Clear();
        }

        foreach (var worker in workers)
        {
            worker.Terminate();
        }

        foreach (var worker in workers)
        {
            worker.Join(JoinTimeout);
        }
    }

    private static PageWorkers PageFor(JsRealm realm) => Pages.TryGetValue(realm, out var page)
        ? page : throw new InvalidOperationException("Workers are not installed in this realm.");

    internal static Func<DedicatedWorkerHandle> Construct(JsRealm realm, JsValue[] args)
    {
        var page = PageFor(realm);
        IdlMarshal.RequireArguments(realm, args, 1, "Worker", "constructor");
        var text = TrustedTypeSinks.ScriptUrl(realm, args[0], "Worker constructor");
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "WorkerOptions");
        var credentials = Credentials(realm, options);
        var nameValue = IdlMarshal.DictionaryMember(realm, options, "name");
        var name = nameValue.IsUndefined ? "" : IdlMarshal.ToDomString(realm, nameValue);
        var isModule = Enum(realm, options, "type", "classic", "classic", "module") == "module";
        var start = Prepare(page, text, name, isModule, credentials, "Worker");
        return () =>
        {
            lock (page.Workers)
            {
                CheckQuota(page);
                var worker = page.Quota.Launch(realm, () => DedicatedWorkerHandle.Start(page.Runtime, page.Http, page.Lifetime.Token, start));
                page.Workers.Add(worker);
                return worker;
            }
        };
    }

    private static void CheckQuota(PageWorkers page)
    {
        page.Workers.RemoveAll(w => !w.IsRunning);
        page.Shared.RemoveWhere(w => w.Thread.IsClosing);
        if (page.Workers.Count + page.Shared.Count >= MaxRunningWorkers)
        {
            throw DomExceptionBinding.Throw(page.Runtime.Realm, "QuotaExceededError",
                $"A page can run at most {MaxRunningWorkers} workers.");
        }
    }

    private static RequestCredentials Credentials(JsRealm realm, JsObject? options) =>
        Enum(realm, options, "credentials", "same-origin", "omit", "same-origin", "include") switch
        {
            "omit" => RequestCredentials.Omit,
            "include" => RequestCredentials.Include,
            _ => RequestCredentials.SameOrigin,
        };

    private static WorkerStart Prepare(PageWorkers page, string text, string name, bool isModule, RequestCredentials credentials, string constructor)
    {
        var realm = page.Runtime.Realm;
        var baseUrl = page.Document.BaseUrl;
        var parsed = baseUrl is null ? UrlParser.Parse(text) : UrlParser.Parse(text, baseUrl);
        if (parsed.IsErr)
        {
            throw DomExceptionBinding.Throw(realm, "SyntaxError", $"Failed to construct '{constructor}': The URL '{text}' is invalid.");
        }

        var client = UrlParser.Parse(WindowBinding.UrlFor(realm, page.Document));
        var clientUrl = client.IsOk ? client.Value : parsed.Value;
        // A data: worker has an opaque origin and no storage key.
        WorkerNavigator navigator;
        if (page.Navigator is { } parent)
        {
            navigator = new WorkerNavigator(parent, parsed.Value.IsData ? null : parent.Storage.Shelf);
        }
        else
        {
            var window = WindowBinding.NavigatorFor(realm) ?? throw new InvalidOperationException("Worker needs a window.");
            navigator = new WorkerNavigator(window, parsed.Value.IsData ? null : window.Storage.Shelf);
        }

        var serviceWorkers = constructor == "Worker" && ServiceWorkerBinding.ContainerFor(realm) is { Closed: false } container
            ? new DedicatedWorkerServiceWorkers(container.Environment, parsed.Value.IsBlob ? container.ControllerRecord : null, parsed.Value,
                parsed.Value.IsData ? null : container.Environment.StorageKey)
            : null;
        var creator = new FetchClient(clientUrl, EnvironmentOrigins.Of(realm, page.Document), EnvironmentPolicies.ForRequest(realm, page.Document),
            EnvironmentLocalFiles.Of(realm, page.Document), Js.Hosting.DocumentReferrers.LivePolicyOf(page.Document))
        {
            EmbedderPolicy = Js.Hosting.DocumentEmbedderPolicies.Of(page.Document),
            ServiceWorker = serviceWorkers is null ? null : serviceWorkers.MainScript,
        };
        return new WorkerStart(parsed.Value, creator, name, isModule, navigator)
        {
            IndexedDb = page.IndexedDb,
            BroadcastChannels = BroadcastChannelBinding.Channels(realm).Hub,
            Quota = page.Quota,
            ModuleCredentials = isModule ? credentials : RequestCredentials.SameOrigin,
            ScriptBlob = parsed.Value.IsBlob ? FileApiBinding.ResolveSameOrigin(realm, parsed.Value) : null,
            IsSecureContext = EnvironmentOrigins.IsSecureContext(realm),
            SourceCache = realm.OwnerRuntime?.SourceCache ?? ParsedSourceCache.Shared.NewPartition(),
            ServiceWorkers = serviceWorkers,
        };
    }

    private static string Enum(JsRealm realm, JsObject? options, string member, string fallback, params string[] values)
    {
        var value = IdlMarshal.DictionaryMember(realm, options, member);
        if (value.IsUndefined)
        {
            return fallback;
        }

        var text = IdlMarshal.ToDomString(realm, value);
        return Array.IndexOf(values, text) >= 0
            ? text
            : throw new JsThrow(realm.NewTypeError($"Failed to construct 'Worker': '{text}' is not a valid value for {member}."));
    }
}

internal static partial class WorkersBindings
{
    private static partial Func<DedicatedWorkerHandle> ConstructWorker(JsRealm realm, JsValue[] args) =>
        WorkerBinding.Construct(realm, args);

    private static partial JsValue WorkerPostMessage(JsRealm realm, DedicatedWorkerHandle self, JsValue[] args)
    {
        self.PostMessage(MessagingBinding.Serialize(realm, args[0], MessagingBinding.ReadTransfer(realm, IdlMarshal.Argument(args, 1)), source: null, sameAgentCluster: true));
        return JsValue.Undefined;
    }
}

internal static partial class WorkerScopeBindings
{
    private static readonly ConditionalWeakTable<JsObject, JsObject> Languages = [];

    private static partial JsValue WorkerNavigatorLanguages(JsRealm realm, WorkerNavigator self, JsObject wrapper) =>
        JsValue.Object(Languages.GetValue(wrapper, _ => IdlMarshal.FrozenArray(realm, [.. self.Languages.Select(JsValue.String)]).AsObject));
}
