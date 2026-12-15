// SPDX-License-Identifier: Apache-2.0
using Starling.Net;
using Starling.Url;

namespace Starling.Ipc;

/// <summary>
/// A browser tab whose top-level documents load in page workers bound to their sites. A navigation to another site
/// starts a worker bound to that site and keeps the previous worker hidden, so back and forward across sites show the
/// previous page live, as it was, without loading it again. A new navigation after back ends the workers ahead.
/// </summary>
/// <remarks>
/// The tab follows GET handoffs and form POSTs a worker refused before any request, which carry their form, when the
/// form's origin and referrer are of the refusing worker's site. The tab checks that itself and does not trust the
/// worker for it. A POST refused at a redirect, submitted by a document with an opaque origin or of another site, such
/// as a cross-site frame, stays on its page, and the result's
/// <see cref="IsolatedPageState.CrossSite"/> reports it. History traversal can show a live POST result but cannot
/// resubmit it. A retired or crashed POST result leaves history. Every worker gets the
/// start options the tab was created with, except <see cref="PageStartRequest.SiteUrl"/>. Calls run one at a time.
/// The tab keeps at most <see cref="MaxLiveWorkers"/> workers and <see cref="MaxSites"/> site visits; see those
/// members for what it gives up past them. A worker is not a sandbox.
/// </remarks>
public sealed class SiteIsolatedTab : IAsyncDisposable
{
    /// <summary>The most workers one call starts, as for redirects. A chain of cross-site handoffs stops there.</summary>
    public const int MaxHandoffsPerCall = 20;

    private readonly PageWorkerCommand _command;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<Segment> _segments = [];
    private PageStartRequest _start;
    private double? _scale;
    private int _current = -1;
    private bool _presentWhole;
    private bool _disposed;

    // The host's view: whether it shows the tab and holds system focus. Only the shown worker follows it; the others
    // stay hidden and unfocused, so at most one of the tab's documents has focus.
    private bool _visible = true;
    private bool _focused = true;

