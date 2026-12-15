// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Bindings.Streams;
using Starling.Js.Hosting;
using Starling.Js.Hosting.Caches;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Fetch;
using Starling.Net.Http;

namespace Starling.Bindings;

/// <summary>The window member of the Cache API.</summary>
internal sealed record CachesWindow(CacheStorage Caches);

/// <summary>The <c>Cache</c> and <c>CacheStorage</c> methods of Service Workers §5.4 and §5.5.
/// Each method runs its storage steps at once and settles its promise from them.</summary>
internal static partial class CachesBindings
{
    private static readonly ConditionalWeakTable<JsRealm, CacheStorage> WindowStorages = [];

    /// <summary>Installs the interfaces and <c>window.caches</c> on a window realm.
    /// <paramref name="map"/> is the map of the window's storage key; null when it has none.</summary>
    internal static void InstallWindowCaches(JsRealm realm, JsObject global, CacheNameMap? map)
    {
        Install(realm);
        var storage = new CacheStorage(map);
        WindowStorages.AddOrUpdate(realm, storage);
        InstallWindow(realm, global, new CachesWindow(storage));
    }

    /// <summary>The cache map of a window realm, which the window's dedicated workers
    /// share. Null when the window has no storage key.</summary>
    internal static CacheNameMap? WindowMap(JsRealm realm) =>
        WindowStorages.TryGetValue(realm, out var storage) ? storage.Map : null;

    /// <summary>A converted <c>RequestInfo</c>: a <c>Request</c> object's request, or a URL string.</summary>
    private abstract record RequestInfo
    {
        private RequestInfo()
        {
        }

        public sealed record Object(FetchRequest Request) : RequestInfo;

        public sealed record Text(string Url) : RequestInfo;
    }

    private static RequestInfo ToRequestInfo(JsRealm realm, JsValue value) =>
        IdlInterfaces.Unwrap<FetchRequest>(value) is { } request
            ? new RequestInfo.Object(request)
            : new RequestInfo.Text(IdlMarshal.ToUsvString(realm, value));

    // The request of a Request object, or the request of new Request(url).
    private static FetchRequest RequestOf(JsRealm realm, RequestInfo info) => info switch
    {
        RequestInfo.Object o => o.Request,
        RequestInfo.Text t => WebFetchBindings.CreateRequest(realm, JsValue.String(t.Url), JsValue.Undefined, FetchBinding.ClientDocument(realm)),
        _ => throw new InvalidOperationException("Unknown RequestInfo."),
    };

