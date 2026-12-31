// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Encoding;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Net;
using Starling.Url;

namespace Starling.Js.Hosting;

// The HTML enums have no unknown state.
public enum NavigationType
{
    Push = 0,
    Replace = 1,
    Reload = 2,
    Traverse = 3,
}

public enum NavigationFocusReset
{
    AfterTransition = 0,
    Manual = 1,
}

public enum NavigationScrollBehavior
{
    AfterTransition = 0,
    Manual = 1,
}

/// <summary>HTML NavigateEvent "interception state".</summary>
public enum NavigationInterceptionState
{
    None = 0,
    Intercepted,
    Committed,
    Scrolled,
    Finished,
}

/// <summary>HTML "the navigation API" of one Window: a view of the session history entries that are
/// same origin and contiguous with the current entry. Each session history entry keeps one
/// <see cref="NavigationHistoryEntry"/> for as long as it stays in the history.</summary>
public sealed class WindowNavigation : EventTarget
{
    private readonly SessionHistory _history;
    private readonly SessionHistoryEntry _documentEntry;
    private readonly Func<bool> _fullyActive;
    private readonly bool _opaqueOrigin;
    private readonly Dictionary<string, NavigationHistoryEntry> _entries = new(StringComparer.Ordinal);

    /// <summary>Starts the view for <paramref name="document"/>, the document of <paramref name="history"/>'s
    /// current entry. <paramref name="fullyActive"/> reports whether that document is still fully active.</summary>
    public WindowNavigation(SessionHistory history, Document document, Func<bool> fullyActive)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(fullyActive);
        _history = history;
        _documentEntry = history.CurrentEntry;
        _fullyActive = fullyActive;
        _opaqueOrigin = document.SandboxedOrigin is not null || OriginOf(_documentEntry.Url) is not { IsOpaque: false };
        Activation = CreateActivation(history.Activation);
    }

    public SessionHistory History => _history;

    /// <summary>HTML "has entries and events disabled": the document is not fully active or its origin
    /// is opaque, which includes the initial <c>about:blank</c> document.</summary>
    public bool EntriesAndEventsDisabled => _opaqueOrigin || !_fullyActive();

    public bool IsFullyActive => _fullyActive();

    public NavigationHistoryEntry? CurrentEntry => EntriesAndEventsDisabled ? null : EntryFor(_history.CurrentEntry);

    public NavigationTransition? Transition { get; set; }

    public NavigationActivation? Activation { get; }

    /// <summary>The event of the navigation that has not yet finished, or null.</summary>
    public NavigateEvent? OngoingNavigateEvent { get; set; }

    public bool CanGoBack => CurrentIndex() > 0;

    public bool CanGoForward => CurrentIndex() is var index && index >= 0 && index < Entries().Count - 1;

    public IReadOnlyList<NavigationHistoryEntry> Entries()
    {
        if (EntriesAndEventsDisabled)
        {
            return [];
        }

        var all = _history.EntryList;
        var current = _history.Index;
        var start = current;
        while (start > 0 && SameOrigin(all[start - 1], all[current]))
        {
            start--;
        }

        var end = current;
        while (end + 1 < all.Count && SameOrigin(all[end + 1], all[current]))
        {
            end++;
        }

        var list = new NavigationHistoryEntry[end - start + 1];
        for (var i = start; i <= end; i++)
        {
            list[i - start] = EntryFor(all[i]);
        }

        return list;
    }

    /// <summary>HTML "getting the navigation API entry index": −1 when the entry is not in the list.</summary>
    public int IndexOf(NavigationHistoryEntry entry)
    {
        var list = Entries();
        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], entry))
            {
                return i;
            }
        }

        return -1;
    }

    public NavigationHistoryEntry? FindByKey(string key)
    {
        foreach (var entry in Entries())
        {
            if (entry.Key == key)
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>The entry object for a session history entry, or null when it is outside the list.</summary>
    public NavigationHistoryEntry? Find(SessionHistoryEntry entry)
    {
        foreach (var candidate in Entries())
        {
            if (candidate.SessionEntry.Id == entry.Id)
            {
                return candidate;
            }
        }

        return null;
    }

    public bool IsSameDocument(SessionHistoryEntry entry) => entry.IsSameDocument(_documentEntry);

    /// <summary>Whether <paramref name="entry"/> has the same origin as the current entry.</summary>
    public bool IsSameOrigin(SessionHistoryEntry entry) => SameOrigin(entry, _history.CurrentEntry);

    /// <summary>Forget the entry objects whose session history entries left the history, and return
    /// them in list order so they can receive <c>dispose</c>.</summary>
    public IReadOnlyList<NavigationHistoryEntry> TakeDisposed()
    {
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _history.EntryList)
        {
            live.Add(entry.Id);
        }

        List<NavigationHistoryEntry>? disposed = null;
        foreach (var (id, entry) in _entries)
        {
            if (!live.Contains(id))
            {
                (disposed ??= []).Add(entry);
            }
        }

        if (disposed is null)
        {
            return [];
        }

        foreach (var entry in disposed)
        {
            _entries.Remove(entry.SessionEntry.Id);
        }

        return disposed;
    }

    /// <summary>The live session history entry with the same ID as <paramref name="snapshot"/>, or the
    /// snapshot itself once the entry has left the history.</summary>
    internal SessionHistoryEntry Live(SessionHistoryEntry snapshot)
    {
        foreach (var entry in _history.EntryList)
        {
            if (entry.Id == snapshot.Id)
            {
                return entry;
            }
        }

        return snapshot;
    }

    private NavigationHistoryEntry EntryFor(SessionHistoryEntry entry)
    {
        if (!_entries.TryGetValue(entry.Id, out var existing))
        {
            existing = new NavigationHistoryEntry(this, entry);
            _entries.Add(entry.Id, existing);
        }

        return existing;
    }

    private int CurrentIndex() => CurrentEntry is { } current ? IndexOf(current) : -1;

    // HTML "update document for history step application", the activation steps.
    private NavigationActivation? CreateActivation(SessionActivation? activation)
    {
        if (activation is null || CurrentEntry is not { } current)
        {
            return null;
        }

        var previous = activation.Previous;
        if (previous is not null && activation.NavigationType != NavigationType.Reload && IsSameDocument(previous))
        {
            return null;
        }

        NavigationHistoryEntry? from = null;
        if (previous is not null)
        {
            from = Find(previous);
            if (from is null && activation.NavigationType == NavigationType.Replace && IsSameOrigin(previous))
            {
                from = new NavigationHistoryEntry(this, previous);
            }
        }

        return new NavigationActivation(from, current, activation.NavigationType);
    }

    // An entry keeps only its URL. Entries of one document share that
    // document's origin. Other entries take their URL's origin, so the
    // entries of two opaque-origin documents are never the same origin.
    private static bool SameOrigin(SessionHistoryEntry a, SessionHistoryEntry b) =>
        a.IsSameDocument(b) || (OriginOf(a.Url) is { } first && OriginOf(b.Url) is { } second && first == second);

    private static Url.Origin? OriginOf(string url) =>
        UrlParser.Parse(url) is { IsOk: true } parsed ? Url.Origin.Of(parsed.Value) : null;
}

