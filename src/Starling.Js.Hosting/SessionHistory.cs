// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Js.Hosting.Caches;
using Starling.Js.Hosting.IndexedDb;
using Starling.Js.Hosting.Workers;
using Starling.Net;
using Starling.Net.Fetch;

namespace Starling.Js.Hosting;

// The HTML enum has no unknown state; new entries use auto.
public enum ScrollRestoration
{
    Auto = 0,
    Manual = 1,
}

/// <summary>HTML session history entry. A new entry gets a fresh navigation API key and ID;
/// <see cref="SessionHistory.Commit"/> keeps the key when it replaces an entry.</summary>
public sealed record SessionHistoryEntry
{
    public required string Url { get; init; }

    /// <summary>How the entry's document was requested. A reload or traversal that loads it again repeats it.</summary>
    public required DocumentRequest Request { get; init; }

    /// <summary>[HTML] The entry's document state, which the load that created its document made. Entries that share
    /// it share one document.</summary>
    internal DocumentState DocumentState { get; init; } = new("");

    /// <summary>The classic history API state that <c>history.state</c> reads.</summary>
    public required SerializedValue State { get; init; }

    /// <summary>The state that <c>NavigationHistoryEntry.getState()</c> reads.</summary>
    public SerializedValue NavigationState { get; init; } = new SerializedValue.Undefined();

    public ScrollRestoration ScrollRestoration { get; init; }

    public string Key { get; init; } = Guid.NewGuid().ToString();

    public string Id { get; init; } = Guid.NewGuid().ToString();

    public bool IsSameDocument(SessionHistoryEntry other) => ReferenceEquals(DocumentState, other.DocumentState);
}

/// <summary>HTML document state's request fields: who requested a document, and the referrer, policy and
/// POST resource the request carried. Same-document entries share their document's request.</summary>
public abstract record DocumentRequest
{
    private DocumentRequest()
    {
    }

    /// <summary>The user, through the host, as by typing an address. No initiator origin and no referrer.</summary>
    public sealed record Host : DocumentRequest;

    /// <summary>A document, as by a link, form or location change.</summary>
    /// <param name="Origin">The initiator origin, which <c>Origin</c> and <c>Sec-Fetch-Site</c> report.</param>
    /// <param name="Referrer">The request's referrer URL before the policy applies, or null for none.</param>
    /// <param name="ReferrerPolicy">The request's referrer policy.</param>
    public sealed record Page(Url.Origin Origin, Url.Url? Referrer, ReferrerPolicy ReferrerPolicy) : DocumentRequest
    {
        /// <summary>The POST resource that a reload sends again, or null for a GET.</summary>
        public PostResource? Post { get; init; }

        /// <summary>The document that started the request. An <c>about:blank</c> document takes its origin and
        /// base URL.</summary>
        public required CreatorEnvironment Creator { get; init; }

        /// <summary>[URL] The blob URL entry that parsing a <c>blob:</c> URL resolved when the navigation started,
        /// so a revocation after that still loads the blob. Null for another scheme, or when the URL named no
        /// blob then.</summary>
        public BlobUrlEntry? Blob { get; init; }
    }
}

/// <summary>The document that creates another document without a fetch: an <c>about:blank</c> navigation, or a
/// <c>javascript:</c> URL whose result is a string.</summary>
/// <param name="Origin">The creator's origin, which the new document takes.</param>
/// <param name="Url">The creator's URL, which keys the storage of an opaque <c>file:</c> origin.</param>
/// <param name="BaseUrl">The creator's base URL, the fallback base URL of an <c>about:blank</c> document.</param>
public sealed record CreatorEnvironment(Url.Origin Origin, Url.Url Url, Url.Url BaseUrl);

/// <summary>HTML POST resource: a request body and its <c>Content-Type</c>, including any multipart boundary.</summary>
public sealed record PostResource(ReadOnlyMemory<byte> Body, string ContentType);

/// <summary>How a document became active: the navigation type and the entry that was active before it.</summary>
/// <summary>[HTML] The document state that same-document entries and every copy of a history share, so a name that
/// the active window sets reaches a navigation already under way.</summary>
internal sealed class DocumentState(string targetName)
{
    /// <summary>The navigable target name, which <c>window.name</c> of a top-level window reads.</summary>
    public string TargetName { get; set; } = targetName;

    /// <summary>The origin of the document the state last held, or null before it held one.</summary>
    public Url.Origin? Origin { get; set; }
}

