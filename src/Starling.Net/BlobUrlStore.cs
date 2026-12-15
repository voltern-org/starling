// SPDX-License-Identifier: Apache-2.0
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net;

/// <summary>A blob URL entry: the blob and the origin of the environment that created it.</summary>
public sealed record BlobUrlEntry(WebBlob Blob, Origin Origin);

/// <summary>File API blob URL store (<see href="https://w3c.github.io/FileAPI/#BlobURLStore"/>)
/// for one browsing session. Page scripts add and revoke entries on their
/// thread. Resource loaders resolve them from the thread pool.</summary>
public sealed class BlobUrlStore
{
    private readonly Lock _lock = new();
    // The object of an entry is a BlobUrlEntry or a MediaSourceEntry.
    private readonly Dictionary<string, (object Entry, Origin Origin, object Owner)> _entries = new(StringComparer.Ordinal);

    /// <summary>"add an entry": returns a new <c>blob:</c> URL for
    /// <paramref name="blob"/>. <paramref name="owner"/> is the page
    /// environment that <see cref="RevokeAll"/> later clears.</summary>
    public string Add(WebBlob blob, Origin origin, object owner)
    {
        ArgumentNullException.ThrowIfNull(blob);
        return AddEntry(new BlobUrlEntry(blob, origin), origin, owner);
    }

    /// <summary>"add an entry" for a Media Source Extensions <c>MediaSource</c>, which this layer does not know.
    /// Fetching the URL gives a network error; only a media element resolves it, through
    /// <see cref="ResolveMediaSource"/>.</summary>
    public string AddMediaSource(object source, Origin origin, object owner)
    {
        ArgumentNullException.ThrowIfNull(source);
        return AddEntry(new MediaSourceEntry(source), origin, owner);
    }

    /// <summary>"resolve a blob URL": the entry for <paramref name="url"/>
    /// without its fragment, or null when there is none.</summary>
    public BlobUrlEntry? Resolve(StarlingUrl url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return Find(url) as BlobUrlEntry;
    }

    /// <summary>The <c>MediaSource</c> that <paramref name="url"/> without its fragment names, or null.</summary>
    public object? ResolveMediaSource(StarlingUrl url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return Find(url) is MediaSourceEntry entry ? entry.Source : null;
    }

    /// <summary><c>URL.revokeObjectURL</c>: removes the entry when the URL
    /// names one that a page of <paramref name="origin"/> created. Other
    /// input is ignored.</summary>
    public void Revoke(string url, Origin origin)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (UrlParser.Parse(url) is not { IsOk: true } parsed || parsed.Value.Scheme != "blob")
        {
            return;
        }

        lock (_lock)
        {
            if (_entries.TryGetValue(url, out var found) && found.Origin == origin)
            {
                _entries.Remove(url);
            }
        }
    }

    /// <summary>Removes every entry that <paramref name="owner"/> added, as
    /// when its page is unloaded.</summary>
    public void RevokeAll(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_lock)
        {
            foreach (var (key, value) in _entries)
            {
                if (ReferenceEquals(value.Owner, owner))
                {
                    _entries.Remove(key);
                }
            }
        }
    }

    private string AddEntry(object entry, Origin origin, object owner)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(owner);
        string url = $"blob:{origin.Serialize()}/{Guid.NewGuid():D}";
        lock (_lock)
        {
            _entries.Add(url, (entry, origin, owner));
        }

        return url;
    }

    private object? Find(StarlingUrl url)
    {
        if (url.Scheme != "blob")
        {
            return null;
        }

        string key = (url with { Fragment = null }).ToString();
        lock (_lock)
        {
            return _entries.TryGetValue(key, out var found) ? found.Entry : null;
        }
    }

    private sealed record MediaSourceEntry(object Source);
}
