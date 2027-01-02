using System.Runtime.CompilerServices;
using Starling.Bindings.Observers;
using Starling.Css.Cssom;
using Starling.Css.Parser;
using Starling.Css.Selectors;
using Starling.Css.Tokenizer;
using Starling.Dom;
using Starling.Dom.Events;
using Hosting = Starling.Js.Hosting;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Http.Cookies;

namespace Starling.Bindings;

/// <summary>
/// Installs the browser global object and core Web API bindings on a
/// <see cref="JsRuntime"/>.
/// </summary>
/// <remarks>
/// <para><b>Window-as-global:</b> the realm's <see cref="JsRealm.GlobalObject"/>
/// is reused as the window object. Its <c>[[Prototype]]</c> is rewired to a
/// fresh <see cref="JsRealm.WindowPrototype"/> that inherits from
/// <see cref="JsRealm.EventTargetPrototype"/>, so an unqualified
/// <c>addEventListener('load', fn)</c> walks the chain to the EventTarget
/// implementation.</para>
/// <para><b>Footprints (simplifications):</b></para>
/// <list type="bullet">
///   <item><c>location</c> setters (assigning to <c>href</c> /
///   <c>location.href = ...</c>) mutate session history for same-document URLs.
///   Cross-document navigation is still reported to the console and ignored.</item>
///   <item>The host engine calls <see cref="FireDomContentLoaded"/> and
///   <see cref="FireLoad"/> when document loading completes.</item>
///   <item><c>innerWidth</c> / <c>innerHeight</c> default to 0 unless the host
///   supplies a viewport via <see cref="WindowInstallOptions"/>.</item>
/// </list>
/// </remarks>
public static class WindowBinding
{
    // realm → runtime: needed by EventTargetBinding to synthesize VMs when
    // host code dispatches events outside a JS-driven entry.
    private static readonly ConditionalWeakTable<JsRealm, JsRuntime> RealmToRuntime = new();
    // Cached Location object per Document — keeps identity stable.
    private static readonly ConditionalWeakTable<Document, JsObject> LocationCache = new();
    // Track the Window so we can fire load events on it later.
    private static readonly ConditionalWeakTable<JsRealm, Document> RealmToDocument = new();
    private static readonly ConditionalWeakTable<Document, JsRealm> ActiveRealms = new();

    // The realm of each window object, to find the window that an operation's this value names.
    private static readonly ConditionalWeakTable<JsObject, JsRealm> WindowRealms = new();
    private static readonly ConditionalWeakTable<Document, string> ParsedDocumentUrls = new();
    // realm → layout host (optional): supplied by the engine when a
    // pre-script layout snapshot is available. Bindings consult it for
    // getBoundingClientRect / offsetWidth / getComputedStyle.
    private static readonly ConditionalWeakTable<JsRealm, ILayoutHost> RealmToLayoutHost = new();

    // Script can unlink the named properties object from Window.prototype, so keep it here.
    private static readonly ConditionalWeakTable<JsRealm, WindowNamedProperties> NamedPropertiesObjects = new();

    private sealed record WindowParts(Hosting.WindowHost Host, Hosting.WindowViewport Viewport, bool IsTopLevel);

    private static readonly ConditionalWeakTable<JsRealm, WindowParts> RealmParts = new();

    /// <summary>The scroll position of the realm's window in CSS pixels, or zero
    /// when the realm has no window.</summary>
    internal static (double X, double Y) ScrollOffset(JsRealm realm) =>
        RealmParts.TryGetValue(realm, out var parts) ? (parts.Viewport.ScrollX, parts.Viewport.ScrollY) : (0, 0);

