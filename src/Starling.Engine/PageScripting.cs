using System.Diagnostics;
using Starling.Bindings;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Hosting;
using Starling.Net;

namespace Starling.Engine;

/// <summary>
/// The live context of an interactively loaded page, which the shell keeps driving after first paint. It lets the
/// shell:
/// <list type="bullet">
/// <item>dispatch DOM events (input/change/focus/keydown/…) into page listeners
/// via <see cref="DispatchEvent"/>, so forms and search-as-you-type handlers
/// run; and</item>
/// <item>pump the page's event loop — image loads, microtasks, <c>setTimeout</c>/<c>setInterval</c>,
/// <c>requestAnimationFrame</c>, and <c>fetch</c>/XHR completions — via <see cref="PumpFrame"/>.</item>
/// </list>
/// Owned by the <see cref="LaidOutPage"/> and disposed with it. On a relayout the owning page transfers this object
/// to its successor, so the same live document survives reflows.
/// </summary>
/// <remarks>
/// A page that loaded without script has no script realm. Its realm starts the first time the page needs one: a
/// host <c>javascript:</c> navigation, a <c>javascript:</c> link or form that is activated, or a script, event
/// handler attribute, frame or <c>link</c> element the host inserts. The realm takes the document as it is, with its
/// history entry, focus, scroll offsets, form values and pending refresh. The document has completely loaded, so
/// <c>DOMContentLoaded</c> and <c>load</c> do not fire again.
/// </remarks>
/// <remarks>
/// Calls must be serialized after loading settles. No UI thread is required.
/// Off-thread <c>fetch</c>/XHR completions enqueue resolve jobs onto
/// the realm's (thread-safe) microtask queue, which <see cref="PumpFrame"/> drains.
/// </remarks>
public sealed class PageScripting : IDisposable
{
    private readonly LoopClock _clock;
    private readonly ImageFetcher.LiveImages _images;
    private readonly LiveFontLoads _fonts;
    private readonly Document _document;
    // The page's shared scroll store. Offset
    // writes only flag it; this host drains the flagged set once per
    // PumpFrame and dispatches the coalesced scroll events. Null for callers
    // that predate the store (bare unit hosts).
    private readonly Starling.Layout.Scroll.ScrollStateStore? _scrollState;
    // Reused per frame so the steady-state no-scroll tick allocates nothing.
    private readonly List<Element> _scrollEventTargets = [];
    private Realm _realm;
    private bool _inScrollSteps;
    private bool _beforeUnloadFired;
    private bool _disposed;
    private readonly long _scriptlessLoadAt;
    private bool _settled;

    /// <summary>On a wall clock, how long after <c>load</c> the load settle waits at most for work that does not
    /// delay <c>load</c>, and the furthest after <c>load</c> a timer may be due for the settle to wait for it.</summary>
    internal const long SettleBudgetMs = 2000;

    internal PageScripting(
        ScriptRealm realm, LoopClock clock, ImageFetcher.LiveImages images, LiveFontLoads fonts,
        Document document, Starling.Layout.Scroll.ScrollStateStore? scrollState = null, BoxLayoutHost? layoutHost = null)
    {
        _realm = new Realm.Started(realm);
        _clock = clock;
        _images = images;
        _fonts = fonts;
        _document = document;
        _scrollState = scrollState;
        LayoutHost = layoutHost;
    }

    private PageScripting(
        Realm.Unstarted realm, LoopClock clock, ImageFetcher.LiveImages images, LiveFontLoads fonts, Document document,
        Starling.Layout.Scroll.ScrollStateStore scrollState, BoxLayoutHost layoutHost)
    {
        _realm = realm;
        _clock = clock;
        _images = images;
        _fonts = fonts;
        _document = document;
        _scrollState = scrollState;
        LayoutHost = layoutHost;
        _scriptlessLoadAt = Stopwatch.GetTimestamp();
    }

