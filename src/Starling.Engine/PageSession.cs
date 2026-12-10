// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Starling.Common;
using Starling.Common.Image;
using Starling.Css.FontLoading;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Dom;
using Starling.Engine.Accessibility;
using Starling.Html;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Net.Http.Cookies;
using Starling.Paint;

namespace Starling.Engine;

/// <summary>Owns one live page. Operations are serialized and need no UI dispatcher.</summary>
/// <remarks>
/// A navigation commits at the new page's first frame and returns. The rest of the load runs in later
/// <see cref="AdvanceAsync"/> and <see cref="RunTasksAsync"/> calls, or in <see cref="WhenLoadedAsync"/>. A load that
/// fails or is cancelled before its first frame keeps the old page. A new navigation stops the shown page's load.
/// No background loop runs. The host calls AdvanceAsync at each of its frames to drive timers and animation frames.
/// A host that sleeps between frames sets <see cref="WorkQueued"/> and calls RunTasksAsync when it fires.
/// Returned state, query results, logs and pixels are snapshots owned by the caller.
/// A call that reads or changes the page throws <see cref="NoPageLoadedException"/> before the first page loads.
/// </remarks>
public sealed partial class PageSession : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly PageSessionDiagnostics _diagnostics;
    private readonly StarlingEngine _engine;
    private readonly Painter _painter;
    private readonly StarlingHttpClient _http;
    private readonly Starling.Net.Fetch.KeepaliveFetches _keepalive;
    private SessionHistory _history = new(SessionHistory.DefaultMaxEntries);
    private readonly Stopwatch _clock = new();
    // Null when the session runs on the wall clock.
    private readonly ManualPageClock? _manualClock;
    // How the page's event loop clock moves, fixed with the session's clock.
    private readonly LoopClock _loopClock;
    private readonly HostWake _wake = new();
    private RenderOptions _options;
    private LaidOutPage? _page;
    private DocumentNavigationRequest? _scriptNavigation;
    // The load whose document may ask for a navigation: the one loading, and the one shown once it commits.
    private object? _loadingDocument;
    private object? _activeDocument;
    private bool _disposed;
    private readonly PageInput _input;
    private long _frameTimeMs;
    // What the current call's last navigation did with its response; null until a call loads one.
    private NavigationResult? _lastNavigation;
    private readonly Lock _stopLock = new();
    // The load that Stop ends; null when none is in progress. Read and written under _stopLock.
    private LoadInProgress? _loading;
    // The shown page's load after its first frame; null once it fired load or ended. Read and written under _gate.
    private PendingLoad? _load;

    private sealed record PendingLoad(LoadTail Steps, Task<Result<DocumentLoad, RenderError>> Load, LoadInProgress Loading);

    /// <summary>The longest one <see cref="AdvanceAsync"/> call runs the shown page's load before it pumps the
    /// page. A script or layout in progress finishes first.</summary>
    private static readonly TimeSpan LoadStepBudget = TimeSpan.FromMilliseconds(8);

    private sealed class LoadInProgress(CancellationTokenSource navigation, DocumentStop document)
    {
        public CancellationTokenSource Navigation { get; } = navigation;
        public DocumentStop Document { get; } = document;
        public bool FirstFrameShown { get; set; }
    }

    /// <summary>HTML "stop loading a navigable" for the load in progress; safe from any thread. Before the load's
    /// first frame, the load throws <see cref="OperationCanceledException"/> and the previous page stays. After it,
    /// the shown page's load stops at its next step: the page's fetches are cancelled, and it fires no
    /// <c>DOMContentLoaded</c> that had not fired, no <c>load</c> and no <c>pageshow</c>.</summary>
    /// <returns>False when no load was in progress, so the stop did nothing. A call that waits for the session to
    /// start its load is not yet in progress.</returns>
    public bool Stop()
    {
        lock (_stopLock)
        {
            if (_loading is null)
            {
                return false;
            }

            if (_loading.FirstFrameShown)
            {
                _loading.Document.Request();
            }
            else
            {
                _loading.Navigation.Cancel();
            }

            return true;
        }
    }

    /// <summary>Creates a session with no page loaded that runs on the wall clock: each
    /// <see cref="AdvanceAsync"/> call runs its frame at the real time since the shown document committed.</summary>
    /// <param name="options">The viewport and render settings, or null for an 800 by 600 viewport.</param>
    /// <param name="loggerFactory">Receives engine and page console logs.</param>
    public PageSession(RenderOptions? options = null, ILoggerFactory? loggerFactory = null)
        : this(options, loggerFactory, manualClock: null)
    {
    }

    /// <summary>Creates a session with no page loaded that runs on <paramref name="clock"/> for its whole life:
    /// each <see cref="AdvanceAsync"/> call runs its frame at the clock's time when the call starts.</summary>
    /// <param name="clock">The clock the caller moves.</param>
    /// <param name="options">The viewport and render settings, or null for an 800 by 600 viewport.</param>
    /// <param name="loggerFactory">Receives engine and page console logs.</param>
    public PageSession(ManualPageClock clock, RenderOptions? options = null, ILoggerFactory? loggerFactory = null)
        : this(options, loggerFactory, clock ?? throw new ArgumentNullException(nameof(clock)))
    {
    }

    private PageSession(RenderOptions? options, ILoggerFactory? loggerFactory, ManualPageClock? manualClock)
    {
        _manualClock = manualClock;
        _loopClock = manualClock is null ? LoopClock.Wall : LoopClock.Stepped;
        _options = options ?? new RenderOptions(new ViewportSize(800, 600), 16);
        ValidateFrame(_options.Viewport, _options.DeviceScaleFactor, nameof(options));
        _diagnostics = new PageSessionDiagnostics(loggerFactory);
        var cookies = new CookieJar();
        var blobUrls = new BlobUrlStore();
        var httpOptions = new StarlingHttpClientOptions
        {
            CookieJar = cookies,
            BlobUrls = blobUrls,
            LoggerFactory = _diagnostics,
            Languages = _options.Languages,
            Transport = _options.HttpTransport,
        };
        _http = new StarlingHttpClient(httpOptions);
        _keepalive = new Starling.Net.Fetch.KeepaliveFetches(_http);
        _options = _options with { Keepalive = _keepalive };
        _painter = new Painter(loggerFactory: _diagnostics);
        _engine = new StarlingEngine(_diagnostics, _painter, httpOptions);
        _input = new PageInput(RequirePage, HitTarget, () =>
        {
            RelayoutIfNeeded();
            return RequirePage();
        }, () => _frameTimeMs, SetHoverTarget, ControlScrollX, _engine.Clipboard);
    }

    /// <summary>The page-started navigations to other documents that one session call follows. A page that keeps
    /// navigating, such as one that reloads itself from an inline script, stops here.</summary>
    public const int MaxPageNavigationsPerCall = PageNavigations.MaxPerCall;

    public Task<Result<PageState, RenderError>> NavigateAsync(string url, CancellationToken ct = default)
        => NavigatingAsync(() => NavigateToAsync(url, ct), ct);

    public Task<Result<PageState, RenderError>> BackAsync(CancellationToken ct = default)
        => NavigatingAsync(() => TraverseAsync(-1, ct), ct);

    public Task<Result<PageState, RenderError>> ForwardAsync(CancellationToken ct = default)
        => NavigatingAsync(() => TraverseAsync(1, ct), ct);

    public Task<Result<PageState, RenderError>> ReloadAsync(CancellationToken ct = default)
        => NavigatingAsync(() => LoadAsync(_history.Fork(), DocumentContent.Fetched.Instance, userActivation: true, ct), ct);

    public Task<PageState> GetStateAsync(CancellationToken ct = default)
        => ReadAsync(State, ct);

    /// <summary>Runs the shown page until its load has settled, without animation frames. It also loads the
    /// documents the page navigates to, to the same point. Cancelling <paramref name="ct"/> stops a load that has
    /// not fired <c>load</c>, as <see cref="Stop"/> does, then throws <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <remarks>
    /// <para>On the wall clock a document's load has settled when <c>load</c> has fired and then either the page
    /// has become quiet or 2 s have passed since <c>load</c>. Quiet means no task, promise job or arrived inserted
    /// script waits in the page or its frames; no frame document, image, link, <c>fetch</c>, XMLHttpRequest,
    /// socket handshake, module or inserted script is in flight; and no timer is due within 2 s of <c>load</c>.
    /// The call runs the page as <see cref="RunTasksAsync"/> does, together with the lazy image loads and
    /// intersection observations of a rendering update, and waits in real time for completions and for timers to
    /// come due. The settle state belongs to the document: the call returns at once on a document that has
    /// settled, and gives the same result whether its own steps or earlier calls fired <c>load</c>. A load still
    /// running 8 s after the call starts fires <c>load</c> at once.</para>
    /// <para>On a <see cref="ManualPageClock"/> the call runs the rest of the load without frames between steps:
    /// until <c>load</c> fires or the load stops, then up to 2 s more for the fetches the page starts, and at most
    /// 8 s in all. Timers and animation frames run ahead of the clock's time within a 2 s clock budget. It
    /// completes at once when <see cref="PageState.Loading"/> is false.</para>
    /// </remarks>
    public Task<PageState> WhenLoadedAsync(CancellationToken ct = default)
        => RunPumpingAsync(async () =>
        {
            for (var count = 0; count <= MaxPageNavigationsPerCall; count++)
            {
                switch (_loopClock)
                {
                    case LoopClock.Stepped:
                        await RunLoadToEndAsync(ct).ConfigureAwait(false);
                        break;
                    case LoopClock.Wall:
                        await SettleLoadAsync(ct).ConfigureAwait(false);
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown loop clock {_loopClock}.");
                }

                if (_page is not null)
                {
                    RelayoutIfNeeded();
                }

                if (!await FollowPageNavigationsAsync(ct).ConfigureAwait(false) || _load is null)
                {
                    break;
                }
            }

            return State();
        }, ct);

    private async Task RunLoadToEndAsync(CancellationToken ct)
    {
        if (_load is { } load)
        {
            using (ct.Register(load.Loading.Document.Request))
            {
                await StepLoadAsync(budget: null).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>The longest <see cref="WhenLoadedAsync"/> on the wall clock gives a load before it fires
    /// <c>load</c>.</summary>
    private static readonly TimeSpan LoadWaitLimit = TimeSpan.FromSeconds(8);

    // The longest a settle sleeps without looking at the page, for work no wake reports.
    private static readonly TimeSpan SettlePoll = TimeSpan.FromMilliseconds(20);

    // The steps a host runs: a load turn and a task step, then a sleep until a wake or the next timer.
    private async Task SettleLoadAsync(CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        // A cancel stops the shown page's load, if it has not fired load, whether it comes in a turn or a wait.
        using var stopOnCancel = ct.Register(() => Stop());
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var wake = _wake.NextSignal();
            if (_load is not null)
            {
                await StepLoadAsync(Stopwatch.GetElapsedTime(started) < LoadWaitLimit ? LoadStepBudget : null).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }

            if (_page?.Scripting is not { } scripting)
            {
                return;
            }

            scripting.RunSettleStep(_page.Viewport.Height);
            if (_load is null && scripting.IsSettled)
            {
                return;
            }

            if (scripting.HasRunnableTasks || _load is { Steps.ReadyForTurn: true })
            {
                continue;
            }

            await Task.WhenAny(wake, Task.Delay(scripting.UntilNextTimer(SettlePoll), ct)).ConfigureAwait(false);
        }
    }

    /// <summary>Shows or hides the page, as a browser does when its tab is shown or hidden. The page's
    /// <c>document.visibilityState</c> follows, and a change fires <c>visibilitychange</c>. A document loaded
    /// while the page is hidden starts hidden. Before the first navigation it sets the state the first page
    /// loads with.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="visibility"/> is not a defined state.</exception>
    public Task<PageState> SetVisibilityAsync(PageVisibility visibility, CancellationToken ct = default)
    {
        var state = visibility switch
        {
            PageVisibility.Visible => DocumentVisibilityState.Visible,
            PageVisibility.Hidden => DocumentVisibilityState.Hidden,
            _ => throw new ArgumentOutOfRangeException(nameof(visibility)),
        };
        return StateAsync(() =>
        {
            _options = _options with { Visibility = state };
            if (_page?.Scripting is { } scripting)
            {
                scripting.UpdateVisibility(state);
                RelayoutIfNeeded();
            }

            return State();
        }, ct);
    }

    /// <summary>Tells the page whether the host's view holds system focus, as a browser window gains or loses
    /// it. <c>document.hasFocus()</c> follows, a change fires <c>focus</c> or <c>blur</c> at the window and the
    /// focused element, and an unfocused page paints its selection in inactive colours without a caret. Pages
    /// start focused. Before the first navigation it sets the state the first page loads with.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="focus"/> is not a defined state.</exception>
    public Task<PageState> SetFocusAsync(PageFocus focus, CancellationToken ct = default)
    {
        var focused = focus switch
        {
            PageFocus.Focused => true,
            PageFocus.Unfocused => false,
            _ => throw new ArgumentOutOfRangeException(nameof(focus)),
        };
        return StateAsync(() =>
        {
            _options = _options with { Unfocused = !focused };
            if (_page is { } page)
            {
                HtmlFocus.SetSystemFocus(page.Document, focused, _input.Dispatch);
                RelayoutIfNeeded();
            }

            return State();
        }, ct);
    }

    /// <summary>
    /// Sets the viewport in CSS pixels and lays out the loaded page again. Before the first navigation it sets
    /// the viewport the first page loads with.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A side is not positive, or the frame would be too large.</exception>
    public Task<PageState> ResizeAsync(ViewportSize viewport, CancellationToken ct = default)
        => StateAsync(() =>
        {
            ValidateFrame(viewport, _options.DeviceScaleFactor, nameof(viewport));
            _options = _options with { Viewport = viewport };
            if (_page is null)
            {
                return State();
            }

            Relayout();
            RequirePage().Scripting?.Resize(viewport.Width, viewport.Height);
            Relayout();
            ImageEnvironmentChanged();
            return State();
        }, ct);

    /// <summary>Runs up to 8 ms of the shown page's load when it has not fired <c>load</c>, then one frame. On
    /// the wall clock the frame is the task step of <see cref="RunTasksAsync"/> followed by a rendering opportunity
    /// at the real time: the timers that came due meanwhile, the scroll steps and one round of animation frame
    /// callbacks. A session on a <see cref="ManualPageClock"/> runs the page's due timers, one animation frame, and
    /// the fetch and image completions at <see cref="ManualPageClock.ElapsedMs"/> as it is when this call starts:
    /// the time in milliseconds since the shown document committed, not the time since the last call. That clock
    /// moves the page clock by at most 1 s per call.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The manual clock's time is less than the last frame
    /// time.</exception>
    public Task<PageState> AdvanceAsync(CancellationToken ct = default)
    {
        // Read at the call, as an argument would be, not when the call gets its turn.
        var manualTime = _manualClock?.ElapsedMs;
        return StateAsync(async () =>
        {
            var time = manualTime ?? Math.Max(_frameTimeMs, _clock.ElapsedMilliseconds);
            if (time < _frameTimeMs)
            {
                throw new ArgumentOutOfRangeException(nameof(ManualPageClock.ElapsedMs), "The frame clock cannot move backwards.");
            }

            await StepLoadAsync(LoadStepBudget).ConfigureAwait(false);
            _frameTimeMs = time;
            var page = RequirePage();
            var scripting = Live(page);
            scripting.PumpFrame(_frameTimeMs, page.Viewport.Height);
            // Animation and transition listeners run here and may change the page, so tick before comparing. The
            // page's event loop moved the animation clock.
            _engine.PrepareAnimationFrame(page, _frameTimeMs, advanceClock: false);
            RelayoutIfNeeded();
            FixUpFocus();
            RelayoutIfNeeded();

            // Hit-test after any reflow from a scroll callback: it can move the box under the pointer.
            if (RehoverIfMoved())
            {
                RelayoutIfNeeded();
            }

            return State();
        }, ct);
    }

    /// <summary>Runs the work that is queued for the page now, without a frame: the fetch, message, worker and
    /// image completions and the promise jobs they start, the inserted scripts that arrived, and up to 8 ms of the
    /// shown page's load. On the wall clock it then runs the timers of the page and its frames whose delay has
    /// passed, as HTML timer tasks. On a <see cref="ManualPageClock"/> it runs no timers. It runs no animation
    /// frame callbacks and does not lay the page out, so <see cref="NeedsRenderAsync"/> may then be true until the
    /// next <see cref="AdvanceAsync"/>. Call it when <see cref="WorkQueued"/> fires; render only after
    /// AdvanceAsync.</summary>
    /// <exception cref="NoPageLoadedException">No page has loaded.</exception>
    public Task<PageState> RunTasksAsync(CancellationToken ct = default)
        => StateAsync(async () =>
        {
            Live(RequirePage()).RunTasks();
            // After the tasks, so the load sees what they finished, such as the last fetch that delays load.
            await StepLoadAsync(LoadStepBudget).ConfigureAwait(false);
            return State();
        }, ct);

    /// <summary>
    /// Called when work for the page is queued while the host is not running a session call that would run it: a
    /// fetch, XMLHttpRequest, WebSocket or event stream completion, a message from a worker or another window, an
    /// image, font or style sheet load, an inserted script's fetch, a finished <c>WebAssembly.compile</c>, work left
    /// over by a call's budget, or the next step of the shown page's load. The host then calls
    /// <see cref="RunTasksAsync"/>, or <see cref="AdvanceAsync"/> if its frame is due. Timers that come due later
    /// do not call it; the host's frames run them.
    /// </summary>
    /// <remarks>It runs on any thread, including engine threads that hold locks, and at most once between two
    /// session calls that run page script. It must not call the session or block: set a flag or signal the host
    /// loop, and clear that flag before the call that runs the work. Null calls nothing. Settable from any
    /// thread; the old callback does not run once the setter returns. Disposing the session clears it.</remarks>
    public Action? WorkQueued
    {
        get => _wake.Callback;
        set => _wake.Callback = value;
    }

    public Task<RenderedBitmap> RenderAsync(CancellationToken ct = default)
        => ReadAsync(PaintFrame, ct);

    /// <summary>The pixels <see cref="RenderAsync"/> would return, for a caller that does not show them.
    /// <see cref="NeedsRenderAsync"/> keeps its answer, so the host still draws a frame it has not shown.</summary>
    public Task<RenderedBitmap> CaptureAsync(CancellationToken ct = default)
        => ReadAsync(() =>
        {
            var shown = _renderedInputs;
            var frame = PaintFrame();
            _renderedInputs = shown;
            return frame;
        }, ct);

    /// <summary>Every element that matches <paramref name="selector"/>, in tree order.</summary>
    /// <exception cref="ArgumentException"><paramref name="selector"/> is blank or not a valid selector list.</exception>
    public Task<IReadOnlyList<PageElement>> QueryAsync(string selector, CancellationToken ct = default)
        => ReadAsync<IReadOnlyList<PageElement>>(() => Query(selector).Select(el => new PageElement(
            el.LocalName, el.Id, el.TextContent, HtmlSerializer.SerializeNode(el),
            HtmlFormControls.IsFormControl(el) ? HtmlFormControls.Value(el) : null)).ToArray(), ct);

    /// <summary>Every element that matches <paramref name="selector"/>, in tree order, without password values:
    /// <see cref="PageElement.Value"/> is null for a password field, and <see cref="PageElement.Html"/> leaves out
    /// the <c>value</c> attribute of each password field in the subtree.</summary>
    /// <exception cref="ArgumentException"><paramref name="selector"/> is blank or not a valid selector list.</exception>
    public Task<IReadOnlyList<PageElement>> QueryWithoutPasswordValuesAsync(string selector, CancellationToken ct = default)
        => ReadAsync<IReadOnlyList<PageElement>>(() => Query(selector).Select(el => new PageElement(
            el.LocalName, el.Id, el.TextContent, HtmlSerializer.SerializeNodeWithoutPasswordValues(el),
            HtmlFormControls.IsFormControl(el) && !HtmlFormControls.IsPasswordField(el) ? HtmlFormControls.Value(el) : null))
            .ToArray(), ct);

    /// <summary>The computed value of <paramref name="property"/> on the first element that matches
    /// <paramref name="selector"/>, as CSS text.</summary>
    /// <exception cref="ArgumentException"><paramref name="selector"/> is blank or not a valid selector list.</exception>
    /// <exception cref="InvalidOperationException">No element matches.</exception>
    public Task<string> GetComputedStyleAsync(string selector, PropertyId property, CancellationToken ct = default)
        => ReadAsync(() =>
        {
            // A sheet the host changed reaches the style engine only through a layout.
            RelayoutIfNeeded();
            return Starling.Css.Cascade.ComputedStyle.ToCssText(RequirePage().Style.Compute(First(selector)).Get(property));
        }, ct);

    public Task<AccessibilityNode> GetAccessibilityTreeAsync(CancellationToken ct = default)
        => ReadAsync(() => AccessibilityTreeBuilder.Build(RequirePage().Root, RequirePage().Document), ct);

    public Task<IReadOnlyList<PageConsoleEntry>> GetConsoleAsync(CancellationToken ct = default)
        => ReadAsync(_diagnostics.ConsoleSnapshot, ct);

    public Task<IReadOnlyList<PageNetworkEntry>> GetNetworkAsync(CancellationToken ct = default)
        => ReadAsync(_diagnostics.NetworkSnapshot, ct);

    /// <summary>The shown document's <c>localStorage</c> items, in <c>key(n)</c> order. Frames are not included.
    /// The read runs no script.</summary>
    /// <exception cref="NoPageLoadedException">No page has loaded.</exception>
    public Task<IReadOnlyList<PageStorageItem>> GetLocalStorageAsync(CancellationToken ct = default)
        => ReadAsync<IReadOnlyList<PageStorageItem>>(() => StorageItems(RequirePage().LocalStorage), ct);

    /// <summary>The shown document's <c>sessionStorage</c> items, in <c>key(n)</c> order. Frames are not included.
    /// The read runs no script.</summary>
    /// <exception cref="NoPageLoadedException">No page has loaded.</exception>
    public Task<IReadOnlyList<PageStorageItem>> GetSessionStorageAsync(CancellationToken ct = default)
        => ReadAsync<IReadOnlyList<PageStorageItem>>(() => StorageItems(RequirePage().SessionStorage), ct);

    /// <summary>
    /// Completes when every image, CSS image and <c>&lt;link&gt;</c> fetch the
    /// page has started so far has finished, the inserted scripts being
    /// fetched have arrived, and each <c>fetch</c>, XMLHttpRequest and response
    /// body read has queued its completion. The next <see cref="AdvanceAsync"/>
    /// runs those scripts, completions and the image and link events. A deferred lazy image is not in flight until it nears the viewport.
    /// </summary>
    public async Task WaitForResourceFetchesAsync(CancellationToken ct = default)
    {
        var fetches = await ReadAsync(() => Task.WhenAll(_page?.Scripting?.WhenFetchesSettle() ?? Task.CompletedTask, _keepalive.WhenIdle()), ct)
            .ConfigureAwait(false);
        await fetches.WaitAsync(ct).ConfigureAwait(false);
    }

    private Task<Result<PageState, RenderError>> TraverseAsync(int delta, CancellationToken ct)
    {
        if (delta < 0 ? !_history.CanGoBack : !_history.CanGoForward)
        {
            return Task.FromResult(Result<PageState, RenderError>.Err(new RenderError("No history entry in that direction.")));
        }

        if (Live(RequirePage()).TryTraverseHistory(delta))
        {
            Relayout();
            return Task.FromResult(Result<PageState, RenderError>.Ok(State()));
        }

        var pending = _history.Fork();
        pending.Go(delta);
        return LoadAsync(pending, DocumentContent.Fetched.Instance, userActivation: true, ct);
    }

    private Task<Result<PageState, RenderError>> NavigateToAsync(string url, CancellationToken ct)
    {
        // HTML "navigate": a URL that differs from the current one only by a non-null fragment stays in the live
        // document, even from browser UI, and fires navigate there.
        if (_page is { } page && Live(page).TryNavigateToFragment(url))
        {
            Relayout();
            return Task.FromResult(Result<PageState, RenderError>.Ok(State()));
        }

        // HTML "navigate to a javascript: URL": the script runs in the current document's next task, never fetched.
        if (url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(_page is { } current && Live(current).TryNavigateToJavaScriptUrl(url)
                ? Result<PageState, RenderError>.Ok(State())
                : Result<PageState, RenderError>.Err(new RenderError("A javascript: URL needs a page.")));
        }

        var pending = _history.Fork();
        pending.Navigate(url, new DocumentRequest.Host());
        return LoadAsync(pending, DocumentContent.Fetched.Instance, userActivation: true, ct);
    }

    /// <summary>The most session history entries the session keeps, <see cref="SessionHistory.DefaultMaxEntries"/>
    /// unless set. A navigation past the limit drops the oldest entry, so <c>history.length</c> stays at the limit
    /// and back cannot reach the dropped entries.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxHistoryEntries
    {
        get => _history.MaxEntries;
        init => _history = new SessionHistory(value);
    }

    /// <summary>When true, the session loads no navigation to another document that the page starts, including link
    /// clicks and form submissions. The page sees each one fail. Host navigation, back, forward and reload still
    /// load.</summary>
    public bool RefusePageNavigations { get; init; }

    /// <summary>Receives the first frame of each load of a document with scripts, before the load returns. The frame
    /// comes once parser-blocking scripts, style sheets and fonts are done. It comes before deferred and async scripts,
    /// images and the load event. The receiver runs on an engine thread while the session is locked, so it must not
    /// call the session. It owns the bitmap. When the load then fails or its token is cancelled,
    /// <see cref="NeedsRenderAsync"/> is true.
    /// Null paints no such frame. A load reads this property when it reaches its first frame.</summary>
    public Action<RenderedBitmap>? LoadFrame { get; set; }

    // Load a navigation the page asked for. The page has fired navigate already.
    private Task<Result<PageState, RenderError>> FollowPageNavigationAsync(DocumentNavigationRequest request, CancellationToken ct)
    {
        var plan = PageNavigations.Plan(request, _history, RefusePageNavigations);
        if (plan.IsErr)
        {
            // HTML "navigate": a navigation that yields no document aborts the page's ongoing navigation.
            _page?.Scripting?.NavigationFailed();
            return Task.FromResult(Result<PageState, RenderError>.Err(new RenderError(plan.Error)));
        }

        return LoadAsync(plan.Value.Pending, plan.Value.Content, plan.Value.UserActivation, ct);
    }

    // HTML "create navigation params by fetching" with the pending entry's document state: a new entry, a reload
    // and a traversal all send the request the entry keeps. userActivation is true when the user started the load.
    private async Task<Result<PageState, RenderError>> LoadAsync(Js.Hosting.SessionHistory pending, DocumentContent content,
        bool userActivation, CancellationToken ct)
    {
        await AbortLoadAsync().ConfigureAwait(false);
        var url = pending.Reload();
        var request = pending.CurrentEntry.Request;
        LaidOutPage? firstPaint = null;
        LaidOutPage? loaded = null;
        var framePublished = false;
        var outgoing = _page;
        var outgoingDocument = _activeDocument;
        var outgoingUnloaded = false;
        var document = new object();
        // The caller's token abandons the load only until the page commits at its first frame. The session owns
        // the rest of the load.
        var navigation = new CancellationTokenSource();
        var callerCancel = ct.Register(navigation.Cancel);
        var loading = new LoadInProgress(navigation, new DocumentStop());
        var steps = new LoadTail(navigation.Token, _wake.Signal, _loopClock);
        var committedAtFirstFrame = false;
        lock (_stopLock)
        {
            _loading = loading;
        }

        // HTML "checking if unloading is canceled": beforeunload fires first. There is no prompt to stay.
        // From then on the outgoing page cannot start another navigation.
        _activeDocument = null;
        outgoing?.Scripting?.FireBeforeUnload();
        _loadingDocument = document;
        try
        {
            // The new document opens once its response arrives. The outgoing page unloads then, before any
            // script of the new document runs.
            var options = _options with
            {
                HistoryForDocument = _ =>
                {
                    outgoingUnloaded = true;
                    outgoing?.Scripting?.Dispose();
                    return pending;
                },
                NavigationRequested = NavigationRequestsOf(document),
                Stop = loading.Document,
                Tail = steps,
                WorkQueued = _wake.Signal,
            };
            // Supplying a callback keeps the script realm alive.
            var load = _engine.NavigateDocumentAsync(url, request, content, userActivation, options, _http, page =>
                {
                    firstPaint = page;
                    lock (_stopLock)
                    {
                        loading.FirstFrameShown = true;
                    }

                    // Paint now, before the rest of the load mutates the page. Only the pixels leave the session.
                    if (LoadFrame is { } receive)
                    {
                        var frame = _engine.RenderViewport(page, (float)options.DeviceScaleFactor, editing: null);
                        framePublished = true;
                        receive(frame);
                    }
                }, navigation.Token);
            await steps.WhenHandedBackAsync(load).ConfigureAwait(false);
            if (!load.IsCompleted)
            {
                if (navigation.IsCancellationRequested)
                {
                    // The caller abandoned the load: it ends at once, without a turn.
                    await load.ConfigureAwait(false);
                }

                _load = new PendingLoad(steps, load, loading);
                Commit(firstPaint!, pending, document);
                committedAtFirstFrame = true;
                outgoingDocument = null;
                return Result<PageState, RenderError>.Ok(State());
            }

            var result = await load.ConfigureAwait(false);
            if (result.IsErr)
            {
                return Result<PageState, RenderError>.Err(result.Error);
            }

            switch (result.Value)
            {
                case DocumentLoad.NoContent noContent:
                    _lastNavigation = new NavigationResult.NoContent(noContent.Status);
                    return Result<PageState, RenderError>.Ok(State());
                case DocumentLoad.Download download:
                    _lastNavigation = new NavigationResult.Download(download.Response);
                    return Result<PageState, RenderError>.Ok(State());
            }

            loaded = ((DocumentLoad.Page)result.Value).Laid;
            ct.ThrowIfCancellationRequested();
            Commit(loaded, pending, document);
            loaded = null;
            outgoingDocument = null;
            return Result<PageState, RenderError>.Ok(State());
        }
        catch (IOException ex)
        {
            return Result<PageState, RenderError>.Err(new RenderError(ex.Message));
        }
        finally
        {
            callerCancel.Dispose();
            if (!committedAtFirstFrame)
            {
                lock (_stopLock)
                {
                    _loading = null;
                }

                navigation.Dispose();
            }

            _loadingDocument = null;
            if (framePublished)
            {
                // The host shows the load's frame, which is not the frame of a page that stayed after a failed load.
                _renderedInputs = null;
            }

            if (outgoingDocument is not null && !outgoingUnloaded)
            {
                // The load failed before a response arrived, so the outgoing page stays live. HTML "navigate": a
                // navigation that yields no document aborts the page's ongoing navigation.
                _activeDocument = outgoingDocument;
                outgoing?.Scripting?.NavigationFailed();
            }

            if (!ReferenceEquals(firstPaint, _page))
            {
                firstPaint?.Dispose();
            }

            if (!ReferenceEquals(loaded, firstPaint))
            {
                loaded?.Dispose();
            }
        }
    }

    private void Commit(LaidOutPage page, Js.Hosting.SessionHistory pending, object document)
    {
        var old = _page;
        ForgetShownDocument();
        _page = page;
        _history = pending;
        _activeDocument = document;
        _clock.Restart();
        _frameTimeMs = 0;
        StartScriptlessNavigation();
        _engine.PrepareAnimationFrame(_page, 0, advanceClock: false);
        AdoptScriptLayout();
        old?.Dispose();
        // The load's layout samples no focus styles. A page that focuses an element while it loads,
        // such as a form with autofocus, lays out with them now, so its first frame shows them and
        // its first key lays out only the focused control's text.
        if (_page.Document.FocusedElement is not null)
        {
            Relayout();
        }

        _lastNavigation = new NavigationResult.Displayed();
    }

    // The shown page's load after its first frame. budget null runs it to its end.
    private async Task StepLoadAsync(TimeSpan? budget)
    {
        if (_load is not { } load)
        {
            return;
        }

        await (budget is { } turn ? load.Steps.StepAsync(turn, load.Load) : load.Steps.RunToEndAsync(load.Load)).ConfigureAwait(false);
        if (load.Load.IsCompleted)
        {
            EndLoad(load);
        }
    }

    // HTML "navigate" aborts the active document's load before another document loads.
    private async Task AbortLoadAsync()
    {
        if (_load is not { } load)
        {
            return;
        }

        load.Loading.Document.StopFromPage();
        await load.Steps.RunToEndAsync(load.Load).ConfigureAwait(false);
        EndLoad(load);
    }

    private void EndLoad(PendingLoad load)
    {
        _load = null;
        lock (_stopLock)
        {
            if (ReferenceEquals(_loading, load.Loading))
            {
                _loading = null;
            }
        }

        load.Loading.Navigation.Dispose();
        var failure = load.Load.Status switch
        {
            TaskStatus.Faulted => load.Load.Exception!.GetBaseException().Message,
            TaskStatus.RanToCompletion when load.Load.Result.IsErr => load.Load.Result.Error.Message,
            _ => null,
        };
        if (failure is not null)
        {
            _diagnostics.AddConsole(LogLevel.Warning, $"The page's load failed after its first frame: {failure}");
        }
    }

    // HTML "destroy a document": nothing the session keeps between calls may refer to the outgoing document, its
    // nodes or its layout, or the session would keep them for as long as it lives. Every navigation that replaces
    // the document comes through here.
    private void ForgetShownDocument()
    {
        if (_page is { } shown)
        {
            HtmlSelectPicker.Close(shown.Document);
        }

        _animationTree = false;
        _displayList.Clear();
        _hitIndex.Clear();
        _retainedFrame = null;
        _animatedInk.Clear();
        _nextAnimatedInk.Clear();
        _renderedInputs = null;
        _styledInputs = null;
        _repaintControls.Clear();
        _caretBlink = null;
        _controlScroll = null;
        _focusRendered = null;
        _composition = null;
        _title = null;
        ResetPointer();
    }

    // The new document's window keeps this for its life, so it captures only the document's token, never the
    // load and its outgoing page.
    private Action<DocumentNavigationRequest> NavigationRequestsOf(object document) => request =>
    {
        if (ReferenceEquals(document, _loadingDocument) || ReferenceEquals(document, _activeDocument))
        {
            _scriptNavigation = request;
        }
    };

    private PageState State()
    {
        var scroll = _page?.ScrollState.Root;
        return new PageState
        {
            Url = _history.Current,
            Title = _page is { } page ? Title(page.Document) : null,
            Viewport = _options.Viewport,
            ScrollX = scroll?.OffsetX ?? 0,
            ScrollY = scroll?.OffsetY ?? 0,
            History = _history.Entries.ToArray(),
            HistoryIndex = _history.Index,
            CanGoBack = _history.CanGoBack,
            CanGoForward = _history.CanGoForward,
            HttpStatus = _page?.HttpStatus,
            Navigation = _lastNavigation,
            Cursor = Cursor(),
            Loading = _load is not null,
        };
    }

    // Every call returns a state, and a document without a title element would be walked whole each time.
    private (Document Document, int MutationVersion, string? Title)? _title;

    private string? Title(Document document)
    {
        if (_title is { } kept && ReferenceEquals(kept.Document, document) && kept.MutationVersion == document.MutationVersion)
        {
            return kept.Title;
        }

        var title = document.DescendantElements().FirstOrDefault(e => e.LocalName == "title")?.TextContent;
        _title = (document, document.MutationVersion, title);
        return title;
    }

    private LaidOutPage RequirePage() => _page ?? throw new NoPageLoadedException();

    private static PageStorageItem[] StorageItems(StorageArea area)
        => Array.ConvertAll(area.Snapshot(), static item => new PageStorageItem(item.Key, item.Value));

    // Every page a session loads stays live.
    private static PageScripting Live(LaidOutPage page) =>
        page.Scripting ?? throw new InvalidOperationException("The loaded page has no script context.");

    private void RelayoutIfNeeded()
    {
        var page = RequirePage();
        var current = CurrentLayoutInputs(page);
        if (current == _styledInputs)
        {
            return;
        }

        // A frame of running animations lays out again only what they move.
        if (_styledInputs is { AnimationTimeMs: not null } animating && current.AnimationTimeMs is not null
            && current == (animating with { AnimationTimeMs = current.AnimationTimeMs }))
        {
            LayoutAnimationFrame();
            _styledInputs = current;
            return;
        }

        // A write to a text control's value changes only the control's inner text.
        if (_styledInputs is { } laidOut && current == (laidOut with { DomVersion = current.DomVersion })
            && page.Document.LayoutVersionOutsideControlValues == _layoutVersionOutsideControlValues
            && _engine.TryRelayoutControlValues(page, page.Root))
        {
            _repaintControls.UnionWith(page.Document.ControlValueWrites);
            page.Document.ClearControlValueWrites();
            _styledInputs = current;
            return;
        }

        Relayout();
    }

    private void ImageEnvironmentChanged()
    {
        var page = RequirePage();
        page.Scripting?.EnvironmentChanged(new ImageSourceContext(
            _options.Viewport.Width, _options.FontSize, _options.DeviceScaleFactor, page.Style.MediaContext));
    }

    private void Relayout()
    {
        var old = RequirePage();
        old.Style.MediaContext = _options.MediaFor(old.Style.MediaContext);
        old.Document.Fonts.Media = old.Style.MediaContext;
        old.Style.InteractionContext = InteractionContext(old.Document, old.Style.InteractionContext?.HoveredElement);
        _engine.PrepareAnimationFrame(old, _frameTimeMs, advanceClock: false);
        var viewport = new Starling.Layout.Size(_options.Viewport.Width, _options.Viewport.Height);
        var root = _engine.LayoutWithPageStyle(old, viewport, _frameTimeMs);
        _page = old.Relayout(root, old.Style, viewport);
        _animationTree = false;

        // A relayout that keeps the box tree keeps the paint order recorded from it; the frame marks what changed.
        if (!ReferenceEquals(root, old.Root))
        {
            _displayList.Clear();
        }

        AdoptScriptLayout();
        old.Dispose();
        // A DOM or stylesheet edit can change which hovered ancestor a rule reads.
        _hoverStyleTarget = _page.Style.HoverStyleTarget(_page.Style.InteractionContext?.HoveredElement);
        _styledInputs = CurrentLayoutInputs(_page);
        _layoutVersionOutsideControlValues = _page.Document.LayoutVersionOutsideControlValues;
        _page.Document.ClearControlValueWrites();
    }

    // True while the page's tree is the retained tree of animation frames,
    // whose boxes hold styles that the frame's animations overlay at paint.
    private bool _animationTree;

    private void LayoutAnimationFrame()
    {
        var old = RequirePage();
        var page = _engine.LayoutAnimationFrame(old, _frameTimeMs);
        _animationTree = true;
        if (ReferenceEquals(page, old))
        {
            return;
        }

        _page = page;
        AdoptScriptLayout();
        old.Dispose();
    }

    private void AdoptScriptLayout()
    {
        var page = RequirePage();
        page.Document.TrackControlValueWrites();
        // Capture this document, not the session's next page: unload handlers
        // may still read geometry after navigation replaces the current page.
        _engine.AdoptScriptLayout(page, () => _frameTimeMs);
    }

    private IEnumerable<Element> Query(string selector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        SelectorList list;
        try
        {
            list = SelectorParser.ParseSelectorList(selector);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"Invalid selector: {ex.Message}", nameof(selector), ex);
        }

        return RequirePage().Document.DescendantElements().Where(el => SelectorMatcher.Matches(list, el));
    }

    private Element First(string selector)
        => Query(selector).FirstOrDefault() ?? throw new InvalidOperationException($"No element matches '{selector}'.");

    /// <summary>The page as the next frame paints it, laid out again first if an input changed.</summary>
    internal Task<LaidOutPage> LaidOutPageAsync(CancellationToken ct = default)
        => ReadAsync(() =>
        {
            RelayoutIfNeeded();
            return RequirePage();
        }, ct);

    /// <summary>The page as it is, without laying it out again.</summary>
    internal Task<LaidOutPage> PageAsync(CancellationToken ct = default) => ReadAsync(RequirePage, ct);

    /// <summary>The cascade work of the page's style engine so far.</summary>
    internal Task<Starling.Css.Cascade.StyleWorkCounts> StyleWorkCountsAsync(CancellationToken ct = default)
        => ReadAsync(() => RequirePage().Style.WorkCounts, ct);

    /// <summary>The page's frame windows at all depths, and the frames whose documents it paints.</summary>
    internal Task<(int Windows, int Painted)> CountFramesAsync(CancellationToken ct = default)
        => ReadAsync(() => (RequirePage().Scripting?.FrameWindowCount ?? 0, RequirePage().Images.FrameCount), ct);

    private Task<T> ReadAsync<T>(Func<T> work, CancellationToken ct)
        => RunAsync(() => Task.FromResult(work()), ct);

    // A call that can run page script. It then loads the documents the page navigated to.
    private Task<PageState> StateAsync(Func<PageState> work, CancellationToken ct)
        => RunPumpingAsync(async () =>
        {
            var state = work();
            return await FollowPageNavigationsAsync(ct).ConfigureAwait(false) ? State() : state;
        }, ct);

    private Task<PageState> StateAsync(Func<Task<PageState>> work, CancellationToken ct)
        => RunPumpingAsync(async () =>
        {
            var state = await work().ConfigureAwait(false);
            return await FollowPageNavigationsAsync(ct).ConfigureAwait(false) ? State() : state;
        }, ct);

    private Task<Result<PageState, RenderError>> NavigatingAsync(Func<Task<Result<PageState, RenderError>>> work, CancellationToken ct)
        => RunPumpingAsync(async () =>
        {
            var result = await work().ConfigureAwait(false);
            return await FollowPageNavigationsAsync(ct).ConfigureAwait(false) ? Result<PageState, RenderError>.Ok(State()) : result;
        }, ct);

    // Returns true when the page asked for a navigation, which can change the page even when it fails. A failed or
    // refused navigation keeps the page and logs a console warning.
    private async Task<bool> FollowPageNavigationsAsync(CancellationToken ct)
    {
        var followed = false;
        for (var count = 0; _scriptNavigation is { } request; count++)
        {
            _scriptNavigation = null;
            followed = true;
            if (count == MaxPageNavigationsPerCall)
            {
                _diagnostics.AddConsole(LogLevel.Warning,
                    $"The session stopped following page navigations after {MaxPageNavigationsPerCall} in one call.");
                break;
            }

            var result = await FollowPageNavigationAsync(request, ct).ConfigureAwait(false);
            if (result.IsErr)
            {
                _diagnostics.AddConsole(LogLevel.Warning, $"Page navigation not loaded: {result.Error.Message}");
            }
        }

        return followed;
    }

    // A call that runs page work. Work that arrives once it has started calls the host again, because the call may
    // already have passed the source. Work the call leaves for later, such as tasks past its budget, calls the host
    // at its end.
    private Task<T> RunPumpingAsync<T>(Func<Task<T>> work, CancellationToken ct)
        => RunAsync(async () =>
        {
            _wake.Rearm();
            try
            {
                return await work().ConfigureAwait(false);
            }
            finally
            {
                if (_page?.Scripting is { HasRunnableTasks: true } || _load is { Steps.ReadyForTurn: true })
                {
                    _wake.Signal();
                }
            }
        }, ct);

    private async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var previous = PageSessionDiagnostics.Current.Value;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            PageSessionDiagnostics.Current.Value = _diagnostics;
            _lastNavigation = null;
            return await work().ConfigureAwait(false);
        }
        finally
        {
            PageSessionDiagnostics.Current.Value = previous;
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Cancelled loads complete their tasks, which would call the host after it has let go of the callback.
        _wake.Callback = null;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (_load is { } load)
                {
                    load.Loading.Navigation.Cancel();
                    await ((Task)load.Load).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    EndLoad(load);
                }

                _page?.Dispose();
                // Beacons and keepalive fetches outlive the page, as they outlive a closed browser tab.
                await _keepalive.WhenIdle().ConfigureAwait(false);
            }
            finally
            {
                ForgetShownDocument();
                _page = null;
                _http.Dispose();
                _diagnostics.Dispose();
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed record PageState
{
    /// <summary>The current session history entry's URL, or null before the first navigation.</summary>
    public required string? Url { get; init; }

    /// <summary>The text of the shown document's first <c>title</c> element, or null when it has none or no
    /// document is shown.</summary>
    public required string? Title { get; init; }

    public required ViewportSize Viewport { get; init; }

    /// <summary>The page's horizontal scroll offset in CSS pixels.</summary>
    public required double ScrollX { get; init; }

    /// <summary>The page's vertical scroll offset in CSS pixels.</summary>
    public required double ScrollY { get; init; }

    /// <summary>The URLs of the session history entries, oldest first.</summary>
    public required IReadOnlyList<string> History { get; init; }

    /// <summary>The index of the current entry in <see cref="History"/>, or -1 before the first navigation.</summary>
    public required int HistoryIndex { get; init; }

    public required bool CanGoBack { get; init; }

    public required bool CanGoForward { get; init; }

    /// <summary>The HTTP status of the shown document's response, or null when no document is shown or it did
    /// not come over HTTP. A document with an error status, such as 404, shows its body.</summary>
    public required int? HttpStatus { get; init; }

    /// <summary>What the last navigation this call loaded did with its response, or null when the call loaded
    /// no response.</summary>
    public required NavigationResult? Navigation { get; init; }

    /// <summary>The CSS cursor at the last pointer position. <see cref="PageCursor.Default"/> before the first
    /// pointer input on the shown document and after a pointer cancel.</summary>
    public required PageCursor Cursor { get; init; }

    /// <summary>True while the shown page has not fired <c>load</c> and its load has not stopped. Each
    /// <see cref="PageSession.AdvanceAsync"/> call runs part of it.</summary>
    public required bool Loading { get; init; }
}

/// <summary>A snapshot of one element. <see cref="Value"/> is the form control's current value, or null when the
/// element is not a form control.</summary>
public sealed record PageElement(string TagName, string Id, string Text, string Html, string? Value);

public sealed record PageStorageItem(string Key, string Value);

/// <summary>Whether the host shows the page, which <c>document.visibilityState</c> reports.</summary>
public enum PageVisibility
{
    Unset = 0,
    Visible,
    Hidden,
}

/// <summary>Whether the host's view holds system focus.</summary>
public enum PageFocus
{
    Unset = 0,
    Focused = 1,
    Unfocused = 2,
}