    /// <summary>Install the full Window / EventTarget / Node / Element /
    /// Document surface on <paramref name="runtime"/>'s realm and bind it to
    /// <paramref name="document"/>. Idempotent per realm.</summary>
    public static Func<int, bool> Install(JsRuntime runtime, Document document, Js.Hosting.WindowState state, WindowInstallOptions options = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(document);
        var realm = runtime.Realm;
        RealmToRuntime.AddOrUpdate(realm, runtime);
        WindowRealms.AddOrUpdate(realm.GlobalObject, realm);
        if (RealmToDocument.TryGetValue(realm, out var previous))
        {
            DeactivateDocument(previous);
        }

        RealmToDocument.AddOrUpdate(realm, document);
        ActiveRealms.AddOrUpdate(document, realm);
        document.WindowDiscarded = false;
        SlotChangeSignals.Attach(document, MutationObservationBindings.NotificationsFor(realm));
        var address = Hosting.DocumentAddress.Attach(document, state.History, state.Creator?.Origin,
            () => Hosting.FrameContext.FrameOf(document) is null ? null : EnvironmentOrigins.Of(realm, document));
        document.BaseUrlCheck = DocumentDirectives.AllowsBase;
        document.SetUrlSource(() =>
            (ActiveRealms.TryGetValue(document, out var active) && ReferenceEquals(active, realm) ? address.ParsedCurrentUrl : address.ParsedInitialUrl)
            ?? AboutBlankUrl);
        HtmlIFrameElements.Attach(document, (frame, change) => IFrameBinding.ProcessAttributes(realm, frame, change), IFrameBinding.OnNameChanged);
        HtmlMetaElements.AttachRefreshSteps(document, meta => NavigationBindings.For(document)?.StartInsertedRefresh(meta));
        HtmlActivation.SetHyperlinkHandler(document, (anchor, href, userInvolved) =>
            NavigationBindings.For(document)?.FollowHyperlink(anchor, href, userInvolved) ?? false);
        document.OpenBackgroundLink = state.TopLevel.RequestTab is null ? null :
            (anchor, href) => NavigationBindings.For(document)?.OpenBackgroundLink(anchor, href);
        document.ConsumePickerActivation = static owner =>
        {
            if (ActiveRealm(owner) is { } active && HasTransientActivation(active))
            {
                ConsumeActivation(active);
            }
        };
        HtmlActivation.SetFormSubmissionHandler(document, (form, submitter, userInvolved) =>
            NavigationBindings.For(document)?.SubmitForm(form, submitter, userInvolved) ?? false);
        document.UserInteractionTaskQueue = task => QueueUserInteractionTask(realm, task);
        HtmlPopover.SetTaskQueue(document, document.UserInteractionTaskQueue);
        document.QueueDomMicrotask = realm.Microtasks.Enqueue;
        var initialUrl = address.InitialUrl;
        EnvironmentOrigins.SetSecureContext(realm, EnvironmentOrigins.IsSecureWindow(document, initialUrl));
        if (options.LayoutHost is { } layoutHost)
        {
            RealmToLayoutHost.AddOrUpdate(realm, layoutHost);
        }

        // 1) EventTarget + Event + Node/Element/Document prototypes.
        EventTargetBinding.Install(realm);
        CloseWatcherBindings.Attach(realm, document);
        DeviceEventsBindings.Install(realm);
        NodeBindings.Install(realm);
        FullscreenBindings.Attach(realm);
        DomExceptionBinding.Install(realm);
        CoreWebApiBinding.Install(runtime);
        FileApiBinding.Install(runtime, options.HttpClient?.BlobUrls);
        CustomElementsBinding.Install(runtime, document);

        // 2) Window interface: Web IDL §3.7.4 puts the named properties object between
        //    Window.prototype and EventTarget.prototype, so an unqualified
        //    `addEventListener('load', fn)` still walks the chain to EventTarget.
        var windowProto = InstallWindowInterface(realm);
        realm.WindowPrototype = windowProto;
        NamedPropertiesObjects.GetValue(realm, static _ => throw new InvalidOperationException("Window is installed first.")).Document = document;

        var global = realm.GlobalObject;
        global.SetPrototypeOf(windowProto);
        // Bind the global to the same host EventTarget so listener bookkeeping
        // is per-realm.
        var hostWindowTarget = new InMemoryEventTarget();
        EventTargetBinding.BindWrapper(global, hostWindowTarget);
        // Mark this as the Window object so touch/wheel listeners on it pick up
        // the DOM default-passive value.
        EventTargetBinding.MarkWindowTarget(hostWindowTarget);
        document.WindowTarget = hostWindowTarget;

        // 3) Window-shaped own properties on the global.
        DomWrappers.Wrap(realm, document);
        // HTML [LegacyUnforgeable] window, document, location and top: own, non-configurable
        // accessors, so a page cannot shadow them to defeat frame-busting. They read the
        // realm's current document, because a second install rebinds the realm.
        var held = HeldValues.GetValue(realm, _ => new WindowHeldValues());
        held.Window.Hold(global);
        held.Document.Clear();
        held.Location.Clear();
        DefineUnforgeable(realm, global, "window", held.Window, () => JsValue.Object(global));
        global.DefineOwnProperty("self",
            PropertyDescriptor.Data(JsValue.Object(global), writable: true, enumerable: true, configurable: true));
        // Top-level browsing context with no parent/opener: parent, top, and
        // frames all refer to this window; opener is null (WHATWG HTML §window).
        // Without these, a script that climbs window.parent or reads
        // window.opener — e.g. testharness.js's _forEach_windows — walks off
        // into undefined and calls postMessage on a phantom window.
        global.DefineOwnProperty("parent",
            PropertyDescriptor.Data(JsValue.Object(global), writable: true, enumerable: true, configurable: true));
        DefineUnforgeable(realm, global, "top", held.Top, () =>
        {
            if (TopResolvers.TryGetValue(realm, out var top))
            {
                return top();
            }

            held.Top.Hold(global);
            return JsValue.Object(global);
        });
        global.DefineOwnProperty("frames",
            PropertyDescriptor.Data(JsValue.Object(global), writable: true, enumerable: true, configurable: true));
        global.DefineOwnProperty("frameElement",
            PropertyDescriptor.Data(JsValue.Null, writable: false, enumerable: true, configurable: true));
        // HTML [Replaceable]: an assignment replaces the attribute with a data property.
        EventTargetBinding.DefineAccessor(realm, global, "length",
            (_, _) => JsValue.Number(IFrameBinding.ChildFrames(AssociatedDocument(realm)).Count),
            (_, args) =>
            {
                global.DefineOwnProperty("length",
                    PropertyDescriptor.Data(args.Length > 0 ? args[0] : JsValue.Undefined, writable: true, enumerable: true, configurable: true));
                return JsValue.Undefined;
            });
        global.DefineOwnProperty("opener",
            PropertyDescriptor.Data(JsValue.Null, writable: true, enumerable: true, configurable: true));
        EventTargetBinding.DefineMethod(realm, global, "open", (_, args) =>
        {
            var url = args.Length == 0 || args[0].IsUndefined ? "" : IdlMarshal.ToUsvString(realm, args[0]);
            var target = args.Length < 2 || args[1].IsUndefined ? "_blank" : IdlMarshal.ToDomString(realm, args[1]);
            var features = args.Length < 3 || args[2].IsNullish ? "" : IdlMarshal.ToDomString(realm, args[2]);
            return NavigationBindings.For(AssociatedDocument(realm))?.OpenWindow(url, target, features) ?? JsValue.Null;
        }, length: 0);
        DefineUnforgeable(realm, global, "document", held.Document, () =>
        {
            var wrapper = DomWrappers.Wrap(realm, AssociatedDocument(realm));
            held.Document.Hold(wrapper);
            return JsValue.Object(wrapper);
        });
        // `location` is exposed as an accessor on the global so reads always
        // resolve through LocationObjectFor (which caches per document). The
        // VM's LoadGlobal now routes through AbstractOperations.Get so the
        // getter is invoked correctly (was previously a data-property
        // workaround for the gap:opcode-fast-path-bypasses-accessors bug).
        // Cross-document navigation is outside this binding. Same-document
        // updates go through HistoryBinding and may dispatch hashchange.
        // Legacy `window.event` (HTML §window.event): the event currently being
        // dispatched, or undefined when no dispatch is active.
        EventTargetBinding.DefineAccessor(realm, global, "event",
            (_, _) => EventTargetBinding.GetCurrentEvent(realm));
        DefineUnforgeable(realm, global, "location", held.Location,
            () =>
            {
                var location = LocationObjectFor(realm, AssociatedDocument(realm));
                held.Location.Hold(location);
                return JsValue.Object(location);
            },
            (_, args) =>
            {
                // [PutForwards=href]: assignment sets the href of the Location object.
                var location = LocationObjectFor(realm, AssociatedDocument(realm));
                var href = location.GetOwnPropertyDescriptor("href")?.Setter
                    ?? throw new InvalidOperationException("Location has no href setter.");
                AbstractOperations.Call(realm.ActiveVm, JsValue.Object(href), JsValue.Object(location), [IdlMarshal.Argument(args, 0)]);
                return JsValue.Undefined;
            });
        if (state.IsNested)
        {
            global.DefineOwnProperty("name",
                PropertyDescriptor.Data(JsValue.String(""), writable: true, enumerable: true, configurable: true));
        }
        else
        {
            EventTargetBinding.DefineAccessor(realm, global, "name",
                (_, _) => JsValue.String(TopLevelName(realm) ?? ""),
                (_, args) =>
                {
                    if (RealmParts.TryGetValue(realm, out var parts))
                    {
                        parts.Host.Name = IdlMarshal.ToDomString(realm, IdlMarshal.Argument(args, 0));
                    }

                    return JsValue.Undefined;
                });
        }

        var viewport = new Hosting.WindowViewport(options.InnerWidth, options.InnerHeight, () => LayoutHostForRealm(realm));
        var clock = options.MonotonicTimeMs ?? StopwatchClock();
        EnvironmentOrigins.Set(document, state.Origin);
        var navigator = new Hosting.WindowNavigator(
            options.UserAgent ?? options.HttpClient?.UserAgent ?? StarlingHttpClientOptions.DefaultUserAgent, options.HttpClient?.Languages ?? StarlingHttpClientOptions.DefaultLanguages,
            new Hosting.UserActivation(clock), state.Clipboard,
            new Hosting.LockManager(state.Locks, state.StorageKey), new Hosting.StorageManager(Shelf(state)),
            new Hosting.CredentialsContainer(state.WebAuthn, canFetch: options.HttpClient is not null));
        var trustedTypes = new Hosting.TrustedTypePolicyFactory(() => EnvironmentPolicies.Of(realm, document), violations => CspReporting.Queue(document, null, violations));
        var originKeyed = state.TopLevel.History.ObtainOriginKeyedAgentCluster(state.Origin, Hosting.DocumentOriginAgentClusters.IsRequested(document));
        var host = new Hosting.WindowHost(state, navigator, trustedTypes, originKeyed)
        {
            StopNavigable = () => NavigationBindings.For(document)?.StopLoading(),
        };
        RealmParts.AddOrUpdate(realm, new WindowParts(host, viewport, !state.IsNested));
        DomStringListBindings.Install(realm);
        WindowServicesBindings.Install(realm);
        WebLocksBindings.Install(realm);
        WebGpuBindings.InstallWithNamespaces(realm);
        StorageManagerBindings.Install(realm);
        CachesBindings.InstallWindowCaches(realm, global, navigator.Storage.Shelf?.Caches);
        CredentialManagementBindings.Install(realm);
        WebAuthnBindings.Install(realm);
        WebAuthnRelatedOrigins.Install(realm, options.HttpClient);
        MediaCapabilitiesBindings.Install(realm);
        MediaSourceBindings.InstallWindow(realm);
        PermissionsPolicyBindings.Install(realm);
        TrustedTypesBindings.Install(realm);
        TrustedTypeSinks.Install(realm, trustedTypes);
        StringCompilation.Install(realm, () => EnvironmentPolicies.Of(realm, document), violations => CspReporting.Queue(document, null, violations));
        CspReporting.Install(realm, document);
        InstallNavigatorExtras(realm, navigator);
        InstallEventTargetWrapper<Hosting.MediaQueryList>(realm);
        InstallEventTargetWrapper<Hosting.VisualViewport>(realm);
        WindowServicesBindings.CaptureListenerMethods(realm);
        WindowServicesBindings.InstallWindow(realm, global, host);
        global.DefineOwnProperty("requestResize", PropertyDescriptor.Data(JsValue.Object(
            new JsNativeFunction(realm, "requestResize", 0, (_, _) =>
            {
                if (!IFrameBinding.RequestResize(document))
                {
                    throw DomExceptionBinding.Throw(realm, "NotAllowedError", "This document cannot resize its frame.");
                }
                return JsValue.Undefined;
            }, isConstructor: false)), writable: true, enumerable: true, configurable: true));
        global.DefineOwnProperty("innerWidth",
            PropertyDescriptor.Data(JsValue.Number(options.InnerWidth), writable: true, enumerable: true, configurable: true));
        global.DefineOwnProperty("innerHeight",
            PropertyDescriptor.Data(JsValue.Number(options.InnerHeight), writable: true, enumerable: true, configurable: true));
        global.DefineOwnProperty("devicePixelRatio",
            PropertyDescriptor.Data(JsValue.Number(options.DevicePixelRatio ?? 1), writable: true, enumerable: true, configurable: true));
        InstallScreenExtras(realm, viewport);
        // CSSOM View §4 window.scrollX / scrollY: the viewport's scroll
        // offset, read live from the scroll store's root entry through the
        // layout host. No host → 0, matching
        // a never-scrolled document. pageXOffset/pageYOffset are the spec'd
        // aliases. Readonly attributes per WebIDL: getter only.
        WindowServicesBindings.InstallWindow(realm, global, viewport);
        WindowServicesBindings.InstallWindow(realm, global, address);
        // CSSOM View §4 window.scroll() / scrollTo() / scrollBy(): write the
        // root entry through the host (flush-if-dirty, clamp, store, flag —
        // no relayout). behavior:"smooth" is accepted and treated as instant.
        EventTargetBinding.DefineMethod(realm, global, "scroll",
            (_, args) => WindowScroll(realm, args, relative: false), length: 0);
        EventTargetBinding.DefineMethod(realm, global, "scrollTo",
            (_, args) => WindowScroll(realm, args, relative: false), length: 0);
        EventTargetBinding.DefineMethod(realm, global, "scrollBy",
            (_, args) => WindowScroll(realm, args, relative: true), length: 0);

        // [HTML] Window focus(). Bound by hand because the operation runs on its this value, which can be
        // another window.
        EventTargetBinding.DefineMethod(realm, global, "focus", (thisValue, _) =>
        {
            FocusWindow(WindowReceiver(realm, thisValue, "focus"));
            return JsValue.Undefined;
        }, length: 0);

        // HTML §8.1.4.6 reportError(e).
        EventTargetBinding.DefineMethod(realm, global, "reportError", (_, args) =>
        {
            if (args.Length == 0)
            {
                throw new JsThrow(realm.NewTypeError("reportError: 1 argument required, but only 0 present"));
            }

            EventTargetBinding.ReportException(realm, args[0], "Uncaught");
            return JsValue.Undefined;
        }, length: 1);

        // 4) Window-as-EventTarget convenience: `addEventListener` already
        //    resolves through the prototype chain. Nothing more to do —
        //    `window.addEventListener('load', fn)` and unqualified
        //    `addEventListener('load', fn)` go to the same EventTarget impl.

        // 5) B5-3: optional fetch + XHR install when an HTTP client is supplied.
        BeaconBinding.Install(runtime, IdlInterfaces.ExistingPrototype(realm, "Navigator"), document, state.Keepalive, options.HttpClient);
        if (options.HttpClient is { } httpClient)
        {
            FetchBinding.Install(runtime, httpClient, document);
            FetchBinding.UseKeepaliveGroup(realm, state.Keepalive);
            XhrBinding.Install(runtime, httpClient, document);
            WebSocketBinding.Install(runtime, httpClient, document);
            WebRtcBinding.Install(runtime, document);
        }

        // 6) B5-5: history, storage, cookies, performance. HistoryBinding
        //    installs first so WindowBinding.UrlFor consults its current entry
        //    when other bindings read the document URL during their own setup.
        var traverse = HistoryBinding.Install(runtime, document, state.History);
        if (state.IsNested)
        {
            state.History.EnterDocument(state.Origin, state.ClientId);
        }
        NavigationBinding.Install(runtime, document, state);
        StorageBinding.Install(runtime, document, state.LocalStorageArea, state.SessionStorageArea);
        BroadcastChannelBinding.Install(runtime, state.BroadcastChannels, state.Origin);
        CookieBinding.Install(runtime, document, options.CookieJar ?? options.HttpClient?.CookieJar);
        PerformanceBinding.Install(runtime,
            () => (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalMilliseconds,
            options.MonotonicTimeMs, state.Navigation, state.History.Reload());
        PerformanceBinding.AttachResourceTimings(realm, document);

        // 7) B5-4: MutationObserver / IntersectionObserver / ResizeObserver
        // surfaces. JS-side only — records are not yet produced (see each
        // binding's file-level TODO for the missing DOM/layout hook).
        MutationObserverBinding.Install(runtime, document);
        IntersectionObserverBinding.Install(runtime, document, options.LayoutHost, options.InnerWidth, options.InnerHeight);
        ResizeObserverBinding.Install(runtime, document);

        // 8) getComputedStyle(el, pseudoElt?) — consults the optional
        // ILayoutHost. Returns a CSSStyleDeclaration-shaped object backed
        // by host.GetComputedProperty; with no host installed, every
        // property reads as the empty string (matches an un-styled doc).
        InstallGetComputedStyle(realm, global);
        WindowFindBinding.Install(realm, global);

        // 9) M3-31: Web Crypto minimal surface — crypto.getRandomValues +
        //    crypto.randomUUID. crypto.subtle is intentionally left undefined.
        CryptoBinding.Install(runtime);

        // 10) Interfaces that tools/Starling.IdlGen binds in full. Selection
        //     takes and returns Range objects, so the Range group comes first.
        RangeBindings.Install(realm);
        RangeBindings.InstallOpaqueRange(realm);
        SelectionBindings.Install(realm);
        GeometryBindings.InstallWindow(realm);
        SvgBindings.Install(realm);
        DomParsingBindings.Install(realm);
        if (IdlInterfaces.TryBeginGroup(realm, "HtmlParsing"))
        {
            SanitizerBindings.Install(realm);
            TrustedParserOptions.Install(realm);
            DomParsingBindings.InstallParseHtml(realm);
            DomParsingBindings.InstallPositionalHtml(realm);
            DomParsingBindings.InstallTemplateFor(realm);
            DomParsingBindings.InstallStreamHtml(realm);
        }

        CssomBindings.InstallDeferringStyleAttributes(realm);
        CanvasBindings.Install(realm, options.CanvasHost);
        MediaCaptureBinding.Install(realm, state.MediaCapture);
        WebGLBindings.Install(realm);

        // 12) WPT-07: stash parent-realm env so iframes inside this realm
        //    can fetch their src through the same HTTP client + resolve
        //    relative URLs against the document URL.
        IFrameBinding.RegisterParent(realm, initialUrl, state, options.HttpClient);

        // 13) CSS-V1 JS-OM: window.CSS namespace (Typed OM numeric factories,
        //     CSS.escape, CSS.registerProperty) + CSSStyleValue.parse.
        CssBinding.Install(realm, document);
        WebAnimationsBinding.Install(runtime, document);

        // 14) CSS Font Loading 3: document.fonts (FontFaceSet) + FontFace ctor.
        FontFaceBinding.Install(runtime, document, options.HttpClient);

        // 15) WebAssembly JavaScript API.
        WebAssemblyBinding.Install(runtime);

        // 16) Members that Web IDL describes in full: constants, event handler
        //     attributes and reflected attributes. This runs last, because it
        //     adds members only to the interfaces that exist and never replaces
        //     a member that an installer above defined.
        Generated.DeclarativeMembersGenerated.Install(realm, null);
        EventHandlers.Attach(realm, document);
        return traverse;
    }

    /// <summary>Resolve the runtime that backs the given realm. Returns null
    /// if <see cref="Install"/> was never called.</summary>
    internal static JsRuntime? RuntimeForRealm(JsRealm realm)
        => RealmToRuntime.TryGetValue(realm, out var r) ? r : null;

    // Browsers run a user interaction task before a timer that script sets after it, and a frame runs its due
    // timers before the window's posted tasks. The window's event loop therefore holds these tasks and runs
    // them before its next timer.
    private static void QueueUserInteractionTask(JsRealm realm, Action task)
    {
        if (XhrBinding.LoopFor(realm) is { } loop)
        {
            loop.QueueTask(() => ErrorReporting.RunWithVm(realm, task));
        }
        else
        {
            PopoverBindings.QueueTask(realm, task);
        }
    }

    /// <summary>Make <see cref="RuntimeForRealm"/> find a realm that has no
    /// Window, such as a worker's.</summary>
    internal static void RegisterRuntime(JsRuntime runtime) => RealmToRuntime.AddOrUpdate(runtime.Realm, runtime);

    /// <summary>Resolve the optional layout host for the realm. Bindings
    /// that surface layout-readback APIs (rect, offsets, computed style)
    /// call this; a null result means no snapshot was supplied, and the
    /// binding should fall back to spec-permitted defaults.</summary>
    internal static ILayoutHost? LayoutHostForRealm(JsRealm realm)
        => RealmToLayoutHost.TryGetValue(realm, out var h) ? h : null;

    /// <summary>The layout host of the realm whose active document is <paramref name="document"/>, or null.</summary>
    internal static ILayoutHost? LayoutHostForDocument(Document document)
        => ActiveRealms.TryGetValue(document, out var realm) ? LayoutHostForRealm(realm) : null;

    /// <summary>window.scroll()/scrollTo()/scrollBy() — shared element/window
    /// argument parsing lives in <see cref="NodeBindings.ParseScrollArgs"/>.</summary>
    private static JsValue WindowScroll(JsRealm realm, JsValue[] args, bool relative)
    {
        if (LayoutHostForRealm(realm) is not { } host)
        {
            return JsValue.Undefined;
        }

        var cur = host.GetRootScrollMetrics();
        NodeBindings.ParseScrollArgs(args, relative, cur.ScrollLeft, cur.ScrollTop, out var x, out var y);
        host.SetScrollDestination(null, x, y, relative);
        return JsValue.Undefined;
    }

    /// <summary>Install <c>window.getComputedStyle(elt, pseudoElt)</c>
    /// (CSSOM §9). Each call returns a new read-only declaration that reads
    /// the layout host when a property is read.</summary>
    private static void InstallGetComputedStyle(JsRealm realm, JsObject global)
    {
        var fn = new JsNativeFunction(realm, "getComputedStyle", 1, (_, args) =>
        {
            var element = args.Length > 0 ? DomWrappers.UnwrapElement(args[0]) : null;
            if (element is null)
            {
                throw new JsThrow(realm.NewTypeError("getComputedStyle requires an Element argument"));
            }

            var pseudoElement = args.Length > 1 && !args[1].IsNullish ? IdlMarshal.ToDomString(realm, args[1]) : string.Empty;
            return JsValue.Object(CssomBinding.BuildDeclaration(realm, ComputedStyle(realm, element, pseudoElement)));
        }, isConstructor: false);
        global.DefineOwnProperty("getComputedStyle",
            EventTargetBinding.IdlOperationProperty(JsValue.Object(fn)));
    }

    // CSSOM §9 getComputedStyle steps 3 and 4: a pseudoElt that starts with a
    // colon selects a pseudo-element; one that is not a pseudo-element
    // selector, or names a pseudo-element without a computed style here, has
    // no declarations. The legacy one-colon form names the CSS 2
    // pseudo-elements only.
    internal static ComputedStyleDeclaration ComputedStyle(JsRealm realm, Element element, string pseudoElement, bool typed = false)
    {
        if (!pseudoElement.StartsWith(':'))
        {
            return new ComputedStyleDeclaration(
                () => HasComputedStyle(realm, element),
                name => (typed ? StyleHost(realm, element)?.GetTypedComputedProperty(element, name)
                    : StyleHost(realm, element)?.GetComputedProperty(element, name)) ?? string.Empty,
                () => StyleHost(realm, element)?.GetComputedCustomPropertyNames(element) ?? []);
        }

        if (ParseComputedPseudo(pseudoElement) is not { } pseudo)
        {
            return ComputedStyleDeclaration.Empty();
        }

        var argument = pseudo switch
        {
            NamedPseudoElementSelector named => named.Argument,
            ScrollButtonSelector button => button.Direction,
            _ => null,
        };
        return new ComputedStyleDeclaration(
            () => HasComputedStyle(realm, element),
            property => StyleHost(realm, element)?.GetComputedPseudoProperty(element, pseudo.Name, argument, property) ?? string.Empty,
            () => []);
    }

    private static PseudoElementSelector? ParseComputedPseudo(string text)
    {
        var values = new CssParser(text).ParseComponentValueList();
        // A selector list admits trailing whitespace. A pseudo-element
        // query must consist of just the pseudo-element selector.
        if (values is not [CssTokenValue { Token.Type: CssTokenType.Colon }, CssTokenValue { Token.Type: CssTokenType.Ident }]
            and not [CssTokenValue { Token.Type: CssTokenType.Colon }, CssTokenValue { Token.Type: CssTokenType.Colon },
                CssTokenValue { Token.Type: CssTokenType.Ident } or CssFunction])
        {
            return null;
        }

        try
        {
            // The selector parser handles legacy colons, escapes, argument
            // syntax and implicit function closure at the end of the input.
            var selectors = SelectorParser.ParseSelectorList(values).Selectors;
            return selectors is [{ Parts: [{ Compound.SimpleSelectors: [PseudoElementSelector pseudo] }] }]
                && pseudo.Kind is not (PseudoElement.Unknown or PseudoElement.Part or PseudoElement.Slotted)
                && pseudo is not NamedPseudoElementSelector { Argument: null } and not NamedPseudoElementSelector { Classes.Count: > 0 }
                    ? pseudo : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // The layout of the element's own document computes its style, also for a
    // call from the window of another document.
    private static ILayoutHost? StyleHost(JsRealm realm, Element element) =>
        element.OwnerDocument is { } document && !ReferenceEquals(document, AssociatedDocument(realm))
            ? LayoutHostForDocument(document)
            : LayoutHostForRealm(realm);

    // CSSOM §9 getComputedStyle step 5: an element has a computed style when
    // it is in the flat tree of a document with a browsing context, and each
    // container of that browsing context is being rendered.
    private static bool HasComputedStyle(JsRealm realm, Element element)
    {
        if (element.OwnerDocument is not { } document || !FlatTree.Contains(element))
        {
            return false;
        }

        while (true)
        {
            if (ActiveRealm(document) is null && IFrameBinding.WindowForDocument(realm, document) is null)
            {
                return false;
            }

            if (Hosting.FrameContext.FrameOf(document) is not { } frame)
            {
                return true;
            }

            if (frame.OwnerDocument is not { } container || ReferenceEquals(container, document)
                || LayoutHostForDocument(container) is not { } layout || !layout.TryGetBoundingClientRect(frame, out _))
            {
                return false;
            }

            document = container;
        }
    }

    /// <summary>Build (or return cached) Location object for a document. The
    /// object is identity-stable per document so
    /// <c>location === location</c> holds.</summary>
    internal static JsObject LocationObjectFor(JsRealm realm, Document doc)
    {
        if (LocationCache.TryGetValue(doc, out var existing))
        {
            return existing;
        }

        var location = new Hosting.WindowLocation(
            () => UrlFor(realm, doc),
            () => (JsVm.RunningRealm is { } running && RealmToDocument.TryGetValue(running, out var entry) ? entry : doc).BaseUrl,
            // Only script of the window's own origin reaches this Location: other origins get a CrossOriginLocation.
            (url, replace) =>
            {
                var source = JsVm.RunningRealm is { } running && RealmToDocument.TryGetValue(running, out _) ? running : realm;
                if (!LocationNavigate(source, realm, doc, url, replace))
                {
                    throw DomException.Create("SecurityError", "The sandbox of the calling frame does not allow it to navigate this window.");
                }
            },
            () =>
            {
                var outcome = NavigationOutcome.CrossDocument;
                if (NavigationBindings.For(doc) is { } navigation)
                {
                    navigation.Run(() => outcome = navigation.Reload(UserInvolvement.None, null, null));
                }

                if (outcome == NavigationOutcome.CrossDocument)
                {
                    realm.ConsoleSink(ConsoleLevel.Warn, "location.reload() ignored: reloading is not wired.");
                }
            },
            new DomStringList(Hosting.FrameContext.AncestorOrigins(doc)));
        var loc = IdlInterfaces.Wrap(realm, location).AsObject;

        // HTML Location object creation steps: an own valueOf and an undefined
        // @@toPrimitive, both non-writable, non-enumerable and non-configurable.
        loc.DefineOwnProperty("valueOf",
            PropertyDescriptor.Data(realm.ObjectPrototype.Get("valueOf"), writable: false, enumerable: false, configurable: false));
        loc.DefineOwnProperty(SymbolCtor.ToPrimitive,
            PropertyDescriptor.Data(JsValue.Undefined, writable: false, enumerable: false, configurable: false));
        LocationCache.Add(doc, loc);
        return loc;
    }

    /// <summary>Resolve the URL string assigned to a document on install.
    /// Defaults to <c>about:blank</c> when none was specified. When the realm
    /// has a session history installed, its current entry takes precedence so
    /// <c>history.pushState</c> is reflected in <c>location.href</c>.</summary>
    internal static string UrlFor(JsRealm realm, Document doc)
    {
        if (DocumentHasBrowsingContext(realm, doc) && Hosting.DocumentAddress.For(doc) is { } address)
        {
            return RealmToDocument.TryGetValue(realm, out var main) && ReferenceEquals(main, doc) ? address.CurrentUrl : address.InitialUrl;
        }
        if (ParsedDocumentUrls.TryGetValue(doc, out var parsedUrl))
        {
            return parsedUrl;
        }

        // createDocument / createHTMLDocument produce documents with no browsing
        // context — their URL is "about:blank".
        return "about:blank";
    }

    /// <summary>Gives a document made by DOMParser its URL. The document stays
    /// without a browsing context.</summary>
    internal static void SetParsedDocumentUrl(Document doc, string url)
    {
        ParsedDocumentUrls.AddOrUpdate(doc, url);
        doc.SetUrl(global::Starling.Url.UrlParser.Parse(url) is { IsOk: true } parsed ? parsed.Value : AboutBlankUrl, aboutBaseUrl: null);
    }

    /// <summary>Fetch "determine request's referrer" for a request whose referrer is
    /// the client: the URL of <paramref name="document"/>, or of the nearest container
    /// that is not an iframe srcdoc document. Null when the URL does not parse.</summary>
    internal static global::Starling.Url.Url? ReferrerSource(JsRealm realm, Document document)
    {
        while (Hosting.FrameContext.FrameDocumentUrl(document) == "about:srcdoc"
            && Hosting.FrameContext.FrameOf(document)?.OwnerDocument is { } container)
        {
            document = container;
        }

        return global::Starling.Url.UrlParser.Parse(UrlFor(realm, document)) is { IsOk: true } parsed ? parsed.Value : null;
    }

    private static readonly global::Starling.Url.Url AboutBlankUrl = global::Starling.Url.UrlParser.Parse("about:blank").Value;

    /// <summary>HTML §7.2.2: the associated Document of the realm's Window.</summary>
    private static readonly ConditionalWeakTable<JsRealm, Func<JsValue>> TopResolvers = new();

    // The results the unforgeable getters hold, so a read skips the call. Each is
    // cleared where its result can change: document and location when an install
    // rebinds the realm, and top when the realm becomes a frame's.
    private sealed class WindowHeldValues
    {
        public JsGetterValue Window { get; } = new();

        public JsGetterValue Document { get; } = new();

        public JsGetterValue Location { get; } = new();

        public JsGetterValue Top { get; } = new();
    }

    private static readonly ConditionalWeakTable<JsRealm, WindowHeldValues> HeldValues = new();

    /// <summary>Makes <c>top</c> in <paramref name="realm"/> read <paramref name="top"/>
    /// at each access: a frame's top-level window is outside its own realm and
    /// changes as the frame moves.</summary>
    internal static void SetTop(JsRealm realm, Func<JsValue> top)
    {
        TopResolvers.AddOrUpdate(realm, top);
        if (HeldValues.TryGetValue(realm, out var held))
        {
            held.Top.Clear();
        }
    }

    private static void DefineUnforgeable(JsRealm realm, JsObject global, string name, JsGetterValue held, Func<JsValue> getter,
        Func<JsValue, JsValue[], JsValue>? setter = null)
    {
        if (global.GetOwnPropertyDescriptor(name) is { Configurable: false })
        {
            return;
        }

        var get = new JsNativeFunction(realm, $"get {name}", 0, (_, _) => getter(), isConstructor: false) { Result = held };
        var set = setter is null ? null : new JsNativeFunction(realm, $"set {name}", 1, setter, isConstructor: false);
        global.DefineOwnProperty(name, PropertyDescriptor.Accessor(get, set, enumerable: true, configurable: false));
    }

    internal static bool IsWindowRealm(JsRealm realm) => RealmToDocument.TryGetValue(realm, out _);

    internal static Document AssociatedDocument(JsRealm realm) =>
        RealmToDocument.TryGetValue(realm, out var document)
            ? document
            : throw new InvalidOperationException("WindowBinding.Install has not run for this realm.");

    /// <summary>HTML "scripting is disabled" for the window of <paramref name="realm"/>.
    /// A realm without a window, such as a worker's, is not sandboxed.</summary>
    internal static bool IsScriptingDisabled(JsRealm realm) =>
        RealmToDocument.TryGetValue(realm, out var document) && DocumentSandboxing.ScriptingDisabled(document);

    internal static bool IsAssociatedDocument(JsRealm realm, Document doc) =>
        RealmToDocument.TryGetValue(realm, out var document) && ReferenceEquals(document, doc);

    internal static JsRealm? ActiveRealm(JsRealm realm, Document doc) =>
        ActiveRealms.TryGetValue(doc, out var active) ? active : IFrameBinding.RealmForDocument(realm, doc);

    internal static void DeactivateDocument(Document doc)
    {
        FullscreenBindings.Unload(doc);
        ActiveRealms.Remove(doc);
        MarkDocumentDestroyed(doc);
        NavigationBindings.For(doc)?.CancelFormPlans();
    }

    internal static void MarkDocumentDestroyed(Document doc)
    {
        doc.WindowDiscarded = true;
        DomParsingBindings.DocumentDestroyed(doc);
    }

    internal static JsRealm? ActiveRealm(Document doc) => ActiveRealms.TryGetValue(doc, out var realm) ? realm : null;

    /// <summary>HTML window.name of the realm's top-level window, or null when the realm's window is a frame's.</summary>
    internal static string? TopLevelName(JsRealm realm) =>
        RealmParts.TryGetValue(realm, out var parts) && parts.IsTopLevel ? parts.Host.Name : null;

    /// <summary>True when the document is the realm's own document or an iframe's
    /// content document — i.e. associated with a browsing context. A document
    /// made by createDocument/createHTMLDocument is not.</summary>
    internal static bool DocumentHasBrowsingContext(JsRealm realm, Document doc)
        => (RealmToDocument.TryGetValue(realm, out var main) && ReferenceEquals(main, doc))
            || IFrameBinding.WindowForDocument(realm, doc) is not null;

    /// <summary>HTML "Location-object navigate" of the window <paramref name="target"/>, whose
    /// document is <paramref name="doc"/>, by script of the window <paramref name="source"/>, whose
    /// origin is the initiator. <paramref name="url"/> is absolute. False, with nothing navigated, when the sandbox of the source's document does not
    /// allow it to navigate the target; the caller then throws <c>SecurityError</c>.</summary>
    internal static bool LocationNavigate(JsRealm source, JsRealm target, Document doc, string url, bool replace)
    {
        if (!DocumentSandboxing.AllowedToNavigate(source, target))
        {
            return false;
        }

        if (NavigationBindings.For(doc) is not { } navigation
            || navigation.NavigateLocation(url, replace, InitiatorFor(source)) != NavigationOutcome.Handled)
        {
            target.ConsoleSink(ConsoleLevel.Warn, $"Navigation to {url} ignored: cross-document navigation is not wired.");
        }

        return true;
    }

    // HTML "Location-object navigate": the source document is that of the script that navigates.
    private static Hosting.NavigationInitiator InitiatorFor(JsRealm source)
    {
        var document = AssociatedDocument(source);
        return NavigationContext.InitiatorOf(WindowProxies.OriginOf(source), document, UrlFor(source, document), null, UserInvolvement.None);
    }

    internal static bool IsActiveDocument(JsRealm realm, Document doc) =>
        ActiveRealms.TryGetValue(doc, out var active) && ReferenceEquals(active, realm);

    // Web IDL §3.7.3 and §3.7.4: Window.prototype inherits from the named properties
    // object, which inherits from EventTarget.prototype and has no interface object.
    private static JsObject InstallWindowInterface(JsRealm realm)
    {
        if (realm.WindowPrototype is { } installed)
        {
            return installed;
        }

        var prototype = IdlInterfaces.Define<Hosting.WindowHost>(realm, "Window", "EventTarget");
        var namedProperties = new WindowNamedProperties(realm,
            realm.EventTargetPrototype ?? throw new InvalidOperationException("EventTarget is installed before Window."));
        NamedPropertiesObjects.AddOrUpdate(realm, namedProperties);
        prototype.SetPrototypeOf(namedProperties);
        return prototype;
    }

    private static Func<double> StopwatchClock()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        return () => stopwatch.Elapsed.TotalMilliseconds;
    }

    private static void InstallNavigatorExtras(JsRealm realm, Hosting.WindowNavigator navigator)
    {
        var prototype = IdlInterfaces.ExistingPrototype(realm, "Navigator");
        if (prototype.HasOwn("webdriver"))
        {
            return;
        }

        // The pinned IDL has no WebDriver or Beacon fragment for the generator to read.
        EventTargetBinding.DefineAccessor(realm, prototype, "webdriver", (thisValue, _) =>
            JsValue.Boolean(IdlMarshal.Receiver<Hosting.WindowNavigator>(realm, thisValue, "Navigator", "webdriver").Webdriver));

        // HTML "navigator compatibility mode": taintEnabled() and oscpu exist only in Gecko
        // mode, a condition the generator cannot express.
        if (navigator.Compatibility == Hosting.NavigatorCompatibility.Gecko)
        {
            EventTargetBinding.DefineMethod(realm, prototype, "taintEnabled", (thisValue, _) =>
                JsValue.Boolean(IdlMarshal.Receiver<Hosting.WindowNavigator>(realm, thisValue, "Navigator", "taintEnabled").TaintEnabled()), length: 0);
            EventTargetBinding.DefineAccessor(realm, prototype, "oscpu", (thisValue, _) =>
                JsValue.String(IdlMarshal.Receiver<Hosting.WindowNavigator>(realm, thisValue, "Navigator", "oscpu").Oscpu));
        }
    }

    // Script listeners on a generated EventTarget interface reach its implementation.
    private static void InstallEventTargetWrapper<T>(JsRealm realm) where T : EventTarget =>
        IdlInterfaces.RegisterWrapper<T>(realm, (prototype, target) =>
        {
            var wrapper = new IdlInterfaces.PlatformObject(realm, prototype, target);
            EventTargetBinding.BindWrapper(wrapper, target);
            return wrapper;
        });

    // availLeft, availTop and orientation predate the Screen interface binding. Pages read
    // them for sizing heuristics, so they stay as own properties of the screen object.
    private static void InstallScreenExtras(JsRealm realm, Hosting.WindowViewport viewport)
    {
        var screen = IdlInterfaces.Wrap(realm, viewport.Screen).AsObject;
        screen.DefineOwnProperty("availLeft", PropertyDescriptor.Data(JsValue.Number(0), writable: false, enumerable: true, configurable: true));
        screen.DefineOwnProperty("availTop", PropertyDescriptor.Data(JsValue.Number(0), writable: false, enumerable: true, configurable: true));
        var orientation = new JsObject(realm.ObjectPrototype);
        orientation.DefineOwnProperty("type",
            PropertyDescriptor.Data(JsValue.String(viewport.Orientation), writable: false, enumerable: true, configurable: true));
        orientation.DefineOwnProperty("angle",
            PropertyDescriptor.Data(JsValue.Number(0), writable: false, enumerable: true, configurable: true));
        foreach (var m in new[] { "addEventListener", "removeEventListener" })
        {
            orientation.DefineOwnProperty(m, PropertyDescriptor.Data(
                JsValue.Object(new JsNativeFunction(realm, m, 2, (_, _) => JsValue.Undefined, isConstructor: false)),
                writable: true, enumerable: false, configurable: true));
        }

        screen.DefineOwnProperty("orientation",
            PropertyDescriptor.Data(JsValue.Object(orientation), writable: false, enumerable: true, configurable: true));
    }

    /// <summary>The host changed the viewport size. Runs the CSSOM View resize steps for
    /// the visual viewport, then reports media query changes. The caller has already
    /// updated <c>innerWidth</c> and <c>innerHeight</c> and fired the window's resize.</summary>
    public static void ViewportResized(JsRuntime runtime, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!RealmParts.TryGetValue(runtime.Realm, out var parts))
        {
            return;
        }

        if (parts.Viewport.Resize(width, height))
        {
            parts.Viewport.VisualViewport.DispatchEvent(new Event("resize") { IsTrusted = true });
        }

        ReportMediaQueryChanges(runtime);
    }

    internal static bool HasMediaQueries(JsRuntime runtime)
        => RealmParts.TryGetValue(runtime.Realm, out var parts) && parts.Viewport.HasMediaQueries;

    /// <summary>CSSOM View "evaluate media queries and report changes": fires
    /// <c>change</c> at each MediaQueryList whose result flipped since the last report.</summary>
    public static void ReportMediaQueryChanges(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!RealmParts.TryGetValue(runtime.Realm, out var parts))
        {
            return;
        }

        foreach (var (target, change) in parts.Viewport.ReportMediaQueryChanges())
        {
            change.IsTrusted = true;
            target.DispatchEvent(change);
        }
    }


