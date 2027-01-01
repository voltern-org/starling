// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Css.FontLoading;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Dom;
using Starling.Engine.Accessibility;
using Starling.Html;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Net.Fetch;
using Starling.Net.Http.Cookies;
using Starling.Paint;

namespace Starling.Engine;

/// <summary>Owns one live page. Operations are serialized and need no UI dispatcher.</summary>
/// <remarks>
/// A navigation commits at the new page's first frame and returns. On the wall clock the session then runs the
/// page by itself between host calls, on its own threads: the rest of the load, the tasks that fetches, sockets,
/// workers and other sources queue, the timers that come due and the navigations the page starts. Each of its turns
/// aims at 8 ms and ends at the first step boundary after that, so host calls interleave with it. The host calls
/// <see cref="AdvanceAsync"/> once per display frame and then <see cref="IPageOutput.PresentIfChangedAsync"/>.
/// A host that shows nothing needs no frames. Each call sees the layout of
/// the page as the work before it left it. When that work fails inside the engine, the next call throws the failure
/// and the page rests until then. On a
/// <see cref="ManualPageClock"/> nothing runs between host calls: AdvanceAsync and <see cref="WhenLoadedAsync"/> run
/// the page. A load that fails or is cancelled before its first frame keeps the old page. A new navigation stops the
/// shown page's load. Returned state, query results, logs and pixels are snapshots owned by the caller. A call that
/// reads or changes the page throws <see cref="NoPageLoadedException"/> before the first page loads.
/// </remarks>
public sealed partial class PageSession : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly PageSessionDiagnostics _diagnostics;
    private readonly StarlingEngine _engine;
    private readonly PageLayout _layout;
    private readonly StarlingHttpClient _http;
    private readonly Starling.Net.Fetch.KeepaliveFetches _keepalive;
    private SessionHistory _history = new(SessionHistory.DefaultMaxEntries);
    private readonly Stopwatch _clock = new();
    private readonly SessionClock _sessionClock;
    // Cancels what a loop turn is doing when the session is disposed, such as a navigation it follows.
    private readonly CancellationTokenSource _lifetime = new();
    // A navigation that a loop turn followed, until a call that returns state reports it.
    private NavigationResult? _unreportedNavigation;
    // On the wall clock, the settle of the shown document; null before the first page and on a manual clock.
    private DocumentSettle? _settle;
    // A loop turn left layout to the next host call that needs geometry.
    private bool _layoutPending;
    // The failure of a loop turn, until the next host call throws it. The loop rests meanwhile.
    private ExceptionDispatchInfo? _loopFault;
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

    /// <summary>True from the start of a load to another document until the load fires <c>load</c> or ends: the load
    /// that <see cref="Stop"/> ends. It covers host loads and the navigations the page starts, such as a link click
    /// that a pointer call follows. Safe from any thread, also while another call holds the session.</summary>
    public bool Navigating
    {
        get
        {
            lock (_stopLock)
            {
                return _loading is not null;
            }
        }
    }

    // A cancelled wait for the load stops the load as Stop does, until the load reaches load.
    private void StopUnlessLoadFired()
    {
        lock (_stopLock)
        {
            if (_loading is not { } loading)
            {
                return;
            }

            if (loading.FirstFrameShown)
            {
                loading.Document.RequestUnlessLoadFired();
            }
            else
            {
                loading.Navigation.Cancel();
            }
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
        _sessionClock = manualClock is null ? new SessionClock.Wall(new PageLoop(RunLoopTurnAsync)) : new SessionClock.Manual(manualClock);
        _options = options ?? new RenderOptions(new ViewportSize(800, 600), 16);
        ValidateFrame(_options.Viewport, _options.DeviceScaleFactor, nameof(options));
        _diagnostics = new PageSessionDiagnostics(loggerFactory);
        var blobUrls = new BlobUrlStore();
        var httpOptions = new StarlingHttpClientOptions
        {
            CookieJar = _options.Cookies ?? new CookieJar(),
            BlobUrls = blobUrls,
            LoggerFactory = _diagnostics,
            Languages = _options.Languages,
            Transport = _options.HttpTransport,
            SharePageConnections = true,
        };
        _http = new StarlingHttpClient(httpOptions) { HttpCachePersistence = _options.HttpCachePersistence };
        _keepalive = new Starling.Net.Fetch.KeepaliveFetches(_http);
        _options = _options with { Keepalive = _keepalive };
        _layout = new PageLayout(null, _diagnostics, _options.Rendering);
        _engine = new StarlingEngine(_diagnostics, _layout, httpOptions)
        {
            CachePersistence = _options.CachePersistence,
            ServiceWorkerPersistence = _options.ServiceWorkerPersistence,
        };
        _input = new PageInput(RequirePage, HitTarget, DocumentPoint, FrameContentPoint, PaintStyle, () =>
        {
            RelayoutIfNeeded();
            return RequirePage();
        }, () => _frameTimeMs, SetHoverTarget, ControlScrollX, _engine.Clipboard);
    }

    /// <summary>The page-started navigations to other documents that one session call or one turn of the page loop
    /// follows. The rest of a page that keeps navigating, such as one that reloads itself from an inline script, is
    /// dropped with a console warning.</summary>
    public const int MaxPageNavigationsPerCall = PageNavigations.MaxPerCall;

    public Task<Result<PageState, RenderError>> NavigateAsync(string url, CancellationToken ct = default)
        => NavigatingAsync(() => NavigateToAsync(url, ct), ct);

    /// <summary>Loads a link or form from another tab into this session's history.</summary>
    public Task<Result<PageState, RenderError>> OpenTabAsync(TabNavigation request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return NavigatingAsync(() =>
        {
            var pending = _history.Fork();
            pending.Navigate(request.Url, request.Request);
            return LoadAsync(pending, DocumentContent.Fetched.Instance, userActivation: true, ct);
        }, ct);
    }

    public Task<Result<PageState, RenderError>> BackAsync(CancellationToken ct = default)
        => NavigatingAsync(() => TraverseAsync(-1, ct), ct);

    public Task<Result<PageState, RenderError>> ForwardAsync(CancellationToken ct = default)
        => NavigatingAsync(() => TraverseAsync(1, ct), ct);

    public Task<Result<PageState, RenderError>> ReloadAsync(CancellationToken ct = default)
        => NavigatingAsync(() => LoadAsync(_history.Fork(), DocumentContent.Fetched.Instance, userActivation: true, ct), ct);

    public Task<PageState> GetStateAsync(CancellationToken ct = default)
        => WithGateAsync(() =>
        {
            // Only hit testing and clamping a nonzero scroll offset need fresh geometry.
            if (_lastPointerHit is not null || _page?.ScrollState.Root is { OffsetX: not 0 } or { OffsetY: not 0 })
            {
                FlushPendingLayout();
            }

            return Task.FromResult(State());
        }, ct);

    /// <summary>Completes once the shown page's load has settled, and that of each document the page navigates to
    /// meanwhile, without animation frames. Cancelling <paramref name="ct"/> stops a load that has not fired
    /// <c>load</c>, as <see cref="Stop"/> does, then throws <see cref="OperationCanceledException"/>. It does not stop
    /// a page that has fired <c>load</c>.</summary>
    /// <remarks>
    /// <para>On the wall clock a document's load has settled when <c>load</c> has fired and then either the page
    /// has become quiet or 2 s have passed since <c>load</c>. Quiet means no task, promise job or arrived inserted
    /// script waits in the page or its frames; no frame document, image, font, link, <c>fetch</c>, XMLHttpRequest,
    /// socket handshake, worker message, module or inserted script is in flight; and no timer is due within 2 s of
    /// <c>load</c>. The session's page loop runs the load and decides when the document settles, once per document;
    /// this call waits for that without holding the session, so other calls run meanwhile. A document whose load has
    /// not fired <c>load</c> 8 s after it committed fires it once this call reaches that point; until then a call
    /// waits. The call completes at once on a document that has settled.</para>
    /// <para>On a <see cref="ManualPageClock"/> the call runs the rest of the load without frames between steps:
    /// until <c>load</c> fires or the load stops, then up to 2 s more for the fetches the page starts, and at most
    /// 8 s for that phase. Timers and animation frames run ahead of the clock's time within a 2 s clock budget.
    /// The first call then allows up to 2 s for fonts requested by layout, even after <c>load</c>.</para>
    /// </remarks>
    public Task<PageState> WhenLoadedAsync(CancellationToken ct = default) => _sessionClock switch
    {
        SessionClock.Manual => RunLoadsToEndAsync(ct),
        SessionClock.Wall => WaitUntilSettledAsync(ct),
        _ => throw new InvalidOperationException($"Unknown session clock {_sessionClock}."),
    };

    private Task<PageState> RunLoadsToEndAsync(CancellationToken ct)
        => RunPumpingAsync(async () =>
        {
            for (var count = 0; count <= MaxPageNavigationsPerCall; count++)
            {
                if (_load is { } load)
                {
                    using (ct.Register(load.Loading.Document.RequestUnlessLoadFired))
                    {
                        await StepLoadAsync(budget: null).ConfigureAwait(false);
                    }

                    ct.ThrowIfCancellationRequested();
                }

                if (_page is { HasLayout: true })
                {
                    RelayoutIfNeeded();
                    await Live(_page).SettleSteppedFontsAsync(ct).ConfigureAwait(false);
                    RelayoutIfNeeded();
                }

                if (!await FollowPageNavigationsAsync(ct).ConfigureAwait(false) || _load is null)
                {
                    break;
                }
            }

            return State();
        }, ct);

    /// <summary>On the wall clock, how long after a document commits a waiting <see cref="WhenLoadedAsync"/> lets
    /// its load run before it fires <c>load</c>.</summary>
    private static readonly TimeSpan LoadWaitLimit = TimeSpan.FromSeconds(8);

    private async Task<PageState> WaitUntilSettledAsync(CancellationToken ct)
    {
        using var stopOnCancel = ct.Register(StopUnlessLoadFired);
        for (var documents = 0; ; documents++)
        {
            var settle = await WithGateAsync(() => Task.FromResult(_settle), ct).ConfigureAwait(false);
            if (settle is not null && !settle.Done.IsCompleted)
            {
                var untilLimit = Stopwatch.GetElapsedTime(settle.CommittedAt, Stopwatch.GetTimestamp());
                var wait = LoadWaitLimit - untilLimit;
                if (wait > TimeSpan.Zero)
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    await Task.WhenAny(settle.Done, Task.Delay(wait, limit.Token)).ConfigureAwait(false);
                    await limit.CancelAsync().ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                if (!settle.Done.IsCompleted)
                {
                    await WithGateAsync(async () =>
                    {
                        FlushPendingLayout();
                        if (ReferenceEquals(_settle, settle))
                        {
                            await StepLoadAsync(budget: null).ConfigureAwait(false);
                        }

                        return true;
                    }, ct).ConfigureAwait(false);
                    await settle.Done.WaitAsync(ct).ConfigureAwait(false);
                }
            }

            var state = await RunPumpingAsync(async () =>
            {
                if (!ReferenceEquals(_settle, settle) && documents < MaxPageNavigationsPerCall)
                {
                    // The loop followed a navigation of the page: wait for the new document.
                    return null;
                }

                if (_page is { HasLayout: true })
                {
                    RelayoutIfNeeded();
                }

                return await FollowPageNavigationsAsync(ct).ConfigureAwait(false) && _load is not null && documents < MaxPageNavigationsPerCall
                    ? null
                    : State();
            }, ct).ConfigureAwait(false);
            if (state is not null)
            {
                return state;
            }
        }
    }

    /// <summary>On the wall clock, the settle of one document: completes true once its load has settled, or false
    /// when another document replaced it or the session ended first.</summary>
    private sealed class DocumentSettle
    {
        private readonly TaskCompletionSource<bool> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The <see cref="Stopwatch"/> timestamp at which the document committed.</summary>
        public long CommittedAt { get; } = Stopwatch.GetTimestamp();

        public Task<bool> Done => _done.Task;

        public void Settled() => _done.TrySetResult(true);

        public void Ended() => _done.TrySetResult(false);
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
    /// the wall clock the frame is a task step, up to 8 ms of the work queued for the page and the timers that came
    /// due, followed by a rendering opportunity at the real time: the scroll steps and one round of animation frame
    /// callbacks. A session on a <see cref="ManualPageClock"/> runs the page's due timers, one animation frame, and
    /// the fetch and image completions at <see cref="ManualPageClock.ElapsedMs"/> as it is when this call starts:
    /// the time in milliseconds since the shown document committed, not the time since the last call. That clock
    /// moves the page clock by at most 1 s per call.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The manual clock's time is less than the last frame
    /// time.</exception>
    public Task<PageState> AdvanceAsync(CancellationToken ct = default)
    {
        // Read at the call, as an argument would be, not when the call gets its turn.
        var manualTime = (_sessionClock as SessionClock.Manual)?.Clock.ElapsedMs;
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

    /// <summary>Exports the current viewport without advancing time or accepting a presentation.</summary>
    public async Task<RenderedBitmap> CaptureAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var lease = await BitmapSlot(ref _capture).AcquireAsync(ct).ConfigureAwait(false);
        return await lease.ExportAsync(ct).ConfigureAwait(false);
    }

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
    /// body read has queued its completion. The page loop, or on a <see cref="ManualPageClock"/> the next
    /// <see cref="AdvanceAsync"/>, runs those scripts, completions and the image and link events. A deferred lazy
    /// image is not in flight until it nears the viewport.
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
        if (_page is not null && url.Contains('#') && Live(RequirePage()).TryNavigateToFragment(url))
        {
            Relayout();
            return Task.FromResult(Result<PageState, RenderError>.Ok(State()));
        }

        // HTML "navigate to a javascript: URL": the script runs in the current document's next task, never fetched.
        if (url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(_page is not null && Live(RequirePage()).TryNavigateToJavaScriptUrl(url)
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

    /// <summary>Receives the first frame of a progressive load before navigation returns. This frame can show
    /// a partial document while HTML, scripts, images or fonts are still loading.
    /// The receiver runs on an engine thread while the session is locked, so it must not
    /// call the session. On the wall clock that includes the loads of navigations the page starts, which the session
    /// follows while no host call is in progress. It owns the bitmap. When the load then fails or its token is cancelled,
    /// all outputs need to present again.
    /// Null paints no such frame. A load reads this property when it reaches its first frame.</summary>
    public Action<RenderedBitmap>? LoadFrame { get; set; }

    // A refused POST of a tuple origin, with the referrer reduced as the destination would receive it. An opaque
    // origin cannot be named in another process, so its POST gets no form.
    private static CrossSiteForm? FormOf(Url.Url target, DocumentRequest request, bool userActivation) =>
        request is DocumentRequest.Page { Post: { } post, Origin: { IsOpaque: false } origin } page
            ? new CrossSiteForm
            {
                Body = post.Body,
                ContentType = post.ContentType,
                Origin = origin.Serialize(),
                Referrer = Referrers.Determine(page.ReferrerPolicy, page.Referrer, target),
                ReferrerPolicy = page.ReferrerPolicy,
                UserActivation = userActivation,
            }
            : null;

    /// <summary>Loads a navigation that a session bound to another site handed off. A GET loads its URL as
    /// <see cref="NavigateAsync"/> does. A form POST sends its body with the submitter's origin and referrer, as the
    /// page's own submission would have, and its entry is a POST result.</summary>
    /// <remarks>The caller vouches for the form: pass only a <see cref="CrossSiteForm"/> that a session refused.</remarks>
    /// <exception cref="ArgumentException">The URL or origin is not HTTP(S), or the handoff is neither a GET
    /// without a form nor a POST with a form.</exception>
    public Task<Result<PageState, RenderError>> FollowCrossSiteAsync(CrossSiteNavigation navigation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        if (Url.UrlParser.Parse(navigation.Url) is not { IsOk: true, Value: { IsHttp: true } or { IsHttps: true } } url)
        {
            throw new ArgumentException($"'{navigation.Url}' is not an HTTP(S) URL.", nameof(navigation));
        }

        return navigation switch
        {
            { Method: "GET", Form: null } => NavigateAsync(navigation.Url, ct),
            { Method: "POST", Form: { } form } => SubmitCrossSiteAsync(url.Value, form, ct),
            _ => throw new ArgumentException("Expected a GET without a form or a POST with a form.", nameof(navigation)),
        };
    }

    private Task<Result<PageState, RenderError>> SubmitCrossSiteAsync(Url.Url url, CrossSiteForm form, CancellationToken ct)
    {
        if (Url.UrlParser.Parse(form.Origin) is not { IsOk: true, Value: { IsHttp: true } or { IsHttps: true } } originUrl)
        {
            throw new ArgumentException($"'{form.Origin}' is not an HTTP(S) origin.", nameof(form));
        }

        var origin = Url.Origin.Of(originUrl.Value);
        var referrer = form.Referrer is { } value && Url.UrlParser.Parse(value) is { IsOk: true } parsed ? parsed.Value : null;
        var request = new DocumentRequest.Page(origin, referrer, form.ReferrerPolicy)
        {
            Post = new PostResource(form.Body, form.ContentType),
            Creator = new CreatorEnvironment(origin, url, url),
        };
        return NavigatingAsync(() =>
        {
            var pending = _history.Fork();
            pending.Navigate(url.ToString(), request);
            return LoadAsync(pending, DocumentContent.Fetched.Instance, form.UserActivation, ct);
        }, ct);
    }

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

        // Refused before the load starts, so the page gets no beforeunload and its own load and frames go on.
        var pending = plan.Value.Pending;
        if (_options.TopLevelSite is { } site && plan.Value.Content is DocumentContent.Fetched
            && Url.UrlParser.Parse(pending.Reload()) is { IsOk: true } target && (target.Value.IsHttp || target.Value.IsHttps)
            && !site.Contains(target.Value))
        {
            _page?.Scripting?.NavigationFailed();
            var refused = StarlingEngine.OutsideSite(target.Value, pending.CurrentEntry.Request, site);
            if (refused.OutsideSite is { Handoff: { } handoff }
                && FormOf(target.Value, pending.CurrentEntry.Request, plan.Value.UserActivation) is { } form)
            {
                refused = refused with { OutsideSite = new SiteRefusal { Handoff = handoff with { Form = form } } };
            }

            return Task.FromResult(Result<PageState, RenderError>.Err(refused));
        }

        return LoadAsync(pending, plan.Value.Content, plan.Value.UserActivation, ct);
    }

    // HTML "create navigation params by fetching" uses the pending entry's document state.
    private async Task<Result<PageState, RenderError>> LoadAsync(Js.Hosting.SessionHistory pending, DocumentContent content,
        bool userActivation, CancellationToken ct)
    {
        // HTML "updating the traversable": a traversal has no allowPOST. Same-document steps need no load.
        if (_options.TopLevelSite is not null && pending.Activation?.NavigationType == NavigationType.Traverse
            && pending.CurrentEntry.Request is DocumentRequest.Page { Post: not null })
        {
            _page?.Scripting?.NavigationFailed();
            return Result<PageState, RenderError>.Err(new RenderError("History traversal would resubmit a POST."));
        }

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
        var steps = new LoadTail(navigation.Token, _sessionClock.Signal, _sessionClock.LoopClock);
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
                ReplacesClientId = _history.ActiveClientId,
                OpenTab = RefusePageNavigations ? null : _options.OpenTab,
                Stop = loading.Document,
                Tail = steps,
                WorkQueued = _sessionClock.Signal,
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
                        var frame = _engine.RenderViewport(page, (float)options.DeviceScaleFactor, editing: null, ScrollbarMode.Overlay);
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
                ForgetScene();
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
        if (_sessionClock is SessionClock.Wall)
        {
            _settle?.Ended();
            _settle = new DocumentSettle();
        }

        StartScriptlessNavigation(page);
        if (page.HasLayout)
        {
            InitializeLayout(page);
        }

        old?.Dispose();
        _lastNavigation = new NavigationResult.Displayed();
    }

    private void InitializeLayout(LaidOutPage page)
    {
        _engine.PrepareAnimationFrame(page, 0, advanceClock: false);
        AdoptScriptLayout();
        // The load's layout samples no focus styles. A page that focuses an element while it loads,
        // such as a form with autofocus, lays out with them now, so its first frame shows them and
        // its first key lays out only the focused control's text.
        if (page.Document.FocusedElement is not null)
        {
            Relayout();
        }
        // A running window needs the incremental layout session for subsequent script edits.
        else if (page.Scripting is { HasRealm: false } && !_engine.HasActiveAnimations(page)
            && StarlingEngine.CanPaintExistingTree(page, _frameTimeMs))
        {
            _styledInputs = CurrentLayoutInputs(page);
            _layoutVersionOutsideControlValues = page.Document.LayoutVersionOutsideControlValues;
            page.Document.ClearControlValueWrites();
        }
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
        _displayList = null;
        _hitIndex.Clear();
        ForgetScene();
        _animatedInk.Clear();
        _nextAnimatedInk.Clear();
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
            _scriptNavigation?.Complete(null);
            _scriptNavigation = request;
        }
        else
        {
            request.Complete(null);
        }
    };

    private PageState State()
    {
        if (_lastNavigation is null && _unreportedNavigation is { } unreported)
        {
            _lastNavigation = unreported;
            _unreportedNavigation = null;
        }

        var scroll = _page?.ScrollState.Root;
        return new PageState
        {
            Url = _history.Current,
            Title = _page is { } page ? Title(page.Document) : null,
            Viewport = _options.Viewport,
            ScrollX = scroll?.OffsetX ?? 0,
            ScrollY = scroll?.OffsetY ?? 0,
            History = _history.Entries.ToArray(),
            HistoryKeys = _history.Keys,
            PostResult = _history.Index >= 0 && _history.CurrentEntry.Request is DocumentRequest.Page { Post: not null },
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

        var title = HtmlDocumentMembers.ReadTitle(document);
        _title = (document, document.MutationVersion, title);
        return title;
    }

    private LaidOutPage RequirePage()
    {
        var page = _page ?? throw new NoPageLoadedException();
        if (!page.HasLayout)
        {
            InitializeLayout(page);
        }

        return page;
    }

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
            AdoptScriptLayout();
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
        old.Style.MediaContext = _options.MediaFor(old.Style.MediaContext).ForDocument(old.Document);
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
            _displayList?.Clear();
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

        // :hover and :active follow the element under the pointer, as the page's styles do.
        var page = _page ?? throw new NoPageLoadedException();
        var context = page.HasLayout ? page.Style.InteractionContext : null;
        return page.Document.DescendantElements().Where(el => SelectorMatcher.Matches(list, el, context));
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
        => WithGateAsync(() =>
        {
            FlushPendingLayout();
            return Task.FromResult(work());
        }, ct);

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
        var followed = _page?.Scripting?.RunFormNavigationTasks() == true;
        if (followed)
        {
            RelayoutIfNeeded();
        }
        for (var count = 0; _scriptNavigation is { } request; count++)
        {
            _scriptNavigation = null;
            if (request.IsCanceled)
            {
                request.Complete(null);
                continue;
            }

            followed = true;
            if (count == MaxPageNavigationsPerCall)
            {
                request.Complete(null);
                _diagnostics.AddConsole(LogLevel.Warning,
                    $"The session stopped following page navigations after {MaxPageNavigationsPerCall} in one call.");
                break;
            }

            var previous = _page?.Document;
            Result<PageState, RenderError> result;
            try
            {
                result = await FollowPageNavigationAsync(request, ct).ConfigureAwait(false);
            }
            finally
            {
                request.Complete(ReferenceEquals(previous, _page?.Document) ? null : _page?.Document);
            }

            if (result.IsErr)
            {
                _diagnostics.AddConsole(LogLevel.Warning, $"Page navigation not loaded: {result.Error.Message}");
                if (result.Error.OutsideSite is { Handoff: { } handoff })
                {
                    _lastNavigation = new NavigationResult.CrossSite(handoff);
                }
            }
        }

        return followed;
    }

    // A host call that can run page work. A load waiting for page tasks gets a turn after it, as the tasks the call
    // ran may be what it waits for.
    private Task<T> RunPumpingAsync<T>(Func<Task<T>> work, CancellationToken ct)
        => WithGateAsync(async () =>
        {
            FlushPendingLayout();
            try
            {
                return await work().ConfigureAwait(false);
            }
            finally
            {
                if (_load is not null)
                {
                    _sessionClock.Signal?.Invoke();
                }
            }
        }, ct);

    private void FlushPendingLayout()
    {
        if (_layoutPending)
        {
            _layoutPending = false;
            if (_page is { HasLayout: true })
            {
                RelayoutIfNeeded();
            }
        }
    }

    private async Task<T> WithGateAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        var admission = _gate.WaitAsync(ct);
        if (!admission.IsCompletedSuccessfully)
        {
            using var wait = StarlingTelemetry.Span("session", "wait");
            await admission.ConfigureAwait(false);
        }

        var previous = PageSessionDiagnostics.Current.Value;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            PageSessionDiagnostics.Current.Value = _diagnostics;
            _lastNavigation = null;
            if (_loopFault is { } fault)
            {
                _loopFault = null;
                fault.Throw();
            }

            return await work().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                ScheduleLoop();
            }
            finally
            {
                PageSessionDiagnostics.Current.Value = previous;
                _gate.Release();
            }
        }
    }

    /// <summary>The longest one turn of the page loop runs tasks and timers after its first, before it gives the
    /// shown page's load the rest of the turn or at least <see cref="MinLoadTurn"/>.</summary>
    private static readonly TimeSpan LoopTurnBudget = TimeSpan.FromMilliseconds(8);

    private static readonly TimeSpan MinLoadTurn = TimeSpan.FromMilliseconds(2);

    // One turn of the page loop on the wall clock, between host calls: HTML event loop processing model without a
    // rendering opportunity, then a step of the load, then the navigations the page asked for.
    private async Task RunLoopTurnAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        var previous = PageSessionDiagnostics.Current.Value;
        try
        {
            if (_disposed || _loopFault is not null)
            {
                return;
            }

            PageSessionDiagnostics.Current.Value = _diagnostics;
            _lastNavigation = null;
            _layoutPending = true;
            try
            {
                await RunLoopStepsAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _loopFault = ExceptionDispatchInfo.Capture(ex);
                // A wait for the load takes the failure from its next step.
                _settle?.Ended();
            }

            _unreportedNavigation = _lastNavigation ?? _unreportedNavigation;
            _lastNavigation = null;
        }
        finally
        {
            try
            {
                ScheduleLoop();
            }
            finally
            {
                PageSessionDiagnostics.Current.Value = previous;
                _gate.Release();
            }
        }
    }

    private async Task RunLoopStepsAsync()
    {
        var started = Stopwatch.GetTimestamp();
        var deadline = started + (long)(LoopTurnBudget.TotalSeconds * Stopwatch.Frequency);
        if (_page?.Scripting is { } scripting)
        {
            using var span = StarlingTelemetry.Span("session", "tasks");
            scripting.RunDueRefresh(_clock.ElapsedMilliseconds);
            if (_settle is { Done.IsCompleted: false })
            {
                scripting.RunSettleStep(_page.Viewport.Height, deadline);
            }
            else
            {
                scripting.RunTasks(deadline);
            }
        }

        // After the tasks, so the load sees what they finished, such as the last fetch that delays load.
        var left = LoopTurnBudget - Stopwatch.GetElapsedTime(started);
        await StepLoadAsync(left > MinLoadTurn ? left : MinLoadTurn).ConfigureAwait(false);
        try
        {
            await FollowPageNavigationsAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
        {
            // The host stopped a navigation that the page started. The shown page stays, and no call asked for the
            // navigation, so none gets the cancellation.
        }
    }

    // At the end of every call and loop turn, with the session held: settles the shown document when it is ready,
    // queues a turn for work that is left and arms the loop for the next deadline. Nothing else wakes the loop for
    // work that a call leaves behind or for a timer that a call sets.
    private void ScheduleLoop()
    {
        if (_disposed || _loopFault is not null || _sessionClock is not SessionClock.Wall { Loop: var loop })
        {
            return;
        }

        var scripting = _page?.Scripting;
        if (_settle is { Done.IsCompleted: false } settle && _load is null && (scripting?.IsSettled ?? true))
        {
            settle.Settled();
        }

        if (_scriptNavigation is not null || _load is { Steps.ReadyForTurn: true }
            || scripting is { HasRunnableTasks: true } or { HasLoadsToStart: true })
        {
            loop.Signal();
        }

        var next = scripting?.UntilNextTimer;
        if (_settle is { Done.IsCompleted: false } && scripting?.UntilSettleBudgetEnds is { } settleEnds)
        {
            next = Earliest(next, settleEnds);
        }

        if (scripting?.RefreshDueMs is { } refreshDue)
        {
            next = Earliest(next, TimeSpan.FromMilliseconds(Math.Max(0, refreshDue - _clock.ElapsedMilliseconds)));
        }

        loop.WakeAfter(next);
    }

    private static TimeSpan Earliest(TimeSpan? a, TimeSpan b) => a is { } first && first < b ? first : b;

    public async ValueTask DisposeAsync()
    {
        // No loop turn starts once the loop stops, and the one in progress, if any, ends before the gate is free.
        (_sessionClock as SessionClock.Wall)?.Loop.Stop();
        _lifetime.Cancel();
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
                _engine.StopUnclaimedServiceWorkers();
                // Beacons and keepalive fetches outlive the page, as they outlive a closed browser tab.
                await _keepalive.WhenIdle().ConfigureAwait(false);
            }
            finally
            {
                ForgetShownDocument();
                _page = null;
                _settle?.Ended();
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

    /// <summary>The navigation API key of each entry in <see cref="History"/>, as <c>NavigationHistoryEntry.key</c>
    /// reads it. A new entry gets a new key; an entry that a navigation replaces keeps its key.</summary>
    public required IReadOnlyList<string> HistoryKeys { get; init; }

    /// <summary>True when the current entry's document came from a POST, which a reload or traversal sends again.</summary>
    public required bool PostResult { get; init; }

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

    /// <summary>True while the shown page has not fired <c>load</c> and its load has not stopped.</summary>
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