public sealed record SessionActivation(NavigationType NavigationType, SessionHistoryEntry? Previous);

/// <summary>Entries for a single navigable. A fork isolates an uncommitted load from the active document.</summary>
public sealed class SessionHistory
{
    /// <summary>The entries a navigable keeps unless its host sets another limit. Chrome and Firefox keep 50.</summary>
    public const int DefaultMaxEntries = 50;

    private ImmutableList<SessionHistoryEntry> _entries = [];

    // Every copy of a top-level traversable's history shares its active document's group state.
    private TopLevelGroup _group = new();

    /// <summary>Creates an empty history that keeps at most <paramref name="maxEntries"/> entries. A new entry
    /// past the limit drops the oldest one.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxEntries"/> is less than 1.</exception>
    public SessionHistory(int maxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        MaxEntries = maxEntries;
    }

    /// <summary>The most entries this history keeps.</summary>
    public int MaxEntries { get; }

    public int Index { get; private set; } = -1;
    public string ActiveClientId { get; private set; } = "";
    public int Count => _entries.Count;
    public bool CanGoBack => Index > 0;
    public bool CanGoForward => Index + 1 < Count;
    public string? Current => Index < 0 ? null : _entries[Index].Url;
    public IReadOnlyList<string> Entries => _entries.ConvertAll(e => e.Url);

    /// <summary>The navigation API keys of the entries, in the order of <see cref="Entries"/>.</summary>
    public IReadOnlyList<string> Keys => _entries.ConvertAll(e => e.Key);
    public IReadOnlyList<SessionHistoryEntry> EntryList => _entries;
    public SessionHistoryEntry CurrentEntry => Index < 0 ? throw new InvalidOperationException("No current entry.") : _entries[Index];
    public SerializedValue State => _entries[Index].State;
    public ScrollRestoration ScrollRestoration
    {
        get => _entries[Index].ScrollRestoration;
        set => _entries = _entries.SetItem(Index, _entries[Index] with { ScrollRestoration = value });
    }

    /// <summary>How the current document became active. A fork that no later call moves reloads its current entry.</summary>
    public SessionActivation? Activation { get; private set; }

    /// <summary>[HTML] The navigable target name of the active entry's document state, which <c>window.name</c> of a
    /// top-level window reads and sets. Empty before the first entry.</summary>
    public string TargetName
    {
        get => Index < 0 ? "" : _entries[Index].DocumentState.TargetName;
        set => _entries[Index].DocumentState.TargetName = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>[HTML] "finalize a cross-document navigation" and "apply the history step" for a top-level document
    /// of <paramref name="origin"/> that the active entry now holds. A navigation clears the navigable target name when
    /// the document it replaces had another origin, and a traversal or reload when the entry's last document did.
    /// Host tabs never have an opener, so the auxiliary browsing context exception does not apply.</summary>
    public void EnterDocument(Url.Origin origin, string clientId)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ActiveClientId = clientId;
        var state = _entries[Index].DocumentState;
        var previous = Activation is { NavigationType: NavigationType.Push or NavigationType.Replace } navigation
            ? navigation.Previous?.DocumentState.Origin
            : state.Origin;
        if (previous != origin)
        {
            state.TargetName = "";
            if (Activation is { NavigationType: NavigationType.Replace, Previous: not null })
            {
                _entries = _entries.SetItem(Index, CurrentEntry with { Key = Guid.NewGuid().ToString() });
            }
        }

        state.Origin = origin;
    }

    /// <summary>[HTML] The cross-origin isolation mode of the browsing context group of the active top-level
    /// document.</summary>
    public CrossOriginIsolationMode CrossOriginIsolation => _group.Isolation;

    /// <summary>[HTML] "obtain a browsing context to use for a navigation response" for a fetched top-level
    /// document with <paramref name="openerPolicy"/> and <paramref name="origin"/>, which becomes the active document.
    /// Opener policies that do not match the active document's switch to a new browsing context group. A group for
    /// <see cref="OpenerPolicy.SameOriginPlusCoep"/> is logically isolated. Returns the mode of the document's group.</summary>
    public CrossOriginIsolationMode EnterTopLevelDocument(OpenerPolicy openerPolicy, Url.Origin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!OpenerPoliciesMatch(_group.OpenerPolicy, _group.Origin, openerPolicy, origin))
        {
            _group.OriginKeyed.Clear();
            _group.Isolation = openerPolicy == OpenerPolicy.SameOriginPlusCoep ? CrossOriginIsolationMode.Logical : CrossOriginIsolationMode.None;
        }