    /// <summary>Ends the window's Web Locks client: its held locks are released
    /// and its pending requests dropped.</summary>
    public static void ReleaseLocks(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (RealmParts.TryGetValue(runtime.Realm, out var parts))
        {
            parts.Host.Navigator.Locks.Close();
        }
    }

    /// <summary>HTML activation notification for an input event the host is about to
    /// dispatch. Only activation triggering input events change the state. The window's
    /// ancestors, and the frames within it of the same origin, are activated too.</summary>
    public static void NotifyUserActivation(JsRuntime runtime, Event inputEvent)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var realm = runtime.Realm;
        if (!RealmParts.TryGetValue(realm, out var parts) || !parts.Host.Navigator.UserActivation.Notify(inputEvent))
        {
            return;
        }

        HtmlCloseWatcher.NotifyActivation(AssociatedDocument(realm));
        for (var ancestor = IFrameBinding.ParentWindow(realm); ancestor is not null; ancestor = IFrameBinding.ParentWindow(ancestor))
        {
            NavigatorFor(ancestor)?.UserActivation.Notify(inputEvent);
            HtmlCloseWatcher.NotifyActivation(AssociatedDocument(ancestor));
        }

        foreach (var frame in IFrameBinding.DescendantWindows(realm))
        {
            if (WindowProxies.SameOrigin(realm, frame))
            {
                NavigatorFor(frame)?.UserActivation.Notify(inputEvent);
                HtmlCloseWatcher.NotifyActivation(AssociatedDocument(frame));
            }
        }
    }

    /// <summary>[HTML] The "allow focus steps" for <paramref name="target"/>: true when the document is allowed
    /// to use the <c>focus-without-user-activation</c> feature, or when its window has transient activation.
    /// The focus() methods of Window and of elements run them first.</summary>
    internal static bool AllowsFocus(Document target) =>
        Hosting.DocumentPermissionsPolicies.IsAllowedToUse(target, Net.Permissions.PolicyControlledFeature.FocusWithoutUserActivation)
        || (ActiveRealm(target) is { } realm && HasTransientActivation(realm));

    /// <summary>[HTML] The Window focus() method steps for the window of <paramref name="target"/>. A window
    /// whose document no navigable shows, such as the window of a removed frame, has no navigable, so nothing
    /// happens.</summary>
    internal static void FocusWindow(JsRealm target)
    {
        var document = AssociatedDocument(target);
        if (Hosting.DocumentPermissionsPolicies.IsFullyActive(document) && AllowsFocus(document))
        {
            HtmlFocus.FocusWindow(document, EventDispatch.Direct);
        }
    }

    internal static JsRealm? RealmOfWindow(JsObject global) =>
        WindowRealms.TryGetValue(global, out var realm) ? realm : null;

    // [Web IDL] An operation of Window runs on its this value, or on the realm's window when that is undefined
    // or null. Another window is the window object itself or its cross-origin view.
    internal static JsRealm WindowReceiver(JsRealm realm, JsValue thisValue, string operation)
    {
        if (thisValue.IsNullish)
        {
            return realm;
        }

        if (thisValue.IsObject)
        {
            if (thisValue.AsObject is CrossOriginWindow crossOrigin)
            {
                return crossOrigin.Target;
            }

            if (RealmOfWindow(thisValue.AsObject) is { } target)
            {
                return target;
            }
        }

        throw new JsThrow(realm.NewTypeError($"Failed to execute '{operation}' on 'Window': Illegal invocation"));
    }

    /// <summary>HTML transient activation of the realm's window. A realm without a window has none.</summary>
    internal static bool HasTransientActivation(JsRealm realm) =>
        RealmParts.TryGetValue(realm, out var parts) && parts.Host.Navigator.UserActivation.IsActive;

    internal static void ConsumeActivation(JsRealm realm)
    {
        var top = WindowProxies.TopOf(realm);
        NavigatorFor(top)?.UserActivation.Consume();
        foreach (var frame in IFrameBinding.DescendantWindows(top))
        {
            NavigatorFor(frame)?.UserActivation.Consume();
        }
    }

    /// <summary>The navigator of the realm's window, or null for a realm without one.</summary>
    private static Hosting.StorageShelf? Shelf(Hosting.WindowState state) =>
        state.StorageKey is { } key ? new Hosting.StorageShelf(key, state.Caches.ForKey(key)) : null;

    internal static Hosting.WindowNavigator? NavigatorFor(JsRealm realm) =>
        RealmParts.TryGetValue(realm, out var parts) ? parts.Host.Navigator : null;

    /// <summary>HTML <c>window.originAgentCluster</c> for the realm's window. False for a realm without one.</summary>
    internal static bool IsOriginKeyed(JsRealm realm) =>
        RealmParts.TryGetValue(realm, out var parts) && parts.Host.OriginAgentCluster;

    /// <summary>Dispatches <c>DOMContentLoaded</c> on the document for host-driven document loading.</summary>
    public static void FireDomContentLoaded(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!RealmToDocument.TryGetValue(runtime.Realm, out var doc))
        {
            return;
        }
        // The event bubbles from the document to the window.
        doc.DispatchEvent(new Event("DOMContentLoaded", new EventInit(Bubbles: true)) { IsTrusted = true });
        ServiceWorkerBinding.ContainerFor(runtime.Realm)?.StartMessages();

        // HTML "process the iframe attributes" for frames that were connected before this window attached its
        // frame steps. A frame that has processed them already is skipped.
        if (doc.DocumentElement is { } root)
        {
            foreach (var el in root.DescendantElements().ToList())
            {
                if (HtmlIFrameElements.CanLoadEmbeddedResource(el)
                    || (IFrameBinding.IsFrameElement(el) && (!string.IsNullOrEmpty(el.GetAttribute("src")) || el.HasAttribute("srcdoc"))))
                {
                    IFrameBinding.LoadSubframeNow(runtime.Realm, el);
                }
            }
        }
    }

    /// <summary>Dispatches <c>load</c> on the window target after host-driven
    /// document loading completes, then <c>pageshow</c>.</summary>
    public static void FireLoad(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var realm = runtime.Realm;
        if (NavigationBindings.For(AssociatedDocument(realm)) is { } navigation)
        {
            navigation.RunLoadEvent(() => FireWindowEvent(realm, new Event("load"), legacyTargetOverride: true));
            navigation.StartDeclarativeRefresh(delayMs: null);
        }
        else
        {
            FireWindowEvent(realm, new Event("load"), legacyTargetOverride: true);
        }

        FirePageTransition(realm, "pageshow");
    }

    public static void FireBeforeUnload(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var document = AssociatedDocument(runtime.Realm);
        if (document.UnloadCounter != 0)
        {
            return;
        }

        document.UnloadCounter++;
        try
        {
            FireWindowEvent(runtime.Realm, new BeforeUnloadEvent("beforeunload", new EventInit(Cancelable: true)), legacyTargetOverride: true);
        }
        finally
        {
            document.UnloadCounter--;
        }
    }

    /// <summary>HTML "unload a document": <c>pagehide</c>, then the visibility state becomes hidden, which fires
    /// <c>visibilitychange</c> at a visible document, then <c>unload</c>.</summary>
    public static void FireUnload(JsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var document = AssociatedDocument(runtime.Realm);
        document.UnloadCounter++;
        try
        {
            FirePageTransition(runtime.Realm, "pagehide");
            document.UpdateVisibilityState(DocumentVisibilityState.Hidden);
            FireWindowEvent(runtime.Realm, new Event("unload"), legacyTargetOverride: true);
        }
        finally
        {
            document.UnloadCounter--;
        }
    }

    // [HTML] "fire a page transition event". Starling keeps no back/forward
    // cache, so a page is never persisted.
    private static void FirePageTransition(JsRealm realm, string type) =>
        FireWindowEvent(realm, new PageTransitionEvent(type, new EventInit(Bubbles: true, Cancelable: true)) { Persisted = false },
            legacyTargetOverride: true);

    internal static void FireWindowEvent(JsRealm realm, Event ev, bool legacyTargetOverride = false)
    {
        if (EventTargetBinding.ResolveHost(JsValue.Object(realm.GlobalObject)) is not { } hostTarget)
        {
            return;
        }

        ev.IsTrusted = true;
        EventDispatcher.Dispatch(hostTarget, ev, legacyTargetOverride ? AssociatedDocument(realm) : null);
    }

}