/// <summary>HTML NavigationHistoryEntry. It keeps reading its session history entry after the entry
/// leaves the history.</summary>
public sealed class NavigationHistoryEntry : EventTarget
{
    private readonly WindowNavigation _navigation;
    private SessionHistoryEntry _entry;

    internal NavigationHistoryEntry(WindowNavigation navigation, SessionHistoryEntry entry)
    {
        _navigation = navigation;
        _entry = entry;
    }

    public SessionHistoryEntry SessionEntry => _entry = _navigation.Live(_entry);

    /// <summary>Empty when the document is not fully active. Starling records no referrer policy,
    /// so the URL is never hidden.</summary>
    public string? Url => _navigation.IsFullyActive ? SessionEntry.Url : "";

    public string Key => _navigation.IsFullyActive ? SessionEntry.Key : "";

    public string Id => _navigation.IsFullyActive ? SessionEntry.Id : "";

    public long Index => _navigation.IsFullyActive ? _navigation.IndexOf(this) : -1;

    public bool SameDocument => _navigation.IsFullyActive && _navigation.IsSameDocument(SessionEntry);

    /// <summary>The navigation API state, or null when the document is not fully active.</summary>
    public SerializedValue? State => _navigation.IsFullyActive ? SessionEntry.NavigationState : null;
}

/// <summary>HTML NavigationDestination. <see cref="Entry"/> is set only for a traversal.</summary>
public sealed class NavigationDestination(string url, NavigationHistoryEntry? entry, SerializedValue state, bool sameDocument)
{
    public string Url { get; private set; } = url;

    public NavigationHistoryEntry? Entry { get; } = entry;

    public SerializedValue State { get; private set; } = state;

