using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common.Diagnostics;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Bytecode;
using Starling.Js.Modules;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Js.Hosting;
using Starling.Loop;
using StarlingUrl = global::Starling.Url.Url;
using ConsoleLevel = global::Starling.Js.Hosting.ConsoleLevel;
using JsConsoleLevel = global::Starling.Js.Runtime.ConsoleLevel;
using Starling.Net.Fetch;

namespace Starling.Bindings.Backend;

/// <summary>
/// The default JS backend: a thin <see cref="IScriptSession"/> wrapper over the
/// from-scratch <c>Starling.Js</c> engine. It encapsulates exactly the wiring
/// that previously lived inline in <c>StarlingEngine.BeginScripts</c> /
/// <c>ExecuteScript</c> / <c>RunModuleScriptAsync</c> / <c>Fire*</c> / the pump
/// methods: it owns the <see cref="JsRuntime"/> and the simulated
/// <see cref="WebEventLoop"/>, installs the Window/Timers/AnimationFrame
/// bindings, owns the dynamic <c>&lt;script src&gt;</c> runner + the
/// script <c>src</c> steps of its document + the runtime-injection routing,
/// runs classic and module scripts, fires DOMContentLoaded/load, drains
/// microtasks, and advances the loop one pump iteration at a time.
/// </summary>
/// <remarks>
/// All JS-engine knowledge stays inside this assembly. The engine talks only to
/// <see cref="IScriptSession"/>, so the engine's script orchestration never
/// depends on the Starling JS engine's internals.
/// </remarks>
internal sealed class StarlingScriptSession : IScriptSession
{
    private readonly JsRuntime _runtime;
    private readonly WebEventLoop _loop;
    private readonly LoopClock _clock;
    // When the clock last took the real time that script used in its task.
    private long _taskTimeReadAt;

    /// <summary>The longest a frame runs window tasks after the first, so a scheduler that posts its next slice
    /// as a message, such as React's, yields to the host between frames.</summary>
    private static readonly TimeSpan WindowTaskBudget = TimeSpan.FromMilliseconds(8);
    private readonly Document _document;
    private readonly Action<Element> _scriptSrcSet;
    private readonly StarlingUrl _baseUrl;
    private readonly ScriptFetcherDelegate _fetcher;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly StarlingDynamicScriptRunner _dynamicRunner;
    private readonly StarlingModuleHost _moduleHost;
    private readonly ModuleLoader _moduleLoader;
    private readonly Func<int, bool> _traverseHistory;
    private readonly Js.Hosting.IndexedDb.IdbFactory? _indexedDb;
    private readonly IDisposable _animationClock;
    private readonly ScriptSessionOptions _options;
    private readonly StarlingScriptSession? _parent;

    // The frame element of a frame's window. Null for the window of a page.
    private readonly Element? _container;

    // HTML "scripting is disabled": the document's flags are fixed when it is created,
    // and a session serves one document.
    private readonly bool _scriptingDisabled;
    private readonly List<StarlingScriptSession> _frames = [];
    private readonly Lock _frameLoadLock = new();
    private readonly List<Task> _frameFetches = [];
    private readonly Queue<Action> _waitingFrameLoads = new();
    private int _frameLoads;
    private bool _disposed;

    // The window of each realm a session owns, so a frame's window can be ended by realm.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsRealm, StarlingScriptSession> Sessions = [];

    // The last frame time a frame window ran its animation frame callbacks at.
    private long _lastFrameMs = -1;
    private bool _renderedFrame;
    private (int Sheets, int HostLayout) _reportedMediaInputs;

    // Live-phase clock tracking on a stepped clock. The host drives PumpFrame with a
    // cumulative "ms since it began driving" stopwatch; the loop's clock moves by the
    // per-tick delta so timers scheduled past load fire.
    private bool _liveStarted;
    private long _livePrevElapsedMs;

    // The clock time at which this window's document fired load.
    private long? _loadFiredMs;

    private Action<ConsoleLevel, string> _consoleSink = static (_, _) => { };

    /// <summary>Creates the window of a page.</summary>
    /// <param name="options">The page and its host services.</param>
    /// <param name="sourceCache">The cache whose partitions the window, its
    /// frames and its workers parse through, one partition per site.</param>
    public StarlingScriptSession(ScriptSessionOptions options, ParsedSourceCache sourceCache)
        : this(options, sourceCache, parent: null, container: null)
    {
    }

    // A frame's window shares its parent's event loop: its clock reads the parent's
    // and one microtask checkpoint serves both realms.
    private StarlingScriptSession(ScriptSessionOptions options, ParsedSourceCache sourceCache, StarlingScriptSession? parent, Element? container)
    {
        ArgumentNullException.ThrowIfNull(sourceCache);
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _parent = parent;
        _container = container;
        _document = options.Document;
        _scriptingDisabled = DocumentSandboxing.ScriptingDisabled(_document);
        _baseUrl = options.BaseUrl;
        _fetcher = options.Fetcher;
        _loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        _log = _loggerFactory.CreateLogger<StarlingScriptSession>();
        _clock = options.Clock;
        _loop = CreateLoop(options, parent);
        if (_clock == LoopClock.Stepped && parent is null && options.WindowState.Navigation.Fetch is not null)
        {
            // HR Time 3 §4: the time origin is the navigation start, so the page
            // clock begins after the fetch and parse that came before this session.
            _loop.AdvanceClockTo(Math.Ceiling(options.WindowState.Navigation.Since(System.Diagnostics.Stopwatch.GetTimestamp())));
        }

        if (_clock == LoopClock.Stepped && parent is null && options.LateStartFrameMs is { } frameMs)
        {
            // The page has been shown on the host's frame clock since it loaded, so this realm's clock continues
            // from that frame time.
            _loop.AdvanceClockTo(frameMs);
            _liveStarted = true;
            _livePrevElapsedMs = frameMs;
        }

        _runtime = parent?.AgentFor(options.WindowState.Origin)?.CreateRuntimeInSameAgent()
            ?? new JsRuntime { SourceCache = ScriptCachePartitions.For(sourceCache, options.WindowState) };
        if (_clock == LoopClock.Stepped)
        {
            // A wall clock already counts the time script runs.
            _loop.TaskTime = TaskTime;
        }
        if (parent is not null)
        {
            _runtime.JoinEventLoop(parent.Root._runtime);
            _consoleSink = (level, message) => parent._consoleSink(level, message);
        }

        // HR Time 3 §2.1: the wall clock and the monotonic clock count at the
        // same rate. Date.now() therefore advances with the simulated loop clock
        // behind performance.now() and rAF timestamps; animation libraries that
        // tick on Date.now() would otherwise stall while frames run.
        _runtime.Realm.TimeProvider = new LoopWallClock(_loop);

        // Stop button / supersede signal. The VM's dispatch loop polls this
        // every ~1024 opcodes and throws OperationCanceledException, which the
        // engine's navigation catch unwinds without treating as a script error.
        _runtime.AbortToken = options.AbortToken;

        // Route the realm's console through the host sink. The realm sink uses
        // Starling.Js.ConsoleLevel; map to the hosting-neutral enum here so the
        // engine never sees an engine-specific type.
        _runtime.Realm.ConsoleSink = (level, message) => _consoleSink(MapLevel(level), message);

        // A page whose promise chain never ends must still return control to
        // the host. The jobs past the limit run at the next checkpoint.
        _runtime.Realm.Microtasks.CheckpointJobLimit = MicrotaskCheckpointJobLimit;

        if (options.WorkQueued is { } workQueued)
        {
            // A job that the thread running the loop queues is seen by the pump that thread is in, which
            // reports leftover work through HasRunnableTasks.
            var runtime = _runtime;
            _runtime.Realm.Microtasks.Enqueued = () =>
            {
                if (!runtime.IsCurrentThreadRunningLoop)
                {
                    workQueued();
                }
            };
            // The settle and the load read these counts, which can drop after the completion's task has run.
            FetchBinding.SignalOnRelease(_runtime, workQueued);
        }

        _traverseHistory = WindowBinding.Install(_runtime, _document, options.WindowState, new WindowInstallOptions(
            InnerWidth: options.ViewportWidth,
            InnerHeight: options.ViewportHeight,
            HttpClient: options.Http,
            LayoutHost: options.LayoutHost,
            MonotonicTimeMs: () => _loop.PreciseNowMilliseconds)
        {
            DevicePixelRatio = options.DevicePixelRatio,
            CanvasHost = options.CanvasHost is { } canvasHost && options.LayoutHost is { } layoutHost
                ? CanvasBindings.WithStyles(canvasHost, layoutHost, _document)
                : options.CanvasHost,
        });

        // setTimeout / setInterval / rAF / idle callbacks ride the same simulated
        // WebEventLoop clock; PumpOnce and PumpFrame advance it.
        TimersBinding.Install(_runtime, _loop, "Window");
        AnimationFrameBinding.Install(_runtime, _loop);
        _loop.EvaluateMediaQueries = EvaluateMediaQueries;
        _animationClock = WebAnimationsBinding.AttachFrameClock(_runtime, _document, _loop);
        _loop.Paint = now =>
        {
            _renderedFrame = true;
            // HTML focus fixup runs after the frame callbacks, including
            // during load. PageSession also checks box visibility after layout.
            HtmlFocus.FixUp(_document, focusedElementIsRendered: true, EventDispatch.Direct);
            SnapshotIntrinsicSizes();
            Html.MediaCapture.MediaStreamTrack.PaintFrames(_document, now);
        };
        MessagingBinding.Install(_runtime);
        if (parent is not null)
        {
            BroadcastChannelBinding.SetLoopOwner(_runtime.Realm, parent.Root._runtime.Realm);
        }
        WorkerBinding.Install(_runtime, options.Http, _document, options.WindowState.IndexedDb, owner: null);
        ServiceWorkerBinding.Install(_runtime, _document, options.WindowState, options.Http);
        // Frame windows have no storage partition of their own yet, so they get no indexedDB.
        _indexedDb = parent is null ? IndexedDbBinding.Install(_runtime, options.WindowState) : null;
        IdleCallbackBindings.Install(_runtime, _loop);
        FullscreenBindings.Install(_runtime, _loop);
        WebGLBindings.InstallPresentation(_runtime.Realm, _loop);

        // HTML §8.1.5.2: a module script's descendants are fetched in cors mode,
        // with the nonce of the script element whose graph is being fetched.
        _moduleHost = new StarlingModuleHost(() => _document.BaseUrl,
            (url, type, token) => FetchModuleText(url, type, _moduleLoader!.StartingFetchFor as ModuleFetchOptions, token),
            options.Http,
            () => new Net.FetchClient(_baseUrl, WindowProxies.OriginOf(_runtime.Realm),
                EnvironmentPolicies.Of(_runtime.Realm, _document).Snapshot(), EnvironmentLocalFiles.Of(_runtime.Realm, _document),
                DocumentReferrers.LivePolicyOf(_document))
            {
                ServiceWorker = ServiceWorkerFetch.ForDocument(_document),
            });
        _moduleLoader = new ModuleLoader(_runtime, _moduleHost)
        {
            // [HTML] Each finished fetch is a networking task on this window's event loop.
            FetchCompleted = () => WindowEventLoop.Post(_runtime.Realm, () => _runtime.WithActiveVm(() => _moduleLoader!.RunCompletedFetches())),
            CssModuleFactory = CreateCssModuleSheet,
        };

        // Dynamic <script src=…> path (HTML §4.12.1 "prepare a script"). The
        // runner shares the session's fetch delegate; it is registered before
        // the NodeConnected hook so the hook can route script-inserted async /
        // external scripts to it.
        _dynamicRunner = new StarlingDynamicScriptRunner(
            _loggerFactory, _runtime,
            (url, cors, metadata, csp, referrerPolicy, localFiles, token) => _fetcher(url, cors, metadata, csp, referrerPolicy, localFiles, token),
            () => EnvironmentPolicies.Of(_runtime.Realm, _document),
            () => EnvironmentLocalFiles.Of(_runtime.Realm, _document),
            StartModuleScript,
            _moduleLoader,
            options.WorkQueued,
            _lifetime.Token);
        _scriptSrcSet = PrepareInsertedScript;
        HtmlScriptElements.AttachSrcSteps(_document, _scriptSrcSet);
        _document.ScriptChildrenInserted = _scriptSrcSet;

        _abortToken = options.AbortToken;
        Html.DynamicMarkupInsertion.For(_document).ScriptHost = CreateDynamicMarkupHost();

        // HTML "prepare the script element" for scripts that page script inserts. A
        // host that also loads other resources replaces this with a handler that
        // calls OnScriptElementConnected too.
        _document.NodeConnected = node =>
        {
            if (node is Element element)
            {
                DocumentCsp.MetaInserted(element);
                DocumentReferrers.MetaInserted(element);
                InlineCsp.ElementConnected(element);
            }

            OnScriptElementConnected(node);
        };
        Sessions.AddOrUpdate(_runtime.Realm, this);
        IFrameBinding.RegisterWindowFactory(_runtime.Realm, CreateFrameWindow);
    }

