// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;

namespace Starling.Js.Hosting;

/// <summary>Entries for a single navigable. A fork isolates an uncommitted load from the active document.</summary>
public sealed class SessionHistory
{
    private sealed record Entry(string Url, object DocumentId, SerializedValue State, bool ManualScroll);
    private ImmutableList<Entry> _entries = [];

    public int Index { get; private set; } = -1;
    public int Count => _entries.Count;
    public bool CanGoBack => Index > 0;
    public bool CanGoForward => Index + 1 < Count;
    public string? Current => Index < 0 ? null : _entries[Index].Url;
    public IReadOnlyList<string> Entries => _entries.ConvertAll(e => e.Url);
    public SerializedValue State => _entries[Index].State;
    public bool ManualScrollRestoration
    {
        get => _entries[Index].ManualScroll;
        set => _entries = _entries.SetItem(Index, _entries[Index] with { ManualScroll = value });
    }

    public SessionHistory Fork() => new() { _entries = _entries, Index = Index };

    public string Navigate(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        Append(new Entry(url, new object(), new SerializedValue.Null(), false));
        return url;
    }

    public void Redirect(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        _entries = _entries.SetItem(Index, new Entry(url, new object(), new SerializedValue.Null(), false));
    }

    /// <summary>Resolve a reference against the active entry. An empty reference keeps its URL.</summary>
    public string ResolveUrl(string? reference)
    {
        var current = Reload();
        return !string.IsNullOrEmpty(reference) && Uri.TryCreate(current, UriKind.Absolute, out var baseUri)
            && Uri.TryCreate(baseUri, reference, out var target) ? target.AbsoluteUri : current;
    }

    private bool CanRewriteUrl(string url)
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
        var entry = _entries[Index] with { Url = url, State = state };
        if (replace)
        {
            _entries = _entries.SetItem(Index, entry);
        }
        else
        {
            Append(entry);
        }
        return true;
    }

    private void Append(Entry entry)
    {
        _entries = _entries.RemoveRange(Index + 1, Count - Index - 1).Add(entry);
        Index++;
    }

    /// <summary>Include navigations committed by another load before this new document first painted.</summary>
    public void RebaseNavigation(SessionHistory active)
    {
        var documentId = _entries[Index].DocumentId;
        var firstNewEntry = _entries.FindIndex(e => e.DocumentId == documentId);
        _entries = active._entries.GetRange(0, active.Index + 1).AddRange(_entries.GetRange(firstNewEntry, Count - firstNewEntry));
        Index += active.Index + 1 - firstNewEntry;
    }

    public bool TryTraverseSameDocument(int delta)
    {
        var target = (long)Index + delta;
        if (delta == 0 || target < 0 || target >= Count || _entries[Index].DocumentId != _entries[(int)target].DocumentId)
        {
            return false;
        }
        Index = (int)target;
        return true;
    }

    public string Back() => CanGoBack ? _entries[--Index].Url : throw new InvalidOperationException("No previous entry.");
    public string Forward() => CanGoForward ? _entries[++Index].Url : throw new InvalidOperationException("No next entry.");
    public string Reload() => Current ?? throw new InvalidOperationException("No current entry.");
}

/// <summary>Each new document receives its own history view and its host's storage sheds.</summary>
public sealed class WindowState(WebStorage localStorage, WebStorage sessionStorage, SessionHistory history)
{
    public WebStorage LocalStorage { get; } = localStorage ?? throw new ArgumentNullException(nameof(localStorage));
    public WebStorage SessionStorage { get; } = sessionStorage ?? throw new ArgumentNullException(nameof(sessionStorage));
    public SessionHistory History { get; } = history;
    public string StorageUrl { get; private init; } = history.Reload();

    public WindowState ForFrame(string url)
    {
        var history = new SessionHistory();
        history.Navigate(url);
        return new(LocalStorage, SessionStorage, history) { StorageUrl = url == "about:blank" ? StorageUrl : url };
    }

    public static WindowState Create(string url)
    {
        var history = new SessionHistory();
        history.Navigate(url);
        return new(new(), new(), history);
    }
}