    /// <summary>The live context of a page that loaded without script. <paramref name="start"/> starts its realm
    /// in the environment the page has at that moment. <paramref name="refreshFor"/> makes the pending refresh
    /// of a refresh value, due after the given host frame time.</summary>
    internal static PageScripting WithoutRealm(
        Func<LateRealmEnvironment, ScriptRealm> start, LoopClock clock, LateRealmEnvironment environment, ImageFetcher.LiveImages images,
        LiveFontLoads fonts, Document document, Starling.Layout.Scroll.ScrollStateStore scrollState, BoxLayoutHost layoutHost,
        WindowState window, PendingRefresh? refresh, Func<DeclarativeRefresh, long, PendingRefresh?> refreshFor)
    {
        var scripting = new PageScripting(
            new Realm.Unstarted(start, environment, window, refresh, refreshFor), clock, images, fonts, document,
            scrollState, layoutHost);
        scripting.WatchForScript();
        if (window.RequestTab is not null)
        {
            document.OpenBackgroundLink = (anchor, href) =>
            {
                scripting.Start();
                document.OpenBackgroundLink?.Invoke(anchor, href);
            };
        }

        scripting.RunDueRefresh();
        return scripting;
    }

    internal BoxLayoutHost? LayoutHost { get; }

    /// <summary>True once the page has a script realm.</summary>
    internal bool HasRealm => _realm is Realm.Started;

    private IScriptSession? Session => _disposed ? null : (_realm as Realm.Started)?.Parts.Session;

    /// <summary>A host traversal by <paramref name="delta"/> entries. True when it stayed in this document.</summary>
    internal bool TryTraverseHistory(int delta) => !_disposed && _realm switch
    {
        Realm.Started started => started.Parts.Session.TryTraverseHistory(delta),
        Realm.Unstarted unstarted => TryTraverseWithoutRealm(unstarted.History, delta),
        _ => false,
    };

    // HTML "update document for history step application" for a same-document entry: the target element follows
    // the entry's fragment. Starling keeps no scroll positions to restore.
    private bool TryTraverseWithoutRealm(SessionHistory history, int delta)
    {
        if (!history.TryTraverseSameDocument(delta))
        {
            return false;
        }

        _document.TargetElement = NavigationTargets.SelectIndicatedPart(_document, history.Reload()) is IndicatedPart.Target { Element: var target }
            ? target
            : null;
        return true;
    }

    /// <summary>HTML "navigate" from browser UI to <paramref name="url"/>. True when it differs from the current URL
    /// only in its fragment and so stayed in this document.</summary>
    internal bool TryNavigateToFragment(string url) => !_disposed && _realm switch
    {
        Realm.Started started => started.Parts.Session.TryNavigateToFragment(url),
        Realm.Unstarted unstarted => TryNavigateToFragmentWithoutRealm(unstarted.History, url),
        _ => false,
    };

    // HTML "navigate to a fragment" in a document no script can observe: a new or replaced entry for the same
    // document, then "scroll to the fragment".
    private bool TryNavigateToFragmentWithoutRealm(SessionHistory history, string url)
    {
        if (Url.UrlParser.Parse(url) is not { IsOk: true } parsed || !NavigationTargets.IsFragmentNavigation(url, history.Reload())
            || LayoutHost is not { } layout)
        {
            return false;
        }

        url = parsed.Value.ToString();
        history.Commit(url, new SerializedValue.Null(), history.CurrentEntry.NavigationState, replace: url == history.Reload());
        NavigationTargets.ScrollToFragment(_document, url, layout);
        return true;
    }

    /// <summary>HTML "navigate to a javascript: URL" from browser UI. A page without a realm starts one first.</summary>
    internal bool TryNavigateToJavaScriptUrl(string url) => !_disposed && Start().Session.TryNavigateToJavaScriptUrl(url);