    private StarlingScriptSession Root => _parent?.Root ?? this;

    // A frame's window reads its page's clock.
    private static WebEventLoop CreateLoop(ScriptSessionOptions options, StarlingScriptSession? parent) => (options.Clock, parent) switch
    {
        (LoopClock.Stepped, null) => new WebEventLoop(),
        (LoopClock.Stepped, { } page) => new WebEventLoop(() => page._loop.NowMilliseconds),
        (LoopClock.Wall, null) => new WebEventLoop(SinceTimestamp(TimeOrigin(options))),
        (LoopClock.Wall, { } page) => new WebEventLoop(() => page._loop.PreciseNowMilliseconds),
        _ => throw new InvalidOperationException($"Unknown loop clock {options.Clock}."),
    };

    private static Func<double> SinceTimestamp(long origin) => () => System.Diagnostics.Stopwatch.GetElapsedTime(origin).TotalMilliseconds;

    // HR Time 3 §4: the time origin of a fetched document is its navigation start, on the Stopwatch clock. A
    // document created without a fetch starts its clock with its window. A window that starts after its document
    // loaded continues from the host's frame time, which counts from the document's commit.
    private static long TimeOrigin(ScriptSessionOptions options)
    {
        if (options.WindowState.Navigation.Fetch is not null)
        {
            return options.WindowState.Navigation.Start;
        }

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        return options.LateStartFrameMs is { } frameMs
            ? now - (long)(Math.Max(0, frameMs) / 1000.0 * System.Diagnostics.Stopwatch.Frequency)
            : now;
    }

    private JsRuntime? AgentFor(Url.Origin origin)
    {
        if (_options.WindowState.Origin == origin)
        {
            return _runtime;
        }

        // A cross-origin parent may separate a frame from a same-origin ancestor or sibling.
        foreach (var window in Root.Windows())
        {
            if (window._options.WindowState.Origin == origin)
            {
                return window._runtime;
            }
        }

        return null;
    }

    // A child document can have an observed size without scheduling any
    // callbacks of its own on the parent's rendering opportunity.
    private void SnapshotIntrinsicSizes()
    {
        _options.LayoutHost?.SnapshotIntrinsicSizes();
        foreach (var frame in _frames)
        {
            if (!frame._disposed)
            {
                frame.SnapshotIntrinsicSizes();
            }
        }
    }

    /// <summary>HTML "create a new browsing context and document" for a frame of this
    /// window: a window with its own realm, timers and tasks on this event loop.</summary>
    private JsRuntime CreateFrameWindow(IFrameBinding.BrowsingContext context)
    {
        var url = global::Starling.Url.UrlParser.Parse(context.DocumentUrl) is { IsOk: true } parsed ? parsed.Value : _baseUrl;
        // The initial window and the embedded document share the fitted viewport.
        var (width, height) = _options.LayoutHost?.GetFrameViewportSize(context.Frame)
            ?? (FrameSize(context.Frame, "width", 300), FrameSize(context.Frame, "height", 150));
        // ForFrame registers this document's resource host on the context.
        var layoutHost = _options.LayoutHost?.ForFrame(context.Frame, context.Document);
        var window = _options.WindowState.ForFrame(context.Context, IFrameBinding.NavigatorFor(context), IFrameBinding.TakeClientId(context));
        var fetcher = context.Resources?.CreateScriptFetcher?.Invoke(window, Lifetime) ?? _options.Fetcher;
        var frame = new StarlingScriptSession(_options with
        {
            Document = context.Document,
            BaseUrl = url,
            LayoutHost = layoutHost,
            WindowState = window,
            Fetcher = fetcher,
            ViewportWidth = width,
            ViewportHeight = height,
            CanvasHost = _options.CanvasHost is { } canvasHost ? canvasHost with { Pixels = canvasHost.Pixels.CreateChild() } : null,
        }, _runtime.SourceCache, this, context.Frame);
        _frames.Add(frame);
        context.Document.ResourceAttributeChanged = DocumentReferrers.MetaAttributeChanged;
        context.Resources?.AttachLinks(frame, fetcher);
        return frame._runtime;
    }

    /// <summary>Reserves one of the page's <see cref="IFrameBinding.MaxFrameWindows"/> frame
    /// slots for a frame load. False when the page is at the cap: <paramref name="retry"/>
    /// then runs when a slot frees. A true result must be followed by <see cref="EndFrameLoad"/>.</summary>
    internal bool TryBeginFrameLoad(Action retry)
    {
        var root = Root;
        lock (root._frameLoadLock)
        {
            if (root._disposed)
            {
                return false;
            }

            if (root.FrameWindowCount + root._frameLoads >= IFrameBinding.MaxFrameWindows)
            {
                root._waitingFrameLoads.Enqueue(retry);
                return false;
            }

            root._frameLoads++;
            return true;
        }
    }

    /// <summary>Ends a load that <see cref="TryBeginFrameLoad"/> reserved.</summary>
    internal void EndFrameLoad()
    {
        var root = Root;
        lock (root._frameLoadLock)
        {
            root._frameLoads--;
        }
    }

    /// <summary>Starts waiting frame loads while the page is under the cap.</summary>
    internal void StartWaitingFrameLoads()
    {
        var root = Root;
        while (true)
        {
            Action next;
            lock (root._frameLoadLock)
            {
                if (root._disposed || root._waitingFrameLoads.Count == 0
                    || root.FrameWindowCount + root._frameLoads >= IFrameBinding.MaxFrameWindows)
                {
                    return;
                }

                next = root._waitingFrameLoads.Dequeue();
            }

            next();
        }
    }

    internal bool IsEnded => _disposed;

    // Never disposed: a fetch that outlives the window still reads the token.
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>Cancelled when this window ends: the page navigates, the frame
    /// goes away, or the session is disposed.</summary>
    internal CancellationToken Lifetime => _lifetime.Token;

    /// <summary>Counts <paramref name="load"/> as host work until it completes, so
    /// <see cref="WhenFrameFetchesSettle"/> waits for it.</summary>
    internal void TrackFrameLoad(Task load)
    {
        var root = Root;
        lock (root._frameLoadLock)
        {
            root._frameFetches.RemoveAll(static task => task.IsCompleted);
            root._frameFetches.Add(load);
        }
    }

    /// <summary>Completes when the frame document fetches in flight now have finished.
    /// Their completions are then tasks on this page's event loop.</summary>
    public Task WhenFrameFetchesSettle()
    {
        var root = Root;
        lock (root._frameLoadLock)
        {
            return Task.WhenAll(root._frameFetches);
        }
    }