        _group.OpenerPolicy = openerPolicy;
        _group.Origin = origin;
        return _group.Isolation;
    }

    // [HTML] "match opener policy values". The initial about:blank document has "unsafe-none", so the popup variant
    // of the group switch check gives the same answer for a tab's first document.
    private static bool OpenerPoliciesMatch(OpenerPolicy documentPolicy, Url.Origin? documentOrigin, OpenerPolicy responsePolicy, Url.Origin responseOrigin) =>
        (documentPolicy, responsePolicy) switch
        {
            (OpenerPolicy.UnsafeNone, OpenerPolicy.UnsafeNone) => true,
            (OpenerPolicy.UnsafeNone, _) or (_, OpenerPolicy.UnsafeNone) => false,
            _ => documentPolicy == responsePolicy && documentOrigin == responseOrigin,
        };

    /// <summary>[HTML] "obtain a similar-origin window agent" in the active top-level document's browsing context
    /// group for a window of <paramref name="origin"/>. Returns whether its agent cluster is origin-keyed. The group
    /// keeps the first answer for each origin, so same-origin windows of a group always share one agent cluster.</summary>
    public bool ObtainOriginKeyedAgentCluster(Url.Origin origin, bool requestsOriginKeyed)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (origin.IsOpaque || _group.Isolation != CrossOriginIsolationMode.None)
        {
            return true;
        }

        if (_group.OriginKeyed.TryGetValue(origin, out var originKeyed))
        {
            return originKeyed;
        }

        _group.OriginKeyed[origin] = requestsOriginKeyed;
        return requestsOriginKeyed;
    }

    private sealed class TopLevelGroup
    {
        // [HTML] The historical agent cluster key map: true for an origin whose key is the origin, false for its site.
        public Dictionary<Url.Origin, bool> OriginKeyed { get; } = [];

        public OpenerPolicy OpenerPolicy { get; set; }

        public Url.Origin? Origin { get; set; }

        public CrossOriginIsolationMode Isolation { get; set; }
    }

    public SessionHistory Fork() => new(MaxEntries)
    {
        _entries = _entries,
        _group = _group,
        ActiveClientId = ActiveClientId,
        Index = Index,
        Activation = Index < 0 ? null : new SessionActivation(NavigationType.Reload, _entries[Index]),
    };

    // The initial about:blank never contributed a navigation API entry.
    internal void OmitInitialDocument()
    {
        if (Activation is { NavigationType: NavigationType.Replace } activation)
        {
            Activation = activation with { Previous = null };
        }
    }

    public string Navigate(string url, DocumentRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentNullException.ThrowIfNull(request);
        Activation = new SessionActivation(NavigationType.Push, Index < 0 ? null : _entries[Index]);
        Append(new SessionHistoryEntry { Url = url, Request = request, DocumentState = new DocumentState(TargetName), State = new SerializedValue.Null() });
        return url;
    }

    /// <summary>Replace the entry. EnterDocument keeps its key only if the origin stays the same.</summary>
    public string Replace(string url, DocumentRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentNullException.ThrowIfNull(request);
        var previous = _entries[Index];
        Activation = new SessionActivation(NavigationType.Replace, previous);
        _entries = _entries.SetItem(Index, new SessionHistoryEntry
        {
            Url = url,
            Request = request,
            DocumentState = new DocumentState(previous.DocumentState.TargetName),
            State = new SerializedValue.Null(),
            Key = previous.Key,
        });
        return url;
    }

    /// <summary>Point the current entry at the URL a redirect led to. <paramref name="request"/> is the
    /// request as its last hop made it, which has no POST resource after a redirect changed the method.</summary>
    public void Redirect(string url, DocumentRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentNullException.ThrowIfNull(request);
        _entries = _entries.SetItem(Index, new SessionHistoryEntry
        {
            Url = url,
            Request = request,
            DocumentState = new DocumentState(_entries[Index].DocumentState.TargetName) { Origin = _entries[Index].DocumentState.Origin },
            State = new SerializedValue.Null(),
            Key = _entries[Index].Key,
            Id = _entries[Index].Id,
        });
    }

    /// <summary>HTML "can have its URL rewritten" for the active entry's document.</summary>
    public bool CanRewriteUrl(string url)
    {
        var current = Reload();
        return current == url || (Uri.TryCreate(current, UriKind.Absolute, out var origin)
            && Uri.TryCreate(url, UriKind.Absolute, out var target)
            && origin.Scheme == target.Scheme && origin.Authority == target.Authority && origin.UserInfo == target.UserInfo
            && (origin.Scheme is "http" or "https" || (origin.AbsolutePath == target.AbsolutePath && (origin.IsFile || origin.Query == target.Query))));
    }

    public bool TryUpdateState(string url, SerializedValue state, bool replace)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!CanRewriteUrl(url))
        {
            return false;
        }

        Commit(url, state, new SerializedValue.Undefined(), replace);
        return true;
    }

    /// <summary>Add or replace a same-document entry for the active document. A replacement keeps the
    /// navigation API key of the entry it replaces; every new entry gets a new ID.</summary>
    public SessionHistoryEntry Commit(string url, SerializedValue state, SerializedValue navigationState, bool replace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(navigationState);
        var active = _entries[Index];
        var entry = new SessionHistoryEntry
        {
            Url = url,
            Request = active.Request,
            DocumentState = active.DocumentState,
            State = state,
            NavigationState = navigationState,
            ScrollRestoration = active.ScrollRestoration,
            Key = replace ? active.Key : Guid.NewGuid().ToString(),
        };
        if (replace)
        {
            _entries = _entries.SetItem(Index, entry);
        }
        else
        {
            Append(entry);
        }

        return entry;
    }

    /// <summary>Set the navigation API state of the entry with <paramref name="id"/>, if it is still in the list.</summary>
    public void SetNavigationState(string id, SerializedValue state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var index = _entries.FindIndex(e => e.Id == id);
        if (index >= 0)
        {
            _entries = _entries.SetItem(index, _entries[index] with { NavigationState = state });
        }
    }

    private void Append(SessionHistoryEntry entry)
    {
        _entries = _entries.RemoveRange(Index + 1, Count - Index - 1).Add(entry);
        Index++;
        DropOldest();
    }

    // The oldest entries go first. The current entry always stays.
    private void DropOldest()
    {
        var excess = Math.Min(Count - MaxEntries, Index);
        if (excess > 0)
        {
            _entries = _entries.RemoveRange(0, excess);
            Index -= excess;
        }
    }

    /// <summary>Include navigations committed by another load before this new document first painted.</summary>
    public void RebaseNavigation(SessionHistory active)
    {
        _group = active._group;
        var documentState = _entries[Index].DocumentState;
        var firstNewEntry = _entries.FindIndex(e => e.DocumentState == documentState);
        _entries = active._entries.GetRange(0, active.Index + 1).AddRange(_entries.GetRange(firstNewEntry, Count - firstNewEntry));
        Index += active.Index + 1 - firstNewEntry;
        DropOldest();
    }

    public bool TryTraverseSameDocument(int delta)
    {
        var target = (long)Index + delta;
        if (delta == 0 || target < 0 || target >= Count || _entries[Index].DocumentState != _entries[(int)target].DocumentState)
        {
            return false;
        }
        Index = (int)target;
        return true;
    }

    /// <summary>The position of the entry with <paramref name="entry"/>'s ID, or −1.</summary>
    public int IndexOf(SessionHistoryEntry entry) => _entries.FindIndex(e => e.Id == entry.Id);

    /// <summary>The entry <paramref name="delta"/> steps from the active one, or null when there is none.</summary>
    public SessionHistoryEntry? EntryAt(int delta)
    {
        var target = (long)Index + delta;
        return delta == 0 || target < 0 || target >= Count ? null : _entries[(int)target];
    }

    public string Back() => CanGoBack ? Go(-1) : throw new InvalidOperationException("No previous entry.");

    public string Forward() => CanGoForward ? Go(1) : throw new InvalidOperationException("No next entry.");

    /// <summary>Make the entry <paramref name="delta"/> steps away the current one and return its URL.</summary>
    /// <exception cref="InvalidOperationException">No entry is that many steps away.</exception>
    public string Go(int delta)
    {
        if (EntryAt(delta) is null)
        {
            throw new InvalidOperationException("No entry is that many steps away.");
        }

        Activation = new SessionActivation(NavigationType.Traverse, _entries[Index]);
        Index += delta;
        return _entries[Index].Url;
    }

    public string Reload() => Current ?? throw new InvalidOperationException("No current entry.");
}

