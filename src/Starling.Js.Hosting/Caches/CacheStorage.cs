// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Text;
using Starling.Net.Http;

namespace Starling.Js.Hosting.Caches;

/// <summary>The Cache API storage of one host: one name to cache map for each
/// storage key, kept in memory for the life of the host. Every window with the
/// same key shares one map, and no window reaches the map of another key.</summary>
public sealed class CacheStorageShed
{
    private readonly ConcurrentDictionary<StorageKey, CacheNameMap> _maps = new();

    /// <summary>The name to cache map of <paramref name="key"/>.</summary>
    public CacheNameMap ForKey(StorageKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _maps.GetOrAdd(key, static _ => new CacheNameMap());
    }
}

/// <summary>Service Workers "name to cache map": the caches of one storage key,
/// in the order they were created. Members are safe to call from any thread.</summary>
public sealed class CacheNameMap
{
    private readonly Lock _lock = new();
    private readonly OrderedDictionary<string, RequestResponseList> _caches = new(StringComparer.Ordinal);

    public bool Has(string cacheName)
    {
        lock (_lock)
        {
            return _caches.ContainsKey(cacheName);
        }
    }

    /// <summary>The cache named <paramref name="cacheName"/>; null when there is none.</summary>
    public RequestResponseList? Find(string cacheName)
    {
        lock (_lock)
        {
            return _caches.TryGetValue(cacheName, out var cache) ? cache : null;
        }
    }

    /// <summary>The cache named <paramref name="cacheName"/>, created empty when there is none.</summary>
    public RequestResponseList Open(string cacheName)
    {
        lock (_lock)
        {
            if (!_caches.TryGetValue(cacheName, out var cache))
            {
                cache = new RequestResponseList();
                _caches.Add(cacheName, cache);
            }

            return cache;
        }
    }

    /// <summary>Removes the cache from the map. A <c>Cache</c> object that
    /// already holds it keeps working on it. Returns false when there was none.</summary>
    public bool Delete(string cacheName)
    {
        lock (_lock)
        {
            return _caches.Remove(cacheName);
        }
    }

    /// <summary>The cache names in creation order.</summary>
    public IReadOnlyList<string> Names()
    {
        lock (_lock)
        {
            return [.. _caches.Keys];
        }
    }

    /// <summary>The caches in creation order.</summary>
    public IReadOnlyList<RequestResponseList> Caches()
    {
        lock (_lock)
        {
            return [.. _caches.Values];
        }
    }
}

/// <summary>The <c>CacheQueryOptions</c> dictionary.</summary>
public readonly record struct CacheQueryOptions(bool IgnoreSearch, bool IgnoreMethod, bool IgnoreVary);

/// <summary>A stored response and its whole body; a null body is a null body.</summary>
public sealed record CachedResponse(FetchResponse Response, ReadOnlyMemory<byte>? Body);

/// <summary>One request and response pair of a cache. Both have immutable headers
/// that no script object shares.</summary>
public sealed class CacheItem
{
    private CacheItem(FetchRequest request, CachedResponse response)
    {
        Request = request;
        Response = response;
    }

    public FetchRequest Request { get; }

    public CachedResponse Response { get; }

    /// <summary>A pair that owns copies of the request and of the response
    /// headers, so later changes through script objects do not reach it.</summary>
    public static CacheItem Of(FetchRequest request, FetchResponse response, ReadOnlyMemory<byte>? body)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        return new CacheItem(CopyOf(request), new CachedResponse(CopyOf(response), body));
    }

    /// <summary>A new request with this item's state and a copy of its headers,
    /// for a script object. The copy's headers are immutable.</summary>
    public static FetchRequest CopyOf(FetchRequest request) => new()
    {
        Method = request.Method,
        ParsedUrl = request.ParsedUrl,
        Headers = ImmutableCopy(request.Headers),
        ReferrerValue = request.ReferrerValue,
        ReferrerPolicy = request.ReferrerPolicy,
        Mode = request.Mode,
        Destination = request.Destination,
        Credentials = request.Credentials,
        Cache = request.Cache,
        Redirect = request.Redirect,
        Integrity = request.Integrity,
        Keepalive = request.Keepalive,
    };

    /// <summary>A new response with this item's state and a copy of its headers,
    /// for a script object. The copy's headers are immutable.</summary>
    public static FetchResponse CopyOf(FetchResponse response) => new()
    {
        Type = response.Type,
        Status = response.Status,
        StatusText = response.StatusText,
        Headers = ImmutableCopy(response.Headers),
        UrlList = response.UrlList,
        Opaque = response.Opaque,
    };

    private static HttpHeaders ImmutableCopy(HttpHeaders headers)
    {
        var copy = headers.Clone();
        copy.Guard = HeadersGuard.Immutable;
        return copy;
    }
}