internal static partial class WindowServicesBindings
{
    private static readonly ConditionalWeakTable<JsObject, JsArray> Languages = [];

    // HTML "cannot show simple dialogs" step 3 optionally returns true. Starling has no dialog
    // surface, so alert() returns after converting its argument.
    private static partial JsValue WindowAlert(JsRealm realm, Hosting.WindowHost self, JsObject wrapper, JsValue[] args)
    {
        if (args.Length > 0)
        {
            IdlMarshal.ToDomString(realm, args[0]);
        }

        return JsValue.Undefined;
    }

    // HTML isSecureContext reports the environment, which the document's own URL
    // cannot decide: a frame also depends on its ancestors.
    private static partial JsValue WindowIsSecureContext(JsRealm realm, Hosting.DocumentAddress self, JsObject wrapper) =>
        JsValue.Boolean(IdlInterfaces.IsSecureContext(realm));

    // CSSOM View: addListener and removeListener append or remove a change listener with
    // capture false, the same as the EventTarget methods.
    private static partial JsValue MediaQueryListAddListener(JsRealm realm, Hosting.MediaQueryList self, JsValue[] args) =>
        ChangeListener(realm, self, args, "addEventListener");

    private static partial JsValue MediaQueryListRemoveListener(JsRealm realm, Hosting.MediaQueryList self, JsValue[] args) =>
        ChangeListener(realm, self, args, "removeEventListener");

