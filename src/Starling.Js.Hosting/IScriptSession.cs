using Microsoft.Extensions.Logging;
using Starling.Bindings;
using Starling.Common.Encoding;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Net;
using StarlingUrl = global::Starling.Url.Url;
using Starling.Net.Fetch;

namespace Starling.Js.Hosting;

/// <summary>
/// Severity of a <c>console.*</c> message, surfaced through
/// <see cref="IScriptSession.ConsoleSink"/>. This is a hosting-local mirror of
/// <c>Starling.Js.ConsoleLevel</c>: the seam project must not reference the
/// concrete JS engine (<c>Starling.Js</c>), so it owns its own neutral enum and
/// the backend maps its native level into this set.
/// </summary>
public enum ConsoleLevel
{
    Log,
    Info,
    Warn,
    Error,
    Debug,
    Dir,
    Table,
    Trace,
}

/// <summary>Fetch the source text of a script/module URL (file:// + data: +
/// http(s)), or <c>null</c> on failure. Matches the engine's existing
/// <c>ScriptFetcher.FetchSourceAsync</c> shape so the same fetch+cache path is
/// reused by the engine and by dynamic <c>&lt;script src&gt;</c> + ES module
/// import resolution.</summary>
/// <param name="url">The script's absolute URL.</param>
/// <param name="cors">The CORS settings of the request: the <c>crossorigin</c> state of a
/// classic script, and at least <see cref="CorsSettings.Anonymous"/> for a module.</param>
/// <param name="metadata">The request's destination, nonce and parser metadata.</param>
/// <param name="csp">The CSP list of the document or worker that fetches.</param>
/// <param name="referrerPolicy">The script element's <c>referrerpolicy</c>, else its document's policy.</param>
/// <param name="localFiles">The local file guard of the document that fetches.</param>
/// <param name="ct">Cancels the fetch.</param>
public delegate Task<ScriptSource?> ScriptFetcherDelegate(
    StarlingUrl url, CorsSettings cors, Net.Csp.RequestMetadata metadata, Net.Csp.CspList csp, Net.Fetch.ReferrerPolicy referrerPolicy,
    LocalFileGuard localFiles, CancellationToken ct);

/// <summary>The text of a fetched script.</summary>
/// <param name="Text">The source for a classic script.</param>
/// <param name="MutedErrors">True when the response was not CORS-same-origin. A classic script with
/// muted errors reports its errors to script only as "Script error." (HTML §8.1.3.1).</param>
/// <param name="MimeType">The lower-case essence of the response's MIME type, or null when the
/// response named none, such as a <c>file:</c> URL whose extension implies no type.</param>
public sealed record ScriptSource(string Text, bool MutedErrors, string? MimeType)
{
    /// <summary>The UTF-8 decoded response. Hosts that supply decoded text can
    /// use the same source for both kinds of script.</summary>
    public string ModuleText { get; init; } = Text;

    // Only responses without a BOM or a valid HTTP charset can need a
    // different decoding when another element reuses the response.
    private byte[]? FallbackBytes { get; init; }

    public static ScriptSource FromResponse(byte[] bytes, string? contentType, bool mutedErrors)
    {
        var type = contentType is null ? null : MimeTypeRecord.Parse(contentType);
        var encoding = HtmlEncodingSniffer.SniffBom(bytes)?.Name
            ?? WhatwgEncodingLabels.TryGetCanonicalName(type?.Parameters.GetValueOrDefault("charset"));
        var utf8 = WhatwgDecoder.Utf8Decode(bytes);
        var classic = encoding is null or WhatwgEncodingLabels.Canonical.Utf8 ? utf8 : WhatwgDecoder.Decode(bytes, encoding);
        return new ScriptSource(classic, mutedErrors, type?.Essence)
        {
            ModuleText = utf8,
            FallbackBytes = encoding is null ? bytes : null,
        };
    }