    // Let the same navigation context handle target selection and sandbox checks as on a scripted page.
    internal bool FollowInRealm(Element anchor, string href, bool userInvolved)
    {
        var tab = _realm is Realm.Unstarted { Window.RequestTab: not null }
            && !NavigationTargets.ChoosesTopLevelSelf(NavigationTargets.Of(anchor, "target"));
        if (_disposed || (!tab && !NavigationTargets.IsJavaScriptUrl(_document, href)))
        {
            return false;
        }

        Start();
        return HtmlActivation.GetHyperlinkHandler(_document)?.Invoke(anchor, href, userInvolved) ?? false;
    }

    internal bool SubmitInRealm(Element form, Element submitter, bool userInvolved)
    {
        var tab = _realm is Realm.Unstarted { Window.RequestTab: not null }
            && !NavigationTargets.ChoosesTopLevelSelf(NavigationTargets.OfSubmission(form, submitter));
        if (_disposed || (!tab && !NavigationTargets.SubmitsToJavaScriptUrl(form, submitter)))
        {
            return false;
        }

        Start();
        return HtmlActivation.GetFormSubmissionHandler(_document)?.Invoke(form, submitter, userInvolved) ?? false;
    }

    // The page stays after its navigation failed: a later navigation fires beforeunload again.
    internal void NavigationFailed()
    {
        if (Session is { } session)
        {
            _beforeUnloadFired = false;
            session.AbortOngoingNavigation();
        }
    }

    /// <summary>The document whose realm this drives — equals the owning page's.</summary>
    public Document Document => _document;

    public void Resize(int width, int height)
    {
        switch (_realm)
        {
            case Realm.Started started:
                started.Parts.Session.Resize(width, height);
                break;
            case Realm.Unstarted unstarted:
                unstarted.Environment = unstarted.Environment with { ViewportWidth = width, ViewportHeight = height };
                break;
        }
    }

    internal void SetDevicePixelRatio(double ratio)
    {
        switch (_realm)
        {
            case Realm.Started started:
                started.Parts.Session.SetDevicePixelRatio(ratio);
                break;
            case Realm.Unstarted unstarted:
                unstarted.Environment = unstarted.Environment with { DevicePixelRatio = ratio };
                break;
        }
    }

    /// <summary>Lets images pick their sources again for a new viewport, scale or media.</summary>
    internal void EnvironmentChanged(ImageSourceContext context)
    {
        if (!_disposed)
        {
            _images.EnvironmentChanged(context);
        }
    }

    /// <summary>
    /// Dispatch <paramref name="evt"/> to <paramref name="target"/> with the
    /// realm's VM active so JS listeners run, then drain the microtasks they
    /// queue. Returns true when the dispatch mutated the DOM (the shell should
    /// re-render). Exceptions thrown by page listeners are swallowed by the
    /// engine's console pipe, never surfacing to the shell.
    /// </summary>
    public bool DispatchEvent(EventTarget target, Event evt)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(evt);
        if (_disposed)
        {
            return false;
        }

        if (Session is { } session)
        {
            return session.DispatchEvent(target, evt);
        }