    private static readonly ConditionalWeakTable<JsRealm, Dictionary<string, JsValue>> ListenerMethods = [];

    /// <summary>Keeps the EventTarget methods before page script can replace them.</summary>
    internal static void CaptureListenerMethods(JsRealm realm) =>
        ListenerMethods.AddOrUpdate(realm, new Dictionary<string, JsValue>(StringComparer.Ordinal)
        {
            ["addEventListener"] = realm.EventTargetPrototype!.Get("addEventListener"),
            ["removeEventListener"] = realm.EventTargetPrototype!.Get("removeEventListener"),
        });

    private static JsValue ChangeListener(JsRealm realm, Hosting.MediaQueryList self, JsValue[] args, string method)
    {
        var callback = IdlMarshal.Argument(args, 0);
        if (callback.IsNullish)
        {
            return JsValue.Undefined;
        }

        if (!callback.IsObject)
        {
            throw new JsThrow(realm.NewTypeError($"Failed to execute '{method}' on 'MediaQueryList': the callback is not an object."));
        }

        var methods = ListenerMethods.GetValue(realm, static _ => throw new InvalidOperationException("WindowBinding.Install has not run for this realm."));
        AbstractOperations.Call(realm.ActiveVm, methods[method], IdlInterfaces.Wrap(realm, self), [JsValue.String("change"), callback]);
        return JsValue.Undefined;
    }