    public bool SameDocument { get; } = sameDocument;

    public string Key => Entry?.Key ?? "";

    public string Id => Entry?.Id ?? "";

    public long Index => Entry?.Index ?? -1;

    /// <summary>NavigationPrecommitController.redirect(): a new URL and, when given, a new state.</summary>
    public void Redirect(string url, SerializedValue? state)
    {
        Url = url;
        State = state ?? State;
    }
}

/// <summary>HTML NavigationActivation.</summary>
public sealed class NavigationActivation(NavigationHistoryEntry? from, NavigationHistoryEntry entry, NavigationType navigationType)
{
    public NavigationHistoryEntry? From { get; } = from;

    public NavigationHistoryEntry Entry { get; } = entry;

    public NavigationType NavigationType { get; } = navigationType;
}

/// <summary>HTML NavigationTransition. Its promises belong to the script realm.</summary>
public sealed class NavigationTransition(NavigationType navigationType, NavigationHistoryEntry from, NavigationDestination to)
{
    public NavigationType NavigationType { get; } = navigationType;

    public NavigationHistoryEntry From { get; } = from;

    public NavigationDestination To { get; } = to;
}

/// <summary>HTML NavigateEvent. <see cref="NavigationType"/> changes only through a precommit redirect.
/// The info value, the abort signal and the handlers belong to the script realm.</summary>
public sealed class NavigateEvent(string type, EventInit init, NavigationDestination destination) : Event(type, init)
{
    public NavigationType NavigationType { get; set; }

    public NavigationDestination Destination { get; } = destination;

    public bool CanIntercept { get; init; }

    public bool UserInitiated { get; init; }

    public bool HashChange { get; init; }

    public WebFormData? FormData { get; init; }

    public string? DownloadRequest { get; init; }

    public bool HasUAVisualTransition { get; init; }

    public Element? SourceElement { get; init; }

    /// <summary>The classic history API state for a <c>pushState</c> or <c>replaceState</c> navigation,
    /// or null.</summary>
    public SerializedValue? ClassicHistoryState { get; init; }

    public NavigationInterceptionState InterceptionState { get; set; }

    public NavigationFocusReset? FocusReset { get; set; }

    public NavigationScrollBehavior? ScrollBehavior { get; set; }
}

/// <summary>HTML NavigationCurrentEntryChangeEvent. A null navigation type means
/// <c>updateCurrentEntry()</c> changed the state.</summary>
public sealed class NavigationCurrentEntryChangeEvent(string type, EventInit init, NavigationType? navigationType, NavigationHistoryEntry from)
    : Event(type, init)
{
    public NavigationType? NavigationType { get; } = navigationType;

    public NavigationHistoryEntry From { get; } = from;
}

/// <summary>HTML NavigationPrecommitController for one intercepted navigation.</summary>
public sealed class NavigationPrecommitController(NavigateEvent navigateEvent)
{
    public NavigateEvent Event { get; } = navigateEvent;
}

/// <summary>Where an HTML form submission navigates. <see cref="Post"/> is null for a GET.</summary>
public sealed record FormNavigation(string Url, FormPostBody? Post)
{
    private const string UrlEncodedType = "application/x-www-form-urlencoded";
    private const string MultipartType = "multipart/form-data";
    private const string PlainTextType = "text/plain";

    /// <summary>HTML "form submission algorithm" steps that choose the target URL. Returns null when the
    /// submission does not navigate, such as for a dialog form or a scheme Starling cannot load.</summary>
    public static FormNavigation? Build(Element form, Element submitter)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(submitter);
        if (form.OwnerDocument is not { } formDocument || submitter.OwnerDocument is not { } submitterDocument)
        {
            return null;
        }

        // An empty action is the form document's URL. Any other action parses
        // against the submitter's document base URL.
        var actionText = Attribute(submitter, form, "formaction", "action");
        var action = formDocument.Url;
        if (!string.IsNullOrEmpty(actionText))
        {
            if (submitterDocument.ResolveUrl(actionText) is not { } resolved)
            {
                return null;
            }

            action = resolved;
        }