        var before = _document.MutationVersion;
        if (HtmlActivation.TriggersActivation(evt))
        {
            HtmlCloseWatcher.NotifyActivation(_document);
        }
        target.DispatchEvent(evt);
        return _document.MutationVersion != before;
    }

    /// <summary>
    /// Advance the page's event loop to <paramref name="elapsedMs"/> (real ms
    /// elapsed since the shell began driving this host), firing any due timers
    /// and one <c>requestAnimationFrame</c> frame, and draining microtasks plus
    /// any <c>fetch</c>/XHR completions that landed since the last pump. Then the
    /// frame's "update intersection observations" step starts the lazy image loads
    /// near a viewport <paramref name="viewportHeight"/> CSS pixels tall. Returns
    /// true when the DOM changed and the shell should re-render.
    /// </summary>
    public bool PumpFrame(long elapsedMs, double viewportHeight)
    {
        if (_disposed)
        {
            return false;
        }

        // On a wall clock the frame is the task step, then the rendering opportunity.
        var mutated = _clock switch
        {
            LoopClock.Stepped => false,
            LoopClock.Wall => RunTasks(Stopwatch.GetTimestamp() + (long)(FrameTaskBudget.TotalSeconds * Stopwatch.Frequency)),
            _ => throw new InvalidOperationException($"Unknown loop clock {_clock}."),
        };

        // HTML event loop ordering: the scroll steps run before this frame's
        // requestAnimationFrame callbacks (which fire inside the session's
        // pump below). A rAF scheduled by a scroll listener still lands in
        // this same frame's rAF phase, matching the spec.
        mutated |= RunScrollSteps();
        // Image events are tasks; the frame pump then drains their microtasks.
        mutated |= _images.Pump(FireImageEvent, nearViewport: null);
        mutated |= _fonts.Pump(elapsedMs);
        switch (_realm)
        {
            case Realm.Started started:
                mutated |= started.Parts.Session.PumpFrame(elapsedMs);
                mutated |= started.Parts.Links.CompleteFinished();
                break;
            case Realm.Unstarted unstarted:
                // Without a realm, no event loop moves the animation clock, so the frame time does.
                unstarted.Environment = unstarted.Environment with { FrameMs = Math.Max(unstarted.Environment.FrameMs, elapsedMs) };
                Css.Animations.AnimationTimeline.For(_document).Document.AdvanceClock(Css.WebAnimations.FrameClockSource.Host, elapsedMs);
                RunDueRefresh();
                break;
        }

        // Media plays on the frame clock that the host moves, so a stepped host decides how far playback goes.
        mutated |= _images.AdvanceMedia(Css.Animations.AnimationTimeline.For(_document).Document.Now, FireImageEvent);

        // A host can query the page immediately after advancing either clock.
        // Give new notifications a task turn, but don't give an existing backlog a second budget.
        var canRunNotifications = !HasRunnableTasks;
        mutated |= UpdateIntersectionObservations(viewportHeight);
        if (canRunNotifications && Session is { HasRunnableTasks: true } session)
        {
            mutated |= session.RunTasks(Stopwatch.GetTimestamp() + (long)(FrameTaskBudget.TotalSeconds * Stopwatch.Frequency));
        }

        return mutated;
    }

    /// <summary>The longest a frame task step runs tasks and timers after their first.</summary>
    private static readonly TimeSpan FrameTaskBudget = TimeSpan.FromMilliseconds(8);

    // Host input calls wait for the document requested by a click. Keep the
    // script checkpoint and any already queued tasks ahead of form navigation.
    internal bool RunFormNavigationTasks()
    {
        if (_document.PlannedFormNavigations == 0 || Session is not { HasRunnableTasks: true } session)
        {
            return false;
        }

        var started = Stopwatch.GetTimestamp();
        do
        {
            // An expired deadline runs one ready task without advancing timers.
            session.RunTasks(0);
        }
        while (_document.PlannedFormNavigations != 0 && session.HasRunnableTasks
            && Stopwatch.GetElapsedTime(started) < FrameTaskBudget);
        return true;
    }

    /// <summary>
    /// HTML event loop processing model between rendering opportunities: completes the image, font and link
    /// loads that finished, then runs the page's queued tasks and promise jobs and its ready inserted scripts, in
    /// the page and its frames. On a wall clock it then runs the timers whose delay has passed. A stepped clock runs
    /// timers only in frames. Tasks and timers each stop once the <see cref="Stopwatch"/> timestamp
    /// <paramref name="deadline"/> has passed, after their first. Runs no scroll steps, animation frames or
    /// observers. Returns true when the DOM changed.
    /// </summary>
    public bool RunTasks(long deadline)
    {
        if (_disposed)
        {
            return false;
        }

        var mutated = _images.Pump(FireImageEvent, nearViewport: null);
        mutated |= _fonts.Pump(frameMs: null);
        if (_realm is Realm.Started started)
        {
            mutated |= started.Parts.Session.RunTasks(deadline);
            mutated |= started.Parts.Links.CompleteFinished();
            // After the completions that arrived, so a watchdog timer that came due meanwhile does not beat them.
            mutated |= started.Parts.Session.RunDueTimers(deadline);
        }

        return mutated;
    }

    /// <summary>On a wall clock, one step of the load settle: the task step, then the lazy image loads near the
    /// viewport and the intersection observations. Returns true when the DOM changed.</summary>
    internal bool RunSettleStep(double viewportHeight, long deadline) => RunTasks(deadline) | UpdateIntersectionObservations(viewportHeight);

    /// <summary>For a page without a realm, moves the host frame clock to <paramref name="elapsedMs"/> and runs a
    /// refresh that has come due. A page with a realm runs its refresh as a timer.</summary>
    internal void RunDueRefresh(long elapsedMs)
    {
        if (!_disposed && _realm is Realm.Unstarted unstarted)
        {
            unstarted.Environment = unstarted.Environment with { FrameMs = Math.Max(unstarted.Environment.FrameMs, elapsedMs) };
            RunDueRefresh();
        }
    }

    /// <summary>For a page without a realm, the host frame time at which its refresh comes due, or null.</summary>
    internal long? RefreshDueMs => !_disposed && _realm is Realm.Unstarted { Refresh: { } refresh } ? refresh.DueMs : null;

    /// <summary>True when the page has image or font loads that its next task step would start, such as a CSS image
    /// or a font that the last layout or paint asked for.</summary>
    internal bool HasLoadsToStart => !_disposed && (_images.HasLoadsToStart || _fonts.HasLoadsToStart);

    /// <summary>Time until a timer or a font block period ends. Null when neither is pending.</summary>
    internal TimeSpan? UntilNextTimer
    {
        get
        {
            var timer = Session?.UntilNextTimer;
            return _fonts.UntilBlockEnds is { } block && (timer is null || block < timer) ? block : timer;
        }
    }

    /// <summary>On a wall clock, for a document that has fired <c>load</c> and not settled, the time until the
    /// settle budget ends; otherwise null.</summary>
    internal TimeSpan? UntilSettleBudgetEnds
        => _settled ? null : Session switch
        {
            { LoadFiredMilliseconds: { } fired } session => TimeSpan.FromMilliseconds(Math.Max(0, fired + SettleBudgetMs - session.ClockMilliseconds)),
            null when _fonts.HasPendingLoads => TimeSpan.FromMilliseconds(Math.Max(0, SettleBudgetMs - Stopwatch.GetElapsedTime(_scriptlessLoadAt).TotalMilliseconds)),
            _ => null,
        };

    /// <summary>On a wall clock, once the document's load has ended: true once the load has settled, which is when
    /// <c>load</c> has fired and either the page has become quiet or <see cref="SettleBudgetMs"/> have passed on the
    /// page clock since. A load that ended without firing <c>load</c> has settled. Quiet means no
    /// task, promise job or ready inserted script is queued in the page or a frame, no frame document, fetch,
    /// XMLHttpRequest, socket handshake, module or inserted script, image, font or link load is in flight, and no timer
    /// is due before the budget ends. A document that has settled stays settled.</summary>
    internal bool IsSettled
    {
        get
        {
            if (_settled || _disposed)
            {
                return true;
            }

            if (Session is not { } session)
            {
                _settled = UntilSettleBudgetEnds is not { TotalMilliseconds: > 0 };
                return _settled;
            }

            // The caller asks once the load has ended. One that ended without firing load, as a stopped load or
            // the load of a page whose realm started later, has nothing to settle.
            if (session.LoadFiredMilliseconds is not { } fired)
            {
                _settled = true;
                return true;
            }

            var ends = fired + SettleBudgetMs;
            var parts = ((Realm.Started)_realm).Parts;
            _settled = session.ClockMilliseconds >= ends
                || (!session.HasRunnableTasks
                    && !(session.NextTimerDueMilliseconds <= ends)
                    && !session.HasPendingHostAsyncWork
                    && !session.HasPendingLoadDelayingWork
                    && !_images.HasPendingWork
                    && !_images.HasStreamingMedia
                    && !_fonts.HasPendingLoads
                    && !parts.Links.HasPendingFetches);
            return _settled;
        }
    }

    /// <summary>True when <see cref="RunTasks"/> has script work it could run now. Finished loads signal the page's
    /// loop themselves, so they do not count.</summary>
    public bool HasRunnableTasks => !_disposed && _realm is Realm.Started started && started.Parts.Session.HasRunnableTasks;

    /// <summary>
    /// "Run the scroll steps": drain every
    /// scroll target the store flagged since the last frame and dispatch their
    /// coalesced <c>scroll</c> events through the session. Runs from the frame
    /// pump only — never from the wheel handler, never inside a paint. The
    /// flags are cleared before any listener runs, so a listener that writes
    /// an offset re-flags its target for the NEXT frame's drain instead of
    /// recursing this one (the latch guards hosts that re-enter the pump from
    /// a listener).
    /// </summary>
    private bool RunScrollSteps()
    {
        var store = _scrollState;
        if (store is null || _inScrollSteps || !store.HasPendingEvents)
        {
            return false;
        }

        _inScrollSteps = true;
        try
        {
            store.DrainPendingEventTargets(_scrollEventTargets, out var documentScrolled);
            var mutated = Session?.DispatchScrollEvents(_scrollEventTargets, documentScrolled) ?? false;
            _scrollEventTargets.Clear();
            return mutated;
        }
        finally
        {
            _inScrollSteps = false;
        }
    }

    // Starts lazy image loads near the viewport and runs the IntersectionObserver "update intersection
    // observations" step of a rendering update. Returns true when an observer callback mutated the DOM.
    private bool UpdateIntersectionObservations(double viewportHeight)
    {
        if (_disposed)
        {
            return false;
        }

        var mutated = false;
        if (_images.HasDeferred && LayoutHost is { } layout)
        {
            // HTML §2.5.7: a lazy image loads once it nears the viewport.
            mutated = _images.Pump(FireImageEvent, image => layout.TryGetBoundingClientRect(image, out var rect)
                && ImageFetcher.LiveImages.IsNear(rect.Top, rect.Bottom, 0, viewportHeight));
        }

        return (Session?.UpdateIntersectionObservations() ?? false) | mutated;
    }

    internal int FrameWindowCount => Session?.FrameWindowCount ?? 0;

    // A stepped load finishes without a page loop. Deliver its font notifications
    // without moving the frame clock or firing animation callbacks.
    internal async Task SettleSteppedFontsAsync(CancellationToken ct)
    {
        if (_settled || _disposed)
        {
            return;
        }

        var started = Stopwatch.GetTimestamp();
        var budget = TimeSpan.FromMilliseconds(SettleBudgetMs);
        while (true)
        {
            if (_fonts.Pump(frameMs: null))
            {
                Session?.RunTasks(started + (long)(budget.TotalSeconds * Stopwatch.Frequency));
            }

            var remaining = budget - Stopwatch.GetElapsedTime(started);
            if (!_fonts.HasPendingLoads || remaining <= TimeSpan.Zero)
            {
                break;
            }

            try
            {
                await _fonts.WhenFetchesSettle().WaitAsync(remaining, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                break;
            }
        }

        _settled = true;
    }

    /// <summary>Completes when the image, font, link and script fetches in flight now have finished.</summary>
    internal Task WhenFetchesSettle()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        if (_realm is not Realm.Started { Parts: var parts })
        {
            return Task.WhenAll(_images.WhenFetchesSettle(), _fonts.WhenFetchesSettle());
        }

        return Task.WhenAll(_images.WhenFetchesSettle(), _fonts.WhenFetchesSettle(), parts.Links.WhenFetchesSettle(), parts.Session.WhenInsertedScriptsSettle(),
            parts.Session.WhenFrameFetchesSettle(), parts.Session.WhenFetchesQueued());
    }

    private void FireImageEvent(Element image, string type)
    {
        if (Session is { } session)
        {
            session.DispatchEvent(image, new Event(type));
        }
        else
        {
            image.DispatchEvent(new Event(type));
        }
    }

    /// <summary>HTML "update the visibility state" for the page and its frames.</summary>
    internal void UpdateVisibility(DocumentVisibilityState state)
    {
        if (_disposed)
        {
            return;
        }

        if (Session is { } session)
        {
            session.UpdateVisibility(state);
        }
        else
        {
            _document.UpdateVisibilityState(state);
        }
    }

    /// <summary>Fire <c>beforeunload</c> once, when a navigation to another document begins.</summary>
    internal void FireBeforeUnload()
    {
        if (_disposed || _beforeUnloadFired)
        {
            return;
        }

        _beforeUnloadFired = true;
        Session?.FireBeforeUnload();
    }

    /// <summary>Unload the document: <c>beforeunload</c> if it has not fired, then <c>pagehide</c> and
    /// <c>unload</c>. Then the realm stops: no timer, frame, socket or fetch callback of this page runs again.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        FireBeforeUnload();
        var started = _realm as Realm.Started;
        started?.Parts.Session.FireUnload();
        // The document stays active through its unload handlers.
        DocumentPermissionsPolicies.Deactivate(_document);
        _disposed = true;
        // Make the document inert again and release the JS-owned resources. The
        // session's own Dispose unregisters the realm's src/inject hooks.
        StopWatchingForScript();
        _images.Detach();
        _fonts.Dispose();
        if (started is not null)
        {
            started.Parts.Links.Stop();
            started.Parts.Session.Dispose();
            started.Parts.Http.Dispose();
            started.Parts.Fetcher.Dispose();
        }
    }

    // A page without a realm starts one when the host inserts what needs it. Scripts, frames and link resources load
    // through the realm's session, and an event handler attribute compiles in the realm.
    private void WatchForScript()
    {
        _document.NodeConnected = node =>
        {
            if (NeedsRealm(node))
            {
                Start();
                _document.NodeConnected?.Invoke(node);
                return;
            }

            if (node is Element element)
            {
                DocumentCsp.MetaInserted(element);
                DocumentReferrers.MetaInserted(element);
                InlineCsp.ElementConnected(element);
            }
        };
        _document.ResourceAttributeChanged = (element, name) =>
        {
            if (element.IsConnected && name is "type" or "data" or "src" && HtmlIFrameElements.CanLoadEmbeddedResource(element))
            {
                Start();
                HtmlIFrameElements.AttributeChanged(element, name);
                return;
            }
            if (element is { LocalName: "link", Namespace: Element.HtmlNamespace, IsConnected: true })
            {
                Start();
                _document.ResourceAttributeChanged?.Invoke(element, name);
                return;
            }

            DocumentReferrers.MetaAttributeChanged(element, name);
        };
        _document.AttachEventHandlerAttributes((element, name) =>
        {
            Start();
            _document.NoteEventHandlerAttribute(element, name);
        });
        HtmlActivation.SetHyperlinkHandler(_document, FollowInRealm);
        HtmlActivation.SetFormSubmissionHandler(_document, SubmitInRealm);
        HtmlMetaElements.AttachRefreshSteps(_document, StartInsertedRefresh);
    }

    // HTML refresh pragma for a refresh meta element the host connects to the loaded page: due its delay after now.
    private void StartInsertedRefresh(Element meta)
    {
        if (_realm is Realm.Unstarted unstarted && DeclarativeRefresh.Parse(meta.GetAttribute("content") ?? "") is { } refresh
            && unstarted.RefreshFor(refresh, unstarted.Environment.FrameMs) is { } pending && HtmlMetaElements.TryBeginRefresh(_document))
        {
            unstarted.Refresh = pending;
        }
    }

    private static bool NeedsRealm(Node node) => node is Element element
        && ((element.LocalName == "script" && element.Namespace is Element.HtmlNamespace or Starling.Dom.Svg.SvgElement.SvgNamespace)
            || HtmlIFrameElements.CanLoadEmbeddedResource(element)
            || (element.Namespace == Element.HtmlNamespace && element.LocalName is "iframe" or "frame" or "link"));

    private void StopWatchingForScript()
    {
        _document.NodeConnected = null;
        _document.ResourceAttributeChanged = null;
        _document.AttachEventHandlerAttributes(null);
        HtmlMetaElements.AttachRefreshSteps(_document, null);
    }

    // The one transition from no realm to a running one.
    private ScriptRealm Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        switch (_realm)
        {
            case Realm.Started started:
                return started.Parts;
            case Realm.Unstarted unstarted:
                StopWatchingForScript();
                var parts = unstarted.Start(unstarted.Environment);
                _realm = new Realm.Started(parts);
                if (unstarted.Refresh is { } refresh)
                {
                    parts.Session.StartDeclarativeRefresh(refresh.DueMs - Math.Min(refresh.DueMs, unstarted.Environment.FrameMs));
                }

                return parts;
            default:
                throw new InvalidOperationException($"Unknown realm state {_realm}.");
        }
    }

    // HTML "shared declarative refresh steps" for a page without a realm: the refresh replaces the entry once its
    // delay has passed on the host's frame clock.
    private void RunDueRefresh()
    {
        if (_realm is Realm.Unstarted { Refresh: { } refresh } unstarted && unstarted.Environment.FrameMs >= refresh.DueMs)
        {
            unstarted.Refresh = null;
            unstarted.Window.RequestNavigation?.Invoke(refresh.Request);
        }
    }

    // The page's script realm: not started yet, or running.
    private abstract class Realm
    {
        private Realm()
        {
        }

        public sealed class Unstarted(
            Func<LateRealmEnvironment, ScriptRealm> start, LateRealmEnvironment environment, WindowState window, PendingRefresh? refresh,
            Func<DeclarativeRefresh, long, PendingRefresh?> refreshFor) : Realm
        {
            public Func<DeclarativeRefresh, long, PendingRefresh?> RefreshFor { get; } = refreshFor;

            public Func<LateRealmEnvironment, ScriptRealm> Start { get; } = start;

            public WindowState Window { get; } = window;

            public SessionHistory History => Window.History;

            public LateRealmEnvironment Environment { get; set; } = environment;

            public PendingRefresh? Refresh { get; set; } = refresh;
        }

        public sealed class Started(ScriptRealm parts) : Realm
        {
            public ScriptRealm Parts { get; } = parts;
        }
    }
}

/// <summary>A running script realm of a page and the resources its session owns.</summary>
internal sealed record ScriptRealm(IScriptSession Session, StarlingHttpClient Http, ScriptFetcher Fetcher, LinkResourceLoader Links);

/// <summary>The page's environment when its realm starts late: the viewport in CSS pixels, the device scale and the
/// host's frame time in milliseconds.</summary>
internal sealed record LateRealmEnvironment(int ViewportWidth, int ViewportHeight, double DevicePixelRatio, long FrameMs);

/// <summary>A meta refresh that replaces the entry with <paramref name="Request"/> at <paramref name="DueMs"/> on the
/// host's frame clock.</summary>
internal sealed record PendingRefresh(long DueMs, DocumentNavigationRequest.Load Request);