/// <summary>A cache operation of Service Workers "Batch Cache Operations".</summary>
public abstract record CacheOperation
{
    private CacheOperation()
    {
    }

    /// <summary>Removes the items that match <paramref name="Request"/>.</summary>
    public sealed record Delete(FetchRequest Request, CacheQueryOptions Options) : CacheOperation;

    /// <summary>Replaces the items that match the item's request with the item.</summary>
    public sealed record Put(CacheItem Item) : CacheOperation;
}

/// <summary>The outcome of a batch of cache operations.</summary>
public abstract record CacheBatchResult
{
    private CacheBatchResult()
    {
    }

    /// <summary>The batch changed the cache. <paramref name="Removed"/> holds the
    /// items that the operations matched, in operation order.</summary>
    public sealed record Committed(IReadOnlyList<CacheItem> Removed) : CacheBatchResult;

    /// <summary>A put stores a request that is not an HTTP(S) <c>GET</c>. The cache is unchanged.</summary>
    public sealed record NotStorable : CacheBatchResult;

    /// <summary>An operation matches an item that an earlier put of the same
    /// batch added. The cache is unchanged.</summary>
    public sealed record DuplicateRequest : CacheBatchResult;
}

/// <summary>Service Workers "request response list": the items of one cache.
/// Members are safe to call from any thread.</summary>
public sealed class RequestResponseList
{
    private readonly Lock _lock = new();
    private readonly List<CacheItem> _items = [];

    /// <summary>Every item, oldest first.</summary>
    public IReadOnlyList<CacheItem> Items()
    {
        lock (_lock)
        {
            return [.. _items];
        }
    }

