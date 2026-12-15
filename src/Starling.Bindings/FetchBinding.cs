// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Text;
using Starling.Bindings.Streams;
using Starling.Common;
using Starling.Dom;
using Starling.Js.Runtime;
using Starling.Net.Csp;
using Starling.Net;
using Starling.Net.Fetch;
using Starling.Net.Http;

namespace Starling.Bindings;

/// <summary>
/// Installs the Fetch Standard's <c>fetch()</c>, <c>Headers</c>, <c>Request</c>
/// and <c>Response</c> against a <see cref="StarlingHttpClient"/>.
/// </summary>
/// <remarks>
/// The network work runs on the thread pool. Its results reach script through
/// <see cref="JsRealm.Microtasks"/>, which is thread-safe; the host pumps it.
/// </remarks>
public static class FetchBinding
{
    private static readonly ConditionalWeakTable<JsRuntime, PendingFetchCounter> PendingFetches = new();

    // The subset of PendingFetches that delays the document's load event: frame document loads and font loads.
    // Fetch, XMLHttpRequest, sockets, event streams and workers do not, as in HTML.
    private static readonly ConditionalWeakTable<JsRuntime, PendingFetchCounter> PendingLoadWork = new();
    private static readonly ConditionalWeakTable<JsRealm, Document> ClientDocuments = new();
    private static readonly ConditionalWeakTable<JsRealm, KeepaliveGroup> KeepaliveGroups = new();
    private static readonly ConditionalWeakTable<JsRealm, Func<JsValue, JsPromise>> Fetchers = new();

    /// <summary>Runs the realm's keepalive fetches in <paramref name="group"/>, so they outlive its document.
    /// With a null group, a keepalive fetch ends with the document like any other.</summary>
    internal static void UseKeepaliveGroup(JsRealm realm, KeepaliveGroup? group)
    {
        if (group is not null)
        {
            KeepaliveGroups.AddOrUpdate(realm, group);
        }
    }

    /// <summary>Install fetch, Headers, Request and Response. Idempotent per realm.</summary>
    public static void Install(JsRuntime runtime, StarlingHttpClient client, Document document)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(document);

        var realm = runtime.Realm;
        if (realm.HeadersConstructor is not null)
        {
            return;
        }