        var method = Attribute(submitter, form, "formmethod", "method");
        var post = string.Equals(method, "post", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(method, "dialog", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // The formdata event can change accept-charset after the encoding is selected.
        var encoding = SubmissionEncoding(form);
        if (HtmlFormControls.ConstructFormDataEntries(form, ReferenceEquals(submitter, form) ? null : submitter, encoding) is not { } entries)
        {
            return null;
        }

        return action.Scheme switch
        {
            "http" or "https" when post => new FormNavigation(action.ToString(), Encode(entries, Attribute(submitter, form, "formenctype", "enctype"), encoding)),
            "http" or "https" or "file" or "data" when !post => new FormNavigation(BuildGetUrl(action, HtmlFormControls.ToNameValuePairs(entries), encoding), null),
            _ => null,
        };
    }

    public static string SubmissionEncoding(Element form)
    {
        if (!form.HasAttribute("accept-charset"))
        {
            return WhatwgEncoder.OutputEncoding(form.OwnerDocument?.CharacterSet ?? WhatwgEncodingLabels.Canonical.Utf8);
        }

        foreach (var label in form.TokenListFor("accept-charset"))
        {
            if (WhatwgEncodingLabels.TryGetCanonicalName(label) is { } name)
            {
                return WhatwgEncoder.OutputEncoding(name);
            }
        }

        return WhatwgEncodingLabels.Canonical.Utf8;
    }

    private static string? Attribute(Element submitter, Element form, string submitterName, string formName) =>
        !ReferenceEquals(submitter, form) && submitter.HasAttribute(submitterName)
            ? submitter.GetAttribute(submitterName)
            : form.GetAttribute(formName);

    // HTML "form submission algorithm", the "Submit as entity body" steps. An unknown enctype is urlencoded.
    private static FormPostBody Encode(IReadOnlyList<FormDataEntry> formData, string? enctype, string encoding)
    {
        var entries = HtmlFormControls.ToNameValuePairs(formData);
        switch (enctype?.Trim().ToLowerInvariant())
        {
            case MultipartType:
                var body = WebFormFile.ToFormData(formData).SerializeMultipart(encoding, out var contentType);
                return new FormPostBody(entries, body, contentType);
            case PlainTextType:
                var text = new System.Text.StringBuilder();
                foreach (var entry in entries)
                {
                    text.Append(entry.Name).Append('=').Append(entry.Value).Append("\r\n");
                }

                return new FormPostBody(entries, WhatwgEncoder.Encode(text.ToString(), encoding), PlainTextType);
            default:
                return new FormPostBody(entries, UrlEncodeBytes(entries, encoding), UrlEncodedType);
        }
    }

    private static string BuildGetUrl(Url.Url action, IReadOnlyList<FormEntry> entries, string encoding)
    {
        if (encoding != WhatwgEncodingLabels.Canonical.Utf8)
        {
            return (action with { Query = UrlEncodeLegacy(entries, encoding) }).ToString();
        }

        using var builder = new UrlStringBuilder(stackalloc char[512]);
        builder.AppendUrl(action, includeQuery: false, includeFragment: false);
        builder.AppendLiteral('?');
        foreach (var entry in entries)
        {
            builder.AppendFormField(entry.Name, entry.Value);
        }

        if (action.Fragment is not null)
        {
            builder.AppendLiteral('#');
            builder.AppendLiteral(action.Fragment);
        }

        return builder.WrittenSpan.ToString();
    }

    private static byte[] UrlEncodeBytes(IReadOnlyList<FormEntry> entries, string encoding)
    {
        if (encoding != WhatwgEncodingLabels.Canonical.Utf8)
        {
            return System.Text.Encoding.ASCII.GetBytes(UrlEncodeLegacy(entries, encoding));
        }

        using var builder = new UrlStringBuilder(stackalloc char[512]);
        foreach (var entry in entries)
        {
            builder.AppendFormField(entry.Name, entry.Value);
        }

        return builder.ToAsciiBytes();
    }

    private static string UrlEncodeLegacy(IReadOnlyList<FormEntry> entries, string encoding)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var entry in entries)
        {
            if (builder.Length > 0)
            {
                builder.Append('&');
            }

            AppendEncoded(builder, entry.Name, encoding);
            builder.Append('=');
            AppendEncoded(builder, entry.Value, encoding);
        }

        return builder.ToString();
    }

    private static void AppendEncoded(System.Text.StringBuilder builder, string value, string encoding)
    {
        const string hex = "0123456789ABCDEF";
        foreach (var octet in WhatwgEncoder.Encode(value, encoding))
        {
            var c = (char)octet;
            if (c == ' ')
            {
                builder.Append('+');
            }
            else if (char.IsAsciiLetterOrDigit(c) || c is '*' or '-' or '.' or '_')
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('%').Append(hex[octet >> 4]).Append(hex[octet & 15]);
            }
        }
    }
}