    /// <summary>HTML "prepare the script element" captures this before the fetch starts.</summary>
    public static string ClassicFallback(Element script) =>
        WhatwgEncodingLabels.TryGetCanonicalName(script.GetAttribute("charset"))
        ?? script.OwnerDocument?.CharacterSet ?? WhatwgEncodingLabels.Canonical.Utf8;

    public ScriptSource ForClassic(string fallback) =>
        FallbackBytes is { } bytes && fallback != WhatwgEncodingLabels.Canonical.Utf8
            ? this with { Text = WhatwgDecoder.Decode(bytes, fallback), FallbackBytes = null }
            : this;

    /// <summary>[HTML] "fetch a single module script": only a response of a
    /// JavaScript MIME type gives a JavaScript module script.</summary>
    public bool HasJavaScriptMimeType =>
        MimeType is { } essence && Net.MimeTypeRecord.Parse(essence) is { } type && Net.MimeSniffing.IsJavaScript(type);
}

/// <summary>A classic script whose parse and compile started when its text
/// arrived, from <see cref="IScriptEngineFactory.PrepareClassicScript"/>. Run it
/// once, through <see cref="IScriptSession.RunClassicScript(PreparedClassicScript, Element?, bool)"/>.</summary>
public abstract class PreparedClassicScript
{
    /// <summary>Holds the text and the label of a script whose compile has started.</summary>
    /// <param name="source">The text being compiled.</param>
    /// <param name="label">The script's URL, or <c>"&lt;inline&gt;"</c>.</param>
    protected PreparedClassicScript(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(label);
        Source = source;
        Label = label;
    }

    /// <summary>The text being compiled.</summary>
    public string Source { get; }

    /// <summary>The script's URL, or <c>"&lt;inline&gt;"</c>.</summary>
    public string Label { get; }
}

/// <summary>
/// Construction inputs for an <see cref="IScriptSession"/>. The
/// <paramref name="LayoutHost"/> is the strongly-typed <see cref="ILayoutHost"/>
/// the engine builds from its pre-script layout pass. Both <c>ILayoutHost</c>
/// and this seam live in the engine-neutral hosting project (depending only on
/// <c>Starling.Dom</c>), so neither JS backend has to reference the other's
/// bindings to consult it; passing <c>null</c> selects spec-permitted
/// "never laid out" readback.
/// </summary>
public sealed record ScriptSessionOptions(
    Document Document,
    StarlingUrl BaseUrl,
    ScriptFetcherDelegate Fetcher,
    StarlingHttpClient Http,
    ILayoutHost? LayoutHost,
    ILoggerFactory LoggerFactory)
{
    public required WindowState WindowState { get; init; }

    /// <summary>Layout viewport size in CSS px. Backends expose this through
    /// <c>window.innerWidth</c>/<c>innerHeight</c> and <c>window.screen</c>.
    /// Defaults to 0 — a "no viewport hint" signal — when the host doesn't
    /// supply one (e.g. bare unit tests). Real pages branch on these (responsive
    /// grids, column-fit math), so the render path passes the real viewport.</summary>
    public int ViewportWidth { get; init; }

    /// <inheritdoc cref="ViewportWidth"/>
    public int ViewportHeight { get; init; }

    /// <summary>Device pixels per CSS pixel, exposed as <c>window.devicePixelRatio</c>.</summary>
    // Already-compiled hosts can still omit the setter.
    public required double DevicePixelRatio { get; init; } = 1;

    /// <summary>Cancellation observed by the backend's JS execution path so a
    /// user-visible Stop interrupts mid-script. Starling.Js checks it from the
    /// VM dispatch loop. Defaults to <see cref="CancellationToken.None"/> for
    /// callers that do not need interruption (PNG/headless tests, unit
    /// tests).</summary>
    public CancellationToken AbortToken { get; init; }

    /// <summary>Draws the page's canvases. Null makes <c>getContext('2d')</c> return null.</summary>
    public required CanvasHost? CanvasHost { get; init; }

    /// <summary>How the clock of the page's event loop moves. A frame's window uses its page's.</summary>
    public required LoopClock Clock { get; init; }

    /// <summary>For a session that starts after its document loaded, the host's frame time at its start in
    /// milliseconds. The session's clock starts no earlier, and its first live frame advances from it. Null for a
    /// session that loads its document.</summary>
    public long? LateStartFrameMs { get; init; }

    /// <summary>Called when a thread other than the one running the page queues work for this window or its
    /// frames, or changes what the page's load or settle waits for: a task, a promise job, a finished fetch of an
    /// inserted script, or the release of a fetch, socket, worker or frame load that the page counts. It may run on
    /// any thread, often while that thread holds a lock, so it must only signal the page's loop and return. Null
    /// calls nothing.</summary>
    public required Action? WorkQueued { get; init; }
}