        ClientDocuments.AddOrUpdate(realm, document);
        HeadersBindings.Install(realm);
        realm.HeadersConstructor = realm.GlobalObject.Get("Headers").AsObject;
        realm.HeadersPrototype = realm.HeadersConstructor.Get("prototype").AsObject;
        WebFetchBindings.Install(realm);
        realm.RequestConstructor = realm.GlobalObject.Get("Request").AsObject;
        realm.RequestPrototype = realm.RequestConstructor.Get("prototype").AsObject;
        realm.ResponseConstructor = realm.GlobalObject.Get("Response").AsObject;
        realm.ResponsePrototype = realm.ResponseConstructor.Get("prototype").AsObject;
        InstallFetch(runtime, client, document);
    }

    /// <summary>The document whose URL is the base and the origin of this
    /// realm's requests: the page's document, or a worker's stand-in.</summary>
    internal static Document ClientDocument(JsRealm realm) =>
        ClientDocuments.TryGetValue(realm, out var document)
            ? document
            : throw new InvalidOperationException("FetchBinding.Install has not run for this realm.");

    /// <summary>True while fetch, XMLHttpRequest, or an iframe load can still
    /// enqueue a completion in this runtime. A request stays counted until its
    /// completion has been queued, including rejection and cancellation.</summary>
    public static bool HasPendingFetches(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return PendingFetches.TryGetValue(runtime, out var counter) && counter.Count > 0;
    }

    /// <summary>True while a frame document load or a font load of this runtime, which delay the document's
    /// <c>load</c> event, can still enqueue a completion. <see cref="HasPendingFetches"/> counts these too.</summary>
    public static bool HasPendingLoadWork(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return PendingLoadWork.TryGetValue(runtime, out var counter) && counter.Count > 0;
    }

    private static void InstallFetch(JsRuntime runtime, StarlingHttpClient client, Document document)
    {
        var realm = runtime.Realm;
        Fetchers.AddOrUpdate(realm, input => Fetch(runtime, client, document, input, JsValue.Undefined));
        var fetch = new JsNativeFunction(realm, "fetch", 1, (_, args) =>
            JsValue.Object(Fetch(runtime, client, document, IdlMarshal.Argument(args, 0), IdlMarshal.Argument(args, 1))),
            isConstructor: false);

        realm.GlobalObject.DefineOwnProperty("fetch",
            EventTargetBinding.IdlOperationProperty(JsValue.Object(fetch)));
    }

    /// <summary>The <c>fetch(input)</c> method steps of the realm, which script
    /// cannot replace.</summary>
    internal static JsPromise Fetch(JsRealm realm, JsValue input) =>
        Fetchers.TryGetValue(realm, out var fetch)
            ? fetch(input)
            : throw new InvalidOperationException("FetchBinding.Install has not run for this realm.");

    /// <summary>The <c>fetch(input, init)</c> method steps.</summary>
    private static JsPromise Fetch(JsRuntime runtime, StarlingHttpClient client, Document document, JsValue input, JsValue init)
    {
        var realm = runtime.Realm;
        var promise = StreamPromises.New(realm);
        FetchRequest request;
        try
        {
            request = WebFetchBindings.CreateRequest(realm, input, init, document);
        }
        catch (JsThrow ex)
        {
            StreamPromises.Reject(realm, promise, ex.Value);
            return promise;
        }

        var signal = WebFetchBindings.Signal(request);
        var requestBody = FetchBodies.Of(request);
        if (signal.Aborted)
        {
            requestBody?.Cancel(signal.Reason);
            StreamPromises.Reject(realm, promise, signal.Reason);
            return promise;
        }

        if (requestBody is { Source: null })
        {
            StreamPromises.Reject(realm, promise, realm.NewTypeError("Failed to fetch: Starling cannot upload a ReadableStream body."));
            return promise;
        }

        BlobUrlEntry? blobEntry = null;
        if (request.ParsedUrl.IsBlob && (blobEntry = FileApiBinding.ResolveSameOrigin(realm, request.ParsedUrl)) is null)
        {
            StreamPromises.Reject(realm, promise, realm.NewTypeError($"Failed to fetch: {request.Url} names no blob this page may read"));
            return promise;
        }

        var networkRequest = new NetworkRequest
        {
            Method = request.Method,
            Url = request.ParsedUrl,
            BlobUrlEntry = blobEntry,
            Headers = request.Headers.Clone(),
            Body = requestBody?.Source,
            Origin = EnvironmentOrigins.Of(realm, document),
            Referrer = request.ReferrerValue switch
            {
                RequestReferrer.Url url => url.Value,
                RequestReferrer.Client => WindowBinding.ReferrerSource(realm, document),
                _ => null,
            },
            // [Fetch] main fetch step 8: the empty policy means the client's policy.
            ReferrerPolicy = request.ReferrerPolicy == ReferrerPolicy.Unset ? Js.Hosting.DocumentReferrers.PolicyOf(document) : request.ReferrerPolicy,
            EmbedderPolicy = Js.Hosting.DocumentEmbedderPolicies.Of(document),
            Mode = request.Mode,
            Trigger = RequestTrigger.Page,
            Credentials = request.Credentials,
            Redirect = request.Redirect,
            Cache = request.Cache,
            Integrity = request.Integrity,
            UnsafeRequest = true,
            Keepalive = request.Keepalive,
            Metadata = RequestMetadata.ScriptApi(RequestDestination.Empty),
            Csp = EnvironmentPolicies.ForRequest(realm, document),
            LocalFiles = EnvironmentLocalFiles.Of(realm, document),
            // The request already went to the service worker before it reached the network.
            ServiceWorker = null,
        };

        // Fetch §2.2.5: a keepalive request is not aborted when its document unloads.
        var keepalive = request.Keepalive && KeepaliveGroups.TryGetValue(realm, out var group) ? group : null;
        var lifetime = WebSocketBinding.Lifetime(runtime);
        var cts = keepalive is null ? CancellationTokenSource.CreateLinkedTokenSource(lifetime) : new CancellationTokenSource();
        var fetchClient = keepalive?.Client ?? client;
        var settled = false;
        FetchBodies.NetworkBody? responseBody = null;
        var abortAlgorithm = signal.Add(reason =>
        {
            cts.Cancel();
            requestBody?.Cancel(reason);
            responseBody?.Abort(reason);
            if (!settled)
            {
                settled = true;
                StreamPromises.Reject(realm, promise, reason);
            }
        });

        // [Fetch] "HTTP fetch" step 5: a controlled window's request goes to its service worker first.
        var intercepted = ServiceWorkerFetch.Intercept(realm, request, requestBody?.Source);
        var clientOrigin = networkRequest.Origin;
        var clientPolicy = networkRequest.EmbedderPolicy;
        var pending = TrackFetch(runtime);
        // HTML "abort a document" cancels the fetch and errors a body still arriving. A keepalive request
        // outlives the document, so a stop leaves it.
        IDisposable? stop = null;
        if (keepalive is null)
        {
            stop = ScriptFetchStops.Register(runtime, () =>
            {
                cts.Cancel();
                responseBody?.Abort(realm.NewTypeError("Failed to fetch"));
            });
        }

        async Task RunAsync()
        {
            var outcome = await intercepted.ConfigureAwait(false);
            if (outcome is not ServiceWorkerFetchOutcome.Fallback)
            {
                WindowEventLoop.Post(realm, () => runtime.WithActiveVm(() => SettleFromServiceWorker(outcome)));
                pending.Dispose();
                return;
            }

            Result<NetworkResponse, FetchFailure> result;
            try
            {
                result = await fetchClient.FetchAsync(networkRequest, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = Result<NetworkResponse, FetchFailure>.Err(new FetchFailure(FetchFailureKind.Transport, "The fetch was aborted."));
            }

            if (lifetime.IsCancellationRequested)
            {
                // The document unloaded while a keepalive request ran: nobody reads the response.
                if (result.IsOk)
                {
                    await result.Value.DisposeAsync().ConfigureAwait(false);
                }

                pending.Dispose();
                return;
            }

            WindowEventLoop.Post(realm, () => runtime.WithActiveVm(() =>
            {
                if (settled)
                {
                    stop?.Dispose();
                    if (result.IsOk)
                    {
                        _ = result.Value.DisposeAsync().AsTask();
                    }

                    return;
                }

                settled = true;
                if (result.IsErr)
                {
                    if (result.Error.Kind == FetchFailureKind.Blocked)
                    {
                        realm.ConsoleSink(ConsoleLevel.Error, $"Fetch API cannot load {request.Url}. {result.Error.Message}");
                    }

                    abortAlgorithm?.Remove();
                    stop?.Dispose();
                    StreamPromises.Reject(realm, promise, realm.NewTypeError("Failed to fetch"));
                    return;
                }

                var network = result.Value;
                var response = ResponseFromNetwork(network);
                if (network.Body is { } body)
                {
                    responseBody = FetchBodies.FromNetwork(runtime, network, body, () =>
                    {
                        abortAlgorithm?.Remove();
                        stop?.Dispose();
                    });
                    FetchBodies.Set(response, responseBody.Body);
                }
                else if (network.Opaque is { Body.IsCompleted: false } opaque)
                {
                    // The internal body still arrives for the Cache API, so an abort or a stop still ends it.
                    _ = opaque.Body.ContinueWith(_ => WindowEventLoop.Post(realm, () => runtime.WithActiveVm(() =>
                    {
                        abortAlgorithm?.Remove();
                        stop?.Dispose();
                    })), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                }
                else
                {
                    abortAlgorithm?.Remove();
                    stop?.Dispose();
                    _ = network.DisposeAsync().AsTask();
                }

                StreamPromises.Resolve(realm, promise, IdlInterfaces.Wrap(realm, response));
            }));
            pending.Dispose();
        }

        void SettleFromServiceWorker(ServiceWorkerFetchOutcome outcome)
        {
            stop?.Dispose();
            abortAlgorithm?.Remove();
            if (settled)
            {
                return;
            }

            settled = true;
            var response = outcome is ServiceWorkerFetchOutcome.Respond respond
                ? ServiceWorkerFetchOutcome.ToClientResponse(request, respond, clientOrigin, clientPolicy)
                : Result<FetchResponse, string>.Err(((ServiceWorkerFetchOutcome.NetworkError)outcome).Message);
            if (response.IsErr)
            {
                realm.ConsoleSink(ConsoleLevel.Error, $"Fetch API cannot load {request.Url}. {response.Error}");
                StreamPromises.Reject(realm, promise, realm.NewTypeError("Failed to fetch"));
                return;
            }

            if (outcome is ServiceWorkerFetchOutcome.Respond { Body: { } bytes })
            {
                FetchBodies.Set(response.Value, FetchBody.FromBytes(bytes));
            }

            StreamPromises.Resolve(realm, promise, IdlInterfaces.Wrap(realm, response.Value));
        }

        if (keepalive is null)
        {
            _ = Task.Run(RunAsync, CancellationToken.None);
        }
        else if (!keepalive.TryStart(requestBody?.Source?.Length ?? 0, RunAsync))
        {
            // Fetch §4.5 step 8.10.5: past the fetch group's keepalive quota the request is a network error.
            abortAlgorithm?.Remove();
            pending.Dispose();
            settled = true;
            StreamPromises.Reject(realm, promise, realm.NewTypeError("Failed to fetch: the keepalive requests in flight exceed 64 KiB."));
        }

        return promise;
    }

    internal static FetchResponse ResponseFromNetwork(NetworkResponse network)
    {
        network.Headers.Guard = HeadersGuard.Immutable;
        return new FetchResponse
        {
            Type = network.Type,
            Status = network.Status,
            StatusText = network.StatusText,
            Headers = network.Headers,
            UrlList = network.UrlList,
            Opaque = network.Opaque,
        };
    }

    /// <summary>"Extract" a body that is not a stream: its bytes and Content-Type, if any.</summary>
    internal static Func<(byte[] Bytes, string? Type)> PrepareBody(JsRealm realm, JsValue body)
    {
        if (body.IsNullish)
        {
            return static () => ([], null);
        }

        if (IdlInterfaces.Unwrap<WebFormData>(body) is { } form)
        {
            return () => (form.SerializeMultipart(out var type), type);
        }

        if (IdlInterfaces.Unwrap<Url.UrlSearchParams>(body) is { } searchParams)
        {
            return () => (Encoding.UTF8.GetBytes(searchParams.Stringify()), "application/x-www-form-urlencoded;charset=UTF-8");
        }

        string? type = IdlInterfaces.Unwrap<WebBlob>(body) is { } blob
            ? (blob.Type.Length > 0 ? blob.Type : null)
            : (body.IsObject && body.AsObject is JsArrayBuffer or JsTypedArray or JsDataView ? null : "text/plain;charset=UTF-8");
        var read = CoreWebApiBinding.PrepareBlobPart(realm, body);
        return () => (read(), type);
    }

    // =====================================================================
    // Promise helpers
    // =====================================================================

    internal static JsValue MakePromise(JsRealm realm, Action<JsValue, JsValue> executor)
    {
        if (realm.PromiseConstructor is null)
        {
            throw new InvalidOperationException("Promise not installed");
        }
        // Invoke the Promise constructor synchronously with a native executor
        // that captures resolve/reject. This routes through the existing
        // resolving-functions plumbing in PromiseCtor.
        var nativeExec = new JsNativeFunction(realm, "", 2, (_, fnArgs) =>
        {
            var resolve = fnArgs.Length > 0 ? fnArgs[0] : JsValue.Undefined;
            var reject = fnArgs.Length > 1 ? fnArgs[1] : JsValue.Undefined;
            executor(resolve, reject);
            return JsValue.Undefined;
        }, isConstructor: false);
        return AbstractOperations.Construct(realm.ActiveVm, JsValue.Object(realm.PromiseConstructor),
            new[] { JsValue.Object(nativeExec) });
    }

    internal static JsValue ResolvedPromise(JsRealm realm, JsValue value)
        => MakePromise(realm, (resolve, _) =>
            AbstractOperations.Call(realm.ActiveVm, resolve, JsValue.Undefined, new[] { value }));

    internal static JsValue RejectedPromise(JsRealm realm, JsValue reason)
        => MakePromise(realm, (_, reject) =>
            AbstractOperations.Call(realm.ActiveVm, reject, JsValue.Undefined, new[] { reason }));

    internal static JsValue MakeAbortError(JsRealm realm, JsValue reason)
    {
        if (!reason.IsUndefined)
        {
            return reason;
        }
        // The default abort reason is a real "AbortError" DOMException, so
        // signal.reason.constructor resolves to the realm's DOMException.
        return DomExceptionBinding.Make(realm, "AbortError", "The operation was aborted.");
    }

    /// <summary>Completes once no request of <paramref name="runtime"/> that
    /// <see cref="HasPendingFetches"/> counts is left: each has queued its completion.</summary>
    internal static Task WhenFetchesQueued(JsRuntime runtime) =>
        PendingFetches.TryGetValue(runtime, out var counter) ? counter.WhenIdle() : Task.CompletedTask;

    // Register on the script thread before dispatching work. Release only
    // after publishing its completion to the runtime's microtask queue.
    internal static IDisposable TrackFetch(JsRuntime runtime)
    {
        var counter = PendingFetches.GetValue(runtime, static _ => new PendingFetchCounter());
        counter.Increment();
        return new PendingFetchScope(counter);
    }

    /// <summary>Like <see cref="TrackFetch"/>, for work that also delays the document's <c>load</c> event.</summary>
    internal static IDisposable TrackLoadWork(JsRuntime runtime)
    {
        var all = PendingFetches.GetValue(runtime, static _ => new PendingFetchCounter());
        var load = PendingLoadWork.GetValue(runtime, static _ => new PendingFetchCounter());
        all.Increment();
        load.Increment();
        return new PendingLoadScope(all, load);
    }

    /// <summary>Counts work that delays the document's <c>load</c> event while it is not on the network, such as
    /// a queued task that loads a frame's document. Unlike <see cref="TrackLoadWork"/>, the fetches in flight do
    /// not wait for it.</summary>
    internal static IDisposable DelayLoad(JsRuntime runtime)
    {
        var load = PendingLoadWork.GetValue(runtime, static _ => new PendingFetchCounter());
        load.Increment();
        return new LoadDelayScope(load);
    }

    private sealed class LoadDelayScope(PendingFetchCounter load) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                load.Decrement();
            }
        }
    }

    /// <summary>Calls <paramref name="released"/>, on the releasing thread, each time work that
    /// <see cref="HasPendingFetches"/> or <see cref="HasPendingLoadWork"/> counts for <paramref name="runtime"/> is
    /// released, after the count has dropped. A release often follows the queuing of the work's completion, which a
    /// page loop may already have run before the count dropped.</summary>
    internal static void SignalOnRelease(JsRuntime runtime, Action? released)
    {
        PendingFetches.GetValue(runtime, static _ => new PendingFetchCounter()).Released = released;
        PendingLoadWork.GetValue(runtime, static _ => new PendingFetchCounter()).Released = released;
    }

    private sealed class PendingFetchCounter
    {
        private readonly Lock _lock = new();
        private int _count;
        private TaskCompletionSource? _idle;

        public Action? Released { get; set; }

        public int Count => Volatile.Read(ref _count);

        public void Increment()
        {
            lock (_lock)
            {
                _count++;
            }
        }

        public void Decrement()
        {
            TaskCompletionSource? idle = null;
            lock (_lock)
            {
                if (--_count == 0)
                {
                    idle = _idle;
                    _idle = null;
                }
            }

            idle?.TrySetResult();
            Released?.Invoke();
        }

        public Task WhenIdle()
        {
            lock (_lock)
            {
                return _count == 0
                    ? Task.CompletedTask
                    : (_idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
        }
    }

    private sealed class PendingLoadScope(PendingFetchCounter all, PendingFetchCounter load) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                load.Decrement();
                all.Decrement();
            }
        }
    }

    private readonly struct PendingFetchScope : IDisposable
    {
        private readonly PendingFetchCounter _counter;

        public PendingFetchScope(PendingFetchCounter counter) => _counter = counter;

        public void Dispose() => _counter.Decrement();
    }
}