/// <summary>Each new document receives its own history view and its host's storage sheds.</summary>
public sealed class WindowState(WebStorage localStorage, WebStorage sessionStorage, BroadcastChannelHub broadcastChannels,
    LockRegistry locks, SessionHistory history, IndexedDbStorage indexedDb, CacheStorageShed caches, SessionClipboard clipboard, NavigationTiming navigation,
    ServiceWorkerRegistry serviceWorkers)
{
    public SessionClipboard Clipboard { get; } = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
    public WebStorage LocalStorage { get; } = localStorage ?? throw new ArgumentNullException(nameof(localStorage));
    public WebStorage SessionStorage { get; } = sessionStorage ?? throw new ArgumentNullException(nameof(sessionStorage));
    public BroadcastChannelHub BroadcastChannels { get; } = broadcastChannels ?? throw new ArgumentNullException(nameof(broadcastChannels));
    public LockRegistry Locks { get; } = locks ?? throw new ArgumentNullException(nameof(locks));
    public SessionHistory History { get; } = history;
    public IndexedDbStorage IndexedDb { get; } = indexedDb ?? throw new ArgumentNullException(nameof(indexedDb));
    public CacheStorageShed Caches { get; } = caches ?? throw new ArgumentNullException(nameof(caches));

    /// <summary>The host's service worker registrations.</summary>
    public ServiceWorkerRegistry ServiceWorkers { get; } = serviceWorkers ?? throw new ArgumentNullException(nameof(serviceWorkers));

    /// <summary>Service Workers client id of the window's environment. A navigation that a
    /// service worker saw sets the id it reserved, which the fetch event reported as
    /// <c>resultingClientId</c>. Any other window gets a new id.</summary>
    public string ClientId { get; init; } = Guid.NewGuid().ToString();

    /// <summary>The window document's origin. Every same-origin decision for the
    /// document uses this one value. A nested about:blank or about:srcdoc window
    /// has its parent's origin.</summary>
    public Url.Origin Origin => Identity.Origin;

    /// <summary>The key of the document's storage shelf, derived from <see cref="Origin"/>;
    /// null when the document has none.</summary>
    public StorageKey? StorageKey => Identity.StorageKey;

    /// <summary>The window's localStorage area. A window without a storage key
    /// has a private area that nothing else sees and that ends with it.</summary>
    public StorageArea LocalStorageArea
    {
        get => field ??= StorageKey is { } key ? LocalStorage.ForKey(key) : new StorageArea();
        private init;
    }

    /// <summary>The window's sessionStorage area, keyed as <see cref="LocalStorageArea"/>.</summary>
    public StorageArea SessionStorageArea
    {
        get => field ??= StorageKey is { } key ? SessionStorage.ForKey(key) : new StorageArea();
        private init;
    }

    /// <summary>Receives the navigations to another document that this window's page starts. Null when the
    /// host cannot load another document for the window.</summary>
    public Action<DocumentNavigationRequest>? RequestNavigation { get; init; }

    /// <summary>A user activation targets another top-level page. A null name requests a fresh tab.</summary>
    public Action<string?, DocumentNavigationRequest.Load, bool>? RequestTab { get; init; }

    /// <summary>HTML "stop loading a navigable" for the window's navigable, which <c>window.stop()</c> runs on
    /// the script thread. Null when nothing stops the window's loads.</summary>
    public Action? StopLoading { get; init; }

    /// <summary>The top-level window's site limit for all frame document fetches. Null allows any site.</summary>
    public Site? FrameSite { get; init; }

    /// <summary>The cameras the host offers the window's page, and its consent prompt. Null for a host that
    /// offers none. Frame windows never get them.</summary>
    public Common.Media.MediaCaptureHost? MediaCapture { get; init; }

    /// <summary>The authenticator the host offers WebAuthn ceremonies. Null, the default, offers none.
    /// Frame windows share it; Permissions Policy decides whether a frame may use it.</summary>
    public WebAuthnHost? WebAuthn { get; init; }

    /// <summary>The document's fetch group for keepalive requests, which outlive the document. Null when no
    /// browsing session hosts the window, so keepalive requests end with the document.</summary>
    public KeepaliveGroup? Keepalive { get; init; }

    /// <summary>The document that created this window's document without a fetch, whose origin it has. Null for a
    /// document whose origin comes from its URL.</summary>
    public CreatorEnvironment? Creator
    {
        get;
        init
        {
            field = value;
            if (value is not null)
            {
                Identity = new DocumentIdentity(value.Origin, Js.Hosting.StorageKey.For(value.Origin, value.Url));
            }
        }
    }

    /// <summary>The timing of the navigation that created the document.</summary>
    public NavigationTiming Navigation { get; } = navigation ?? throw new ArgumentNullException(nameof(navigation));

    /// <summary>True for the window of a child navigable, such as an iframe.</summary>
    public bool IsNested { get; private init; }

    /// <summary>[HTML] The cross-origin isolation mode of the window's browsing context group, which the top-level
    /// window's navigation chose.</summary>
    public CrossOriginIsolationMode CrossOriginIsolation
    {
        get => IsNested ? TopLevel.CrossOriginIsolation : field;
        init;
    }

    /// <summary>The state of the top-level window of this window's page: this state for a top-level window.
    /// [HTML] Its origin is the top-level origin of this window's environment.</summary>
    public WindowState TopLevel
    {
        get => field ?? this;
        private init;
    }

    private DocumentIdentity Identity { get; init; } = DocumentIdentity.Of(history.Reload());

    /// <summary>The state of the window of the document <paramref name="frame"/> shows.
    /// A document sandboxed into an opaque origin has that origin and no storage key.
    /// <paramref name="requestNavigation"/> loads the documents the frame's own page navigates to.</summary>
    /// <paramref name="clientId"/> is the window's client id.
    public WindowState ForFrame(FrameContext frame, Action<DocumentNavigationRequest> requestNavigation, string clientId)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(requestNavigation);
        var url = frame.DocumentUrl;
        var history = frame.History;
        var timing = NavigationTiming.StartNow(history.Activation?.NavigationType switch
        {
            NavigationType.Traverse => NavigationTimingType.BackForward,
            NavigationType.Reload => NavigationTimingType.Reload,
            _ => NavigationTimingType.Navigate,
        });
        var keepalive = Keepalive?.Session.NewGroup();
        if ((frame.Document.SandboxedOrigin ?? frame.OpaqueOrigin) is { } sandboxed)
        {
            return new(LocalStorage, SessionStorage, BroadcastChannels, Locks, history, IndexedDb, Caches, Clipboard, timing, ServiceWorkers)
            {
                Identity = new DocumentIdentity(sandboxed, null),
                ClientId = clientId,
                IsNested = true,
                TopLevel = TopLevel,
                RequestNavigation = requestNavigation,
                Keepalive = keepalive,
                WebAuthn = WebAuthn,
            };
        }

        return Dom.HtmlNavigation.InheritsFrameEnvironment(url)
            ? new(LocalStorage, SessionStorage, BroadcastChannels, Locks, history, IndexedDb, Caches, Clipboard, timing, ServiceWorkers)
            {
                Identity = Identity,
                LocalStorageArea = LocalStorageArea,
                SessionStorageArea = SessionStorageArea,
                ClientId = clientId,
                IsNested = true,
                TopLevel = TopLevel,
                RequestNavigation = requestNavigation,
                Keepalive = keepalive,
                WebAuthn = WebAuthn,
            }
            : new(LocalStorage, SessionStorage, BroadcastChannels, Locks, history, IndexedDb, Caches, Clipboard, timing, ServiceWorkers) { ClientId = clientId, IsNested = true, TopLevel = TopLevel, RequestNavigation = requestNavigation, Keepalive = keepalive, WebAuthn = WebAuthn };
    }

    public static WindowState Create(string url)
    {
        var history = new SessionHistory(SessionHistory.DefaultMaxEntries);
        history.Navigate(url, new DocumentRequest.Host());
        return new(new(), new(), new(), new(), history, new IndexedDbStorage(new InMemoryIndexedDbStore()), new CacheStorageShed(CacheStorageShed.DefaultQuotaBytes), new(),
            NavigationTiming.StartNow(NavigationTimingType.Navigate), new ServiceWorkerRegistry());
    }

    // The origin and the storage key come from one parse of one URL.
    private sealed record DocumentIdentity(Url.Origin Origin, StorageKey? StorageKey)
    {
        public static DocumentIdentity Of(string url)
        {
            if (Url.UrlParser.Parse(url) is not { IsOk: true } parsed)
            {
                return new DocumentIdentity(Url.Origin.NewOpaque(), null);
            }

            var origin = Url.Origin.Of(parsed.Value);
            return new DocumentIdentity(origin, Js.Hosting.StorageKey.For(origin, parsed.Value));
        }
    }
}