    public Task WhenFetchesQueued() => FetchBinding.WhenFetchesQueued(_runtime);

    /// <summary>The frame windows of this window and of every frame nested in it.</summary>
    public int FrameWindowCount
    {
        get
        {
            var count = 0;
            var pending = new Stack<StarlingScriptSession>();
            pending.Push(this);
            while (pending.TryPop(out var session))
            {
                foreach (var frame in session._frames)
                {
                    count++;
                    pending.Push(frame);
                }
            }

            return count;
        }
    }

    private static int FrameSize(Element frame, string attribute, int fallback) =>
        int.TryParse(frame.GetAttribute(attribute), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    /// <summary>The session that owns <paramref name="realm"/>, or null.</summary>
    internal static StarlingScriptSession? ForRealm(JsRealm realm) => Sessions.TryGetValue(realm, out var session) ? session : null;

    /// <summary>HTML "destroy a document": ends the frame window of <paramref name="realm"/>.
    /// Its timers, animation frames, tasks and fetch completions never run again.</summary>
    internal static void EndFrameWindow(JsRealm realm)
    {
        if (ForRealm(realm) is not { _parent: { } parent } session || session._disposed)
        {
            return;
        }

        parent._frames.Remove(session);
        session.FireUnload();
        session.Dispose();
        IdlInterfaces.Release(realm);
        parent.StartWaitingFrameLoads();
    }

    private readonly CancellationToken _abortToken;

    /// <summary>Runs the scripts that document.write markup inserts (HTML
    /// §13.2.6.4.8) on this session's realm.</summary>
    private Html.DynamicMarkupScriptHost CreateDynamicMarkupHost() => new()
    {
        RunInlineScript = script =>
        {
            if (!IsClassicJavascriptType(script))
            {
                return;
            }

            try
            {
                CustomElementsBinding.RunIsolated(_runtime.Realm,
                    () => RunClassicScript(script.ChildText, "<written inline>", script));
            }
            catch (ScriptThrow ex)
            {
                StarlingTelemetry.Counter("engine.script.failed", 1);
                StarlingScriptSessionLog.InjectedScriptError(_log, ex, "<written inline>");
            }
        },
        RunBlockingExternalScript = script =>
        {
            if (!_scriptingDisabled && IsClassicJavascriptType(script))
            {
                CustomElementsBinding.RunIsolated(_runtime.Realm, () => _dynamicRunner.RunBlocking(script));
            }
        },
        ParsingBlockingScriptReady = (script, resume) =>
            _scriptingDisabled || !IsClassicJavascriptType(script) || _dynamicRunner.ParsingBlockingReady(script, resume),
        QueueAsyncScript = script =>
        {
            if (!_scriptingDisabled)
            {
                _dynamicRunner.StartParserAsync(script);
            }
        },
        QueueDeferredScript = (script, writer) =>
        {
            if (!_scriptingDisabled)
            {
                _dynamicRunner.StartParserDeferred(script, writer);
            }
        },
        QueueStreamedDeferredScript = (stream, script) =>
        {
            if (!_scriptingDisabled)
            {
                _dynamicRunner.StartStreamDeferred(stream, script);
            }
        },
        RunStreamedDeferredScripts = _dynamicRunner.FinishStream,
        AbandonStreamedScripts = _dynamicRunner.AbandonStream,
        PerformMicrotaskCheckpoint = () => _runtime.WithActiveVm(static () => { }),
        PrepareImportMap = script =>
        {
            if (!_scriptingDisabled)
            {
                PrepareImportMap(script);
            }
        },
        EraseEventListenersAndHandlers = targets =>
        {
            foreach (var target in targets)
            {
                EventHandlers.Erase(target);
            }

            if (EventTargetBinding.ResolveHost(JsValue.Object(_runtime.Realm.GlobalObject)) is { } window)
            {
                EventHandlers.Erase(window);
            }
        },
        // A document without a navigation context is not fully active.
        ValidateOpenOrigin = () => NavigationBindings.For(_document)?.ValidateOpenOrigin(),
        StopPendingNavigation = () => NavigationBindings.For(_document)?.StopForOpen(),
        DiscardNavigationInput = () => IFrameBinding.StopLoading(_document),
        UpdateUrlAndHistory = () => NavigationBindings.For(_document)?.UpdateUrlAndHistoryForOpen(),
        ScriptCreatedParserFinished = () =>
        {
            // HTML §13.2.7 "the end": DOMContentLoaded and load are tasks.
            _runtime.WithActiveVm(() => _document.UpdateReadiness(DocumentReadyState.Interactive));
            _dynamicRunner.FinishScriptCreatedParsing(() =>
            {
                _loop.SetTimeout(() => _runtime.WithActiveVm(() => WindowBinding.FireDomContentLoaded(_runtime)), 0);
                _loop.SetTimeout(() => _runtime.WithActiveVm(() =>
                {
                    _document.UpdateReadiness(DocumentReadyState.Complete);

                    // HTML "navigate" aborts the document that a started navigation replaces. Its parser
                    // then fires no load, and the container gets the load of the new document only.
                    if (_container is { } navigating && IFrameBinding.HasOngoingNavigation(navigating))
                    {
                        return;
                    }

                    WindowBinding.FireLoad(_runtime);

                    // HTML "completely finish loading": the container gets load too.
                    if (_parent is { _disposed: false } parent && _container is { } container && !_disposed)
                    {
                        IFrameBinding.FireLoadAtContainer(parent._runtime.Realm, container, _document);
                    }
                }), 0);
            });
        },
    };

    public Action<ConsoleLevel, string> ConsoleSink
    {
        get => _consoleSink;
        set => _consoleSink = value ?? throw new ArgumentNullException(nameof(value));
    }

    private const int MicrotaskCheckpointJobLimit = 100_000;

    private static int s_scriptDumpSeq;

    public void RunClassicScript(string source, string label, Element? element = null, bool mutedErrors = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        RunClassic(source, compile: null, label, element, mutedErrors);
    }

    public void RunClassicScript(PreparedClassicScript script, Element? element, bool mutedErrors)
    {
        ArgumentNullException.ThrowIfNull(script);
        var prepared = script as StarlingPreparedClassicScript
            ?? throw new ArgumentException("The script was prepared by another backend.", nameof(script));
        RunClassic(prepared.Source, prepared.Compile, prepared.Label, element, mutedErrors);
    }

    // The compile, when there is one, is used only if the text that runs is the text it compiled.
    private void RunClassic(string source, PendingCompile<Chunk>? compile, string label, Element? element, bool mutedErrors)
    {
        // HTML "run a classic script": a script does not run while scripting is disabled.
        if (_scriptingDisabled)
        {
            return;
        }

        // Per-script span so `STARLING_DIAG_TRACE=1` reveals which inline tag
        // or external URL is responsible for the run_scripts wall time. The
        // label is the source url (or "<inline>") set by the engine.
        using var _ = StarlingTelemetry.Span("js", $"run {label} ({source.Length} chars)");
        // STARLING_DIAG_DUMP_SCRIPTS=<dir> writes every classic script to that
        // directory so the source of a slow inline can be inspected without
        // re-fetching the page. Numbered so order matches the trace stream.
        var dumpDir = Environment.GetEnvironmentVariable("STARLING_DIAG_DUMP_SCRIPTS");
        if (!string.IsNullOrEmpty(dumpDir))
        {
            var seq = System.Threading.Interlocked.Increment(ref s_scriptDumpSeq);
            try
            {
                System.IO.Directory.CreateDirectory(dumpDir);
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dumpDir, $"script-{seq:D3}.js"),
                    "// label: " + label + "\n" + source);
            }
            catch (IOException ex)
            {
                // dumping is best-effort
                StarlingScriptSessionLog.ScriptDumpFailed(_log, ex, dumpDir);
            }
        }
        // HTML §8.1.4.4 "run a classic script" (via §4.12.1 "execute the script
        // element"): document.currentScript is the element while it runs, or
        // null for an element in a shadow tree, then the previous value.
        // HTML "prepare the script element": an inline script runs its Trusted
        // Types-checked text (step 5), and only if CSP allows it (step 19).
        if (element is { LocalName: "script" } script && ScriptElementType.SourceAttribute(script) is null)
        {
            if (PrepareScriptText(script, source) is not { } prepared)
            {
                return;
            }

            source = prepared;
            if (!InlineCsp.AllowsScript(script, source))
            {
                return;
            }
        }