    /// <summary>Creates a tab with no worker. The first <see cref="NavigateAsync"/> starts one.</summary>
    /// <param name="command">The command that starts each worker.</param>
    /// <param name="start">The options of every worker. Its <see cref="PageStartRequest.SiteUrl"/> is ignored.</param>
    public SiteIsolatedTab(PageWorkerCommand command, PageStartRequest start)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(start);
        _command = command;
        _start = start with { SiteUrl = null };
    }

    /// <summary>
    /// The most running workers, 4 unless set. Past it, the tab retires the worker farthest in history from the shown
    /// one. A retired worker's process ends, and the tab keeps only the entry it showed, which back or forward loads
    /// again with a GET in a new worker: its other entries, script state, form values and scroll position are gone.
    /// A retired worker whose shown entry came from a POST leaves history, because loading it again would send a GET.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxLiveWorkers
    {
        get;
        init => field = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "A tab needs a worker.");
    } = 4;

    /// <summary>
    /// The most site visits the tab keeps, live or retired, 50 unless set. A visit is the entries of one worker. Past
    /// it, the oldest visit leaves history, as the oldest entry of a session history does. Each worker keeps at most
    /// 50 entries of its own, so the tab's history is bounded by both limits.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxSites
    {
        get;
        init => field = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "A tab needs a site.");
    } = 50;

    /// <summary>The number of running workers.</summary>
    public int WorkerCount => _segments.Count(segment => segment.Page is not null);

    /// <summary>The number of site visits in history: running workers and retired ones that back and forward reach.</summary>
    public int SiteCount => _segments.Count;

    /// <summary>The worker of the shown page, or null before the first page. It changes when a navigation, back or
    /// forward moves to another worker, and an earlier one may be disposed then. Calls on it skip the tab's handoffs;
    /// use <see cref="RunAsync"/> for calls that can navigate.</summary>
    public IsolatedPageSession? ActivePage => _current >= 0 ? _segments[_current].Page : null;

    /// <summary>Loads an HTTP(S) URL. A URL of another site, first or after redirects, loads in a new worker.</summary>
    /// <exception cref="IsolatedPageException">The URL did not load, or no worker can load it, such as a
    /// <c>data:</c> URL after the first page. The current page stays.</exception>
    /// <remarks>When the shown worker has exited, the URL loads in a new worker.</remarks>
    public Task<IsolatedPageState> NavigateAsync(string url, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        return LockedAsync(async () =>
        {
            if (_current < 0)
            {
                return await OpenAsync(Get(url), ct).ConfigureAwait(false);
            }

            try
            {
                return await CallAsync((page, token) => page.NavigateAsync(url, token), ct).ConfigureAwait(false);
            }
            catch (IsolatedPageException ex) when (IsGone(ex))
            {
                return await OpenAsync(Get(url), ct).ConfigureAwait(false);
            }
        }, ct);
    }

    /// <summary>Loads the shown entry again. When the shown worker has exited, the tab starts a new worker at the
    /// entry's URL in the host's visibility and focus, with a GET; the worker's other entries are gone, and the tab's
    /// other visits stay.</summary>
    /// <exception cref="IsolatedPageException">With <see cref="PageWorkerErrorCode.WorkerExited"/> when the exited
    /// worker's entry came from a POST, which the tab does not send again as a GET. A navigation loads a new
    /// page.</exception>
    public Task<IsolatedPageState> ReloadAsync(CancellationToken ct) => LockedAsync(async () =>
    {
        var segment = Current;
        try
        {
            return await CallAsync((page, token) => page.ReloadAsync(token), ct).ConfigureAwait(false);
        }
        catch (IsolatedPageException ex) when (IsGone(ex))
        {
            if (segment.State.PostResult is true)
            {
                throw PostNotReplayed(segment.State.Url);
            }
        }

        var (revived, state, site) = await StartAtAsync(Get(segment.State.Url!), ct).ConfigureAwait(false);
        await Live(segment).DisposeAsync().ConfigureAwait(false);
        segment.Page = revived;
        segment.State = state;
        segment.Site = site;
        segment.ExitKey = _current + 1 < _segments.Count ? CurrentKey(state) : null;
        _presentWhole = true;
        return View();
    }, ct);

    /// <summary>Goes back one entry. Before the first entry of the current worker, the tab shows the previous worker.</summary>
    /// <exception cref="IsolatedPageException">With <see cref="PageWorkerErrorCode.NavigationFailed"/> when there is
    /// no entry back or the traversal would resubmit a POST.</exception>
    public Task<IsolatedPageState> BackAsync(CancellationToken ct) => LockedAsync(async () =>
    {
        if (Current.State.HistoryIndex > 0)
        {
            return await CallAsync((page, token) => page.BackAsync(token), ct).ConfigureAwait(false);
        }

        return _current > 0 ? await SwitchAsync(_current - 1, ct).ConfigureAwait(false) : throw NoEntry();
    }, ct);

    /// <summary>Goes forward one entry. At the entry where the tab left for another worker, the tab shows that
    /// worker again.</summary>
    /// <exception cref="IsolatedPageException">With <see cref="PageWorkerErrorCode.NavigationFailed"/> when there is
    /// no entry forward or the traversal would resubmit a POST.</exception>
    public Task<IsolatedPageState> ForwardAsync(CancellationToken ct) => LockedAsync(async () =>
    {
        if (AtExit(Current))
        {
            return await SwitchAsync(_current + 1, ct).ConfigureAwait(false);
        }

        return Current.State.CanGoForward
            ? await CallAsync((page, token) => page.ForwardAsync(token), ct).ConfigureAwait(false)
            : throw NoEntry();
    }, ct);

    /// <summary>Runs a call on the current worker, such as a click, key press or <see cref="IsolatedPageSession.AdvanceAsync"/>.
    /// A cross-site GET navigation the call starts loads in a new worker. Do not keep the worker.</summary>
    public Task<IsolatedPageState> RunAsync(Func<IsolatedPageSession, CancellationToken, Task<IsolatedPageState>> call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        return LockedAsync(() => CallAsync(call, ct), ct);
    }

    /// <summary>The current frame when it changed since the last frame this method returned, otherwise null. After
    /// the tab shows another worker, it returns that worker's frame.</summary>
    public Task<IsolatedPageFrame?> PresentIfChangedAsync(CancellationToken ct) => LockedAsync(async () =>
    {
        if (!_presentWhole)
        {
            return await Live(Current).PresentIfChangedAsync(ct).ConfigureAwait(false);
        }

        var frame = await Live(Current).PresentAsync(ct).ConfigureAwait(false);
        _presentWhole = false;
        return frame;
    }, ct);

    /// <summary>Sets the viewport of every running worker and of workers the tab starts later, in CSS px.</summary>
    public Task<IsolatedPageState> ResizeAsync(int width, int height, CancellationToken ct) => LockedAsync(async () =>
    {
        _start = _start with { Width = width, Height = height };
        return await UpdateWorkersAsync((page, token) => page.ResizeAsync(width, height, token), ct).ConfigureAwait(false);
    }, ct);

    /// <summary>Sets the device scale of every running worker and of workers the tab starts later.</summary>
    public Task<IsolatedPageState> SetDeviceScaleAsync(double scale, CancellationToken ct) => LockedAsync(async () =>
    {
        _scale = scale;
        return await UpdateWorkersAsync((page, token) => page.SetDeviceScaleAsync(scale, token), ct).ConfigureAwait(false);
    }, ct);

    private async Task<IsolatedPageState> UpdateWorkersAsync(
        Func<IsolatedPageSession, CancellationToken, Task<IsolatedPageState>> update, CancellationToken ct)
    {
        for (var i = _segments.Count - 1; i >= 0; i--)
        {
            var segment = _segments[i];
            if (segment.Page is not { } page)
            {
                continue;
            }

            try
            {
                segment.State = await update(page, ct).ConfigureAwait(false);
            }
            catch (IsolatedPageException ex) when (i != _current && IsGone(ex))
            {
                await RetireAsync(i).ConfigureAwait(false);
            }
        }

        return View();
    }

    /// <summary>Shows or hides the tab, as a browser does for a background tab. The shown worker's page follows, and
    /// every worker the tab shows later starts in this state. Returns the shown page's state, or null before the first
    /// page.</summary>
    public Task<IsolatedPageState?> SetVisibilityAsync(bool visible, CancellationToken ct) => LockedAsync(async () =>
    {
        _visible = visible;
        if (_current < 0)
        {
            return null;
        }

        Current.State = await Live(Current).SetVisibilityAsync(visible, ct).ConfigureAwait(false);
        return (IsolatedPageState?)View();
    }, ct);

    /// <summary>Tells the tab whether the host's view holds system focus. The shown worker's page follows, and every
    /// worker the tab shows later starts in this state. Pages behind and ahead in history never have focus. Returns
    /// the shown page's state, or null before the first page.</summary>
    public Task<IsolatedPageState?> SetFocusAsync(bool focused, CancellationToken ct) => LockedAsync(async () =>
    {
        _focused = focused;
        if (_current < 0)
        {
            return null;
        }

        Current.State = await Live(Current).SetFocusAsync(focused, ct).ConfigureAwait(false);
        return (IsolatedPageState?)View();
    }, ct);

    /// <summary>Ends every worker.</summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await DropFromAsync(0).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Segment Current => _current >= 0 ? _segments[_current] : throw new IsolatedPageException(PageWorkerErrorCode.Failed, "The tab has no page.");

    // The shown segment always has a worker.
    private static IsolatedPageSession Live(Segment segment) => segment.Page!;

    private async Task<T> LockedAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await work().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Runs a call on the current worker, then follows a handoff from its error or its state.
    private async Task<IsolatedPageState> CallAsync(Func<IsolatedPageSession, CancellationToken, Task<IsolatedPageState>> call, CancellationToken ct)
    {
        var segment = Current;
        IsolatedPageState state;
        try
        {
            state = await call(Live(segment), ct).ConfigureAwait(false);
        }
        catch (IsolatedPageException ex) when (Followable(ex.CrossSite, segment.Site) is { } handoff)
        {
            return await OpenAsync(handoff, ct).ConfigureAwait(false);
        }

        segment.State = state;

        // A new entry after the one where the tab left this worker, or the loss of that entry, ends the workers ahead.
        if (segment.ExitKey is { } exit && (IndexOf(state, exit) is not { } at || state.HistoryIndex > at))
        {
            segment.ExitKey = null;
            await DropFromAsync(_current + 1).ConfigureAwait(false);
        }

        return Followable(state.CrossSite, segment.Site) is { } next ? await OpenAsync(next, ct).ConfigureAwait(false) : View();
    }

    // Loads a URL in new workers bound to its site, following handoffs, and makes the last one current.
    // The page it leaves loses focus before the new one loads, so the two never have focus at once.
    private async Task<IsolatedPageState> OpenAsync(PageCrossSiteNavigation navigation, CancellationToken ct)
    {
        await BlurAsync(_current >= 0 ? Current : null, ct).ConfigureAwait(false);
        try
        {
            for (var hop = 0; hop < MaxHandoffsPerCall; hop++)
            {
                var (page, state, site) = await StartAtAsync(navigation, ct).ConfigureAwait(false);
                await PushAsync(page, state, site, ct).ConfigureAwait(false);
                if (Followable(state.CrossSite, site) is not { } next)
                {
                    return View();
                }

                navigation = next;
            }

            throw TooManyHandoffs();
        }
        catch
        {
            await RestoreFocusAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Starts a worker bound to the URL's site and loads the navigation, following a handoff at a redirect.
    private async Task<(IsolatedPageSession Page, IsolatedPageState State, Site? Site)> StartAtAsync(
        PageCrossSiteNavigation navigation, CancellationToken ct)
    {
        for (var hop = 0; hop < MaxHandoffsPerCall; hop++)
        {
            var site = SiteOf(navigation.Url);
            var page = await IsolatedPageSession.StartAsync(_command, _start with { SiteUrl = navigation.Url }, ct).ConfigureAwait(false);
            try
            {
                if (_scale is { } scale)
                {
                    await page.SetDeviceScaleAsync(scale, ct).ConfigureAwait(false);
                }

                // Pages start visible and focused; the first document loads in the host's state.
                if (!_visible)
                {
                    await page.SetVisibilityAsync(visible: false, ct).ConfigureAwait(false);
                }

                if (!_focused)
                {
                    await page.SetFocusAsync(focused: false, ct).ConfigureAwait(false);
                }

                return (page, await page.FollowCrossSiteAsync(navigation, ct).ConfigureAwait(false), site);
            }
            catch (IsolatedPageException ex) when (Followable(ex.CrossSite, site) is { } redirected)
            {
                await page.DisposeAsync().ConfigureAwait(false);
                navigation = redirected;
            }
            catch
            {
                await page.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        throw TooManyHandoffs();
    }

    private async Task PushAsync(IsolatedPageSession page, IsolatedPageState state, Site? site, CancellationToken ct)
    {
        var previous = _current >= 0 ? Current : null;
        if (previous is not null)
        {
            previous.ExitKey = CurrentKey(previous.State);
            await DropFromAsync(_current + 1).ConfigureAwait(false);
        }

        _segments.Add(new Segment { Page = page, State = state, Site = site });
        _current = _segments.Count - 1;
        _presentWhole = true;
        await LeaveAsync(previous, ct).ConfigureAwait(false);
        await RetainAsync().ConfigureAwait(false);
    }

    // Shows another visit, starting a worker for a retired one. When that fails, the tab stays where it was.
    private async Task<IsolatedPageState> SwitchAsync(int index, CancellationToken ct)
    {
        var previous = Current;
        var target = _segments[index];
        await BlurAsync(previous, ct).ConfigureAwait(false);
        try
        {
            if (target.Page is { } page)
            {
                try
                {
                    await page.SetVisibilityAsync(_visible, ct).ConfigureAwait(false);
                    target.State = await page.SetFocusAsync(_focused, ct).ConfigureAwait(false);
                }
                catch (IsolatedPageException ex) when (IsGone(ex))
                {
                    await page.DisposeAsync().ConfigureAwait(false);
                    target.Page = null;
                }
            }

            if (target.Page is null)
            {
                if (target.State.PostResult is true)
                {
                    await RemoveAsync(index).ConfigureAwait(false);
                    throw PostNotReplayed(target.State.Url);
                }

                (target.Page, target.State, target.Site) = await StartAtAsync(Get(target.State.Url!), ct).ConfigureAwait(false);
                target.ExitKey = index + 1 < _segments.Count ? CurrentKey(target.State) : null;
            }
        }
        catch
        {
            await RestoreFocusAsync().ConfigureAwait(false);
            throw;
        }

        _current = index;
        _presentWhole = true;
        await LeaveAsync(previous, ct).ConfigureAwait(false);
        await RetainAsync().ConfigureAwait(false);
        return View();
    }

    // A worker that has exited has no focus to lose.
    private static async Task BlurAsync(Segment? segment, CancellationToken ct)
    {
        if (segment?.Page is { } page)
        {
            try
            {
                segment.State = await page.SetFocusAsync(focused: false, ct).ConfigureAwait(false);
            }
            catch (IsolatedPageException ex) when (IsGone(ex))
            {
            }
        }
    }

    // A page behind or ahead in history is hidden and has no focus. A worker that has exited retires, so a later visit
    // loads its entry again.
    private static async Task LeaveAsync(Segment? segment, CancellationToken ct)
    {
        await BlurAsync(segment, ct).ConfigureAwait(false);
        if (segment?.Page is { } page)
        {
            try
            {
                segment.State = await page.SetVisibilityAsync(visible: false, ct).ConfigureAwait(false);
            }
            catch (IsolatedPageException ex) when (IsGone(ex))
            {
                await page.DisposeAsync().ConfigureAwait(false);
                segment.Page = null;
            }
        }
    }

    // A failed switch leaves the shown page as it was. The restore runs even when the caller's token is canceled.
    private async Task RestoreFocusAsync()
    {
        if (_focused && _current >= 0 && Current.Page is { } page)
        {
            try
            {
                Current.State = await page.SetFocusAsync(focused: true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (IsolatedPageException)
            {
                // The worker is gone; the next call reports it.
            }
        }
    }

    // Drops the oldest visits past MaxSites, then retires the workers farthest from the shown one past MaxLiveWorkers.
    private async Task RetainAsync()
    {
        // A retired visit on a POST result cannot load again without sending the POST as a GET.
        for (var i = _segments.Count - 1; i >= 0; i--)
        {
            if (i != _current && _segments[i] is { Page: null, State.PostResult: true })
            {
                await RemoveAsync(i).ConfigureAwait(false);
            }
        }

        while (_segments.Count > MaxSites)
        {
            await RemoveAsync(_current > 0 ? 0 : _segments.Count - 1).ConfigureAwait(false);
        }

        while (WorkerCount > MaxLiveWorkers)
        {
            var farthest = -1;
            for (var i = 0; i < _segments.Count; i++)
            {
                if (i != _current && _segments[i].Page is not null
                    && (farthest < 0 || Math.Abs(i - _current) > Math.Abs(farthest - _current)))
                {
                    farthest = i;
                }
            }

            await RetireAsync(farthest).ConfigureAwait(false);
        }
    }

    private async Task RetireAsync(int index)
    {
        var segment = _segments[index];
        if (segment.State.PostResult is true)
        {
            await RemoveAsync(index).ConfigureAwait(false);
        }
        else
        {
            await Live(segment).DisposeAsync().ConfigureAwait(false);
            segment.Page = null;
        }
    }

    private async Task RemoveAsync(int index)
    {
        if (_segments[index].Page is { } page)
        {
            await page.DisposeAsync().ConfigureAwait(false);
        }

        _segments.RemoveAt(index);
        if (index < _current)
        {
            _current--;
        }
    }

    private async Task DropFromAsync(int index)
    {
        for (var i = _segments.Count - 1; i >= index; i--)
        {
            await RemoveAsync(i).ConfigureAwait(false);
        }
    }

    // The current worker's state, with history flags for the whole tab.
    private IsolatedPageState View()
    {
        var segment = Current;
        return segment.State with
        {
            CanGoBack = segment.State.CanGoBack || _current > 0,
            CanGoForward = AtExit(segment) || segment.State.CanGoForward,
        };
    }

    private bool AtExit(Segment segment) =>
        segment.ExitKey is { } exit && _current + 1 < _segments.Count && CurrentKey(segment.State) == exit;

    private static string? CurrentKey(IsolatedPageState state) =>
        state is { HistoryKeys: { } keys, HistoryIndex: { } index } && index >= 0 && index < keys.Count ? keys[index] : null;

    private static int? IndexOf(IsolatedPageState state, string key)
    {
        for (var i = 0; i < (state.HistoryKeys?.Count ?? 0); i++)
        {
            if (state.HistoryKeys![i] == key)
            {
                return i;
            }
        }

        return null;
    }

    private static PageCrossSiteNavigation Get(string url) => new(url, "GET");

    // A GET, or a form POST the worker refused before any request. A POST without its form is not sent again. A
    // worker could forge a form's origin and referrer, which the destination trusts, so both must be of the site the
    // tab bound the refusing worker to.
    private static PageCrossSiteNavigation? Followable(PageCrossSiteNavigation? navigation, Site? boundSite) =>
        navigation switch
        {
            { Method: "GET", Form: null } => navigation,
            { Method: "POST", Form: { Body: not null } form } when boundSite is not null
                && Within(form.Origin, boundSite)
                && (form.Referrer is null || Within(form.Referrer, boundSite)) => navigation,
            _ => null,
        };

    private static bool Within(string url, Site site) => UrlParser.Parse(url) is { IsOk: true } parsed && site.Contains(parsed.Value);

    // The site the worker that loads this URL is bound to, as the worker computes it from SiteUrl.
    private static Site? SiteOf(string url) =>
        UrlParser.Parse(url) is { IsOk: true } parsed ? Site.Of(Origin.Of(parsed.Value)) : null;

    private static bool IsGone(IsolatedPageException ex) => ex.Code == PageWorkerErrorCode.WorkerExited;

    private static IsolatedPageException PostNotReplayed(string? url) =>
        new(PageWorkerErrorCode.WorkerExited, $"The worker of '{url}' exited, and its page came from a POST, which the tab does not send again.");

    private static IsolatedPageException NoEntry() =>
        new(PageWorkerErrorCode.NavigationFailed, "No history entry in that direction.");

    private static IsolatedPageException TooManyHandoffs() =>
        new(PageWorkerErrorCode.NavigationFailed, $"The tab stopped after {MaxHandoffsPerCall} cross-site handoffs.");

    // One site visit: a running worker, or a retired one of which the tab keeps only its last state.
    private sealed class Segment
    {
        public required IsolatedPageSession? Page { get; set; }

        public required IsolatedPageState State { get; set; }

        // The site the tab bound this worker to. Null only for a URL that does not parse, which no worker loads.
        public required Site? Site { get; set; }

        // The key of the entry the tab left this worker from for the next one, or null for the last worker.
        public string? ExitKey { get; set; }
    }
}