    private static partial Func<Hosting.MediaQueryListEvent> ConstructMediaQueryListEvent(JsRealm realm, JsValue[] args)
    {
        var type = IdlMarshal.Argument(args, 0);
        if (type.IsUndefined)
        {
            throw new JsThrow(realm.NewTypeError("Failed to construct 'MediaQueryListEvent': 1 argument required, but only 0 present."));
        }

        var typeName = IdlMarshal.ToDomString(realm, type);
        var init = IdlMarshal.Argument(args, 1);
        if (!init.IsNullish && !init.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("Failed to construct 'MediaQueryListEvent': the init argument is not an object."));
        }

        // Web IDL dictionary conversion: inherited EventInit members first, then this
        // dictionary's members in lexicographic order.
        var eventInit = EventTargetBinding.ReadInit(init);
        var matches = init.IsObject && JsValue.ToBoolean(init.AsObject.Get("matches"));
        var media = init.IsObject && init.AsObject.Get("media") is { IsUndefined: false } value ? IdlMarshal.ToDomString(realm, value) : "";
        return () => new Hosting.MediaQueryListEvent(typeName, eventInit) { Media = media, Matches = matches };
    }

    private static partial JsValue NavigatorLanguages(JsRealm realm, Hosting.WindowNavigator self, JsObject wrapper) =>
        JsValue.Object(Languages.GetValue(wrapper, _ => new JsArray(realm, [.. self.Languages.Select(JsValue.String)])));
}

/// <summary>Optional knobs for <see cref="WindowBinding.Install"/>.</summary>
public readonly record struct WindowInstallOptions(
    string? UserAgent = null,
    double InnerWidth = 0,
    double InnerHeight = 0,
    StarlingHttpClient? HttpClient = null,
    CookieJar? CookieJar = null,
    ILayoutHost? LayoutHost = null,
    Func<double>? MonotonicTimeMs = null)
{
    /// <summary>Value of <c>window.devicePixelRatio</c>; null means 1.</summary>
    public double? DevicePixelRatio { get; init; }

    /// <summary>Draws the realm's canvases; null makes <c>getContext('2d')</c> return null.</summary>
    public CanvasHost? CanvasHost { get; init; }
}

internal static class ConditionalWeakTableExtensions
{
    public static void AddOrUpdate<TKey, TValue>(this ConditionalWeakTable<TKey, TValue> table, TKey key, TValue value)
        where TKey : class where TValue : class
    {
        if (table.TryGetValue(key, out _))
        {
            table.Remove(key);
        }

        table.Add(key, value);
    }
}
