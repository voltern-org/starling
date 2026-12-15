// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Dom;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Url;
using FontFaceModel = Starling.Css.FontLoading.FontFace;

namespace Starling.Bindings;

/// <summary>
/// The script side of CSS Font Loading 3: promises, events, setlike
/// iteration and font fetches. The faces and sets themselves live in
/// <c>Starling.Css.FontLoading</c>. A realm keeps its own promises and event
/// listeners; realms that share a document share its faces.
/// </summary>
/// <remarks>
/// Fetches run on the thread pool. Their results reach the face as tasks on
/// the session's task queue, and count as pending network work until then.
/// </remarks>
internal static class FontFaceBinding
{
    private sealed record Page(JsRuntime Runtime, Document Document, StarlingHttpClient? Http);

    private sealed class ReadyState
    {
        public JsPromise? Promise { get; set; }

        public int Cycle { get; set; }
    }

    private static readonly ConditionalWeakTable<JsRealm, Page> Pages = [];
    private static readonly ConditionalWeakTable<JsObject, JsPromise> LoadedPromises = [];
    private static readonly ConditionalWeakTable<JsObject, ReadyState> ReadyStates = [];
    private static readonly ConditionalWeakTable<JsObject, StrongBox<JsValue>> FontFacesArrays = [];

    public static void Install(JsRuntime runtime, Document document, StarlingHttpClient? http)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(document);