/// <summary>
/// Engine-neutral handle to one page's live JS execution context. The engine
/// keeps ALL orchestration (ordered → async → module ordering,
/// DOMContentLoaded/load timing, the async pump loop) and delegates every
/// JS-touching operation to this interface, the seam to the Starling JS engine.
/// </summary>
public interface IScriptSession : IDisposable
{
    /// <summary>Sink for <c>console.*</c> output. Set by the engine before any
    /// script runs; the backend routes its native console through it.</summary>
    Action<ConsoleLevel, string> ConsoleSink { get; set; }

    /// <summary>Parse, compile, and run one classic script against the shared
    /// realm/global. JS throws are caught and normalized to
    /// <see cref="ScriptThrow"/> (then logged fail-soft by the caller); a bad
    /// script must not abort the render. <paramref name="label"/> is a
    /// diagnostic source label (URL or <c>"&lt;inline&gt;"</c>).
    /// <paramref name="element"/> is the script element, exposed as
    /// <c>document.currentScript</c> while the script runs. With <paramref name="mutedErrors"/>,
    /// an error the script throws reaches script only as "Script error.".</summary>
    void RunClassicScript(string source, string label, Element? element = null, bool mutedErrors = false);

    /// <summary>Runs <paramref name="script"/> as
    /// <see cref="RunClassicScript(string, string, Element?, bool)"/> runs its
    /// text, with the compile that started when the text arrived. A compile
    /// still running is awaited, not repeated. When script must run other text,
    /// such as the result of a Trusted Types default policy, that text compiles
    /// here.</summary>
    void RunClassicScript(PreparedClassicScript script, Element? element, bool mutedErrors);

    /// <summary>Evaluate <paramref name="body"/> as the entry of an ES module
    /// graph. Imported modules are fetched via the session's
    /// <see cref="ScriptFetcherDelegate"/>. When a module in the graph cannot be
    /// fetched, <paramref name="element"/> gets an <c>error</c> event and nothing
    /// runs. An external module fires <c>load</c> at it after evaluation.</summary>
    Task RunModuleScriptAsync(ModuleScriptBody body, Element element, CancellationToken ct);

    /// <summary>Run, in order, the deferred classic and module scripts that
    /// <c>document.write</c> calls made by the page parser script
    /// <paramref name="writer"/> inserted. HTML adds them to the list of
    /// scripts that run when parsing ends, at the writer's place, so the host
    /// calls this when its walk of that list reaches the writer. Each script
    /// runs once its fetch finishes and fires <c>load</c> or <c>error</c>.</summary>
    Task RunWrittenDeferredScriptsAsync(Element writer, CancellationToken ct);

    /// <summary>Add the JavaScript module at <paramref name="url"/>, whose
    /// fetched text is <paramref name="source"/>, to the module map without
    /// linking or evaluating it. Returns false when the parse fails.</summary>
    bool PreloadModule(StarlingUrl url, string source);

