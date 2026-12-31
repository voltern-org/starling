// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Common;
using Starling.Net.Csp;
using Starling.Net.Http;
using Origin = global::Starling.Url.Origin;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Net.Fetch;

/// <summary>HTML “map of preloaded resources”. One document owns each map.
/// Consumers take the entry once, including an in-progress or failed fetch.</summary>
internal sealed class ResourcePreloads
{
    // Net does not reference the DOM. Both the engine and bindings use the
    // associated Document as the key, never an origin or the HTTP client.
    private static readonly ConditionalWeakTable<object, ResourcePreloads> Documents = new();

    private readonly record struct Key(string Url, RequestDestination Destination, RequestMode Mode,
        RequestCredentials Credentials, Origin Origin, EmbedderPolicy EmbedderPolicy)
    {
        internal Key(NetworkRequest request)
            : this(request.Url.ToString(), request.Metadata.Destination, request.Mode, request.Credentials,
                request.Origin, request.EmbedderPolicy)
        {
        }
    }

    internal sealed record Entry(string Integrity, Task<Result<PreloadedResource, FetchFailure>> Fetch, Timing? Delivery);

    // A parser script or stylesheet can join while the response is in
    // flight. Its blocking state then belongs to the original link entry.
    internal sealed class Timing(Action<ResourceTimingInfo> report)
    {
        public volatile bool Blocking;

        internal void Report(ResourceTimingInfo info) =>
            report(Blocking && !info.RenderBlocking ? info with { RenderBlocking = true } : info);
    }

    private readonly Lock _gate = new();
    private Dictionary<Key, Entry>? _entries;
    private string? _linkHeader;

    // A final navigation response can supply Link fields before the engine
    // creates the fetch client and knows the document's viewport.
    internal static void SetLinkHeader(object document, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            ForDocument(document)._linkHeader = value;
        }
    }

    internal string? TakeLinkHeader() => Interlocked.Exchange(ref _linkHeader, null);

    internal Task? HeaderFetches { get; set; }

    internal static ResourcePreloads ForDocument(object document) => Documents.GetOrCreateValue(document);

    internal static ResourcePreloads? Find(object document) =>
        Documents.TryGetValue(document, out var map) ? map : null;

    internal void Store(NetworkRequest request, Task<Result<PreloadedResource, FetchFailure>> fetch, Timing? delivery)
    {
        lock (_gate)
        {
            (_entries ??= [])[new Key(request)] = new Entry(request.Integrity, fetch, delivery);
        }
    }

    // Fetch §4.1 considers only GET requests with no author-supplied
    // headers. An internal range fetch needs an actual partial response.
    internal Entry? Take(NetworkRequest request)
    {
        if (Volatile.Read(ref _entries) is null || request.Method != "GET" || request.Body is not null
            || request.Mode is not (RequestMode.Cors or RequestMode.NoCors or RequestMode.SameOrigin)
            || !request.Url.IsHttp && !request.Url.IsHttps
            || request.UnsafeRequest && request.Headers.Count != 0 || request.Headers.Contains("Range")
            || request.Redirect != RequestRedirect.Follow || request.TopLevelSite is not null)
        {
            return null;
        }

        var key = new Key(request);
        lock (_gate)
        {
            if (_entries is null || !_entries.TryGetValue(key, out var entry)
                || !Integrity.MetadataMatches(request.Integrity, entry.Integrity))
            {
                return null;
            }

            _entries.Remove(key);
            if (request.Timing.RenderBlocking && entry.Delivery is { } delivery)
            {
                delivery.Blocking = true;
            }
            if (_entries.Count == 0)
            {
                _entries = null;
            }

            return entry;
        }
    }
}

// Keep response data only. Do not retain the stream, HTTP connection, or
// transfer timing object until a consumer arrives.
internal sealed record PreloadedResource(ResponseType Type, int Status, string StatusText,
    HttpHeaders Headers, IReadOnlyList<StarlingUrl> Urls, StarlingUrl InternalUrl, byte[]? Body,
    OpaqueResponseInternals? Opaque);