        var realm = runtime.Realm;
        Pages.AddOrUpdate(realm, new Page(runtime, document, http));
        IdlInterfaces.RegisterWrapper<FontFaceModel>(realm, (prototype, face) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, face);
            face.Changed += _ => SettleLoaded(realm, wrapper, face);
            return wrapper;
        });
        IdlInterfaces.RegisterWrapper<FontFaceSet>(realm, (prototype, set) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, set);
            EventTargetBinding.BindWrapper(wrapper, new InMemoryEventTarget());
            set.LoadingStarted += _ => QueueTask(realm, () => Fire(realm, wrapper, set, "loading", []));
            set.LoadingFinished += (_, loaded, failed) => OnLoadingFinished(realm, wrapper, set, loaded, failed);
            return wrapper;
        });
        FontFaceBindings.Install(realm);
    }

    private static Page PageOf(JsRealm realm) =>
        Pages.TryGetValue(realm, out var page) ? page : throw new InvalidOperationException("FontFace is not installed in this realm.");

    internal static JsValue LoadedPromise(JsRealm realm, FontFaceModel face, JsObject wrapper)
    {
        if (!LoadedPromises.TryGetValue(wrapper, out var promise))
        {
            promise = new JsPromise(realm.PromisePrototype);
            LoadedPromises.Add(wrapper, promise);
            SettleLoaded(realm, wrapper, face);
        }

        return JsValue.Object(promise);
    }

    private static void SettleLoaded(JsRealm realm, JsObject wrapper, FontFaceModel face)
    {
        if (!LoadedPromises.TryGetValue(wrapper, out var promise) || promise.State != PromiseState.Pending)
        {
            return;
        }

        if (face.Status == FontFaceLoadStatus.Loaded)
        {
            PromiseCtor.Resolve(realm, promise, JsValue.Object(wrapper));
        }
        else if (face.Error is { } error)
        {
            PromiseCtor.Reject(realm, promise, LoadError(realm, error));
        }
    }

    internal static JsValue LoadError(JsRealm realm, FontFaceLoadError error) => error == FontFaceLoadError.Syntax
        ? DomExceptionBinding.Make(realm, "SyntaxError", "The font face could not be parsed.")
        : DomExceptionBinding.Make(realm, "NetworkError", "A network error occurred while loading the font.");

    /// <summary>Runs the steps of <c>FontFace.load()</c> after the status check.</summary>
    internal static void StartLoad(JsRealm realm, FontFaceModel face)
    {
        if (!face.TryBeginLoad())
        {
            return;
        }

        var page = PageOf(realm);
        var baseUrl = face.BaseUrl is { } sheetUrl && UrlParser.Parse(sheetUrl) is { IsOk: true } parsed
            ? parsed.Value
            : page.Document.BaseUrl;
        var origin = EnvironmentOrigins.Of(realm, page.Document);
        var csp = EnvironmentPolicies.ForRequest(realm, page.Document);
        var localFiles = EnvironmentLocalFiles.Of(realm, page.Document);
        var referrer = WindowBinding.ReferrerSource(realm, page.Document);
        var referrerPolicy = Js.Hosting.DocumentReferrers.PolicyOf(page.Document);
        var requests = new List<Net.Http.HttpRequest>();
        foreach (var source in face.Sources)
        {
            // local() names an installed face, which script sessions cannot reach.
            // A blob: URL resolves now, while its entry is still registered, and
            // only for the page's origin.
            if (source is UrlFontSource url && FontSourceSupport.IsSupported(url)
                && (baseUrl is null ? UrlParser.Parse(url.Url) : UrlParser.Parse(url.Url, baseUrl)) is { IsOk: true } resolved
                && FileApiBinding.WithBlobUrlEntry(realm, Net.Http.HttpRequest.Get(resolved.Value)) is { } request)
            {
                requests.Add(request);
            }
        }

        var accepts = page.Document.Fonts.AcceptsFontData;
        var serviceWorker = ServiceWorkerFetch.ForDocument(page.Document);
        var pending = FetchBinding.TrackLoadWork(page.Runtime);
        _ = Task.Run(async () =>
        {
            byte[]? font = null;
            try
            {
                foreach (var request in requests)
                {
                    if (await FetchAsync(request, page.Http, origin, referrer, referrerPolicy, csp, localFiles, serviceWorker).ConfigureAwait(false) is { } bytes && accepts(bytes))
                    {
                        font = bytes;
                        break;
                    }
                }
            }
            finally
            {
                WindowEventLoop.Post(realm, () =>
                {
                    if (font is null || !face.CompleteLoad(font, accepts))
                    {
                        face.FailLoad();
                    }
                });
                pending.Dispose();
            }
        });
    }

    private const int MaxFontBytes = 64 * 1024 * 1024;

    private static async Task<byte[]?> FetchAsync(
        Net.Http.HttpRequest request, StarlingHttpClient? http, Origin origin, Url.Url? referrer, Net.Fetch.ReferrerPolicy referrerPolicy,
        Net.Csp.CspList csp, LocalFileGuard localFiles, Net.Fetch.ServiceWorkerFetchHandler serviceWorker)
    {
        var url = request.Url;
        var metadata = Net.Csp.RequestMetadata.ScriptApi(Net.Csp.RequestDestination.Font);
        try
        {
            // [Fetch] main fetch checks CSP before it answers a data: URL too.
            if (url.IsData && csp.BlocksRequest(metadata, "", url, url, 0))
            {
                return null;
            }

            if (url.IsData)
            {
                return DataUrl.TryDecode(url, out var payload) ? payload.Bytes : null;
            }

            if ((url.IsHttp || url.IsHttps || url.IsBlob || url.IsFile) && http is not null)
            {
                // CSS Fonts 4 §4.8.2: a font request is a CORS request with same-origin credentials.
                var response = await http.FetchSubresourceAsync(
                    new Net.Fetch.NetworkRequest
                    {
                        Method = "GET",
                        Url = url,
                        BlobUrlEntry = request.BlobUrlEntry,
                        Headers = new Net.Http.HttpHeaders(),
                        Body = null,
                        Origin = origin,
                        Referrer = referrer,
                        ReferrerPolicy = referrerPolicy,
                        Mode = Net.Fetch.RequestMode.Cors,
                        Trigger = Net.Fetch.RequestTrigger.Page,
                        Credentials = Net.Fetch.RequestCredentials.SameOrigin,
                        Redirect = Net.Fetch.RequestRedirect.Follow,
                        Cache = Net.Fetch.RequestCache.Default,
                        Integrity = "",
                        UnsafeRequest = false,
                        HttpsOnly = false,
                        Keepalive = false,
                        Metadata = metadata,
                        Csp = csp,
                        LocalFiles = localFiles,
                        ServiceWorker = serviceWorker,
                    },
                    MaxFontBytes,
                    CancellationToken.None).ConfigureAwait(false);
                return response.IsOk && response.Value.Status is >= 200 and < 300 ? response.Value.Body : null;
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static void OnLoadingFinished(JsRealm realm, JsObject wrapper, FontFaceSet set, IReadOnlyList<FontFaceModel> loaded, IReadOnlyList<FontFaceModel> failed)
    {
        if (ReadyStates.TryGetValue(wrapper, out var ready)
            && ready.Promise is { State: PromiseState.Pending } promise
            && ready.Cycle == set.ReadyCycle)
        {
            PromiseCtor.Resolve(realm, promise, JsValue.Object(wrapper));
        }

        QueueTask(realm, () =>
        {
            Fire(realm, wrapper, set, "loadingdone", loaded);
            if (failed.Count > 0)
            {
                Fire(realm, wrapper, set, "loadingerror", failed);
            }
        });
    }

    internal static JsValue Ready(JsRealm realm, FontFaceSet set, JsObject wrapper)
    {
        WindowBinding.LayoutHostForRealm(realm)?.RequestFontsForLayout();
        var state = ReadyStates.GetValue(wrapper, static _ => new ReadyState());
        if (state.Promise is null || state.Cycle != set.ReadyCycle)
        {
            state.Promise = new JsPromise(realm.PromisePrototype);
            state.Cycle = set.ReadyCycle;
            if (set.IsReady)
            {
                PromiseCtor.Resolve(realm, state.Promise, JsValue.Object(wrapper));
            }
        }

        return JsValue.Object(state.Promise);
    }

    // CSS Font Loading 3 §3.2 "fire a font load event": the event lists only
    // the faces still in the set.
    private static void Fire(JsRealm realm, JsObject wrapper, FontFaceSet set, string type, IReadOnlyList<FontFaceModel> faces)
    {
        if (EventTargetBinding.ResolveHost(JsValue.Object(wrapper)) is not { } target)
        {
            return;
        }

        var contained = faces.Where(set.Has).ToArray();
        target.DispatchEvent(new FontFaceSetLoadEvent(type, contained) { IsTrusted = true });
    }

    internal static JsValue FontFacesArray(JsRealm realm, FontFaceSetLoadEvent ev, JsObject wrapper) =>
        FontFacesArrays.GetValue(wrapper, _ => new StrongBox<JsValue>(
            IdlMarshal.FrozenArray(realm, ev.FontFaces.Select(f => IdlInterfaces.Wrap(realm, f)).ToArray()))).Value;

    internal static void QueueTask(JsRealm realm, Action task)
    {
        if (!MessagingBinding.TryQueueTask(realm, task))
        {
            ErrorReporting.RunWithVm(realm, task);
        }
    }

    /// <summary>The faces of <paramref name="set"/> as a fresh JS <c>Set</c>,
    /// whose iterators back the setlike iteration methods.</summary>
    internal static JsSet Snapshot(JsRealm realm, FontFaceSet set)
    {
        var snapshot = new JsSet(realm);
        foreach (var face in set.Entries)
        {
            snapshot.Add(IdlInterfaces.Wrap(realm, face));
        }

        return snapshot;
    }

    internal static FontFaceModel Create(JsRealm realm, string family, JsValue source, FontFaceInit init, IdlMarshal.BufferSlice? data)
    {
        if (data is { } slice)
        {
            var face = FontFaceModel.Create(family, slice.ReadBytes.ToArray(), init);
            if (face.Status == FontFaceLoadStatus.Unloaded)
            {
                // CSS Font Loading 3 §2.1 steps 3: one task moves the face to
                // loading; parsing ends in a second task.
                QueueTask(realm, () =>
                {
                    face.BeginDataLoad();
                    var accepts = PageOf(realm).Document.Fonts.AcceptsFontData;
                    QueueTask(realm, () => face.CompleteDataLoad(accepts));
                });
            }

            return face;
        }

        var page = PageOf(realm);
        var baseUrl = page.Document.BaseUrl.ToString();
        return FontFaceModel.Create(family, IdlMarshal.ToDomString(realm, source), init, baseUrl);
    }
}

internal static partial class FontFaceBindings
{
    private static partial Func<FontFaceModel> ConstructFontFace(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 2, "FontFace", "constructor");
        var family = IdlMarshal.ToDomString(realm, args[0]);

        // (CSSOMString or BufferSource): a buffer or view is binary data; any
        // other value converts to a string.
        var source = args[1];
        IdlMarshal.BufferSlice? data = source.IsObject && source.AsObject is JsArrayBuffer or JsDataView or JsTypedArray
            ? IdlMarshal.ToBufferSource(realm, source)
            : null;
        var sourceText = data is null ? JsValue.String(IdlMarshal.ToDomString(realm, source)) : JsValue.Undefined;

        // Web IDL dictionary members convert in lexicographic order.
        var dictionary = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 2), "FontFaceDescriptors");
        var init = new FontFaceInit();
        string? Member(string name)
        {
            var value = IdlMarshal.DictionaryMember(realm, dictionary, name);
            return value.IsUndefined ? null : IdlMarshal.ToDomString(realm, value);
        }

        var ascentOverride = Member("ascentOverride");
        var descentOverride = Member("descentOverride");
        var display = Member("display");
        var featureSettings = Member("featureSettings");
        var lineGapOverride = Member("lineGapOverride");
        var stretch = Member("stretch");
        var style = Member("style");
        var unicodeRange = Member("unicodeRange");
        var variationSettings = Member("variationSettings");
        var weight = Member("weight");
        init = init with
        {
            AscentOverride = ascentOverride ?? init.AscentOverride,
            DescentOverride = descentOverride ?? init.DescentOverride,
            Display = display ?? init.Display,
            FeatureSettings = featureSettings ?? init.FeatureSettings,
            LineGapOverride = lineGapOverride ?? init.LineGapOverride,
            Stretch = stretch ?? init.Stretch,
            Style = style ?? init.Style,
            UnicodeRange = unicodeRange ?? init.UnicodeRange,
            VariationSettings = variationSettings ?? init.VariationSettings,
            Weight = weight ?? init.Weight,
        };
        return () => FontFaceBinding.Create(realm, family, sourceText, init, data);
    }

    private static partial JsValue FontFaceLoad(JsRealm realm, FontFaceModel self, JsObject wrapper)
    {
        FontFaceBinding.StartLoad(realm, self);
        return FontFaceBinding.LoadedPromise(realm, self, wrapper);
    }

    private static partial JsValue FontFaceLoaded(JsRealm realm, FontFaceModel self, JsObject wrapper) =>
        FontFaceBinding.LoadedPromise(realm, self, wrapper);

    private static partial Func<FontFaceSetLoadEvent> ConstructFontFaceSetLoadEvent(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "FontFaceSetLoadEvent", "constructor");
        var type = IdlMarshal.ToDomString(realm, args[0]);
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "FontFaceSetLoadEventInit");
        var eventInit = EventTargetBinding.ReadInit(init is null ? JsValue.Undefined : JsValue.Object(init));
        var faces = new List<FontFaceModel>();
        var list = IdlMarshal.DictionaryMember(realm, init, "fontfaces");
        if (!list.IsUndefined)
        {
            if (!list.IsObject)
            {
                throw new JsThrow(realm.NewTypeError("FontFaceSetLoadEventInit.fontfaces is not a sequence."));
            }

            var vm = realm.ActiveVm;
            var iterator = AbstractOperations.GetIterator(realm, vm, list);
            while (AbstractOperations.IteratorStep(realm, vm, ref iterator) is { } step)
            {
                faces.Add(IdlMarshal.ToInterface<FontFaceModel>(realm, AbstractOperations.IteratorValue(vm, step), "FontFace"));
            }
        }

        return () => new FontFaceSetLoadEvent(type, faces, eventInit);
    }

    private static partial JsValue FontFaceSetLoadEventFontfaces(JsRealm realm, FontFaceSetLoadEvent self, JsObject wrapper) =>
        FontFaceBinding.FontFacesArray(realm, self, wrapper);

    private static partial JsValue FontFaceSetReady(JsRealm realm, FontFaceSet self, JsObject wrapper) =>
        FontFaceBinding.Ready(realm, self, wrapper);

    // CSS Font Loading 3 §3.4: matching and loading run in a task; the promise
    // waits for every matched face, in order.
    private static partial JsValue FontFaceSetLoad(JsRealm realm, FontFaceSet self, JsObject wrapper, string font, string text)
    {
        var promise = new JsPromise(realm.PromisePrototype);
        FontFaceBinding.QueueTask(realm, () =>
        {
            IReadOnlyList<FontFaceModel> faces;
            try
            {
                faces = self.MatchingFaces(font, text);
            }
            catch (DomException ex)
            {
                PromiseCtor.Reject(realm, promise, DomExceptionBinding.Make(realm, ex.Name, ex.Message));
                return;
            }

            foreach (var face in faces)
            {
                FontFaceBinding.StartLoad(realm, face);
            }

            void Settle(FontFaceModel? _)
            {
                if (promise.State != PromiseState.Pending)
                {
                    return;
                }

                foreach (var face in faces)
                {
                    if (face.Error is { } error)
                    {
                        PromiseCtor.Reject(realm, promise, FontFaceBinding.LoadError(realm, error));
                        Unsubscribe();
                        return;
                    }
                }

                if (faces.All(f => f.Status == FontFaceLoadStatus.Loaded))
                {
                    PromiseCtor.Resolve(realm, promise, NodeBindings.MakeArray(realm, faces.Select(f => IdlInterfaces.Wrap(realm, f)).ToArray()));
                    Unsubscribe();
                }
            }

            void Unsubscribe()
            {
                foreach (var face in faces)
                {
                    face.Changed -= Settle;
                }
            }

            foreach (var face in faces)
            {
                face.Changed += Settle;
            }

            Settle(null);
        });
        return JsValue.Object(promise);
    }

    private static partial void InstallFontFaceSetSetlike(JsRealm realm, JsObject prototype)
    {
        // Web IDL §3.7.11: the iterators are Set iterators over a backing Set.

        IdlInterfaces.Getter(realm, prototype, "size", thisValue =>
            JsValue.Number(IdlMarshal.Receiver<FontFaceSet>(realm, thisValue, "FontFaceSet", "size").Count));
        IdlInterfaces.Operation(realm, prototype, "has", 1, (thisValue, args) =>
        {
            var self = IdlMarshal.Receiver<FontFaceSet>(realm, thisValue, "FontFaceSet", "has");
            IdlMarshal.RequireArguments(realm, args, 1, "FontFaceSet", "has");
            return JsValue.Boolean(self.Has(IdlMarshal.ToInterface<FontFaceModel>(realm, args[0], "FontFace")));
        });

        JsValue Iterate(JsValue thisValue, string name, SetIteratorKind kind)
        {
            var self = IdlMarshal.Receiver<FontFaceSet>(realm, thisValue, "FontFaceSet", name);

            // %SetIteratorPrototype% is filled in when Set is first installed.
            ((JsGlobalObject)realm.GlobalObject).EnsureInstalled("Set");
            return JsValue.Object(new JsSetIterator(realm, FontFaceBinding.Snapshot(realm, self), kind));
        }

        var valuesFunction = new JsNativeFunction(realm, "values", 0, (thisValue, _) => Iterate(thisValue, "values", SetIteratorKind.Value));
        prototype.DefineOwnProperty("values", PropertyDescriptor.Data(JsValue.Object(valuesFunction), writable: true, enumerable: true, configurable: true));
        prototype.DefineOwnProperty("keys", PropertyDescriptor.Data(JsValue.Object(valuesFunction), writable: true, enumerable: true, configurable: true));
        prototype.DefineOwnProperty(SymbolCtor.Iterator, PropertyDescriptor.Data(JsValue.Object(valuesFunction), writable: true, enumerable: false, configurable: true));
        IdlInterfaces.Operation(realm, prototype, "entries", 0, (thisValue, _) => Iterate(thisValue, "entries", SetIteratorKind.KeyAndValue));
        IdlInterfaces.Operation(realm, prototype, "forEach", 1, (thisValue, args) =>
        {
            var self = IdlMarshal.Receiver<FontFaceSet>(realm, thisValue, "FontFaceSet", "forEach");
            var callback = IdlMarshal.Argument(args, 0);
            if (!AbstractOperations.IsCallable(callback))
            {
                throw new JsThrow(realm.NewTypeError("FontFaceSet.forEach: the callback is not a function."));
            }

            var thisArg = IdlMarshal.Argument(args, 1);
            foreach (var face in self.Entries.ToArray())
            {
                var value = IdlInterfaces.Wrap(realm, face);
                AbstractOperations.Call(realm.ActiveVm, callback, thisArg, [value, value, thisValue]);
            }

            return JsValue.Undefined;
        });
    }
}