    /// <summary>Register the fetched module without evaluation. The destination
    /// selects the module type and its MIME check. Return true for a successful
    /// transfer even if a later import will report a parse error. Hosts without
    /// typed module support retain their JavaScript preload behavior.</summary>
    bool PreloadModule(StarlingUrl url, ScriptSource source, Net.Csp.RequestDestination destination) =>
        destination == Net.Csp.RequestDestination.Script && source.HasJavaScriptMimeType && PreloadModule(url, source.ModuleText);

    /// <summary>Fire <c>DOMContentLoaded</c> on the document/window.</summary>
    void FireDomContentLoaded();

    /// <summary>Sets the document's readiness as loading progresses (HTML §3.1.4)
    /// and fires <c>readystatechange</c> when it changes: loading while
    /// parser-inserted scripts run, interactive before deferred scripts and
    /// DOMContentLoaded, complete before <c>load</c>.</summary>
    void SetDocumentReadiness(DocumentReadyState readiness);

    /// <summary>HTML "abort a document and its descendants", for the fetches the session owns: page script's
    /// <c>fetch()</c> and XMLHttpRequest calls, inserted scripts, and frame documents, here and in every frame.
    /// An XMLHttpRequest fires <c>abort</c> and a <c>fetch()</c> rejects; the rest fire nothing. Later fetches
    /// work. Module graph fetches and <c>keepalive</c> requests are not cancelled.</summary>
    void AbortDocumentFetches();

    /// <summary>Fire <c>load</c> on the window.</summary>
    void FireLoad();

    /// <summary>HTML "shared declarative refresh steps" for a document that completely loaded before this session
    /// started: its refresh navigates after <paramref name="delayMs"/> more milliseconds on the session's clock.</summary>
    void StartDeclarativeRefresh(long delayMs);

    /// <summary>Fire <c>beforeunload</c> on the window.</summary>
    void FireBeforeUnload();

    /// <summary>HTML "unload a document": <c>pagehide</c>, the visibility state becomes hidden, then <c>unload</c>.</summary>
    void FireUnload();

    /// <summary>HTML "update the visibility state" of the document and of every frame document in it, after the
    /// host's own visibility changed. Fires <c>visibilitychange</c> where the state changes.</summary>
    void UpdateVisibility(DocumentVisibilityState state);

    /// <summary>Traverse and dispatch popstate, or return false if the target is outside this document.</summary>
    bool TryTraverseHistory(int delta);

    /// <summary>Navigate to <paramref name="url"/> from browser UI when it differs from the document's URL only by a
    /// non-null fragment. Returns false, doing nothing, for any other URL.</summary>
    bool TryNavigateToFragment(string url) => false;

    /// <summary>HTML "navigate to a <c>javascript:</c> URL" from browser UI. The script runs in a later task of
    /// the document's event loop. Returns false, doing nothing, when the window has no navigation state.</summary>
    bool TryNavigateToJavaScriptUrl(string url) => false;

    /// <summary>HTML "inform the navigation API about aborting navigation", for a navigation the host could not
    /// load.</summary>
    void AbortOngoingNavigation()
    {
    }

    /// <summary>Drain the engine's microtask/promise-job queue to quiescence
    /// against the active VM.</summary>
    void DrainMicrotasks();

    /// <summary>Advance the session one pump iteration: drive due timers, rAF
    /// callbacks, and promise jobs, and service any due runtime-injected /
    /// <c>src</c>-triggered dynamic scripts. A <see cref="LoopClock.Stepped"/> clock moves ahead
    /// so the next timers and one frame run. A <see cref="LoopClock.Wall"/> clock never moves
    /// ahead: the iteration runs only the timers whose delay has passed, and no frame. Returns
    /// <c>false</c> when nothing on any front could run now, so the engine's outer pump loop can
    /// wait or terminate.</summary>
    bool PumpOnce();

