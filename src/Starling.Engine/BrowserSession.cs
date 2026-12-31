using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Hosting.Caches;
using Starling.Js.Hosting.Workers;
using Starling.Net;
using Starling.Net.Http.Cookies;

namespace Starling.Engine;

/// <summary>
/// Small stateful browsing session for headless and shell hosts. It keeps
/// navigation history and a shared cookie jar across page loads.
/// </summary>
public sealed class BrowserSession : IDisposable
{
    private readonly Lazy<StarlingEngine> _engine;
    private readonly CacheStoragePersistence _cachePersistence = new CacheStoragePersistence.InMemory();
    private readonly ServiceWorkerPersistence _serviceWorkerPersistence = new ServiceWorkerPersistence.InMemory();
    private readonly ILoggerFactory _loggerFactory;
    private readonly Lazy<StarlingHttpClient> _http;
    private readonly Lock _commitLock = new();
    // The load whose document may ask for a navigation: the latest one started, and the one shown once it commits.
    private object? _loadingDocument;
    private object? _activeDocument;
    private DocumentNavigationRequest? _scriptNavigation;

    /// <summary>Creates a session with its own history.</summary>
    /// <param name="loggerFactory">Receives engine and page console logs.</param>
    /// <param name="cookieJar">The cookies the session sends, or null for a new jar.</param>
    public BrowserSession(ILoggerFactory? loggerFactory = null, CookieJar? cookieJar = null)
    {
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        Cookies = cookieJar ?? new CookieJar();
        var blobUrls = new BlobUrlStore();
        var httpOptions = new StarlingHttpClientOptions
        {
            CookieJar = Cookies,
            BlobUrls = blobUrls,
            LoggerFactory = _loggerFactory,
        };
        _http = new(() => new StarlingHttpClient(httpOptions) { HttpCachePersistence = HttpCachePersistence });
        // Built on first use, so the persistence init properties apply to it.
        _engine = new Lazy<StarlingEngine>(() => new StarlingEngine(_loggerFactory, new Starling.Paint.PageLayout(null, _loggerFactory, null), httpOptions)
        {
            CachePersistence = _cachePersistence,
            ServiceWorkerPersistence = _serviceWorkerPersistence,
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Where interactive navigations keep automatic HTTP responses. Defaults to memory only.</summary>
    public HttpCachePersistence HttpCachePersistence { get; init; } = new HttpCachePersistence.InMemory();

    /// <summary>Where the session keeps the Cache API storage of its pages, as
    /// <see cref="StarlingEngine.CachePersistence"/> describes. In memory unless set.</summary>
    public CacheStoragePersistence CachePersistence
    {
        get => _cachePersistence;
        init => _cachePersistence = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Where the session keeps its service worker registrations, as
    /// <see cref="StarlingEngine.ServiceWorkerPersistence"/> describes. In memory unless set.</summary>
    public ServiceWorkerPersistence ServiceWorkerPersistence
    {
        get => _serviceWorkerPersistence;
        init => _serviceWorkerPersistence = value ?? throw new ArgumentNullException(nameof(value));
    }

    public SessionHistory History { get; private set; } = new(SessionHistory.DefaultMaxEntries);

    /// <summary>The most session history entries the session keeps, <see cref="SessionHistory.DefaultMaxEntries"/>
    /// unless set. A navigation past the limit drops the oldest entry.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxHistoryEntries
    {
        get => History.MaxEntries;
        init => History = new SessionHistory(value);
    }
    public CookieJar Cookies { get; }

    private (RenderOptions Options, Action Commit) BeginNavigation(RenderOptions options, DocumentRequest request)
    {
        var pending = new SessionHistory(History.MaxEntries);
        SessionHistory OpenDocument(string url)
        {
            pending.Navigate(url, request);
            pending.RebaseNavigation(History);
            return pending;
        }
        void Commit()
        {
            lock (_commitLock)
            {
                pending.RebaseNavigation(History);
                History = pending;
            }
        }
        return (options with { HistoryForDocument = OpenDocument, ReplacesClientId = History.ActiveClientId }, Commit);
    }

    private (string Url, DocumentRequest Request, RenderOptions Options) BeginTraversal(RenderOptions options, Func<SessionHistory, string> move)
    {
        lock (_commitLock)
        {
            var pending = History.Fork();
            var url = move(pending);
            History = pending;
            return (url, pending.CurrentEntry.Request, options with { HistoryForDocument = _ => pending, ReplacesClientId = pending.ActiveClientId });
        }
    }

    public async Task<Result<RenderOutcome, RenderError>> NavigateAsync(
        string url,
        RenderOptions options,
        string outputPath,
        CancellationToken ct = default)
    {
        return await TrackAsync("navigate", url, async () =>
        {
            var navigation = BeginNavigation(options, new DocumentRequest.Host());
            var result = await _engine.Value.RenderAsync(url, navigation.Options, outputPath, ct).ConfigureAwait(false);
            if (result.IsOk)
            {
                navigation.Commit();
            }

            return result;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Same flow as <see cref="NavigateAsync"/> but returns a laid-out page
    /// the caller can walk for interactive rendering, instead of saving a PNG.
    /// </summary>
    /// <remarks>
    /// History commits at navigation-commit time — first paint on the
    /// progressive (scripted) path, or successful settle on the snapshot
    /// (script-free) path — not after the deferred phase finishes. That way
    /// a navigation the user already saw is recorded in history even if a
    /// later click cancels its deferred phase, matching browser behaviour
    /// and keeping Back/Forward from "skipping" a page the user visited.
    /// </remarks>
    public Task<Result<LaidOutPage, RenderError>> NavigateInteractiveAsync(
        string url,
        RenderOptions options,
        CancellationToken ct = default,
        Action<LaidOutPage>? onFirstPaint = null)
        => NavigateWithHistoryAsync(
            "navigate",
            url,
            new DocumentRequest.Host(),
            options,
            onFirstPaint,
            (navigationOptions, onCommit) => _engine.Value.LayoutPageAsync(url, navigationOptions, ct, sharedHttp: _http.Value, onFirstPaint: onCommit));

    /// <summary>
    /// Navigates by posting a form to <paramref name="url"/>, with the same
    /// history commit as <see cref="NavigateInteractiveAsync"/>. Back, Forward
    /// and Reload to that entry post the same body again. The initiator is the page that submitted the form, from <see cref="LaidOutPage.InitiatorFor"/>.
    /// </summary>
    public Task<Result<LaidOutPage, RenderError>> PostInteractiveAsync(
        string url,
        FormPost post,
        Js.Hosting.NavigationInitiator initiator,
        RenderOptions options,
        Action<LaidOutPage>? onFirstPaint,
        CancellationToken ct)
        => NavigateWithHistoryAsync(
            "post",
            url,
            new DocumentRequest.Page(initiator.Origin, initiator.Referrer, initiator.ReferrerPolicy)
            {
                Post = new PostResource(post.Body, post.ContentType),
                Creator = initiator.Creator,
            },
            options,
            onFirstPaint,
            (navigationOptions, onCommit) => _engine.Value.LayoutPostedPageAsync(url, post, initiator, navigationOptions, _http.Value, onCommit, ct));

    /// <summary>
    /// Follows a link or GET form of the shown page, with the same history commit as
    /// <see cref="NavigateInteractiveAsync"/>. The request sends the initiator's page as its
    /// referrer. Get the initiator from <see cref="LaidOutPage.InitiatorFor"/>.
    /// </summary>
    public Task<Result<LaidOutPage, RenderError>> FollowInteractiveAsync(
        string url,
        Js.Hosting.NavigationInitiator initiator,
        RenderOptions options,
        Action<LaidOutPage>? onFirstPaint,
        CancellationToken ct)
        => NavigateWithHistoryAsync(
            "follow",
            url,
            new DocumentRequest.Page(initiator.Origin, initiator.Referrer, initiator.ReferrerPolicy) { Creator = initiator.Creator },
            options,
            onFirstPaint,
            (navigationOptions, onCommit) => _engine.Value.LayoutFollowedPageAsync(url, initiator, navigationOptions, _http.Value, onCommit, ct));

    /// <summary>Loads a user activation from another tab with its original document request.</summary>
    public Task<Result<LaidOutPage, RenderError>> OpenTabAsync(TabNavigation request, RenderOptions options,
        Action<LaidOutPage>? onFirstPaint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return NavigateWithHistoryAsync("open tab", request.Url, request.Request, options, onFirstPaint,
            (navigationOptions, onCommit) => _engine.Value.LayoutHistoryEntryAsync(request.Url, request.Request, navigationOptions, _http.Value, onCommit, ct));
    }

    private async Task<Result<LaidOutPage, RenderError>> NavigateWithHistoryAsync(
        string operation,
        string url,
        DocumentRequest request,
        RenderOptions options,
        Action<LaidOutPage>? onFirstPaint,
        Func<RenderOptions, Action<LaidOutPage>, Task<Result<LaidOutPage, RenderError>>> layout)
    {
        return await TrackAsync(operation, url, async () =>
        {
            var committed = false;
            var document = BeginDocument();
            var navigation = BeginNavigation(WithPageNavigations(options, document), request);
            void Commit()
            {
                if (committed)
                {
                    return;
                }

                committed = true;
                navigation.Commit();
                CommitDocument(document);
            }
            void OnCommit(LaidOutPage page)
            {
                Commit();
                onFirstPaint?.Invoke(page);
            }
            var result = await layout(navigation.Options, OnCommit).ConfigureAwait(false);
            // Script-free pages skip the progressive path: OnCommit never
            // fires, so commit on a successful settle instead. Cancelled or
            // failed loads that never first-painted stay out of history.
            if (result.IsOk)
            {
                Commit();
            }

            return result;
        }).ConfigureAwait(false);
    }

    public Task<Result<LaidOutPage, RenderError>> BackInteractiveAsync(
        RenderOptions options,
        CancellationToken ct = default,
        Action<LaidOutPage>? onFirstPaint = null)
    {
        var document = BeginDocument();
        var (url, request, traversal) = BeginTraversal(WithPageNavigations(options, document), static h => h.Back());
        CommitDocument(document);
        return TrackAsync("back", url, () => _engine.Value.LayoutHistoryEntryAsync(url, request, traversal, _http.Value, onFirstPaint, ct));
    }

    public Task<Result<LaidOutPage, RenderError>> ForwardInteractiveAsync(
        RenderOptions options,
        CancellationToken ct = default,
        Action<LaidOutPage>? onFirstPaint = null)
    {
        var document = BeginDocument();
        var (url, request, traversal) = BeginTraversal(WithPageNavigations(options, document), static h => h.Forward());
        CommitDocument(document);
        return TrackAsync("forward", url, () => _engine.Value.LayoutHistoryEntryAsync(url, request, traversal, _http.Value, onFirstPaint, ct));
    }

    public Task<Result<LaidOutPage, RenderError>> ReloadInteractiveAsync(
        RenderOptions options,
        CancellationToken ct = default,
        Action<LaidOutPage>? onFirstPaint = null)
    {
        var document = BeginDocument();
        var (url, request, traversal) = BeginTraversal(WithPageNavigations(options, document), static h => h.Reload());
        CommitDocument(document);
        return TrackAsync("reload", url, () => _engine.Value.LayoutHistoryEntryAsync(url, request, traversal, _http.Value, onFirstPaint, ct));
    }

    /// <summary>
    /// Loads the navigations to another document that <paramref name="current"/>, the page this session showed
    /// last, asked for: a <c>location</c> change, a link or form its activation followed, a refresh, a history
    /// traversal or a <c>javascript:</c> URL's string result. Each one commits a history entry as a host
    /// navigation does, and a document that asks for another navigation while it loads is followed too, at most
    /// <see cref="PageSession.MaxPageNavigationsPerCall"/> per call. <paramref name="current"/> fires
    /// <c>beforeunload</c>, and unloads when the new document's response arrives.
    /// </summary>
    /// <returns>Null when the page asked for no navigation. Otherwise the last page loaded, which the caller shows
    /// and later disposes, or the error of the navigation that failed or was refused. A failed navigation keeps
    /// <paramref name="current"/> live; once a page loaded, the caller disposes <paramref name="current"/>.</returns>
    public async Task<Result<LaidOutPage, RenderError>?> FollowPageNavigationsAsync(LaidOutPage current, RenderOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(current);
        Result<LaidOutPage, RenderError>? outcome = null;
        var shown = current;
        for (var count = 0; TakeScriptNavigation() is { } request; count++)
        {
            if (count == PageNavigations.MaxPerCall)
            {
                request.Complete(null);
                BrowserSessionLog.NavigationLimit(_log, PageNavigations.MaxPerCall);
                break;
            }

            var plan = PageNavigations.Plan(request, History, refuseAll: false);
            if (plan.IsErr)
            {
                // HTML "navigate": a navigation that yields no document aborts the page's ongoing navigation.
                shown.Scripting?.NavigationFailed();
                request.Complete(null);
                outcome = Result<LaidOutPage, RenderError>.Err(new RenderError(plan.Error));
                BrowserSessionLog.NavigationFailed(_log, "page navigation", plan.Error);
                continue;
            }

            Result<LaidOutPage, RenderError> loaded;
            try
            {
                loaded = await LoadPlannedAsync(shown, plan.Value, options, ct).ConfigureAwait(false);
            }
            catch
            {
                request.Complete(null);
                throw;
            }

            request.Complete(loaded.IsOk ? loaded.Value.Document : null);
            if (loaded.IsErr)
            {
                outcome = Result<LaidOutPage, RenderError>.Err(loaded.Error);
                continue;
            }

            if (!ReferenceEquals(shown, current))
            {
                shown.Dispose();
            }

            shown = loaded.Value;
            outcome = Result<LaidOutPage, RenderError>.Ok(shown);
        }

        // A later failure keeps the last page that loaded.
        return ReferenceEquals(shown, current) ? outcome : Result<LaidOutPage, RenderError>.Ok(shown);
    }

    // HTML "navigate" to a planned document: beforeunload first, and the outgoing page unloads when the new
    // document's response arrives.
    private Task<Result<LaidOutPage, RenderError>> LoadPlannedAsync(LaidOutPage outgoing, PlannedPageLoad plan, RenderOptions options, CancellationToken ct)
    {
        var pending = plan.Pending;
        var url = pending.Reload();
        return TrackAsync("page navigation", url, async () =>
        {
            var document = BeginDocument();
            var unloaded = false;
            outgoing.Scripting?.FireBeforeUnload();
            var loadOptions = WithPageNavigations(options, document) with
            {
                ReplacesClientId = History.ActiveClientId,
                HistoryForDocument = _ =>
                {
                    unloaded = true;
                    outgoing.Scripting?.Dispose();
                    return pending;
                },
            };
            LaidOutPage? firstPaint = null;
            var result = await _engine.Value.NavigateDocumentAsync(url, pending.CurrentEntry.Request, plan.Content, plan.UserActivation, loadOptions, _http.Value,
                page => firstPaint = page, ct).ConfigureAwait(false);
            var page = result.IsOk && result.Value is DocumentLoad.Page loadedPage ? loadedPage.Laid : null;
            if (firstPaint is not null && !ReferenceEquals(firstPaint, page))
            {
                firstPaint.Dispose();
            }

            if (page is null)
            {
                if (!unloaded)
                {
                    outgoing.Scripting?.NavigationFailed();
                }

                return Result<LaidOutPage, RenderError>.Err(result.IsErr ? result.Error : new RenderError($"{url} gave no document to display."));
            }

            lock (_commitLock)
            {
                History = pending;
            }

            CommitDocument(document);
            return Result<LaidOutPage, RenderError>.Ok(page);
        });
    }

    private object BeginDocument()
    {
        var document = new object();
        lock (_commitLock)
        {
            _loadingDocument = document;
        }

        return document;
    }

    private void CommitDocument(object document)
    {
        lock (_commitLock)
        {
            _activeDocument = document;
            if (ReferenceEquals(_loadingDocument, document))
            {
                _loadingDocument = null;
            }
        }
    }

    private DocumentNavigationRequest? TakeScriptNavigation()
    {
        lock (_commitLock)
        {
            var request = _scriptNavigation;
            _scriptNavigation = null;
            if (request is { IsCanceled: true })
            {
                request.Complete(null);
                return null;
            }

            return request;
        }
    }

    // Only the document loading now, or the one shown, may start a navigation; the last request wins.
    private RenderOptions WithPageNavigations(RenderOptions options, object document) => options with
    {
        NavigationRequested = request =>
        {
            lock (_commitLock)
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
            }
        },
    };

    /// <summary>
    /// Reflows <paramref name="page"/> at a new viewport size without touching
    /// the network or history — used when the shell window resizes. Returns a
    /// fresh page reusing the existing document/resources; the caller shows it
    /// and disposes the old one. See <see cref="StarlingEngine.RelayoutPage"/>.
    /// </summary>
    public LaidOutPage RelayoutCurrent(LaidOutPage page, RenderOptions options)
        => _engine.Value.RelayoutPage(page, options);

    /// <summary>Runs one rendering opportunity at the elapsed milliseconds since navigation. Returns true
    /// when script or an animation needs a new frame, including the final sample of a transition.</summary>
    public bool PumpFrame(LaidOutPage page, long elapsedMs)
    {
        ArgumentNullException.ThrowIfNull(page);
        var animating = HasActiveAnimations(page);
        var before = page.Document.MutationVersion;
        var changed = page.Scripting?.PumpFrame(elapsedMs, page.Viewport.Height) == true;
        _engine.Value.PrepareAnimationFrame(page, elapsedMs, advanceClock: page.Scripting is null);
        return changed || before != page.Document.MutationVersion || animating || HasActiveAnimations(page);
    }

    /// <summary>Advance the page's animation/transition clocks to
    /// <paramref name="nowMs"/> (and import script animations) so the next
    /// render samples the animated values.</summary>
    public void PrepareAnimationFrame(LaidOutPage page, long nowMs)
        => _engine.Value.PrepareAnimationFrame(page, nowMs);

    /// <summary>True while the page has an in-flight animation or transition.</summary>
    public bool HasActiveAnimations(LaidOutPage page)
        => _engine.Value.HasActiveAnimations(page) || page.Images.HasAnimatedImages;

    /// <summary>
    /// Capture <paramref name="page"/> to a PNG at <paramref name="outputPath"/>.
    /// Pass-through to <see cref="StarlingEngine.CaptureToPng"/> — used by the
    /// shell's MCP screenshot tool. Synchronous: callers
    /// marshal to the UI thread.
    /// </summary>
    public RenderOutcome CaptureToPng(LaidOutPage page, string outputPath, long nowMs = 0, bool fullPage = true)
        => _engine.Value.CaptureToPng(page, outputPath, nowMs, fullPage);

    public IFrameLease<BitmapView> AcquireViewport(LaidOutPage page, float scale, ViewportEditing? editing, ScrollbarMode scrollbars)
        => _engine.Value.AcquireViewport(page, scale, editing, scrollbars);

    public Paint.RenderPlan PlanViewport(LaidOutPage page, float scale, ViewportEditing? editing, ScrollbarMode scrollbars)
        => _engine.Value.PlanViewport(page, scale, editing, scrollbars);

    public Task<Result<RenderOutcome, RenderError>> BackAsync(
        RenderOptions options,
        string outputPath,
        CancellationToken ct = default)
    {
        var (url, _, traversal) = BeginTraversal(options, static h => h.Back());
        return TrackAsync("back", url, () => _engine.Value.RenderAsync(url, traversal, outputPath, ct));
    }

    public Task<Result<RenderOutcome, RenderError>> ForwardAsync(
        RenderOptions options,
        string outputPath,
        CancellationToken ct = default)
    {
        var (url, _, traversal) = BeginTraversal(options, static h => h.Forward());
        return TrackAsync("forward", url, () => _engine.Value.RenderAsync(url, traversal, outputPath, ct));
    }

    public Task<Result<RenderOutcome, RenderError>> ReloadAsync(
        RenderOptions options,
        string outputPath,
        CancellationToken ct = default)
    {
        var (url, _, traversal) = BeginTraversal(options, static h => h.Reload());
        return TrackAsync("reload", url, () => _engine.Value.RenderAsync(url, traversal, outputPath, ct));
    }

    public void Dispose()
    {
        // A service worker that no page uses, such as one a failed navigation started, stops with the session.
        if (_engine.IsValueCreated)
        {
            _engine.Value.StopUnclaimedServiceWorkers();
        }

        _http.Value.Dispose();
    }

    /// <summary>
    /// Wraps a navigation operation in a "session" span, tags the URL,
    /// increments per-op counters, and surfaces error status on the active
    /// activity. Returns the underlying result unchanged.
    /// </summary>
    private async Task<Result<T, RenderError>> TrackAsync<T>(
        string op,
        string? url,
        Func<Task<Result<T, RenderError>>> work)
    {
        using var span = StarlingTelemetry.Span("session", op);
        if (!string.IsNullOrEmpty(url))
        {
            Activity.Current?.SetTag("http.url", url);
        }

        StarlingTelemetry.Counter("session.navigations", 1);

        var result = await work().ConfigureAwait(false);
        if (result.IsErr)
        {
            StarlingTelemetry.Counter("session.navigation_failures", 1);
            BrowserSessionLog.NavigationFailed(_log, op, result.Error.Message);
            Activity.Current?.SetStatus(ActivityStatusCode.Error, result.Error.Message);
        }
        return result;
    }

    private ILogger _log => _loggerFactory.CreateLogger<BrowserSession>();
}

internal static partial class BrowserSessionLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "{Op} failed: {Message}")]
    public static partial void NavigationFailed(ILogger logger, string op, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The session stopped following page navigations after {Count} in one call.")]
    public static partial void NavigationLimit(ILogger logger, int count);
}