    /// <summary>Service Workers "Query Cache": the items that match <paramref name="query"/>, oldest first.</summary>
    public IReadOnlyList<CacheItem> Query(FetchRequest query, CacheQueryOptions options)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_lock)
        {
            return QueryLocked(_items, query, options);
        }
    }

    /// <summary>Service Workers "Batch Cache Operations": applies every operation,
    /// or none of them when one fails.</summary>
    public CacheBatchResult Batch(IReadOnlyList<CacheOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        lock (_lock)
        {
            var backup = _items.ToArray();
            var added = new List<CacheItem>();
            var removed = new List<CacheItem>();
            foreach (var operation in operations)
            {
                var (request, options) = operation switch
                {
                    CacheOperation.Delete delete => (delete.Request, delete.Options),
                    CacheOperation.Put put => (put.Item.Request, default(CacheQueryOptions)),
                    _ => throw new InvalidOperationException("Unknown cache operation."),
                };
                if (QueryLocked(added, request, options).Count > 0)
                {
                    return Restore(backup, new CacheBatchResult.DuplicateRequest());
                }

                if (operation is CacheOperation.Put { Item: var item } && !IsStorable(item.Request))
                {
                    return Restore(backup, new CacheBatchResult.NotStorable());
                }

                var matched = QueryLocked(_items, request, options);
                foreach (var match in matched)
                {
                    _items.Remove(match);
                }

                removed.AddRange(matched);
                if (operation is CacheOperation.Put { Item: var stored })
                {
                    _items.Add(stored);
                    added.Add(stored);
                }
            }

            return new CacheBatchResult.Committed(removed);
        }
    }

    /// <summary>A request that a put may store: an HTTP(S) <c>GET</c>.</summary>
    public static bool IsStorable(FetchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return (request.ParsedUrl.IsHttp || request.ParsedUrl.IsHttps) && request.Method == "GET";
    }

    /// <summary>Whether the <c>Vary</c> header of a response's internal response lists <c>*</c>.</summary>
    public static bool VariesOnEverything(FetchResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return CombinedValue(response.Opaque?.Headers ?? response.Headers, "Vary") is { } vary && GetDecodeSplit(vary).Contains("*");
    }

    private CacheBatchResult Restore(CacheItem[] backup, CacheBatchResult result)
    {
        _items.Clear();
        _items.AddRange(backup);
        return result;
    }

    private static List<CacheItem> QueryLocked(List<CacheItem> items, FetchRequest query, CacheQueryOptions options)
    {
        var matches = new List<CacheItem>();
        foreach (var item in items)
        {
            if (Matches(query, item, options))
            {
                matches.Add(item);
            }
        }

        return matches;
    }

    // Service Workers "Request Matches Cached Item".
    private static bool Matches(FetchRequest query, CacheItem item, CacheQueryOptions options)
    {
        if (!options.IgnoreMethod && query.Method != "GET")
        {
            return false;
        }

        var queryUrl = query.ParsedUrl with { Fragment = null };
        var cachedUrl = item.Request.ParsedUrl with { Fragment = null };
        if (options.IgnoreSearch)
        {
            queryUrl = queryUrl with { Query = null };
            cachedUrl = cachedUrl with { Query = null };
        }

        if (!string.Equals(queryUrl.ToString(), cachedUrl.ToString(), StringComparison.Ordinal))
        {
            return false;
        }

        if (options.IgnoreVary || CombinedValue(item.Response.Response.Headers, "Vary") is not { } vary)
        {
            return true;
        }

        foreach (var fieldName in GetDecodeSplit(vary))
        {
            if (fieldName == "*")
            {
                return false;
            }

            if (!string.Equals(CombinedValue(query.Headers, fieldName), CombinedValue(item.Request.Headers, fieldName), StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    // Fetch "get" a header: the values of every field with the name, joined
    // with ", ". A name that is not a valid header name has no fields.
    private static string? CombinedValue(HttpHeaders headers, string name)
    {
        var values = headers.GetAll(name);
        return values.Count == 0 ? null : string.Join(", ", values);
    }

    // Fetch "get, decode, and split" over a value that is already decoded.
    private static List<string> GetDecodeSplit(string input)
    {
        var values = new List<string>();
        var position = 0;
        var temporary = new StringBuilder();
        while (true)
        {
            var start = position;
            while (position < input.Length && input[position] is not ('"' or ','))
            {
                position++;
            }

            temporary.Append(input, start, position - start);
            if (position < input.Length && input[position] == '"')
            {
                temporary.Append(QuotedString(input, ref position));
                if (position < input.Length)
                {
                    continue;
                }
            }

            values.Add(temporary.ToString().AsSpan().Trim(" \t").ToString());
            temporary.Clear();
            if (position >= input.Length)
            {
                return values;
            }

            position++;
        }
    }

    // Fetch "collect an HTTP quoted string" with the extract-value flag unset.
    private static ReadOnlySpan<char> QuotedString(string input, ref int position)
    {
        var start = position;
        position++;
        while (true)
        {
            while (position < input.Length && input[position] is not ('"' or '\\'))
            {
                position++;
            }

            if (position >= input.Length)
            {
                break;
            }

            var quoteOrBackslash = input[position];
            position++;
            if (quoteOrBackslash == '\\')
            {
                if (position >= input.Length)
                {
                    break;
                }

                position++;
                continue;
            }

            break;
        }

        return input.AsSpan(start, position - start);
    }
}

/// <summary>The <c>CacheStorage</c> object of one global. A global without a
/// storage key has no map, and every operation fails with a SecurityError.</summary>
public sealed class CacheStorage(CacheNameMap? map)
{
    /// <summary>The map of the global's storage key; null when the global has none.</summary>
    public CacheNameMap? Map { get; } = map;
}

/// <summary>A <c>Cache</c> object: a view of one request response list. It keeps
/// working after <c>caches.delete</c> removes its name.</summary>
public sealed class Cache(RequestResponseList list)
{
    public RequestResponseList List { get; } = list ?? throw new ArgumentNullException(nameof(list));
}