    /// <summary>True while host-side asynchronous work can still enqueue JS
    /// jobs even though the in-realm queues are currently empty. The engine uses
    /// this to avoid declaring the page settled between a background fetch and
    /// the promise job that will resolve it.</summary>
    bool HasPendingHostAsyncWork { get; }

    /// <summary>True while host work that delays the document's <c>load</c> event can still enqueue JS jobs:
    /// frame document loads, font loads, and the fetches of inserted and module scripts, at any frame depth. A
    /// subset of <see cref="HasPendingHostAsyncWork"/>, which also counts <c>fetch</c>, XMLHttpRequest, socket
    /// and event stream handshakes, and worker messages.</summary>
    bool HasPendingLoadDelayingWork { get; }

    /// <summary>Completes when the fetches of the script-inserted external
    /// scripts in flight now have finished, whatever their outcome. The next
    /// <see cref="PumpFrame"/> runs those scripts and fires <c>load</c> or <c>error</c>.</summary>
    Task WhenInsertedScriptsSettle();

    /// <summary>Waits until the next pump can process a newly queued job or
    /// script, or until the host must service its clock.</summary>
    Task WaitForPumpAsync(TimeSpan interval, CancellationToken ct)
    {
        var scripts = WhenInsertedScriptsSettle();
        var tick = Task.Delay(interval, ct);
        return scripts.IsCompleted ? tick : Task.WhenAny(scripts, tick);
    }

    /// <summary>Completes when the frame document fetches in flight now, at any frame
    /// depth, have finished. Each completion is then a task on the page's event loop.</summary>
    Task WhenFrameFetchesSettle();

    /// <summary>Completes once every <c>fetch</c>, XMLHttpRequest and response
    /// body read in flight now, and any started after it, has queued its
    /// completion as a task on the page's event loop.</summary>
    Task WhenFetchesQueued();

    /// <summary>The frame windows of this window and of every frame nested in it.</summary>
    int FrameWindowCount { get; }

    /// <summary>True when the only in-realm work still pending is timers,
    /// <c>requestAnimationFrame</c> or <c>requestIdleCallback</c> callbacks, so the
    /// next <see cref="PumpOnce"/> would only advance a stepped clock. Posted
    /// message tasks count as other work until their batch budget is spent. Host async work is reported
    /// separately by <see cref="HasPendingHostAsyncWork"/>. Repeating timers and
    /// self-rescheduling rAF loops never report idle, so the load-time pump uses
    /// this to bound how far it advances the clock before handing the page to
    /// the live <see cref="PumpFrame"/> phase.</summary>
    bool OnlyClockWorkPending { get; }

    /// <summary>The event-loop clock in milliseconds: the time base of
    /// <c>performance.now()</c>, timers and rAF timestamps.</summary>
    long ClockMilliseconds { get; }

    /// <summary>The clock time at which the earliest timer of the page or of a frame is due, or null when none is
    /// pending.</summary>
    long? NextTimerDueMilliseconds { get; }

    /// <summary>The clock time at which the document fired <c>load</c>, or null before it fires.</summary>
    long? LoadFiredMilliseconds { get; }

    /// <summary>Route a runtime-injected <c>&lt;script&gt;</c> that was just
    /// connected to the document: inline non-async scripts run synchronously,
    /// external/async scripts are queued for the dynamic pump. Mirrors the
    /// "prepare a script" connection path (HTML §4.12.1). An inline
    /// <c>type="importmap"</c> script merges into the document's import map.
    /// The engine also passes each parser-batch import map here, in document
    /// order with the classic scripts.</summary>
    void OnScriptElementConnected(Node scriptEl);

    /// <summary>Mark a parser-batch <c>&lt;script&gt;</c> element as "already
    /// started" (HTML §4.12.1) so a later <c>src</c> write from JS never re-runs
    /// a script the engine already executed. The engine calls this for every
    /// element it ran via <see cref="RunClassicScript(PreparedClassicScript, Element?, bool)"/> /
    /// <see cref="RunModuleScriptAsync"/>, since those entry points are
    /// element-agnostic.</summary>
    void MarkScriptStarted(Node scriptEl);