    // Web IDL reads dictionary members in lexicographic order, inherited members first.
    private static CacheQueryOptions ReadQueryOptions(JsRealm realm, JsObject? dictionary) => new(
        IgnoreMethod: JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "ignoreMethod")),
        IgnoreSearch: JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "ignoreSearch")),
        IgnoreVary: JsValue.ToBoolean(IdlMarshal.DictionaryMember(realm, dictionary, "ignoreVary")));

    private static CacheQueryOptions ToQueryOptions(JsRealm realm, JsValue value) =>
        ReadQueryOptions(realm, IdlMarshal.ToDictionary(realm, value, "CacheQueryOptions"));

    private static JsValue ResponseObject(JsRealm realm, CachedResponse cached)
    {
        var response = CacheItem.CopyOf(cached.Response);
        if (cached.Body is { } body)
        {
            FetchBodies.Set(response, FetchBody.FromBytes(body));
        }

        return IdlInterfaces.Wrap(realm, response);
    }

    private static JsValue Rejected(JsRealm realm, JsValue reason)
    {
        var promise = StreamPromises.New(realm);
        StreamPromises.Reject(realm, promise, reason);
        return JsValue.Object(promise);
    }

    // §5.4.1 match(request, options).
    private static partial JsValue CacheMatch(JsRealm realm, Cache self, JsValue[] args)
    {
        var info = ToRequestInfo(realm, args[0]);
        var options = ToQueryOptions(realm, IdlMarshal.Argument(args, 1));
        return Match(realm, self.List, info, options);
    }

    private static JsValue Match(JsRealm realm, RequestResponseList list, RequestInfo info, CacheQueryOptions options) =>
        MatchAll(realm, list, info, options) is [var first, ..] ? ResponseObject(realm, first.Response) : JsValue.Undefined;

    // §5.4.2 matchAll(request, options). The whole call rejects when the global, under
    // its own embedder policy, may not use one of the opaque responses.
    private static List<CacheItem> MatchAll(JsRealm realm, RequestResponseList list, RequestInfo? info, CacheQueryOptions options)
    {
        var items = MatchingItems(realm, list, info, options);
        var document = FetchBinding.ClientDocument(realm);
        var origin = EnvironmentOrigins.Of(realm, document);
        var policy = DocumentEmbedderPolicies.Of(document);
        foreach (var item in items)
        {
            if (item.Response.Response.Opaque is { UrlList: [.., var url] } opaque
                && !StarlingHttpClient.AllowsResource(origin, url, opaque.Headers, policy, opaque.RequestIncludesCredentials))
            {
                throw new JsThrow(realm.NewTypeError(
                    $"The Cross-Origin-Resource-Policy of the cached response for {item.Request.Url} blocks this global."));
            }
        }

        return items;
    }

    // The items that match, or every item for no request. keys() uses them as they
    // are, because it returns only requests and so runs no resource policy check.
    private static List<CacheItem> MatchingItems(JsRealm realm, RequestResponseList list, RequestInfo? info, CacheQueryOptions options)
    {
        if (info is null)
        {
            return [.. list.Items()];
        }

        if (info is RequestInfo.Object { Request.Method: not "GET" } && !options.IgnoreMethod)
        {
            return [];
        }

        return [.. list.Query(RequestOf(realm, info), options)];
    }

    private static partial JsValue CacheMatchAll(JsRealm realm, Cache self, JsValue[] args)
    {
        var request = IdlMarshal.Argument(args, 0);
        var info = request.IsUndefined ? null : ToRequestInfo(realm, request);
        var options = ToQueryOptions(realm, IdlMarshal.Argument(args, 1));
        var responses = new List<JsValue>();
        foreach (var item in MatchAll(realm, self.List, info, options))
        {
            responses.Add(ResponseObject(realm, item.Response));
        }

        return IdlMarshal.FrozenArray(realm, responses);
    }

    // §5.4.7 keys(request, options).
    private static partial JsValue CacheKeys(JsRealm realm, Cache self, JsValue[] args)
    {
        var request = IdlMarshal.Argument(args, 0);
        var info = request.IsUndefined ? null : ToRequestInfo(realm, request);
        var options = ToQueryOptions(realm, IdlMarshal.Argument(args, 1));
        var requests = new List<JsValue>();
        foreach (var item in MatchingItems(realm, self.List, info, options))
        {
            requests.Add(WebFetchBindings.WrapRequest(realm, CacheItem.CopyOf(item.Request), AbortSignalObject.Create(realm)));
        }

        return IdlMarshal.FrozenArray(realm, requests);
    }

    // §5.4.6 delete(request, options).
    private static partial JsValue CacheDelete(JsRealm realm, Cache self, JsValue[] args)
    {
        var info = ToRequestInfo(realm, args[0]);
        var options = ToQueryOptions(realm, IdlMarshal.Argument(args, 1));
        if (info is RequestInfo.Object { Request.Method: not "GET" } && !options.IgnoreMethod)
        {
            return JsValue.Boolean(false);
        }

        var result = self.List.Batch([new CacheOperation.Delete(RequestOf(realm, info), options)]);
        return JsValue.Boolean(result is CacheBatchResult.Committed { Removed.Count: > 0 });
    }

    // §5.4.5 put(request, response).
    private static partial JsValue CachePut(JsRealm realm, Cache self, JsValue[] args)
    {
        var info = ToRequestInfo(realm, args[0]);
        var response = IdlInterfaces.Unwrap<FetchResponse>(args[1])
            ?? throw new JsThrow(realm.NewTypeError("Failed to execute 'put' on 'Cache': parameter 2 is not of type 'Response'."));
        var request = RequestOf(realm, info);
        if (!RequestResponseList.IsStorable(request))
        {
            throw new JsThrow(realm.NewTypeError($"Cache.put cannot store a {request.Method} request for {request.Url}."));
        }

        // The checks read the internal response, which an opaque response hides from script.
        if ((response.Opaque?.Status ?? response.Status) == 206)
        {
            throw new JsThrow(realm.NewTypeError("Cache.put cannot store a partial (206) response."));
        }

        if (RequestResponseList.VariesOnEverything(response))
        {
            throw new JsThrow(realm.NewTypeError("Cache.put cannot store a response with 'Vary: *'."));
        }

        if (FetchBodies.Of(response) is { Unusable: true })
        {
            throw new JsThrow(realm.NewTypeError("Cache.put cannot store a response whose body is already used."));
        }

        if (response.Opaque is { } opaque)
        {
            return JsValue.Object(StreamPromises.Transform(realm, InternalBody(realm, opaque), _ =>
            {
                Commit(realm, self.List, [new CacheOperation.Put(CacheItem.Of(request, response, null))]);
                return JsValue.Undefined;
            }));
        }

        var hasBody = FetchBodies.Of(response) is not null;
        return JsValue.Object(FetchBodies.Consume(realm, response, bytes =>
        {
            ReadOnlyMemory<byte>? body = hasBody ? bytes.Span.ToArray() : (ReadOnlyMemory<byte>?)null;
            Commit(realm, self.List, [new CacheOperation.Put(CacheItem.Of(request, response, body))]);
            return JsValue.Undefined;
        }));
    }

    // Fulfills once the fetch has read the whole internal body of an opaque response,
    // which may still arrive after the fetch settled. Rejects when the fetch dropped it.
    private static JsPromise InternalBody(JsRealm realm, OpaqueResponseInternals opaque)
    {
        var promise = StreamPromises.New(realm);
        void Settle()
        {
            if (opaque.Body.Result is OpaqueBody.NotKept)
            {
                StreamPromises.Reject(realm, promise,
                    realm.NewTypeError("Cache.put cannot store an opaque response whose body the fetch did not keep."));
            }
            else
            {
                StreamPromises.Resolve(realm, promise, JsValue.Undefined);
            }
        }

        if (opaque.Body.IsCompleted)
        {
            Settle();
        }
        else
        {
            var runtime = realm.OwnerRuntime!;
            _ = opaque.Body.ContinueWith(_ => WindowEventLoop.Post(realm, () => runtime.WithActiveVm(Settle)),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        return promise;
    }

    private static void Commit(JsRealm realm, RequestResponseList list, IReadOnlyList<CacheOperation> operations)
    {
        switch (list.Batch(operations))
        {
            case CacheBatchResult.Committed:
                return;
            case CacheBatchResult.NotStorable:
                throw new JsThrow(realm.NewTypeError("A cache can store only HTTP(S) GET requests."));
            case CacheBatchResult.DuplicateRequest:
                throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The batch stores two responses for one request.");
            default:
                throw new InvalidOperationException("Unknown cache batch result.");
        }
    }

    // §5.4.3 add(request).
    private static partial JsValue CacheAdd(JsRealm realm, Cache self, JsValue[] args) =>
        AddAll(realm, self.List, [ToRequestInfo(realm, args[0])]);

    // §5.4.4 addAll(requests).
    private static partial JsValue CacheAddAll(JsRealm realm, Cache self, JsValue[] args) =>
        AddAll(realm, self.List, IdlMarshal.ToSequence(realm, args[0], value => ToRequestInfo(realm, value)));

    private static JsValue AddAll(JsRealm realm, RequestResponseList list, IReadOnlyList<RequestInfo> infos)
    {
        var requests = new List<FetchRequest>(infos.Count);
        foreach (var info in infos)
        {
            var request = RequestOf(realm, info);
            if (!RequestResponseList.IsStorable(request))
            {
                return Rejected(realm, realm.NewTypeError($"Cache.addAll cannot store a {request.Method} request for {request.Url}."));
            }

            requests.Add(request);
        }

        var promise = StreamPromises.New(realm);
        if (requests.Count == 0)
        {
            Settle(realm, promise, () => Commit(realm, list, []));
            return JsValue.Object(promise);
        }

        var items = new CacheItem?[requests.Count];
        var remaining = requests.Count;
        var failed = false;

        // One failure terminates every fetch still running, and its connection closes.
        var fetches = AbortSignalObject.Create(realm);
        void Fail(JsValue reason)
        {
            if (!failed)
            {
                failed = true;
                StreamPromises.Reject(realm, promise, reason);
                fetches.SignalAbort(realm, JsValue.Undefined);
            }
        }

        for (var i = 0; i < requests.Count; i++)
        {
            var index = i;
            var request = requests[i];
            var fetched = FetchBinding.Fetch(realm, WebFetchBindings.WrapRequest(realm, CacheItem.CopyOf(request), fetches));
            StreamPromises.Upon(realm, fetched, value =>
            {
                if (failed)
                {
                    return;
                }

                var response = IdlInterfaces.Unwrap<FetchResponse>(value)!;
                if (response.Type == Net.Fetch.ResponseType.Error || !response.Ok || response.Status == 206)
                {
                    Fail(realm.NewTypeError($"Cache.addAll got status {response.Status} for {request.Url}."));
                    return;
                }

                if (RequestResponseList.VariesOnEverything(response))
                {
                    Fail(realm.NewTypeError($"Cache.addAll got 'Vary: *' for {request.Url}."));
                    return;
                }

                var hasBody = FetchBodies.Of(response) is not null;
                var read = FetchBodies.Consume(realm, response, bytes =>
                {
                    items[index] = CacheItem.Of(request, response, hasBody ? bytes.Span.ToArray() : (ReadOnlyMemory<byte>?)null);
                    return JsValue.Undefined;
                });
                StreamPromises.Upon(realm, read, _ =>
                {
                    if (failed || --remaining > 0)
                    {
                        return;
                    }

                    var operations = new List<CacheOperation>(items.Length);
                    foreach (var item in items)
                    {
                        operations.Add(new CacheOperation.Put(item!));
                    }

                    Settle(realm, promise, () => Commit(realm, list, operations));
                }, Fail);
            }, Fail);
        }

        return JsValue.Object(promise);
    }

    private static void Settle(JsRealm realm, JsPromise promise, Action run)
    {
        try
        {
            run();
            StreamPromises.Resolve(realm, promise, JsValue.Undefined);
        }
        catch (JsThrow ex)
        {
            StreamPromises.Reject(realm, promise, ex.Value);
        }
    }

    // A global without a storage key cannot obtain a storage bottle map.
    private static CacheNameMap MapOf(JsRealm realm, CacheStorage self) =>
        self.Map ?? throw DomExceptionBinding.Throw(realm, "SecurityError", "This origin has no cache storage.");

    // §5.5.1 match(request, options).
    private static partial JsValue CacheStorageMatch(JsRealm realm, CacheStorage self, JsValue[] args)
    {
        var info = ToRequestInfo(realm, args[0]);
        var dictionary = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "MultiCacheQueryOptions");
        var options = ReadQueryOptions(realm, dictionary);
        var cacheNameValue = IdlMarshal.DictionaryMember(realm, dictionary, "cacheName");
        var cacheName = cacheNameValue.IsUndefined ? null : IdlMarshal.ToDomString(realm, cacheNameValue);
        var map = MapOf(realm, self);
        if (cacheName is not null)
        {
            return map.Find(cacheName) is { } named ? Match(realm, named, info, options) : JsValue.Undefined;
        }

        foreach (var cache in map.Caches())
        {
            var response = Match(realm, cache, info, options);
            if (!response.IsUndefined)
            {
                return response;
            }
        }

        return JsValue.Undefined;
    }

    // §5.5.2 has(cacheName).
    private static partial JsValue CacheStorageHas(JsRealm realm, CacheStorage self, JsObject wrapper, string cacheName) =>
        JsValue.Boolean(MapOf(realm, self).Has(cacheName));

    // §5.5.3 open(cacheName): a new Cache object on each call.
    private static partial JsValue CacheStorageOpen(JsRealm realm, CacheStorage self, JsObject wrapper, string cacheName) =>
        IdlInterfaces.Wrap(realm, new Cache(MapOf(realm, self).Open(cacheName)));

    // §5.5.4 delete(cacheName).
    private static partial JsValue CacheStorageDelete(JsRealm realm, CacheStorage self, JsObject wrapper, string cacheName) =>
        JsValue.Boolean(MapOf(realm, self).Delete(cacheName));

    // §5.5.5 keys().
    private static partial JsValue CacheStorageKeys(JsRealm realm, CacheStorage self, JsObject wrapper)
    {
        var names = new List<JsValue>();
        foreach (var name in MapOf(realm, self).Names())
        {
            names.Add(JsValue.String(name));
        }

        return NodeBindings.MakeArray(realm, names);
    }
}