        var previousScript = _document.CurrentScript;
        _document.CurrentScript = element is { IsInShadowTree: true } ? null : element;
        try
        {
            Chunk chunk;
            using (StarlingTelemetry.Span("js", "parse+compile"))
            {
                chunk = compile is not null && string.Equals(compile.Source, source, StringComparison.Ordinal)
                    ? compile.Take()
                    : JsCompiler.Compile(_runtime.SourceCache.ParseScript(source), label);
            }
            var vm = new JsVm(_runtime);
            using (StarlingTelemetry.Span("js", "execute"))
            {
                vm.Run(chunk);
            }
        }
        catch (JsThrow ex)
        {
            // HTML §8.1.4.4 step 7: report the exception. A canceled error
            // event leaves nothing for the host to log.
            var canceled = mutedErrors ? ErrorReporting.FireMutedError(_runtime.Realm) : ErrorReporting.FireError(_runtime.Realm, ex.Value, ex);
            if (!canceled)
            {
                throw new ScriptThrow(DescribeThrow(ex.Value), jsStack: ExtractJsStack(ex.Value), ex);
            }
        }
        catch (Starling.Js.Parse.JsParseException ex)
        {
            // HTML §8.1.4.4 "run a classic script" step 4: a script whose parse
            // failed reports its SyntaxError.
            var canceled = mutedErrors ? ErrorReporting.FireMutedError(_runtime.Realm) : ErrorReporting.FireParseError(_runtime.Realm, ex, label);
            if (!canceled)
            {
                throw new ScriptThrow($"SyntaxError: {ex.Message}", jsStack: null, ex);
            }
        }
        finally
        {
            _document.CurrentScript = previousScript;
        }
    }

    // Trusted Types "prepare the script text". The default policy it may call is script.
    private string? PrepareScriptText(Element script, string source)
    {
        if (script.Namespace != Element.HtmlNamespace || TrustedTypeSinks.MatchesScriptText(script, source))
        {
            return source;
        }

        string? prepared = null;
        _runtime.WithActiveVm(() => prepared = TrustedTypeSinks.PrepareScriptText(_runtime.Realm, script, source));
        return prepared;
    }

    /// <summary>Pull the JS-side <c>error.stack</c> string off a thrown Error
    /// object so it can ride along in <see cref="ScriptThrow.JsStack"/> and be
    /// logged at the engine's fail-soft path. The Starling VM builds this string
    /// via <c>FormatJsStack</c>. Returns
    /// <see langword="null"/> when the thrown value is not an object or has no
    /// <c>stack</c>.</summary>
    internal static string? ExtractJsStack(JsValue v)
    {
        if (!v.IsObject)
        {
            return null;
        }

        try
        {
            var stack = v.AsObject.Get("stack");
            return stack.IsUndefined ? null : JsValue.ToStringValue(stack);
        }
        catch (Exception ex)
        {
            // best-effort: a getter on `stack` could throw; fall back to no stack
            StarlingScriptSessionLog.ExtractJsStackFailed(NullLogger<StarlingScriptSession>.Instance, ex);
            return null;
        }
    }

    public async Task RunModuleScriptAsync(ModuleScriptBody body, Element element, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(element);
        ct.ThrowIfCancellationRequested();
        if (StartModuleScript(element, EntryOf(body)) is not { } pending)
        {
            return;
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct, _abortToken);
        while (!pending.Ready.IsCompleted)
        {
            await Task.WhenAny(pending.Ready, _moduleLoader.WhenFetchCompletes()).WaitAsync(cancel.Token).ConfigureAwait(false);
            _runtime.WithActiveVm(() => _moduleLoader.RunCompletedFetches());
        }

        // Aborting the session fails its fetches, which can finish the graph:
        // the load is cancelled, not a fetch error.
        cancel.Token.ThrowIfCancellationRequested();
        pending.Run();
    }

    /// <summary>Runs <paramref name="then"/> from a task of the event loop once
    /// <paramref name="fetch"/> has completed, whatever its outcome. The host
    /// waits for the fetch as for an inserted script's.</summary>
    internal void RunAfterFetch(Task fetch, Action then) => _dynamicRunner.RunAfterFetch(fetch, then);

    /// <summary>Runs a module script, then <paramref name="then"/>. A graph
    /// that loads at once runs before this returns. Otherwise the event loop
    /// runs the script and <paramref name="then"/> once the graph has loaded.</summary>
    internal void RunModuleScriptThen(ModuleScriptBody body, Element element, Action then)
    {
        if (StartModuleScript(element, EntryOf(body)) is not { } pending)
        {
            then();
            return;
        }

        _runtime.WithActiveVm(() => _moduleLoader.RunCompletedFetches());
        if (!pending.Ready.IsCompleted)
        {
            _dynamicRunner.RunModuleThen(element, pending, then);
            return;
        }

        _dynamicRunner.RunModuleNow(element, pending);
        then();
    }

    private static ModuleEntry EntryOf(ModuleScriptBody body) => body switch
    {
        ModuleScriptBody.Inline inline => new ModuleEntry.Inline(inline.BaseUrl, inline.Source),
        ModuleScriptBody.External external => new ModuleEntry.External(external.Url, Task.FromResult<string?>(external.Source)),
        _ => throw new System.Diagnostics.UnreachableException(),
    };

    /// <summary>HTML "fetch an inline module script graph" or "fetch an
    /// external module script graph" for <paramref name="element"/>. Returns
    /// null when the script must not run: scripting is disabled, or CSP blocks
    /// the inline module.</summary>
    private PendingModuleScript? StartModuleScript(Element element, ModuleEntry entry)
    {
        if (_scriptingDisabled)
        {
            return null;
        }

        string key;
        switch (entry)
        {
            case ModuleEntry.Inline inline:
                if (PrepareScriptText(element, inline.Source) is not { } prepared || !InlineCsp.AllowsScript(element, prepared))
                {
                    return null;
                }

                key = _moduleHost.RegisterInlineModule(prepared, inline.BaseUrl);
                break;
            case ModuleEntry.External external:
                key = external.Url.ToString();
                _moduleHost.PrimeSource(key, external.Source);
                break;
            default:
                throw new System.Diagnostics.UnreachableException();
        }

        var isInline = entry is ModuleEntry.Inline;
        ModuleScriptGraph? graph = null;
        _runtime.WithActiveVm(() => graph = _moduleLoader.FetchScriptGraph(key, new ModuleFetchOptions(Dom.ReflectedAttributes.GetNonce(element), DocumentReferrers.ForElement(element))));
        return new PendingModuleScript(graph!, loaded => RunModuleGraph(element, loaded, isInline));
    }

    // HTML "execute the script element" for a module script whose graph has loaded.
    private void RunModuleGraph(Element element, ModuleScriptGraph graph, bool isInline)
    {
        // HTML §8.1.4.2: a graph with a module that cannot be fetched has a
        // null result, and the element gets error instead.
        if (!graph.Fetched)
        {
            DispatchEvent(element, new Event("error"));
            return;
        }

        Exception? captured = null;
        // HTML §4.12.1 "execute the script element": currentScript is null
        // while a module script runs.
        var previousScript = _document.CurrentScript;
        _document.CurrentScript = null;
        _runtime.WithActiveVm(() =>
        {
            using var module = Html.DynamicMarkupInsertion.For(_document).EnterExternalScript();
            try
            {
                _moduleLoader.EvaluateScriptGraph(graph);
            }
            catch (JsThrow ex)
            {
                if (!ErrorReporting.FireError(_runtime.Realm, ex.Value, ex))
                {
                    captured = new ScriptThrow(DescribeThrow(ex.Value), jsStack: ExtractJsStack(ex.Value), ex);
                }
            }
            catch (Starling.Js.Parse.JsParseException ex)
            {
                // HTML §8.1.4.5 "run a module script": a graph whose module
                // failed to parse reports that module's SyntaxError.
                if (!ErrorReporting.FireParseError(_runtime.Realm, ex, element.OwnerDocument?.Url.ToString() ?? ""))
                {
                    captured = new ScriptThrow($"SyntaxError: {ex.Message}", jsStack: null, ex);
                }
            }
            finally
            {
                _document.CurrentScript = previousScript;
            }
        });

        if (!isInline)
        {
            DispatchEvent(element, new Event("load"));
        }

        if (captured is not null)
        {
            throw captured;
        }
    }

    // HTML "create a CSS module script": a constructed sheet of this document,
    // whose @import rules replaceSync drops.
    private JsValue CreateCssModuleSheet(string source)
    {
        var sheet = Css.Cssom.CssomStyleSheet.Construct(_document, disabled: false);
        sheet.ReplaceSync(source);
        return JsValue.Object(CssomBindings.BuildStyleSheet(_runtime.Realm, sheet));
    }

    // A module that a module script imports, fetched with that script's nonce.
    // HTML §8.1.5.2: descendants use the nonce and referrer policy of the
    // element whose graph is fetched. HTML "fetch a single module script":
    // the request's destination follows the module type, and a response
    // whose MIME type does not fit the type fails the import.
    private async Task<string?> FetchModuleText(StarlingUrl url, ModuleType type, ModuleFetchOptions? options, CancellationToken token)
    {
        var destination = type switch
        {
            ModuleType.Json => Net.Csp.RequestDestination.Json,
            ModuleType.Css => Net.Csp.RequestDestination.Style,
            ModuleType.Text => Net.Csp.RequestDestination.Text,
            _ => Net.Csp.RequestDestination.Script,
        };
        var fetched = await _fetcher(url, CorsSettings.Anonymous,
            new Net.Csp.RequestMetadata(destination, options?.Nonce ?? "", Net.Csp.ParserMetadata.NotParserInserted),
            EnvironmentPolicies.Of(_runtime.Realm, _document), options?.ReferrerPolicy ?? DocumentReferrers.PolicyOf(_document),
            EnvironmentLocalFiles.Of(_runtime.Realm, _document), token).ConfigureAwait(false);
        if (fetched is null)
        {
            return null;
        }

        return FitsModuleType(fetched, type) ? fetched.ModuleText : null;
    }

    private static bool FitsModuleType(ScriptSource fetched, ModuleType type) =>
        type switch
        {
            ModuleType.Json => fetched.MimeType is { } json && Net.MimeTypeRecord.Parse(json) is { } record && Net.MimeSniffing.IsJson(record),
            ModuleType.Css => fetched.MimeType == "text/css",
            ModuleType.JavaScript => fetched.HasJavaScriptMimeType,
            _ => true,
        };

    /// <summary>The fetch options a module script element gives its graph.</summary>
    private sealed record ModuleFetchOptions(string Nonce, Net.Fetch.ReferrerPolicy ReferrerPolicy);

    public Task RunWrittenDeferredScriptsAsync(Element writer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return _dynamicRunner.RunWrittenDeferredAsync(writer, ct);
    }

    public bool PreloadModule(StarlingUrl url, ScriptSource source, Net.Csp.RequestDestination destination)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(source);
        var type = destination switch
        {
            Net.Csp.RequestDestination.Script => ModuleType.JavaScript,
            Net.Csp.RequestDestination.Json => ModuleType.Json,
            Net.Csp.RequestDestination.Style => ModuleType.Css,
            Net.Csp.RequestDestination.Text => ModuleType.Text,
            _ => (ModuleType?)null,
        };
        if (_disposed || type is not { } moduleType || !FitsModuleType(source, moduleType))
        {
            return false;
        }

        // HTML reports a successful module fetch even for a parse error.
        // The later import reuses the primed source and sees that error.
        var key = url.ToString();
        _moduleHost.PrimeSource(key, source.ModuleText, moduleType);
        _runtime.WithActiveVm(() => _moduleLoader.Preload(key, moduleType));
        return true;
    }

    public bool PreloadModule(StarlingUrl url, string source)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(source);
        if (_disposed)
        {
            return false;
        }

        // A primed source loads at once, so the preload never waits.
        _moduleHost.PrimeSource(url.ToString(), source);
        var preloaded = false;
        _runtime.WithActiveVm(() => preloaded = _moduleLoader.Preload(url.ToString()));
        return preloaded;
    }

    public void FireDomContentLoaded()
    {
        var performance = PerformanceBinding.For(_runtime.Realm);
        performance?.NavigationEntry.RecordDomContentLoadedEventStart(performance.Now());
        _runtime.WithActiveVm(() => WindowBinding.FireDomContentLoaded(_runtime));
        performance?.NavigationEntry.RecordDomContentLoadedEventEnd(performance.Now());
    }

    public void SetDocumentReadiness(DocumentReadyState readiness)
    {
        // Navigation Timing 2 §3.1: the time before the readiness changes.
        if (PerformanceBinding.For(_runtime.Realm) is { } performance)
        {
            // A streamed response can outlast the first script. The stepped
            // clock must include that wait before it records domInteractive.
            var navigation = performance.NavigationEntry.Navigation;
            if (_clock == LoopClock.Stepped && readiness == DocumentReadyState.Interactive
                && navigation.Fetch?.Response.ResponseEnd is > 0 and var end)
            {
                _loop.AdvanceClockTo(Math.Ceiling(navigation.Since(end)));
            }

            performance.NavigationEntry.RecordReadiness(readiness, performance.Now());
        }

        _runtime.WithActiveVm(() => _document.UpdateReadiness(readiness));
    }

    public void AbortDocumentFetches()
    {
        if (_disposed)
        {
            return;
        }

        ScriptFetchStops.CancelAll(_runtime);
        _dynamicRunner.CancelFetches();
        IFrameBinding.AbortFrameFetches(_document);
        foreach (var frame in _frames.ToArray())
        {
            frame.AbortDocumentFetches();
        }
    }

    public void FireLoad()
    {
        _loadFiredMs = _loop.NowMilliseconds;
        var performance = PerformanceBinding.For(_runtime.Realm);
        performance?.NavigationEntry.RecordLoadEventStart(performance.Now());
        _runtime.WithActiveVm(() => WindowBinding.FireLoad(_runtime));
        if (performance is not null)
        {
            performance.NavigationEntry.RecordLoadEventEnd(performance.Now());
            performance.Timeline.QueueNavigationEntry();
        }
    }

    public void StartDeclarativeRefresh(long delayMs)
    {
        if (NavigationBindings.For(_document) is { } navigation)
        {
            _runtime.WithActiveVm(() => navigation.StartDeclarativeRefresh(delayMs));
        }
    }

    public void FireBeforeUnload()
        => _runtime.WithActiveVm(() => WindowBinding.FireBeforeUnload(_runtime));

    public void FireUnload()
        => _runtime.WithActiveVm(() => WindowBinding.FireUnload(_runtime));

    public void UpdateVisibility(DocumentVisibilityState state)
    {
        _runtime.WithActiveVm(() => _document.UpdateVisibilityState(state));
        foreach (var frame in _frames.ToArray())
        {
            frame.UpdateVisibility(state);
        }
    }

    public bool TryTraverseHistory(int delta)
    {
        var traversed = false;
        _runtime.WithActiveVm(() => traversed = _traverseHistory(delta));
        return traversed;
    }

    public bool TryNavigateToFragment(string url)
    {
        if (NavigationBindings.For(_document) is not { } navigation)
        {
            return false;
        }

        var navigated = false;
        _runtime.WithActiveVm(() => navigated = navigation.NavigateToFragmentFromBrowser(url));
        return navigated;
    }

    public bool TryNavigateToJavaScriptUrl(string url)
    {
        if (NavigationBindings.For(_document) is not { } navigation)
        {
            return false;
        }

        _runtime.WithActiveVm(() => navigation.NavigateToJavaScriptUrlFromBrowser(url));
        return true;
    }

    public void AbortOngoingNavigation()
    {
        if (NavigationBindings.For(_document) is { } navigation)
        {
            _runtime.WithActiveVm(navigation.AbortNavigationThatLoadedNothing);
        }
    }

    public void DrainMicrotasks() => _runtime.WithActiveVm(() => { });

    public bool PumpOnce()
    {
        // One pump iteration, factored out of the engine's old
        // PumpPendingAsync/PumpWithDynamicScriptsAsync inner bodies:
        //   1) drain pending microtasks/promise jobs;
        //   2) else advance the simulated clock so the next due timers + one rAF
        //      frame fire (their callbacks land back on the microtask queue);
        //   3) else run any due dynamic <script src> fetches.
        // Returns true while any front still has pending work, false when fully
        // idle. The engine's outer loop owns the wall-clock / idle budgets.
        const int SimulatedStepMs = 50;

        if (_disposed)
        {
            return false;
        }

        // The pump can wait on other threads for a script fetch. None of them may enter meanwhile.
        using var scriptThread = _runtime.EnterScriptThread();
        if (_runtime.Realm.Microtasks.PendingCount > 0)
        {
            _runtime.WithActiveVm(() => { });
            return true;
        }

        foreach (var frame in _frames.ToArray())
        {
            if (frame.PumpFrameWindow(_loop.NowMilliseconds))
            {
                return true;
            }
        }

        // "Run the update intersection observations steps" (IO spec §3.2.2)
        // modelled as a pump front: deliver any queued IntersectionObserver
        // notifications off the layout snapshot. Callbacks can enqueue more work
        // (class toggles, microtasks), picked up on the next iteration.
        //
        // This front sits above the clock front: a self-rescheduling rAF loop
        // keeps the clock front busy forever, so an IO front below it would never
        // drain, OnlyClockWorkPending would stay false, and the settle clock
        // budget would never end the load.
        if (Observers.IntersectionObserverBinding.HasPending(_runtime))
        {
            Observers.IntersectionObserverBinding.RunPending(_runtime, _loop.NowMilliseconds);
            return true;
        }

        // Resize Observer 1 §3.4 runs in the same rendering step. A frame reuses
        // the layout the host already holds. It may lay out once per frame when an
        // initial observation is owed, or when no task, frame or fetch remains.
        var unreported = Observers.ResizeObserverBinding.HasUnreported(_runtime);
        var settling = !_dynamicRunner.HasPending && !HasPendingHostAsyncWork
            && (unreported || (_loop.PendingTimerCount == 0 && _loop.PendingAnimationFrameCount == 0
                && _loop.PendingIdleCallbackCount == 0));
        _options.LayoutHost?.SnapshotScrollQueries();
        // A pending first animation frame runs before the initial resize
        // notifications in the same rendering step.
        if ((_renderedFrame || _clock != LoopClock.Stepped || _loop.PendingAnimationFrameCount == 0)
            && Observers.ResizeObserverBinding.Update(_runtime, _loop.NowMilliseconds, settling))
        {
            return true;
        }

        // Dynamic <script src> fetches run BEFORE the clock advances: a real
        // browser's network wins the race against watchdog timers (webpack's
        // chunk loader arms a 120 s timeout per injected script — advancing
        // the simulated clock first fires that timeout before the script ever
        // executes, and every chunk load "times out").
        if (_dynamicRunner.HasPending)
        {
            // A script whose fetch has finished runs here. While one is still
            // on the network, posted tasks run but the clock stands still, and
            // the host waits for the fetch through WhenInsertedScriptsSettle.
            return RunReadyScriptsOrTasks();
        }

        // Posted message tasks (MessageChannel, postMessage, rejection
        // events) share the pump with the clock: when both have
        // work, they alternate, so a scheduler that keeps posting to itself
        // cannot starve timers and timers cannot starve it.
        var clockPending = ClockFrontPending;
        if (TaskFrontOpen && !(clockPending && _tasksRanLastPump))
        {
            _tasksRanLastPump = true;
            _taskBatches++;
            RunTaskBatch();
            return true;
        }

        _tasksRanLastPump = false;
        if (clockPending)
        {
            RunClockFront(SimulatedStepMs);
            return true;
        }

        // A target observed after this frame's resize update gets its initial
        // observation in the next frame. While a fetch or script load holds the
        // update back, the pump reports idle so the host waits on real time. A
        // wall clock has no frame inside the pump.
        if (unreported && settling && _clock == LoopClock.Stepped)
        {
            _loop.AdvanceBy(SimulatedStepMs);
            return true;
        }

        return false;
    }

    // A stepped clock moves ahead so the next timers and one frame run. A wall clock runs the timers whose delay
    // has passed, as tasks, and never moves ahead of real time.
    private bool ClockFrontPending => _clock switch
    {
        LoopClock.Stepped => HasClockWork,
        LoopClock.Wall => HasDueTimer,
        _ => throw new InvalidOperationException($"Unknown loop clock {_clock}."),
    };

    private void RunClockFront(int stepMs)
    {
        switch (_clock)
        {
            case LoopClock.Stepped:
                _loop.AdvanceBy(stepMs);
                break;
            case LoopClock.Wall:
                _runtime.WithActiveVm(() => _loop.RunUntilIdle());
                break;
            default:
                throw new InvalidOperationException($"Unknown loop clock {_clock}.");
        }
    }

    private bool HasDueTimer => _loop.NextTimerDueMilliseconds is { } due && due <= _loop.NowMilliseconds;

    // A self-perpetuating message loop never empties the task queue. After
    // this many batches without the queue becoming empty, the load settle
    // stops waiting on it; the live phase (PumpFrame) keeps delivering.
    private const int MessageBatchBudget = 500;
    private int _taskBatches;
    private bool _tasksRanLastPump;

    private bool TaskFrontOpen
    {
        get
        {
            if (!MessagingBinding.HasPendingTasks(_runtime.Realm) && _loop.PendingTaskCount == 0)
            {
                _taskBatches = 0;
                return false;
            }

            return _taskBatches < MessageBatchBudget;
        }
    }

    // The window's ready tasks: those its loop holds for the user interaction task source, then the posted ones.
    private void RunTaskBatch()
    {
        _loop.RunQueuedTasks();
        MessagingBinding.RunPendingTasks(_runtime);
    }

    public bool OnlyClockWorkPending => !HasOtherWork && HasClockWork;

    // One load-time step while inserted scripts are pending. Returns false when
    // nothing could run, which leaves the clock where it is.
    private bool RunReadyScriptsOrTasks()
    {
        if (_dynamicRunner.RunReady())
        {
            return true;
        }

        if (TaskFrontOpen)
        {
            _taskBatches++;
            RunTaskBatch();
            return true;
        }

        return false;
    }

    private bool HasOtherWork =>
        _runtime.Realm.Microtasks.PendingCount > 0
        || _dynamicRunner.HasPending
        || Observers.IntersectionObserverBinding.HasPending(_runtime)
        || TaskFrontOpen
        || Observers.ResizeObserverBinding.HasUnreported(_runtime)
        || _frames.Exists(static frame => frame.HasOtherWork);

    // Page metadata and the frame element's size or color scheme change
    // media queries without a window resize. A listener can itself edit
    // metadata, so record these inputs before dispatching its event.
    private (int Sheets, int HostLayout) MediaInputs
        => (_document.StyleSheetVersion, _parent?._document.LayoutInvalidationVersion ?? 0);

    private bool MediaQueriesPending => _reportedMediaInputs != MediaInputs && WindowBinding.HasMediaQueries(_runtime);

    private void EvaluateMediaQueries()
    {
        if (MediaQueriesPending)
        {
            _reportedMediaInputs = MediaInputs;
            _runtime.WithActiveVm(() => WindowBinding.ReportMediaQueryChanges(_runtime));
        }
    }

    // A pending idle callback is clock work: a frame runs it.
    private bool HasClockWork =>
        _loop.PendingTimerCount > 0 || _loop.PendingAnimationFrameCount > 0 || _loop.PendingIdleCallbackCount > 0 || MediaQueriesPending
        || _frames.Exists(static frame => frame.HasClockWork);

    public long ClockMilliseconds => _loop.NowMilliseconds;

    public long? NextTimerDueMilliseconds
    {
        get
        {
            var next = _disposed ? null : _loop.NextTimerDueMilliseconds;
            foreach (var frame in _frames)
            {
                if (frame.NextTimerDueMilliseconds is { } due && (next is null || due < next))
                {
                    next = due;
                }
            }

            return next;
        }
    }

    public long? LoadFiredMilliseconds => _loadFiredMs;

    public bool HasPendingHostAsyncWork =>
        FetchBinding.HasPendingFetches(_runtime) || _moduleLoader.HasFetchesInFlight || _dynamicRunner.HasFetchesInFlight
        || _frames.Exists(static frame => frame.HasPendingHostAsyncWork);

    public bool HasPendingLoadDelayingWork =>
        FetchBinding.HasPendingLoadWork(_runtime) || _moduleLoader.HasFetchesInFlight || _dynamicRunner.HasFetchesInFlight
        || _frames.Exists(static frame => frame.HasPendingLoadDelayingWork);

    /// <summary>One load-time pump step of a frame window at the page's clock time
    /// <paramref name="now"/>. Returns false when the frame and its own frames had nothing to run.</summary>
    private bool PumpFrameWindow(long now)
    {
        if (_disposed)
        {
            return false;
        }

        if (_runtime.Realm.Microtasks.PendingCount > 0)
        {
            _runtime.WithActiveVm(() => { });
            return true;
        }

        if (Observers.IntersectionObserverBinding.HasPending(_runtime))
        {
            Observers.IntersectionObserverBinding.RunPending(_runtime, _loop.NowMilliseconds);
            return true;
        }

        if (_dynamicRunner.HasPending)
        {
            return RunReadyScriptsOrTasks();
        }

        if (TaskFrontOpen)
        {
            _taskBatches++;
            RunTaskBatch();
            return true;
        }

        var timerDue = _loop.NextTimerDueMilliseconds is { } due && due <= now;
        switch (_clock)
        {
            case LoopClock.Stepped:
                var frameDue = now > _lastFrameMs && (_loop.PendingAnimationFrameCount > 0 || _loop.PendingIdleCallbackCount > 0 || MediaQueriesPending);
                if (timerDue || frameDue)
                {
                    RunFrameAt(now);
                    return true;
                }

                break;
            case LoopClock.Wall:
                if (timerDue)
                {
                    _runtime.WithActiveVm(() => _loop.RunUntilIdle());
                    return true;
                }

                break;
            default:
                throw new InvalidOperationException($"Unknown loop clock {_clock}.");
        }

        foreach (var frame in _frames.ToArray())
        {
            if (frame.PumpFrameWindow(now))
            {
                return true;
            }
        }

        return false;
    }

    private void RunFrameAt(long now)
    {
        _lastFrameMs = now;
        switch (_clock)
        {
            case LoopClock.Stepped:
                _runtime.WithActiveVm(() => _loop.RunFrame(Math.Max(now, _loop.NowMilliseconds)));
                break;
            case LoopClock.Wall:
                // The clock reads the page's, which has moved on since now was read.
                _runtime.WithActiveVm(() => _loop.RunFrame());
                break;
            default:
                throw new InvalidOperationException($"Unknown loop clock {_clock}.");
        }
    }

    /// <summary>The live-phase frame of a frame window at the page's clock time.</summary>
    private void PumpLiveFrameWindow(long now)
    {
        if (_disposed)
        {
            return;
        }

        _dynamicRunner.RunReady();
        RunFrameAt(now);
        RunTaskBatch();
        _options.LayoutHost?.SnapshotScrollQueries();
        Observers.ResizeObserverBinding.Update(_runtime, now, settling: false);

        foreach (var frame in _frames.ToArray())
        {
            frame.PumpLiveFrameWindow(now);
        }
    }

    /// <summary>HTML §4.12.1.1 "prepare the script element": only a JavaScript type or language makes the
    /// element a runnable classic script. Data blocks (<c>application/ld+json</c> and friends, which React apps
    /// inject for structured data) and module scripts must not be fed to the classic parser.</summary>
    internal static bool IsClassicJavascriptType(Element script) => ScriptElementType.KindOf(script) == ScriptElementKind.Classic;

    public Task WaitForPumpAsync(TimeSpan interval, CancellationToken ct)
    {
        var wakes = new List<Task> { Task.Delay(interval, ct) };
        var scripts = WhenInsertedScriptsSettle();
        if (!scripts.IsCompleted)
        {
            wakes.Add(scripts);
        }

        AddJobSignals(wakes);
        return Task.WhenAny(wakes);
    }

    private void AddJobSignals(List<Task> wakes)
    {
        if (_disposed)
        {
            return;
        }

        wakes.Add(_runtime.Realm.Microtasks.WhenJobQueued());
        // PumpFrameWindow services an inserted script before its child frames.
        // A queued child job cannot wake this pump until that script is ready.
        if (_parent is not null && _dynamicRunner.HasPending)
        {
            return;
        }

        foreach (var frame in _frames)
        {
            frame.AddJobSignals(wakes);
        }
    }

    public Task WhenInsertedScriptsSettle()
    {
        if (_frames.Count == 0)
        {
            return _dynamicRunner.WhenFetchesSettle();
        }

        var settles = new List<Task> { _dynamicRunner.WhenFetchesSettle() };
        foreach (var frame in _frames)
        {
            settles.Add(frame.WhenInsertedScriptsSettle());
        }

        return Task.WhenAll(settles);
    }

    public void OnScriptElementConnected(Node scriptEl)
    {
        ArgumentNullException.ThrowIfNull(scriptEl);
        if (scriptEl is Element { LocalName: "script" } script)
        {
            PrepareInsertedScript(script);
        }
    }

    /// <summary>HTML §4.12.1.1 "prepare the script element" for a script that is
    /// not parser-inserted, on connection, source assignment or child insertion.</summary>
    private void PrepareInsertedScript(Element script)
    {
        // Step 1: a started script (parser batch, fragment parser, or an earlier
        // insertion) never runs again. A script of a document whose scripting is
        // disabled is neither fetched nor run.
        if (script.ScriptAlreadyStarted || _scriptingDisabled || !script.IsConnected)
        {
            return;
        }

        var external = ScriptElementType.SourceAttribute(script) is not null;
        var inline = external ? null : script.ChildText;
        if (inline is { Length: 0 })
        {
            return;
        }

        var kind = ScriptElementType.KindOf(script);
        switch (kind)
        {
            case ScriptElementKind.None:
                return;
            case ScriptElementKind.ImportMap:
                PrepareImportMap(script);
                return;
        }

        script.ScriptAlreadyStarted = true;
        if (ScriptElementType.StopsAfterStart(script, kind))
        {
            return;
        }

        // Steps 31 and 32: an external or module script waits for its fetch in
        // the queue its async state picks. An inline classic script runs now,
        // inside the insertion, so the code that appended it sees its effects.
        if (external || kind == ScriptElementKind.Module)
        {
            _dynamicRunner.StartInserted(script);
            return;
        }

        var label = "<injected inline>";
        try
        {
            // Its own DOM calls run their custom element reactions when they return.
            CustomElementsBinding.RunIsolated(_runtime.Realm, () => RunClassicScript(inline!, label, script));
        }
        catch (ScriptThrow ex)
        {
            StarlingTelemetry.Counter("engine.script.failed", 1);
            StarlingScriptSessionLog.InjectedScriptError(_log, ex, label);
        }
    }

    internal static bool IsModuleType(Element script) => ScriptElementType.KindOf(script) == ScriptElementKind.Module;

    /// <summary>HTML §4.12.1 "prepare the script element" and "execute the
    /// script element" for <c>type="importmap"</c>. An inline map merges into
    /// the document's import map at once, so it applies to every module
    /// specifier resolved after it. An invalid map is reported to the console
    /// and adds no rules. The standard has no external import maps: a
    /// <c>src</c> attribute fires <c>error</c> at the element and nothing is
    /// fetched.</summary>
    private void PrepareImportMap(Element script)
    {
        var hasSrc = ScriptElementType.SourceAttribute(script) is not null;
        var text = script.ChildText;
        if (!hasSrc && text.Length == 0)
        {
            return;
        }

        script.ScriptAlreadyStarted = true;
        if (hasSrc)
        {
            _consoleSink(ConsoleLevel.Error, "External import maps are not supported: the src attribute was ignored");

            // A zero-delay timer stands in for the element task that fires the event.
            _loop.SetTimeout(() => _runtime.WithActiveVm(() => script.DispatchEvent(new Event("error"))), 0);
            return;
        }

        try
        {
            _moduleHost.RegisterImportMap(_runtime.Realm, text);
        }
        catch (JsThrow ex)
        {
            _consoleSink(ConsoleLevel.Error, $"Uncaught {DescribeThrow(ex.Value)} (in import map)");
        }
    }

    public void MarkScriptStarted(Node scriptEl)
    {
        ArgumentNullException.ThrowIfNull(scriptEl);
        if (scriptEl is Element script)
        {
            script.ScriptAlreadyStarted = true;
        }
    }

    public bool DispatchEvent(EventTarget target, Event evt)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(evt);
        if (_disposed)
        {
            return false;
        }

        // Input that the host hit-tested into a frame's document runs in the frame's window, which takes the
        // user activation, as do its ancestors.
        if (FrameSessionOf(target) is { } frame)
        {
            return frame.DispatchEvent(target, evt);
        }

        var before = _document.MutationVersion;
        _runtime.WithActiveVm(() =>
        {
            WindowBinding.NotifyUserActivation(_runtime, evt);
            target.DispatchEvent(evt);
        });
        return _document.MutationVersion != before;
    }

    // The session of a frame window below this one whose active document holds target, or null.
    private StarlingScriptSession? FrameSessionOf(EventTarget target)
    {
        if (target is not Node { OwnerDocument: { } document } || ReferenceEquals(document, _document)
            || WindowBinding.ActiveRealm(document) is not { } realm || ForRealm(realm) is not { _disposed: false } session
            || !ReferenceEquals(session._document, document))
        {
            return null;
        }

        for (var ancestor = session._parent; ancestor is not null; ancestor = ancestor._parent)
        {
            if (ReferenceEquals(ancestor, this))
            {
                return session;
            }
        }

        return null;
    }

    public void Resize(int width, int height)
    {
        _runtime.WithActiveVm(() =>
        {
            var global = _runtime.Realm.GlobalObject;
            global.Set("innerWidth", JsValue.Number(width));
            global.Set("innerHeight", JsValue.Number(height));
            EventTargetBinding.ResolveHost(JsValue.Object(global))?.DispatchEvent(new Event("resize"));
            WindowBinding.ViewportResized(_runtime, width, height);
        });
    }

    public void SetDevicePixelRatio(double ratio)
        => _runtime.WithActiveVm(() =>
        {
            _runtime.Realm.GlobalObject.Set("devicePixelRatio", JsValue.Number(ratio));
            WindowBinding.ReportMediaQueryChanges(_runtime);
        });

    public bool DispatchScrollEvents(IReadOnlyList<Element> scrolledElements, bool documentScrolled)
    {
        ArgumentNullException.ThrowIfNull(scrolledElements);
        if (_disposed)
        {
            return false;
        }

        if (scrolledElements.Count == 0 && !documentScrolled)
        {
            return false;
        }

        // Same shape as DispatchEvent: run with the VM active so the bridged
        // JS listeners execute, drain the microtasks they queue on exit, and
        // report whether any listener mutated the DOM. The dispatcher never
        // re-reads the scroll store, so a listener that writes an offset
        // re-flags it for the NEXT frame's drain — no same-frame recursion.
        var before = _document.MutationVersion;
        _runtime.WithActiveVm(() =>
            ScrollEventDispatcher.Dispatch(_runtime.Realm, _document, scrolledElements, documentScrolled));
        return _document.MutationVersion != before;
    }

    // HR Time "current high resolution time" and the HTML timer steps share one clock. Real time passes on it while
    // script runs, so script that measures its own work sees it, and a timer set after slow work counts its delay
    // from the time script saw. Between tasks only the host moves it.
    private double TaskTime()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var since = Math.Max(_taskTimeReadAt, _runtime.TaskStartedAt);
        _taskTimeReadAt = now;
        return since == 0 || Starling.Js.Runtime.JsVm.IsExecutionContextStackEmpty
            ? 0
            : System.Diagnostics.Stopwatch.GetElapsedTime(since, now).TotalMilliseconds;
    }

    public bool PumpFrame(long elapsedMs)
    {
        if (_disposed)
        {
            return false;
        }

        if (_clock == LoopClock.Stepped && !_liveStarted)
        {
            _liveStarted = true;
            // Anchor the cumulative stopwatch at zero so the FIRST tick advances
            // by its full elapsed (still clamped below), rather than swallowing
            // the first interval. The shell's first pump arrives at ~0ms anyway;
            // a pump that arrives late after a load stall is caught by the clamp.
            _livePrevElapsedMs = 0;
            _loop.TakeTaskTime();
        }

        using var scriptThread = _runtime.EnterScriptThread();
        var before = _document.MutationVersion;

        // Microtasks left by a checkpoint that hit its job limit run before
        // any task. While they keep the limit busy, no frame runs.
        if (_runtime.Realm.Microtasks.PendingCount > 0)
        {
            _runtime.WithActiveVm(static () => { });
            if (_runtime.Realm.Microtasks.PendingCount > 0)
            {
                return _document.MutationVersion != before;
            }
        }

        // Scripts whose fetch finished since the last frame run before any timer
        // that came due meanwhile, so a loader's watchdog timer cannot beat its script.
        _dynamicRunner.RunReady();
        switch (_clock)
        {
            case LoopClock.Stepped:
                RunSteppedFrame(elapsedMs);
                break;
            case LoopClock.Wall:
                // The frame runs at the real time, however long the host waited since the last one. Timers that
                // came due meanwhile run once each, and a repeating timer starts its next delay from now.
                _runtime.WithActiveVm(() => _loop.RunFrame());
                break;
            default:
                throw new InvalidOperationException($"Unknown loop clock {_clock}.");
        }

        // A stepped frame with no elapsed time runs no timers, and the loop's queued tasks are ready whatever the clock.
        _loop.RunQueuedTasks();
        MessagingBinding.RunPendingTasks(_runtime, System.Diagnostics.Stopwatch.GetTimestamp() + (long)(WindowTaskBudget.TotalSeconds * System.Diagnostics.Stopwatch.Frequency), atLeastOne: true);
        var queriesChanged = _options.LayoutHost?.SnapshotScrollQueries() == true;
        Observers.ResizeObserverBinding.Update(_runtime, _loop.NowMilliseconds, settling: false);
        foreach (var frame in _frames.ToArray())
        {
            frame.PumpLiveFrameWindow(_loop.NowMilliseconds);
        }

        return queriesChanged || _document.MutationVersion != before;
    }

    // Moves the clock by the host's elapsed time since the last frame, at most 1 s per frame. The rest of a longer
    // gap is dropped, so after it the page clock stays behind the host's frame time.
    private void RunSteppedFrame(long elapsedMs)
    {
        const long MaxTickAdvanceMs = 1_000;
        var nowElapsed = Math.Max(0, elapsedMs);
        var hostAdvance = Math.Clamp(nowElapsed - _livePrevElapsedMs, 0, MaxTickAdvanceMs);
        _livePrevElapsedMs = nowElapsed;
        _runtime.WithActiveVm(() =>
        {
            // A tick with no elapsed time runs no frame. It still drains the realm microtask queue on
            // WithActiveVm exit, so promise/fetch completions are serviced regardless.
            if (hostAdvance > 0)
            {
                // The host's elapsed time includes the time that script already put on the clock.
                _loop.RunFrame(_loop.PreciseNowMilliseconds + Math.Max(0, hostAdvance - _loop.TakeTaskTime()));
            }
        });
    }

    public bool RunTasks(long deadline)
    {
        if (_disposed)
        {
            return false;
        }

        using var scriptThread = _runtime.EnterScriptThread();
        var before = _document.MutationVersion;

        // The checkpoint runs the jobs other threads queued for every realm on this loop. Jobs left past its
        // limit run before any task, as in PumpFrame.
        _runtime.WithActiveVm(static () => { });
        if (_runtime.Realm.Microtasks.PendingCount > 0)
        {
            return _document.MutationVersion != before;
        }

        var ran = false;
        foreach (var window in WindowsInTurn())
        {
            if (ran && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
            {
                break;
            }

            ran |= window.RunWindowTasks(deadline, atLeastOne: !ran);
        }

        return _document.MutationVersion != before;
    }

    public bool RunDueTimers(long deadline)
    {
        if (_disposed || _clock != LoopClock.Wall)
        {
            return false;
        }

        using var scriptThread = _runtime.EnterScriptThread();
        var before = _document.MutationVersion;
        var ran = false;
        foreach (var window in WindowsInTurn())
        {
            if (ran && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
            {
                break;
            }

            if (!window._disposed && window.HasDueTimer)
            {
                var loop = window._loop;
                window._runtime.WithActiveVm(() => loop.RunDueTimersUntil(deadline));
                ran = true;
            }
        }

        return _document.MutationVersion != before;
    }

    public TimeSpan? UntilNextTimer
    {
        get
        {
            TimeSpan? next = null;
            foreach (var window in Windows())
            {
                if (!window._disposed && window._loop.NextTimerDueMilliseconds is { } due)
                {
                    var until = TimeSpan.FromMilliseconds(Math.Max(0, due - window._loop.PreciseNowMilliseconds));
                    if (next is not { } earliest || until < earliest)
                    {
                        next = until;
                    }
                }
            }

            return next;
        }
    }

    // This window and its frames at every depth, in tree order.
    private List<StarlingScriptSession> Windows()
    {
        var windows = new List<StarlingScriptSession>();
        var pending = new Stack<StarlingScriptSession>();
        pending.Push(this);
        while (pending.TryPop(out var window))
        {
            windows.Add(window);
            for (var i = window._frames.Count - 1; i >= 0; i--)
            {
                pending.Push(window._frames[i]);
            }
        }

        return windows;
    }

    // The windows rotated by one place more than at the last call, so each goes first in turn.
    private IEnumerable<StarlingScriptSession> WindowsInTurn()
    {
        var windows = Windows();
        var start = (int)(unchecked((uint)_windowTurn++) % (uint)windows.Count);
        for (var i = 0; i < windows.Count; i++)
        {
            yield return windows[(start + i) % windows.Count];
        }
    }

    private int _windowTurn;

    public bool HasRunnableTasks =>
        !_disposed
        && (_runtime.Realm.Microtasks.PendingCount > 0 || MessagingBinding.HasPendingTasks(_runtime.Realm) || _loop.PendingTaskCount > 0
            || _dynamicRunner.HasRunnable
            || _frames.Exists(static frame => frame.HasRunnableTasks));

    // The task steps of one window, without its frames: its ready inserted scripts, then its queued tasks. Returns
    // true when anything ran.
    private bool RunWindowTasks(long deadline, bool atLeastOne)
    {
        if (_disposed)
        {
            return false;
        }

        var ran = _dynamicRunner.RunReady();
        ran |= _loop.RunQueuedTasks();
        ran |= MessagingBinding.RunPendingTasks(_runtime, deadline, atLeastOne && !ran);
        return ran;
    }

    public bool UpdateIntersectionObservations()
    {
        if (_disposed)
        {
            return false;
        }

        var before = _document.MutationVersion;
        // WithActiveVm drains the microtask queue on exit, so microtasks the
        // callbacks queue run before the mutation version is read back.
        _runtime.WithActiveVm(() => Observers.IntersectionObserverBinding.RunPending(_runtime, _loop.NowMilliseconds));
        var framesChanged = false;
        foreach (var frame in _frames.ToArray())
        {
            framesChanged |= frame.UpdateIntersectionObservations();
        }

        return framesChanged || _document.MutationVersion != before;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        foreach (var frame in _frames.ToArray())
        {
            frame.Dispose();
        }

        _frames.Clear();
        _runtime.Realm.Microtasks.Enqueued = null;
        FetchBinding.SignalOnRelease(_runtime, null);
        _runtime.LeaveEventLoop(keepMicrotaskQueue: _parent is not null);

        // HTML "unloading document cleanup steps": a discarded document's
        // timers, frame callbacks and idle callbacks never run.
        _loop.Discard();
        WebSocketBinding.Shutdown(_runtime);
        BroadcastChannelBinding.Shutdown(_runtime);
        MediaCaptureBinding.Shutdown(_runtime.Realm, _document);
        CredentialManagementBindings.Shutdown(_runtime.Realm);
        CanvasBindings.EndRealm(_runtime.Realm);
        WindowBinding.ReleaseLocks(_runtime);
        IFrameBinding.EndFrames(_document);
        WorkerBinding.Shutdown(_runtime);
        ServiceWorkerBinding.Shutdown(_runtime);
        FileApiBinding.Shutdown(_runtime);
        _animationClock.Dispose();
        HtmlScriptElements.DetachSrcSteps(_document, _scriptSrcSet);
        if (ReferenceEquals(_document.ScriptChildrenInserted, _scriptSrcSet))
        {
            _document.ScriptChildrenInserted = null;
        }
        _indexedDb?.Discard();
        // A live ancestor can still hold a discarded frame's document.
        // Its registry belongs to that document, including after removal.
        if (_parent is null or { _disposed: true })
        {
            _document.CustomElementHost = null;
        }
        Html.DynamicMarkupInsertion.For(_document).ScriptHost = null;
    }

    /// <summary>Render a thrown JS value for diagnostics, pulling
    /// <c>name</c>/<c>message</c> out of Error objects so they read legibly
    /// instead of stringifying to "[object Object]".</summary>
    internal static string DescribeThrow(JsValue v)
    {
        if (v.IsObject)
        {
            try
            {
                var o = v.AsObject;
                var name = o.Get("name");
                var message = o.Get("message");
                if (!name.IsUndefined || !message.IsUndefined)
                {
                    var n = name.IsUndefined ? "Error" : JsValue.ToStringValue(name);
                    var m = message.IsUndefined ? "" : JsValue.ToStringValue(message);
                    return string.IsNullOrEmpty(m) ? n : $"{n}: {m}";
                }
            }
            catch (Exception ex)
            {
                // fall through to generic stringification
                StarlingScriptSessionLog.DescribeThrowFailed(NullLogger<StarlingScriptSession>.Instance, ex);
            }
        }
        return JsValue.ToStringValue(v);
    }

    private static ConsoleLevel MapLevel(JsConsoleLevel level) => level switch
    {
        JsConsoleLevel.Log => ConsoleLevel.Log,
        JsConsoleLevel.Info => ConsoleLevel.Info,
        JsConsoleLevel.Warn => ConsoleLevel.Warn,
        JsConsoleLevel.Error => ConsoleLevel.Error,
        JsConsoleLevel.Debug => ConsoleLevel.Debug,
        JsConsoleLevel.Dir => ConsoleLevel.Dir,
        JsConsoleLevel.Table => ConsoleLevel.Table,
        JsConsoleLevel.Trace => ConsoleLevel.Trace,
        _ => ConsoleLevel.Log,
    };

    /// <summary>Wall time at construction plus the loop's simulated time since.</summary>
    private sealed class LoopWallClock(WebEventLoop loop) : TimeProvider
    {
        private readonly DateTimeOffset _origin = System.GetUtcNow() - TimeSpan.FromMilliseconds(loop.NowMilliseconds);

        public override DateTimeOffset GetUtcNow() => _origin + TimeSpan.FromMilliseconds(loop.NowMilliseconds);
    }
}

/// <summary>
/// The Starling backend's <see cref="IScriptEngineFactory"/>. Named
/// <c>"starling"</c> — the one JS engine.
/// </summary>
/// <summary>Creates Starling sessions that parse through partitions of one cache.</summary>
/// <param name="sourceCache">The cache whose partitions the sessions, frames
/// and workers of this factory parse through, one partition per site. A
/// session finds the trees of prepared scripts only when they were prepared
/// through the factory that <see cref="ForWindow"/> returns for its window.</param>
public sealed partial class StarlingScriptEngineFactory(ParsedSourceCache sourceCache) : IScriptEngineFactory
{
    public string Name => "starling";

    /// <summary>A factory whose prepared scripts parse in the partition that a
    /// session for <paramref name="window"/> parses in. Prepare a page's
    /// scripts through it, so its window finds their trees and no other
    /// site does.</summary>
    public StarlingScriptEngineFactory ForWindow(WindowState window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return new StarlingScriptEngineFactory(ScriptCachePartitions.For(sourceCache, window));
    }

    public IScriptSession CreateSession(ScriptSessionOptions options)
        => new StarlingScriptSession(options, sourceCache);

    public PreparedClassicScript PrepareClassicScript(string source, string label, CancellationToken ct)
        => new StarlingPreparedClassicScript(BackgroundCompile.Script(sourceCache, source, label, ct), label);

    public void PrepareModuleScript(string source, CancellationToken ct)
        => BackgroundCompile.ParseModule(sourceCache, source, ct);
}

/// <summary>A classic script with its <see cref="PendingCompile{T}"/>.</summary>
internal sealed class StarlingPreparedClassicScript(PendingCompile<Chunk> compile, string label)
    : PreparedClassicScript(compile.Source, label)
{
    public PendingCompile<Chunk> Compile { get; } = compile;
}

internal static partial class StarlingScriptSessionLog
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "script dump to '{DumpDir}' failed (best-effort, ignored)")]
    public static partial void ScriptDumpFailed(ILogger logger, Exception ex, string dumpDir);

    [LoggerMessage(Level = LogLevel.Warning, Message = "injected script error in {Label}")]
    public static partial void InjectedScriptError(ILogger logger, Exception ex, string label);

    [LoggerMessage(Level = LogLevel.Debug, Message = "failed to extract name/message from thrown JS object (falling back to ToString)")]
    public static partial void DescribeThrowFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "failed to read stack from thrown JS object (no JS stack attached)")]
    public static partial void ExtractJsStackFailed(ILogger logger, Exception ex);
}