    // ---- Live (post-load) interactive phase ----
    // After first paint the engine stops driving the session and hands it to the
    // page's PageScripting host, which keeps the realm alive and routes the
    // shell's events + pump ticks through the two methods below. They run on the
    // UI thread, with the backend's VM made active for the duration.

    /// <summary>Dispatch <paramref name="evt"/> to <paramref name="target"/> with
    /// the VM active so page listeners run, then drain the microtasks they queue.
    /// Returns <c>true</c> when the dispatch mutated the DOM (the shell should
    /// re-render). Listener throws are logged fail-soft, never propagated.</summary>
    bool DispatchEvent(EventTarget target, Event evt);

    /// <summary>Update the viewport exposed to scripts and dispatch a window resize event.</summary>
    void Resize(int width, int height) { }

    /// <summary>Update <c>window.devicePixelRatio</c>.</summary>
    void SetDevicePixelRatio(double ratio) { }

    /// <summary>One rendering opportunity: fire the due timers and one rAF frame, draining microtasks and
    /// servicing any <c>fetch</c>/XHR completions and <c>src</c>-triggered dynamic scripts that landed since the
    /// last call. On a <see cref="LoopClock.Stepped"/> clock the frame runs <paramref name="elapsedMs"/>, the host's
    /// milliseconds since the live phase began, moving the clock by at most 1 s per call. On a
    /// <see cref="LoopClock.Wall"/> clock it runs at the real time and ignores <paramref name="elapsedMs"/>.
    /// Returns <c>true</c> when the DOM changed and the shell should re-render.</summary>
    bool PumpFrame(long elapsedMs);

    /// <summary>HTML event loop processing model without a rendering opportunity: runs the promise jobs left by
    /// a checkpoint that hit its job limit, then the inserted scripts that are ready and the queued tasks of the
    /// page and its frames, until none is left or the <see cref="System.Diagnostics.Stopwatch"/> timestamp
    /// <paramref name="deadline"/> has passed. Windows take turns going first from one call to the next, and the
    /// first task of the call runs whatever the deadline, so no window starves. Runs no timer (see
    /// <see cref="RunDueTimers"/>), animation frame callback, resize observation or idle callback. Returns
    /// <c>true</c> when the DOM changed.</summary>
    bool RunTasks(long deadline);

    /// <summary>HTML "run steps after a timeout" on a <see cref="LoopClock.Wall"/> clock: runs the timers whose
    /// delay has passed as tasks without a rendering opportunity, until none is left or the
    /// <see cref="System.Diagnostics.Stopwatch"/> timestamp <paramref name="deadline"/> has passed. Within a window
    /// they run in due order. The windows of the page and its frames take turns going first from one call to the
    /// next, because each document's timers are a task source of their own, which HTML does not order against
    /// another's. The first due timer of the call runs whatever the deadline. Runs none on a
    /// <see cref="LoopClock.Stepped"/> clock, whose timers run only in frames. Returns <c>true</c> when the DOM
    /// changed.</summary>
    bool RunDueTimers(long deadline);

    /// <summary>The time until the next timer of the page or a frame comes due, zero when one is due, or null when
    /// none is set.</summary>
    TimeSpan? UntilNextTimer { get; }

    /// <summary>True when <see cref="RunTasks"/> has work it could run now: promise jobs, queued tasks or ready
    /// inserted scripts, in the page or a frame. Timers and animation frame callbacks do not count.</summary>
    bool HasRunnableTasks { get; }

    /// <summary>Runs the IntersectionObserver "update intersection observations"
    /// step of a rendering update for the page and its frames, delivering
    /// entries to observers whose targets crossed a threshold or changed
    /// intersecting state. Returns <c>true</c> when a callback mutated the DOM
    /// (the shell should re-render).</summary>
    bool UpdateIntersectionObservations();

    /// <summary>HTML event loop "run the scroll steps": dispatch this frame's
    /// coalesced <c>scroll</c> events, drained from the engine session's scroll
    /// store. The engine's frame pump calls
    /// this once per frame, before the rAF callbacks of the same frame fire.
    /// <paramref name="scrolledElements"/> are the element scrollers whose
    /// offset moved since the last drain (each fires a non-bubbling
    /// <c>scroll</c>); <paramref name="documentScrolled"/> reports the document
    /// scroller (fires on the document and reaches window listeners). Returns
    /// <c>true</c> when a listener mutated the DOM (the shell should
    /// re-render). Default: no-op — backends without scroll dispatch keep
    /// compiling and simply never fire scroll events.</summary>
    bool DispatchScrollEvents(IReadOnlyList<Element> scrolledElements, bool documentScrolled) => false;
}

/// <summary>
/// A factory that stands up JS sessions. Starling.Bindings supplies the one
/// implementation, <c>StarlingScriptEngineFactory</c>; the engine and tests
/// construct sessions through it so they never name the concrete session type.
/// </summary>
public interface IScriptEngineFactory
{
    /// <summary>Stable backend identifier, <c>"starling"</c>.</summary>
    string Name { get; }

    /// <summary>Stand up a fresh session (realm + bindings + hooks) for one
    /// page render.</summary>
    IScriptSession CreateSession(ScriptSessionOptions options);

    /// <summary>Starts parsing and compiling a classic script on a background
    /// thread. Call it as soon as the text arrives. The result belongs to no
    /// session until one runs it.</summary>
    /// <param name="source">The script text.</param>
    /// <param name="label">The script's URL, or <c>"&lt;inline&gt;"</c>.</param>
    /// <param name="ct">Stops work that has not started, such as for a
    /// navigation that ends.</param>
    PreparedClassicScript PrepareClassicScript(string source, string label, CancellationToken ct);

    /// <summary>Starts parsing a module on a background thread, so the module
    /// loader finds its syntax tree when the module's turn comes.</summary>
    /// <param name="source">The module text.</param>
    /// <param name="ct">Stops the parse if it has not started.</param>
    void PrepareModuleScript(string source, CancellationToken ct);
}

/// <summary>
/// Engine-neutral normalized form of an uncaught JavaScript exception. The
/// Starling backend converts its native throw (<c>Starling.Js.JsThrow</c>) into
/// this so the engine's fail-soft logging path stays uniform. The original JS
/// stack (when the engine can produce one) rides in <see cref="JsStack"/>.
/// </summary>
public sealed class ScriptThrow : Exception
{
    public ScriptThrow() { }

    public ScriptThrow(string message) : base(message) { }

    public ScriptThrow(string message, Exception? inner) : base(message, inner) { }

    public ScriptThrow(string message, string? jsStack) : base(message)
    {
        JsStack = jsStack;
    }

    public ScriptThrow(string message, string? jsStack, Exception? inner) : base(message, inner)
    {
        JsStack = jsStack;
    }

    /// <summary>The JS-side stack trace, if the backend produced one.</summary>
    public string? JsStack { get; }
}

/// <summary>The entry module of a module script element.</summary>
public abstract record ModuleScriptBody(string Source)
{
    /// <summary>A module fetched from <paramref name="Url"/>, which its imports resolve against.</summary>
    public sealed record External(StarlingUrl Url, string Source) : ModuleScriptBody(Source);

    /// <summary>An inline module. Its imports resolve against <paramref name="BaseUrl"/>,
    /// the document base URL when the script element was prepared.</summary>
    public sealed record Inline(StarlingUrl BaseUrl, string Source) : ModuleScriptBody(Source);
}
