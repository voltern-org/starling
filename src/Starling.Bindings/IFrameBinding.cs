using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Codecs;
using Starling.Common;
using Starling.Common.Encoding;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Html;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Permissions;
using FrameContext = Starling.Js.Hosting.FrameContext;

namespace Starling.Bindings;

/// <summary>
/// WPT-07 — minimal HTMLIFrameElement / browsing-context surface. Each
/// <c>&lt;iframe&gt;</c> gets a <see cref="BrowsingContext"/>: a nested
/// <see cref="Document"/>, optionally a nested <see cref="JsRuntime"/> with its
/// own Window bindings. Lifetime is tied to the element via a
/// <see cref="ConditionalWeakTable{TKey,TValue}"/> — when the iframe goes away,
/// so does its context.
/// </summary>
/// <remarks>
/// <para>Scope: just what WPT's iframe-driven tests touch.
/// <c>contentDocument</c>/<c>contentWindow</c> work; <c>src</c> fetches +
/// parses + runs scripts in a fresh realm and fires <c>load</c> on the
/// iframe. A window of another origin is a <see cref="CrossOriginWindow"/>.
/// Same-origin frame windows have no <c>postMessage</c>, and frames have no history. The
/// engine, not this binding, paints a frame's child document.</para>
/// <para>The loader uses the parent's <see cref="StarlingHttpClient"/> so
/// loopback test servers (WPT corpus) are reachable from inside frames
/// without each frame standing up its own client.</para>
/// </remarks>
public static partial class IFrameBinding
{
    // HTML lets an implementation bound nesting; a page that frames itself stops here.
    internal const int MaxFrameDepth = 8;

    // Each loaded frame has its own window, realm and painted surface. A page holds
    // at most this many frame windows and frame loads in flight, across all levels.
    // A frame past the cap waits on its initial about:blank, without a load event,
    // until a frame window ends or a load finishes without one.
    internal const int MaxFrameWindows = 100;

    private static readonly ConditionalWeakTable<Element, BrowsingContext> Contexts = new();
    private static readonly ConditionalWeakTable<Document, object> ErrorDocuments = new();
    private static readonly object ErrorDocumentMark = new();
    private static readonly ConditionalWeakTable<JsRealm, ParentEnv> Parents = new();
    private static readonly ConditionalWeakTable<JsRealm, Func<BrowsingContext, JsRuntime>> WindowFactories = new();

    /// <summary>Gives the frames of <paramref name="realm"/>'s window their windows
    /// through <paramref name="create"/>, which returns a runtime with the Window
    /// bindings installed for the context's document. Without one, a frame gets a
    /// window with no timers, tasks or event loop.</summary>
    internal static void RegisterWindowFactory(JsRealm realm, Func<BrowsingContext, JsRuntime> create) =>
        WindowFactories.AddOrUpdate(realm, create);

    public sealed record PendingSheet(Task Fetch, Action Apply, bool BlocksScripts);

    public sealed class FrameResources(
        Func<Element, CancellationToken, PendingSheet?> startSheet, Func<Action, bool> delayLoad,
        Action<Js.Hosting.IScriptSession, Js.Hosting.ScriptFetcherDelegate, CancellationToken> attachLinks)
    {
        private readonly List<PendingSheet> _sheets = [];

        public bool HasPendingSheets => _sheets.Count != 0;

        public Func<(double Width, double Height)>? MeasureContent { get; init; }

        /// <summary>When provided, each child document gets a fetcher with its
        /// own module sources, preloaded responses and resource timings.</summary>
        public Func<Js.Hosting.WindowState, CancellationToken, Js.Hosting.ScriptFetcherDelegate>? CreateScriptFetcher { get; init; }

        internal void AttachLinks(Backend.StarlingScriptSession session, Js.Hosting.ScriptFetcherDelegate fetcher) =>
            attachLinks(session, fetcher, session.Lifetime);

        internal bool DelayLoad(Action resume) => delayLoad(resume);

        internal void StartSheet(Element element, CancellationToken ct)
        {
            if (startSheet(element, ct) is { } sheet)
            {
                _sheets.Add(sheet);
            }
        }

        // HTML §4.2.7: only sheets the parser has reached can block a script. Apply them on the page thread.
        internal PendingSheet? ApplyReadySheets(bool blockingOnly)
        {
            for (var i = 0; i < _sheets.Count;)
            {
                var sheet = _sheets[i];
                if (blockingOnly && !sheet.BlocksScripts)
                {
                    i++;
                    continue;
                }

                if (!sheet.Fetch.IsCompleted)
                {
                    return sheet;
                }

                _sheets.RemoveAt(i);
                if (sheet.Fetch.IsCompletedSuccessfully)
                {
                    sheet.Apply();
                }
            }

            return null;
        }
    }

    // HTML §4.2.7 checks the immediate container, not every ancestor. Top-level sheets settle before parsing frames.
    private static PendingSheet? BlockingSheet(BrowsingContext ctx)
    {
        if (ctx.Resources?.ApplyReadySheets(blockingOnly: true) is { } pending)
        {
            return pending;
        }

        return ctx.Frame.OwnerDocument is { } owner && FrameContext.FrameOf(owner) is { } container
            ? TryGetContext(container)?.Resources?.ApplyReadySheets(blockingOnly: true) : null;
    }

    /// <summary>Per-iframe nested browsing context. Holds the nested document
    /// (always) and the nested runtime + window object (lazily, on first
    /// <c>contentWindow</c> read or src load).</summary>
    public sealed class BrowsingContext
    {
        internal FrameContext Context { get; }

        /// <summary>The client id that the frame's navigation in progress reserved for the
        /// window it creates; null when no navigation reserved one.</summary>
        internal string? ReservedClientId { get; set; }
        internal Document? NavigatingFrom { get; set; }
        internal string ActiveClientId { get; set; } = "";
        public Element Frame => Context.Frame;
        public Document Document => Context.Document;
        public JsRuntime? Runtime { get; internal set; }
        public JsObject? WindowObject => Runtime?.Global;
        public string DocumentUrl => Context.DocumentUrl;
        public FrameResources? Resources { get; set; }

        internal BrowsingContext(FrameContext context)
        {
            Context = context;
        }
    }

    private sealed record ParentEnv(
        JsRealm Realm,
        Js.Hosting.WindowState State,
        StarlingHttpClient? Http,
        string DocumentUrl,
        ILoggerFactory LoggerFactory)
    {
        public ILogger Log { get; } = LoggerFactory.CreateLogger(typeof(IFrameBinding));
    }

    /// <summary>Register the parent realm's environment so subframes can
    /// resolve relative URLs and reuse the parent's HTTP client.</summary>
    public static void RegisterParent(
        JsRealm parentRealm, string documentUrl, Js.Hosting.WindowState state,
        StarlingHttpClient? http, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(parentRealm);
        var env = new ParentEnv(parentRealm, state, http, documentUrl, loggerFactory ?? NullLoggerFactory.Instance);
        Parents.AddOrUpdate(parentRealm, env);
    }

    /// <summary>The realm of the window that contains the frame whose window is
    /// <paramref name="frameRealm"/>, or null when it is not a live frame window.</summary>
    internal static JsRealm? ParentWindow(JsRealm frameRealm)
    {
        Element? frame = null;
        foreach (var (element, context) in Contexts)
        {
            if (context.Runtime is { } runtime && ReferenceEquals(runtime.Realm, frameRealm))
            {
                frame = element;
                break;
            }
        }

        // A container document whose window script never created has no realm;
        // climb to the window that contains it. A frame moved into its own
        // document makes a cycle, so stop after visiting every context once.
        for (var steps = Contexts.Count(); frame?.OwnerDocument is { } document && steps >= 0; steps--)
        {
            if (WindowBinding.ActiveRealm(document) is { } realm)
            {
                return realm;
            }

            frame = ContainerOf(document);
        }

        return null;
    }

    private static Element? ContainerOf(Document document)
    {
        foreach (var (element, context) in Contexts)
        {
            if (ReferenceEquals(context.Document, document))
            {
                return element;
            }
        }

        return null;
    }

    /// <summary>True when <paramref name="e"/> is a frame element (iframe or
    /// frame).</summary>
    public static bool IsFrameElement(Element e) => FrameContext.IsFrameElement(e) || e.ShowsEmbeddedDocument;

    /// <summary>Resolve or create the browsing context for <paramref name="frame"/>.
    /// The context's document is initialized as a fresh about:blank
    /// (<c>&lt;html&gt;&lt;head&gt;&lt;/head&gt;&lt;body&gt;&lt;/body&gt;&lt;/html&gt;</c>).
    /// </summary>
    public static BrowsingContext EnsureContext(Element frame) => Contexts.GetValue(frame, static element =>
    {
        var context = new BrowsingContext(new FrameContext(element, DocumentSandboxing.CreationFlags(element)));
        if (element.OwnerDocument is { } owner)
        {
            // Once per document, however many of its frames get a navigable.
            owner.FrameElementRemoved -= FrameRemoved;
            owner.FrameElementRemoved += FrameRemoved;
            Js.Hosting.DocumentEmbedderPolicies.Open(context.Document, Js.Hosting.DocumentEmbedderPolicies.Of(owner));
            Js.Hosting.DocumentPermissionsPolicies.Open(context.Document, element,
                context.Document.SandboxedOrigin ?? Js.Hosting.DocumentPermissionsPolicies.PolicyOf(owner).Origin, PermissionsPolicyHeader.None);
        }

        return context;
    });

    // HTML "destroy a child navigable".
    private static void FrameRemoved(Element frame)
    {
        frame.EmbeddedSize = null;
        if (frame.LocalName is "object" or "embed")
        {
            EmbeddedUpdates.Remove(frame);
            HtmlEmbeddedImages.Clear(frame);
            frame.SetEmbeddedDocument(null);
            HtmlIFrameElements.ClearFallback(frame);
        }
        AbortFrameFetch(frame);
        if (Contexts.TryGetValue(frame, out var context))
        {
            // navigateerror can synchronously reinsert the frame. It must
            // get a new context, independent of the one we are destroying.
            Contexts.Remove(frame);
            EndWindows(context.Document, context, removed: true);
        }
    }

    /// <summary>Ends the windows of the frames in <paramref name="document"/>,
    /// and of the frames nested in them, when the document stops being fully active.</summary>
    internal static void EndFrames(Document document) => EndWindows(document, null);

    // Ends root's window, then the window of every frame nested in document.
    // A loop, not recursion: nesting depth is under page control. A frame
    // moved into its own document makes a cycle, so each document is visited once.
    private static void EndWindows(Document document, BrowsingContext? root, bool removed = false)
    {
        var windows = new List<JsRuntime>();
        if (root?.Runtime is { } rootRuntime)
        {
            windows.Add(rootRuntime);
        }

        var visited = new HashSet<Document>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Document>();
        pending.Push(document);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
            {
                continue;
            }

            if (removed)
            {
                WindowBinding.MarkDocumentDestroyed(current);
            }

            foreach (var (frame, context) in Contexts)
            {
                if (!ReferenceEquals(frame.OwnerDocument, current))
                {
                    continue;
                }

                AbortFrameFetch(frame);
                if (context.Runtime is { } runtime)
                {
                    windows.Add(runtime);
                }

                pending.Push(context.Document);
            }
        }

        // No handler may stream into this document or a descendant after
        // removal. Use the original windows even if a handler moves a frame.
        if (removed)
        {
            NavigationBindings.For(document)?.ChildNavigableDestroyed();
        }

        // A parent session disposes its descendants. Give the descendants
        // their own unload steps first, while the parent is still available.
        var replacing = root is not null && !removed;
        if (replacing)
        {
            document.UnloadCounter++;
        }

        try
        {
            if (replacing)
            {
                foreach (var runtime in windows)
                {
                    if (!ReferenceEquals(root!.Runtime, runtime))
                    {
                        Backend.StarlingScriptSession.ForRealm(runtime.Realm)?.FireBeforeUnload();
                    }
                }
            }

            for (var i = windows.Count - 1; i >= 0; i--)
            {
                EndWindow(windows[i]);
            }
        }
        finally
        {
            if (replacing)
            {
                document.UnloadCounter--;
            }
        }
    }

    private static void EndWindow(JsRuntime runtime)
    {
        WindowBinding.DeactivateDocument(WindowBinding.AssociatedDocument(runtime.Realm));
        BroadcastChannelBinding.Shutdown(runtime);
        WindowBinding.ReleaseLocks(runtime);
        MediaCaptureBinding.Shutdown(runtime.Realm, WindowBinding.AssociatedDocument(runtime.Realm));
        CredentialManagementBindings.Shutdown(runtime.Realm);
        CanvasBindings.EndRealm(runtime.Realm);
        Backend.StarlingScriptSession.EndFrameWindow(runtime.Realm);
    }

    /// <summary>Get the existing context for <paramref name="frame"/>, or null
    /// if none has been created yet (no contentDocument/contentWindow read,
    /// no src load).</summary>
    public static BrowsingContext? TryGetContext(Element frame)
        => Contexts.TryGetValue(frame, out var context) ? context : null;

    /// <summary>The window (browsing-context global) that a document belongs to,
    /// or null if the document is not the content document of any iframe. Used by
    /// <c>document.defaultView</c> so an iframe's contentDocument resolves to its
    /// contentWindow (the few live iframes make the scan cheap).</summary>
    public static JsObject? WindowForDocument(JsRealm parentRealm, Document doc)
        => RuntimeForDocument(parentRealm, doc)?.Global;

    /// <summary>The JS realm associated with <paramref name="doc"/> when it is the
    /// content document of some iframe, or null when it has no nested browsing
    /// context. Used so a DOM method invoked on a cross-realm document (e.g.
    /// <c>iframeDoc.createElementNS(bad)</c>) throws its DOMException from that
    /// document's realm — WebIDL's "relevant realm" — so the error is an instance
    /// of the iframe's <c>DOMException</c>, not the caller's.</summary>
    public static JsRealm? RealmForDocument(JsRealm parentRealm, Document doc)
        => RuntimeForDocument(parentRealm, doc)?.Realm;

    private static JsRuntime? RuntimeForDocument(JsRealm parentRealm, Document doc)
    {
        foreach (var (_, context) in Contexts)
        {
            if (ReferenceEquals(context.Document, doc))
            {
                EnsureContentWindow(parentRealm, context);
                return context.Runtime;
            }
        }

        return null;
    }

    internal static bool HasPendingNavigation(Document document) =>
        FrameContext.FrameOf(document) is { } frame && TryGetContext(frame) is { } ctx
        && (ctx.Context.ShowsInitialDocument || ReferenceEquals(ctx.NavigatingFrom, document)) && HasOngoingNavigation(frame);

    internal static void StopLoading(Document document)
    {
        if (FrameContext.FrameOf(document) is { } frame && TryGetContext(frame) is { } ctx
            && ReferenceEquals(ctx.Document, document))
        {
            ctx.NavigatingFrom = null;
            AbortFrameFetch(frame);
        }
    }

    private static void BeforeUnload(BrowsingContext ctx)
    {
        if (ctx.Runtime is { } runtime && !ctx.Context.ShowsInitialDocument)
        {
            Backend.StarlingScriptSession.ForRealm(runtime.Realm)?.FireBeforeUnload();
        }
    }

    // opaqueOrigin is the document's origin when it is opaque whatever its URL.
    private static void AssignDocument(
        BrowsingContext ctx, Document doc, string url, SandboxingFlagSet sandboxingFlags, Url.Origin? opaqueOrigin,
        PermissionsPolicyHeader permissionsPolicy, Js.Hosting.SessionHistory? pending = null)
    {
        ctx.NavigatingFrom = null;
        if (pending is null)
        {
            BeforeUnload(ctx);
        }

        // The navigable keeps the name the outgoing window had; the next window starts with it.
        if (ctx.WindowObject is { } outgoing)
        {
            ctx.Context.TargetName = TargetName(outgoing);
        }

        WindowBinding.DeactivateDocument(ctx.Document);
        EndWindows(ctx.Document, ctx);

        ctx.Resources = null;
        var previousOrigin = Js.Hosting.DocumentPermissionsPolicies.PolicyOf(ctx.Document).Origin;
        ctx.Context.Replace(doc, url, sandboxingFlags, opaqueOrigin, pending);
        if (ctx.Frame.LocalName is "object" or "embed")
        {
            ctx.Frame.SetEmbeddedDocument(ErrorDocuments.TryGetValue(doc, out _) ? null : doc);
        }
        if (opaqueOrigin is not null)
        {
            EnvironmentOrigins.Set(doc, opaqueOrigin);
        }

        if (ctx.Frame.OwnerDocument is { } container)
        {
            // The origin EnvironmentOrigins derives: the sandbox's or the fixed opaque origin, the
            // container's for about:blank and about:srcdoc, else the URL's.
            var origin = doc.SandboxedOrigin ?? opaqueOrigin ?? (HtmlNavigation.InheritsFrameEnvironment(url)
                ? Js.Hosting.DocumentPermissionsPolicies.PolicyOf(container).Origin
                : ParseUrl(url) is { } parsed ? Url.Origin.Of(parsed) : Url.Origin.NewOpaque());
            // A new origin must never see the previous document's size.
            if (origin != previousOrigin || !doc.IsHtml)
            {
                ctx.Frame.EmbeddedSize = null;
            }
            Js.Hosting.DocumentPermissionsPolicies.Open(doc, ctx.Frame, origin, permissionsPolicy);
        }

        ctx.Runtime = null;
    }

    /// <summary>Return the JS object that backs <c>iframe.contentWindow</c>.
    /// Lazily creates the nested runtime + Window bindings on first read so
    /// cross-realm property access (<c>iframe.contentWindow.foo = …</c>)
    /// works even for srcless iframes.</summary>
    public static JsObject EnsureContentWindow(JsRealm parentRealm, BrowsingContext ctx)
    {
        if (ctx.WindowObject is not null)
        {
            return ctx.WindowObject;
        }

        var container = ContainerRealm(ctx) ?? parentRealm;
        var parent = Parents.GetValue(container, static _ => throw new InvalidOperationException("The parent window has not been installed."));
        EnsureRuntime(ctx, parent);
        return ctx.WindowObject!;
    }

    /// <summary>The client id of the frame's next window: the one its navigation
    /// reserved, or a new one. A reserved id is used once.</summary>
    internal static string TakeClientId(BrowsingContext ctx)
    {
        var id = ctx.ReservedClientId ?? Guid.NewGuid().ToString();
        ctx.ReservedClientId = null;
        ctx.ActiveClientId = id;
        return id;
    }

    private static void EnsureRuntime(BrowsingContext ctx, ParentEnv parent)
    {
        if (ctx.Runtime is not null)
        {
            return;
        }

        JsRuntime runtime;
        Js.Hosting.WindowState state;
        if (WindowFactories.TryGetValue(parent.Realm, out var create))
        {
            // The session's frame window takes the reserved client id. This state only
            // carries the storage and registrations that nested frames reach through it.
            runtime = create(ctx);
            state = parent.State.ForFrame(ctx.Context, NavigatorFor(ctx), Guid.NewGuid().ToString());
        }
        else
        {
            state = parent.State.ForFrame(ctx.Context, NavigatorFor(ctx), TakeClientId(ctx));
            runtime = parent.State.Origin == state.Origin && parent.Realm.OwnerRuntime is { } owner
                ? owner.CreateRuntimeInSameAgent()
                : new JsRuntime { SourceCache = ScriptCachePartitions.For(parent.Realm.OwnerRuntime?.SourceCache ?? ParsedSourceCache.Shared, state) };
            WindowBinding.Install(runtime, ctx.Document, state, new WindowInstallOptions(
                HttpClient: parent.Http)
            {
                CanvasHost = CanvasBindings.HostForFrame(parent.Realm),
            });
        }

        ctx.Runtime = runtime;
        SetWindowName(runtime.Global, ctx.Context.TargetName);

        WireFrameWindow(ctx, parent);
        // Propagate the same parent-env onto the child realm so an iframe
        // nested inside an iframe (rare in WPT but the spec allows it)
        // resolves its src and reuses the same HTTP client. The child's own
        // document URL is the resolution base, so callers up the tree don't
        // bleed.
        RegisterParent(runtime.Realm, ctx.DocumentUrl, state, parent.Http, parent.LoggerFactory);
    }

    // HTML Window parent, top and frameElement, read at each access so a frame
    // that moves or loads a cross-origin document is seen as it is now.
    private static void WireFrameWindow(BrowsingContext ctx, ParentEnv parent)
    {
        var childRealm = ctx.Runtime!.Realm;
        var child = ctx.WindowObject!;
        var realm = ctx.Runtime!.Realm;
        var self = new FrameRef(ctx);
        IdlInterfaces.ReplaceableGetter(realm, child, "parent", _ => WindowValue(realm, self.Parent()));
        WindowBinding.SetTop(realm, () => WindowValue(realm, self.Top()));
        EventTargetBinding.DefineAccessor(realm, child, "frameElement", (_, _) =>
            ctx.Frame.OwnerDocument is { } container && IsSameOrigin(realm, container) && WindowBinding.ActiveRealm(container) is { } containerRealm
                ? JsValue.Object(DomWrappers.Wrap(containerRealm, ctx.Frame))
                : JsValue.Null);
    }

    /// <summary>HTML <c>contentDocument</c>: the frame's document when it is same
    /// origin with <paramref name="realm"/>'s, else null.</summary>
    public static JsValue ContentDocument(JsRealm realm, Element frame)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(frame);
        if (!frame.IsConnected || !IsFrameElement(frame))
        {
            return JsValue.Null;
        }

        var context = EnsureContext(frame);
        if (ErrorDocuments.TryGetValue(context.Document, out _) || !IsSameOrigin(realm, context.Document))
        {
            return JsValue.Null;
        }

        // A node has one wrapper, in its document's realm, so contentWindow.document is contentDocument.
        EnsureContentWindow(realm, context);
        return IdlMarshal.Wrap(context.Runtime!.Realm, context.Document);
    }

    // HTML §4.8.16. Require the SVG navigation MIME type and the same
    // document access check as contentDocument, even for an SVG root.
    internal static JsValue SvgDocument(JsRealm realm, Element frame) =>
        TryGetContext(frame)?.Document.ContentType == "image/svg+xml"
            ? ContentDocument(realm, frame) : JsValue.Null;

    /// <summary>HTML <c>contentWindow</c>: the frame's window, or its cross-origin
    /// view when the frame's document is not same origin with <paramref name="realm"/>'s.</summary>
    public static JsValue ContentWindow(JsRealm realm, Element frame)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(frame);
        return frame.IsConnected && IsFrameElement(frame) ? WindowValue(realm, new FrameRef(EnsureContext(frame))) : JsValue.Null;
    }

    /// <summary>HTML "process the iframe attributes" for a frame of the window <paramref name="parentRealm"/>, after
    /// <paramref name="change"/>.</summary>
    internal static void ProcessAttributes(JsRealm parentRealm, Element frame, FrameAttributeChange change)
    {
        if (frame.LocalName is "object" or "embed")
        {
            QueueEmbeddedUpdate(parentRealm, frame, change == FrameAttributeChange.Src);
            return;
        }

        switch (change)
        {
            case FrameAttributeChange.Inserted:
                LoadSubframeNow(parentRealm, frame);
                break;
            case FrameAttributeChange.Src:
                OnSrcSet(parentRealm, frame);
                break;
            case FrameAttributeChange.Srcdoc:
                OnSrcdocChanged(parentRealm, frame);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change), change, null);
        }
    }

    /// <summary>HTML §iframe — "process the iframe attributes" for <c>src</c>.
    /// Resolves the iframe's src attribute against the parent's document URL,
    /// fetches the resource, parses it into the iframe's nested document,
    /// runs any scripts, then fires <c>load</c> on the iframe element. All
    /// asynchronous — the setter is non-blocking, and the load event lands
    /// on the parent realm's microtask queue when ready.</summary>
    public static void OnSrcSet(JsRealm parentRealm, Element frame)
    {
        ArgumentNullException.ThrowIfNull(parentRealm);
        ArgumentNullException.ThrowIfNull(frame);
        // HTML: a src change does not process the attributes of an iframe that has srcdoc.
        if (!IsFrameElement(frame) || HasSrcdoc(frame))
        {
            return;
        }

        var src = FrameSource(frame);
        if (string.IsNullOrEmpty(src))
        {
            return;
        }

        if (frame.IsConnected)
        {
            EnsureContext(frame).Context.AttributesProcessed = true;
        }

        var parentEnv = Parents.GetValue(parentRealm, static _ => throw new InvalidOperationException("The parent window has not been installed."));
        var resolved = ResolveAgainstDocument(frame, src);
        var session = Backend.StarlingScriptSession.ForRealm(parentRealm);
        // A new src ends the load in flight, whether or not the new load may start.
        AbortFrameFetch(frame);
        if (TryNavigateWithoutFetch(parentRealm, frame, parentEnv, resolved, initialInsertion: false))
        {
            return;
        }

        // [URL] Parsing a blob: URL resolves its entry, so a later revocation does not stop the load.
        var blob = ParseUrl(resolved) is { IsBlob: true } blobUrl ? FileApiBinding.Resolve(parentRealm, blobUrl) : null;
        NavigateFrame(parentRealm, frame, parentEnv, resolved, blob, post: null, FrameClient(parentRealm, parentEnv, frame),
            () => RetryLoad(parentRealm, frame, src), completed: null);
    }

    // HTML "navigate" for a frame's fetched document. post is the form data of a
    // submission that targets the frame. client is the source document, or null when
    // its URL does not parse. retry runs the navigation again when it waited for one
    // of the page's frame slots.
    private static void NavigateFrame(
        JsRealm parentRealm, Element frame, ParentEnv parentEnv, string resolved, BlobUrlEntry? blob, DocumentPost? post, FetchClient? client,
        Action retry, Action<Document?>? completed, Js.Hosting.SessionHistory? pendingHistory = null)
    {
        var session = Backend.StarlingScriptSession.ForRealm(parentRealm);
        var sandboxingFlags = DocumentSandboxing.CreationFlags(frame);
        FrameResourceTiming? timing = null;
        if (client?.Timing.Report is not null && ParseUrl(resolved) is { } target && (target.IsHttp || target.IsHttps))
        {
            timing = new FrameResourceTiming(client.Timing, target);
            client = client with { Timing = timing.Receiver };
        }
        if (!MayEmbed(parentRealm, frame, resolved))
        {
            // HTML "display an error": the error document completes like any other, so
            // the frame fires load whether or not the path exists.
            IFrameBindingLog.SubframeRefused(parentEnv.Log, resolved);
            ShowErrorDocument(EnsureContext(frame), sandboxingFlags);
            timing?.Finish();
            completed?.Invoke(null);
            QueueLoad(parentRealm, frame);

            return;
        }

        if (!MayLoad(frame, resolved))
        {
            ShowRefusal(frame, sandboxingFlags);
            completed?.Invoke(null);
            return;
        }

        if (session?.TryBeginFrameLoad(retry) == false)
        {
            return;
        }

        var ctx = EnsureContext(frame);
        var resultingClientId = Guid.NewGuid().ToString();
        var replacesClientId = ctx.ActiveClientId;
        var parentRuntime = WindowBinding.RuntimeForRealm(parentRealm);
        var loop = WindowEventLoop.For(parentRealm);
        ctx.NavigatingFrom = ctx.Document;
        var fetch = BeginFrameFetch(frame, session?.Lifetime ?? default);
        var token = fetch.Token;
        var destination = FrameDestination(frame);
        var containerEncoding = frame.OwnerDocument?.CharacterSet ?? WhatwgEncodingLabels.Canonical.Utf8;

        // HTML runs the load as a navigation: the fetch runs on a worker, and only
        // its completion, posted as a task to the page's event loop, touches a realm.
        // The frame delays its container's load event until its own load ends, including
        // while that task waits in the queue.
        var pending = parentRuntime is null ? null : FetchBinding.TrackLoadWork(parentRuntime);
        var loadDelay = parentRuntime is null ? null : FetchBinding.DelayLoad(parentRuntime);
        // A removed window cannot run a parser continuation to release its parent's load.
        var release = loadDelay is null ? default : token.Register(loadDelay.Dispose);
        var load = Task.Run(async () =>
        {
            using var pendingFetch = pending;
            var fetched = Result<FrameResponse, string>.Err("The fetch was aborted.");
            try
            {
                fetched = await FetchFrameDocumentAsync(client, parentEnv, resolved, blob, post, destination, resultingClientId,
                    replacesClientId, sandboxingFlags, containerEncoding, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The frame or the page went away, or the frame navigated again.
            }
            catch (Exception ex)
            {
                IFrameBindingLog.SubframeFetchFailed(parentEnv.Log, ex, resolved);
                fetched = Result<FrameResponse, string>.Err(ex.Message);
            }

            void Settle()
            {
                session?.EndFrameLoad();
                var settled = false;
                // The frame's module scripts can finish its load from a later task.
                void Finish(bool fireLoad)
                {
                    if (settled)
                    {
                        return;
                    }

                    settled = true;
                    if (fetched.IsOk)
                    {
                        fetched.Value.Input?.Close();
                    }

                    try
                    {
                        // Downloads have no load event or timing entry.
                        if (!token.IsCancellationRequested && (fireLoad || fetched.IsOk && fetched.Value.Body.Status is 204 or 205))
                        {
                            timing?.Finish();
                        }
                        completed?.Invoke(fireLoad && !token.IsCancellationRequested && fetched.IsOk ? ctx.Document : null);
                        if (fireLoad && !token.IsCancellationRequested)
                        {
                            FireLoad(parentRealm, frame);
                        }
                    }
                    finally
                    {
                        release.Dispose();
                        loadDelay?.Dispose();
                    }

                    EndFrameFetch(frame, fetch);
                    session?.StartWaitingFrameLoads();
                }

                void Loaded() => Finish(fireLoad: true);

                if (token.IsCancellationRequested)
                {
                    Loaded();
                    return;
                }

                try
                {
                    Complete(parentRealm, frame, ctx, parentEnv, resolved, fetched, resultingClientId, sandboxingFlags, token,
                        timing, Loaded, () => Finish(fireLoad: false), pendingHistory);
                }
                catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
                {
                    IFrameBindingLog.SubframeLoadFailed(parentEnv.Log, ex, resolved);
                    Loaded();
                }
            }

            if (loop is not null)
            {
                loop.Post(Settle);
            }
            else if (parentRuntime is { } pr)
            {
                parentRealm.Microtasks.Enqueue(() => pr.WithActiveVm(Settle));
            }
            else
            {
                parentRealm.Microtasks.Enqueue(Settle);
            }
        });
        session?.TrackFrameLoad(load);
    }

    // HTML "display an error" covers every failed fetch the same way: a refused
    // redirect, an oversized body and an unreachable server look alike. The
    // response's URL, after redirects, is the document's URL and origin.
    // Calls loaded once the frame document has fired load, which can be from a later task.
    private static void Complete(
        JsRealm parentRealm, Element frame, BrowsingContext ctx, ParentEnv parent, string requested,
        Result<FrameResponse, string> fetched, string resultingClientId, SandboxingFlagSet sandboxingFlags, CancellationToken lifetime,
        FrameResourceTiming? timing, Action loaded, Action kept, Js.Hosting.SessionHistory? pending)
    {
        if (fetched.IsErr)
        {
            IFrameBindingLog.SubframeNotLoaded(parent.Log, requested, fetched.Error);
            // An about: URL other than about:blank is not fetched, so the frame keeps the document it shows.
            if (ParseUrl(requested) is not { IsHttp: false, IsHttps: false, IsBlob: false, IsFile: false, IsData: false })
            {
                ShowErrorDocument(ctx, sandboxingFlags);
            }

            loaded();
            return;
        }

        var body = fetched.Value.Body;
        var input = fetched.Value.Input;
        var url = body.Url.ToString();
        // frame-ancestors and sandbox come from the final response, after redirects.
        if (!MayLoad(frame, url) || !AllowsEmbedding(parentRealm, frame, url, body))
        {
            IFrameBindingLog.SubframeRefused(parent.Log, url);
            ShowErrorDocument(ctx, sandboxingFlags);
            loaded();
            return;
        }

        var outcome = input is null
            ? NavigationResponses.Classify(body.Status, body.Headers, body.Bytes, static essence => ImageTypes.IsSupported(essence), fetched.Value.ParentEncoding)
            : new NavigationResponseOutcome.Document(input.First);
        var container = frame.OwnerDocument ?? throw new InvalidOperationException("The frame has no document.");
        var parentPolicy = Js.Hosting.DocumentEmbedderPolicies.Of(container);
        var embedder = body.Url.IsBlob || body.Url.IsData ? parentPolicy
            : body.Url.IsPotentiallyTrustworthy && EnvironmentOrigins.IsSecureContext(parentRealm)
                ? EmbedderPolicies.FromResponse(body.Headers) : EmbedderPolicy.UnsafeNone;
        var canEmbed = parentPolicy == EmbedderPolicy.UnsafeNone || embedder != EmbedderPolicy.UnsafeNone;
        // A container can observe an allowed fetch even when the response
        // selects fallback content or leaves the previous document in place.
        if (canEmbed && (outcome is not NavigationResponseOutcome.Download || frame.LocalName is "object" or "embed"))
        {
            timing?.Allow();
        }

        // Embed may represent an HTTP error response. Object needs an OK
        // status, or a local response with no HTTP status.
        if (frame.LocalName is "object" or "embed" && canEmbed
            && (frame.LocalName == "embed" || body.Status is null or >= 200 and < 300)
            && outcome is NavigationResponseOutcome.Document { Content: NavigationContent.Image image }
            && HtmlEmbeddedImages.TryShow(frame, body.Url, image.Body))
        {
            loaded();
            return;
        }
        if (frame.LocalName == "object" && (body.Status is < 200 or >= 300 ||
            outcome is not NavigationResponseOutcome.Document { Content: NavigationContent.Html or NavigationContent.Xml or NavigationContent.Text }))
        {
            ShowErrorDocument(ctx, sandboxingFlags);
            loaded();
            return;
        }

        switch (outcome)
        {
            case NavigationResponseOutcome.Document document:
                if (!canEmbed)
                {
                    IFrameBindingLog.SubframeRefused(parent.Log, url);
                    ShowErrorDocument(ctx, sandboxingFlags);
                    loaded();
                    return;
                }

                var requestsOriginAgentCluster = body.Url.IsPotentiallyTrustworthy && EnvironmentOrigins.IsSecureContext(parentRealm)
                    && OriginAgentClusters.Requested(body.Headers);
                ctx.ReservedClientId = resultingClientId;
                LoadIntoFrame(ctx, parent, url, document.Content, body.Policies, embedder, PermissionsPolicyHeader.FromResponse(body.Headers),
                    requestsOriginAgentCluster, sandboxingFlags, creatorOrigin: null, input, lifetime, loaded, pending, body.Headers.Get("Link"));
                break;

            case var other:
                // HTML "attempt to populate the history entry's document": no content and downloads end the
                // navigation, so the frame keeps its document and fires no load. Starling saves no file.
                IFrameBindingLog.SubframeNotLoaded(parent.Log, url, other is NavigationResponseOutcome.NoContent noContent
                    ? $"HTTP {noContent.Status} has no content to display."
                    : $"{((NavigationResponseOutcome.Download)other).MimeType} is a download, not a document.");
                ctx.NavigatingFrom = null;
                if (pending is not null)
                {
                    NavigationBindings.For(ctx.Document)?.AbortNavigationThatLoadedNothing();
                }

                kept();
                break;
        }
    }

    // A frame load that waited for a slot runs if the frame still wants it.
    private static void RetryLoad(JsRealm parentRealm, Element frame, string src)
    {
        if (frame.IsConnected && FrameSource(frame) == src
            && Backend.StarlingScriptSession.ForRealm(parentRealm) is { IsEnded: false })
        {
            if (frame.LocalName is "object" or "embed")
            {
                ProcessAttributes(parentRealm, frame, FrameAttributeChange.Src);
            }
            else
            {
                OnSrcSet(parentRealm, frame);
            }
        }
    }

    // A load that the page may not make leaves a new frame unloaded on its initial
    // about:blank. A frame that already shows a document shows an error document
    // instead, so the old one is never read as the refused one.
    private static void ShowRefusal(Element frame, SandboxingFlagSet sandboxingFlags)
    {
        if (TryGetContext(frame) is { } context && context.DocumentUrl != "about:blank")
        {
            ShowErrorDocument(context, sandboxingFlags);
        }
    }

    // HTML "display an error": an empty document with a new opaque origin, so it is
    // cross-origin to its container although its URL is about:blank.
    private static void ShowErrorDocument(BrowsingContext context, SandboxingFlagSet sandboxingFlags)
    {
        var document = Html.HtmlParser.Parse("<!DOCTYPE html><html><head></head><body></body></html>", scriptingEnabled: false);
        ErrorDocuments.AddOrUpdate(document, ErrorDocumentMark);
        AssignDocument(context, document, "about:blank", sandboxingFlags, Url.Origin.NewOpaque(), PermissionsPolicyHeader.None);
    }

    private static string? FrameSource(Element frame) => frame.GetAttribute(frame.LocalName == "object" ? "data" : "src");

    private static Net.Csp.RequestDestination FrameDestination(Element frame) =>
        frame.LocalName switch
        {
            "object" => Net.Csp.RequestDestination.Object,
            "embed" => Net.Csp.RequestDestination.Embed,
            "frame" => Net.Csp.RequestDestination.Frame,
            _ => Net.Csp.RequestDestination.IFrame,
        };

    // creatorOrigin is the origin of the document whose javascript: URL result the
    // frame shows, or null when the URL, or the container for about:, gives it. Only
    // an opaque one differs from those.
    private static void LoadIntoFrame(
        BrowsingContext ctx, ParentEnv parent, string url, NavigationContent content, ImmutableArray<ContentSecurityPolicy> policies,
        EmbedderPolicy embedder, PermissionsPolicyHeader permissionsPolicy, bool requestsOriginAgentCluster, SandboxingFlagSet sandboxingFlags,
        Url.Origin? creatorOrigin, FrameInput? input, CancellationToken lifetime, Action loaded, Js.Hosting.SessionHistory? pending = null,
        string? linkHeader = null)
    {
        // The flags apply before parsing, so <noscript> parses with scripting disabled.
        sandboxingFlags = sandboxingFlags.Union(DocumentDirectives.SandboxFlags(policies));
        var scripting = !sandboxingFlags.Has(SandboxingFlag.Scripts);
        Document document;
        if (input is not null)
        {
            var first = content is NavigationContent.Text text ? text.Body : ((NavigationContent.Html)content).Body;
            document = new Document
            {
                AllowDeclarativeShadowRoots = true,
                CharacterSet = first.EncodingName,
                ContentType = content is NavigationContent.Text plain ? plain.ContentType : "text/html",
            };
            DynamicMarkupInsertion.For(document).FeedPageParser(first.Text, input.Complete);
        }
        else
        {
            document = scripting && content is NavigationContent.Html html
                ? NavigatedDocuments.ParseScriptedHtml(html.Body, isIframeSrcdoc: false)
                : NavigatedDocuments.Create(content, url, scripting);
        }

        Js.Hosting.DocumentEmbedderPolicies.Open(document, embedder);
        if (requestsOriginAgentCluster)
        {
            Js.Hosting.DocumentOriginAgentClusters.Request(document);
        }

        document.ApplySandboxingFlags(sandboxingFlags);
        ResourcePreloads.SetLinkHeader(document, linkHeader);
        var hadSize = ctx.Frame.EmbeddedSize.HasValue;
        AssignDocument(ctx, document, url, sandboxingFlags, creatorOrigin is { IsOpaque: true } ? creatorOrigin : null,
            permissionsPolicy, pending);

        // [HTML] A document at a local-scheme URL has a copy of its creator's policy
        // container. The container document creates the frame's documents.
        if (ParseUrl(url) is { Scheme: "about" } or { IsBlob: true } or { IsData: true } && ctx.Frame.OwnerDocument is { } container)
        {
            EnvironmentPolicies.OpenInherited(document, EnvironmentPolicies.Of(parent.Realm, container));
        }
        else
        {
            EnvironmentPolicies.OpenForResponse(document, url, policies);
        }

        // Give the container a rendering opportunity for a reset viewport
        // before a new origin can block the loop with parser scripts.
        if (hadSize && ctx.Frame.EmbeddedSize is null && XhrBinding.LoopFor(parent.Realm) is { } loop)
        {
            loop.QueueRenderingStep(() =>
            {
                WindowBinding.LayoutHostForRealm(parent.Realm)?.GetFrameViewportSize(ctx.Frame);
                PostToContainer(parent.Realm, () =>
                {
                    if (lifetime.IsCancellationRequested || ctx.Document != document)
                    {
                        loaded();
                        return;
                    }
                    RunFrameDocument(ctx, parent, url, input, lifetime, loaded);
                });
            });
            return;
        }
        RunFrameDocument(ctx, parent, url, input, lifetime, loaded);
    }

    internal static bool RequestResize(Document document)
    {
        const string prefix = "allow-origins=";
        if (document.EmbeddedSizingPolicy is not { } policy || !policy.StartsWith(prefix, StringComparison.Ordinal)
            || FrameContext.FrameOf(document) is not { LocalName: "iframe", IsConnected: true, OwnerDocument: { } parent } frame
            || TryGetContext(frame) is not { } ctx || ctx.Document != document
            || ctx.Resources?.MeasureContent is not { } measure)
        {
            return false;
        }

        // Match the container's actual origin, never its address (a sandbox
        // can give a document an opaque origin despite an HTTP URL).
        var allowed = policy[prefix.Length..].Trim();
        if (allowed != "*")
        {
            var origin = Js.Hosting.DocumentPermissionsPolicies.PolicyOf(parent).Origin;
            if (origin.IsOpaque || ParseUrl(origin.Serialize()) is not { } url || allowed.Contains(';'))
            {
                return false;
            }
            var self = Js.Hosting.DocumentPermissionsPolicies.PolicyOf(document).Origin;
            var sources = ContentSecurityPolicy.Parse("frame-ancestors " + allowed, CspDisposition.Enforce, CspSource.Header);
            if (sources.SourceListOf(CspDirective.FrameAncestors) is not { } list
                || !new CspList(new CspSelfOrigin(self, ParseUrl(self.Serialize())), []).UrlMatches(url, list, 0))
            {
                return false;
            }
        }

        frame.EmbeddedSize = measure();
        return true;
    }

    // HTML: the frame's new document runs its scripts and reaches "the end".
    // Calls loaded once the document has fired load, which can be from a later task.
    private static void RunFrameDocument(BrowsingContext ctx, ParentEnv parent, string url, FrameInput? input, CancellationToken lifetime, Action loaded)
    {
        EnsureRuntime(ctx, parent);
        var session = Backend.StarlingScriptSession.ForRealm(ctx.Runtime!.Realm);
        var document = ctx.Document;
        session?.SetDocumentReadiness(DocumentReadyState.Loading);
        var afterParsing = new List<Element>();
        var asSoonAsPossible = new List<Element>();
        ExecuteFrameScripts(ctx, parent, url, session, afterParsing, asSoonAsPossible, input, lifetime, () =>
        {
            input?.Close();
            if (input is { Complete: false })
            {
                ShowErrorDocument(ctx, ctx.Document.ActiveSandboxingFlags);
                loaded();
                return;
            }

            // The target may be after a blocking script. Resolve it on the completed tree.
            if (ctx.Document.Url.Fragment is not null)
            {
                Js.Hosting.NavigationTargets.ScrollToFragment(ctx.Document, ctx.Document.Url.ToString(), WindowBinding.LayoutHostForRealm(ctx.Runtime!.Realm));
            }

            if (session is null)
            {
                loaded();
                return;
            }

            // HTML §13.2.7 "the end". The async scripts run in document order
            // once DOMContentLoaded has fired. A script still on the network, or
            // a module script whose graph is still loading, holds the scripts
            // after it, and the load, until the event loop runs it.
            session.SetDocumentReadiness(DocumentReadyState.Interactive);
            void RunDeferred()
            {
                if (lifetime.IsCancellationRequested)
                {
                    return;
                }

                if (afterParsing.Count != 0 && BlockingSheet(ctx) is { } pending)
                {
                    session.RunAfterFetch(pending.Fetch, RunDeferred);
                    return;
                }

                RunFrameScriptsInOrder(ctx, parent, url, session, afterParsing, 0, lifetime, RunAsyncScripts);
            }

            void RunAsyncScripts()
            {
                session.FireDomContentLoaded();
                if (ctx.Document == document && !RequestResize(document))
                {
                    ctx.Frame.EmbeddedSize = null;
                }
                RunFrameScriptsInOrder(ctx, parent, url, session, asSoonAsPossible, 0, lifetime, TryLoad);
            }

            var realm = ctx.Runtime!.Realm;
            void Resume()
            {
                if (!WindowEventLoop.TryPost(realm, TryLoad))
                {
                    loaded();
                }
            }

            // §13.2.7: a completion listener can start another load. Recheck every delay on resumption.
            void TryLoad()
            {
                if (lifetime.IsCancellationRequested)
                {
                    return;
                }

                if (ctx.Resources?.ApplyReadySheets(blockingOnly: false) is { } pending)
                {
                    session.RunAfterFetch(pending.Fetch, TryLoad);
                    return;
                }

                if (ctx.Resources?.DelayLoad(Resume) == true || HtmlMediaElements.DelayLoadEvent(ctx.Document, Resume))
                {
                    return;
                }

                session.SetDocumentReadiness(DocumentReadyState.Complete);
                session.FireLoad();
                RequestResize(document);
                loaded();
            }

            RunDeferred();
        });
    }

    private static void RunFrameScriptsInOrder(
        BrowsingContext ctx, ParentEnv parent, string url, Backend.StarlingScriptSession session,
        List<Element> scripts, int index, CancellationToken ct, Action then)
    {
        for (; index < scripts.Count && !ct.IsCancellationRequested; index++)
        {
            if (FrameScriptFetch(ctx, parent, url, scripts[index], ct) is { IsCompleted: false } fetch)
            {
                var waiting = index;
                session.RunAfterFetch(fetch, () => RunFrameScriptsInOrder(ctx, parent, url, session, scripts, waiting, ct, then));
                return;
            }

            if (RunFrameScript(ctx, parent, url, session, scripts[index], parserBlocking: false, ct) is { } module)
            {
                var next = index + 1;
                session.RunModuleScriptThen(module, scripts[index],
                    () => RunFrameScriptsInOrder(ctx, parent, url, session, scripts, next, ct, then));
                return;
            }
        }

        if (!ct.IsCancellationRequested)
        {
            then();
        }
    }

    /// <summary>HTML §4.12.1.1 "prepare the script element" for each parser-inserted script of a frame document,
    /// in document order, then <paramref name="then"/>. Parser-blocking scripts run here, and the parser waits
    /// for each one's fetch while the page's event loop runs. Deferred classic scripts and non-async modules go to
    /// <paramref name="afterParsing"/>; async scripts go to <paramref name="asSoonAsPossible"/>.</summary>
    private static void ExecuteFrameScripts(
        BrowsingContext ctx, ParentEnv parent, string frameUrl, Backend.StarlingScriptSession? session,
        List<Element> afterParsing, List<Element> asSoonAsPossible, FrameInput? input, CancellationToken ct, Action then)
    {
        if (ctx.Runtime is null)
        {
            then();
            return;
        }

        // Only the prefix through the first blocking script is in the tree.
        // Snapshot it before running anything that can mutate the document.
        var scripting = !DocumentSandboxing.ScriptingDisabled(ctx.Document);
        var elements = new List<Element>();
        foreach (var node in ctx.Document.ShadowIncludingDescendants())
        {
            if (node is not Element element)
            {
                continue;
            }

            if (scripting && element.LocalName == "script")
            {
                elements.Add(element);
                if (session is not null)
                {
                    StartFrameScript(ctx, parent, frameUrl, element, ct);
                }
            }
            else if (session is not null && element.LocalName is "link" or "style")
            {
                elements.Add(element);
            }
        }

        ParseFrameScripts(ctx, parent, frameUrl, session, elements, 0, afterParsing, asSoonAsPossible, input, ct, then);
    }

    private static void ParseFrameScripts(
        BrowsingContext ctx, ParentEnv parent, string frameUrl, Backend.StarlingScriptSession? session, List<Element> elements,
        int index, List<Element> afterParsing, List<Element> asSoonAsPossible, FrameInput? input, CancellationToken ct, Action then)
    {
        var document = ctx.Document;
        var markup = DynamicMarkupInsertion.For(document);
        bool Active() => ReferenceEquals(ctx.Document, document) && !ct.IsCancellationRequested;

        void Resume()
        {
            if (Active())
            {
                ParseFrameScripts(ctx, parent, frameUrl, session, elements, index, afterParsing, asSoonAsPossible, input, ct, then);
            }
        }

        while (Active())
        {
            if (index == elements.Count)
            {
                if (session is not null && markup.IsPageParserBlocked)
                {
                    // Let the event loop run the written script. An unrelated
                    // async fetch must not keep the original input paused.
                    var realm = ctx.Runtime!.Realm;
                    session.RunAfterFetch(session.WaitForPumpAsync(TimeSpan.FromMilliseconds(20), ct), () => PostToContainer(realm, Resume));
                    return;
                }

                var nextScript = markup.ContinuePageParser(final: input is null || input.Complete);
                if (!Active())
                {
                    input?.Close();
                    return;
                }

                foreach (var style in markup.TakeParserStyles())
                {
                    if (style.IsConnected)
                    {
                        ctx.Resources?.StartSheet(style, ct);
                    }
                }

                if (nextScript is null)
                {
                    if (input is { Complete: false })
                    {
                        var read = input.ReadAsync();
                        void ContinueInput()
                        {
                            if (!Active())
                            {
                                return;
                            }

                            if (!read.IsCompletedSuccessfully)
                            {
                                IFrameBindingLog.SubframeNotLoaded(parent.Log, frameUrl, read.Exception?.GetBaseException().Message ?? "Response timed out.");
                                then();
                                return;
                            }

                            markup.FeedPageParser(read.Result.Text, input.Complete);
                            Resume();
                        }

                        if (session is not null)
                        {
                            session.RunAfterFetch(read, ContinueInput);
                        }
                        else
                        {
                            read.GetAwaiter().OnCompleted(() => PostToContainer(parent.Realm, ContinueInput));
                        }

                        return;
                    }

                    then();
                    return;
                }

                elements.Clear();
                index = 0;
                elements.Add(nextScript);
                if (session is not null)
                {
                    StartFrameScript(ctx, parent, frameUrl, nextScript, ct);
                }
            }

            var sc = elements[index++];
            if (sc.LocalName is "link" or "style")
            {
                ctx.Resources?.StartSheet(sc, ct);
                continue;
            }

            var kind = ScriptElementType.KindOf(sc);
            if (kind == ScriptElementKind.None || sc.ScriptAlreadyStarted)
            {
                continue;
            }

            if (kind == ScriptElementKind.ImportMap)
            {
                // The session registers an inline map and starts the element.
                session?.OnScriptElementConnected(sc);
                continue;
            }

            var hasSrc = ScriptElementType.SourceAttribute(sc) is not null;
            if (!hasSrc && sc.ChildText.Length == 0)
            {
                continue;
            }

            // Without a session modules cannot run, so a nomodule fallback still does.
            if (ScriptElementType.StopsAfterStart(sc, kind) && (session is not null || !sc.HasAttribute("nomodule")))
            {
                sc.ScriptAlreadyStarted = true;
                continue;
            }

            if (session is not null && kind == ScriptElementKind.Classic && !(hasSrc && (sc.HasAttribute("async") || sc.HasAttribute("defer")))
                && BlockingSheet(ctx) is { } pending)
            {
                index--;
                session.RunAfterFetch(pending.Fetch, Resume);
                return;
            }

            sc.ScriptAlreadyStarted = true;

            if (kind == ScriptElementKind.Module)
            {
                if (session is not null)
                {
                    (sc.HasAttribute("async") ? asSoonAsPossible : afterParsing).Add(sc);
                }

                continue;
            }

            if (hasSrc && sc.HasAttribute("async"))
            {
                asSoonAsPossible.Add(sc);
            }
            else if (hasSrc && sc.HasAttribute("defer"))
            {
                afterParsing.Add(sc);
            }
            else if (session is not null && FrameScriptFetch(ctx, parent, frameUrl, sc, ct) is { IsCompleted: false } fetch)
            {
                // HTML §13.2.6.4.8: the parser waits for the parser-blocking script's fetch.
                session.RunAfterFetch(fetch, () =>
                {
                    if (Active())
                    {
                        _ = RunFrameScript(ctx, parent, frameUrl, session, sc, parserBlocking: true, ct);
                        Resume();
                    }
                });
                return;
            }
            else
            {
                // Parser-blocking scripts are classic, so none waits for a module graph.
                _ = RunFrameScript(ctx, parent, frameUrl, session, sc, parserBlocking: true, ct);
            }
        }
    }

    // The fetch of sc's source: the one started before its turn, or, for a module script from the
    // network, one started now. A completed task when RunFrameScript reads the source itself.
    private static Task FrameScriptFetch(BrowsingContext ctx, ParentEnv parent, string frameUrl, Element sc, CancellationToken ct)
    {
        if (s_frameScriptStarts.TryGetValue(sc, out var started))
        {
            return started.Url is null ? Task.CompletedTask : started.Source;
        }

        var src = ScriptElementType.SourceAttribute(sc);
        var resolved = string.IsNullOrEmpty(src) ? null : ResolveAgainstDocument(sc, src);
        // The local file guard decides a file: script at its turn.
        if (ScriptElementType.KindOf(sc) != ScriptElementKind.Module || resolved is null || ParseUrl(resolved) is null or { IsFile: true })
        {
            return Task.CompletedTask;
        }

        var source = FetchFrameScriptAsync(ctx, parent, frameUrl, resolved, sc, Net.Fetch.CorsSettings.Anonymous, ct);
        s_frameScriptStarts.AddOrUpdate(sc, new FrameScriptStart(resolved, source, Task.FromResult<PendingCompile<Chunk>?>(null)));
        return source;
    }

    /// <summary>A classic script of a frame document, fetched and compiling before its turn, as a page's
    /// parser-inserted scripts are. <see cref="Url"/> is null for an inline script.</summary>
    private sealed record FrameScriptStart(string? Url, Task<string> Source, Task<PendingCompile<Chunk>?> Compile);

    private static readonly ConditionalWeakTable<Element, FrameScriptStart> s_frameScriptStarts = [];

    // A file: script is left to its turn, where the local file guard decides and logs. ct is the
    // load's fetch deadline; the compiles do not take it, because a script after a timed-out fetch still runs.
    private static void StartFrameScript(BrowsingContext ctx, ParentEnv parent, string frameUrl, Element sc, CancellationToken ct)
    {
        var kind = ScriptElementType.KindOf(sc);
        if (kind != ScriptElementKind.Classic || sc.ScriptAlreadyStarted || ScriptElementType.StopsAfterStart(sc, kind))
        {
            return;
        }

        var cache = ctx.Runtime!.SourceCache;
        var src = ScriptElementType.SourceAttribute(sc);
        if (src is null)
        {
            var text = sc.ChildText;
            s_frameScriptStarts.AddOrUpdate(sc, new FrameScriptStart(null, Task.FromResult(text),
                Task.FromResult<PendingCompile<Chunk>?>(BackgroundCompile.Script(cache, text, InlineFrameLabel(frameUrl), CancellationToken.None))));
            return;
        }

        var resolved = src.Length == 0 ? null : ResolveAgainstDocument(sc, src);
        if (resolved is null || ParseUrl(resolved) is null or { IsFile: true })
        {
            return;
        }

        var source = FetchFrameScriptAsync(ctx, parent, frameUrl, resolved, sc, Net.Fetch.CorsSettings.NoCors, ct);
        var compile = source.ContinueWith(
            fetched =>
            {
                if (!fetched.IsCompletedSuccessfully)
                {
                    // The script's turn rethrows the failure and reports it.
                    _ = fetched.Exception;
                    return null;
                }

                return BackgroundCompile.Script(cache, fetched.Result, resolved, CancellationToken.None);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        s_frameScriptStarts.AddOrUpdate(sc, new FrameScriptStart(resolved, source, compile));
    }

    private static string InlineFrameLabel(string frameUrl) => "<inline:" + frameUrl + ">";

    // The started compile of sc when it compiles this source under this label.
    private static PendingCompile<Chunk>? TakeStartedCompile(Element sc, string source, string label)
    {
        if (!s_frameScriptStarts.TryGetValue(sc, out var started))
        {
            return null;
        }

        s_frameScriptStarts.Remove(sc);
        return started.Url == (label.StartsWith("<inline:", StringComparison.Ordinal) ? null : label)
            && started.Compile.GetAwaiter().GetResult() is { } compile
            && string.Equals(compile.Source, source, StringComparison.Ordinal)
                ? compile
                : null;
    }

    // Runs a classic script, or returns the module script for the caller to run on the session.
    private static Js.Hosting.ModuleScriptBody? RunFrameScript(
        BrowsingContext ctx, ParentEnv parent, string frameUrl, Backend.StarlingScriptSession? session, Element sc,
        bool parserBlocking, CancellationToken ct)
    {
        var isModule = ScriptElementType.KindOf(sc) == ScriptElementKind.Module;
        string source;
        string label;
        var src = ScriptElementType.SourceAttribute(sc);
        var resolved = string.IsNullOrEmpty(src) ? null : sc.OwnerDocument?.ResolveUrl(src)?.ToString();
        var markup = DynamicMarkupInsertion.For(ctx.Document);
        using DynamicMarkupInsertion.ParserScriptScope? insertion =
            parserBlocking && (src is null || resolved is not null)
                ? markup.EnterPageParserScript(sc, external: false) : null;
        if (src is not null)
        {
            if (resolved is null)
            {
                session?.DispatchEvent(sc, new Event("error") { IsTrusted = true });
                return null;
            }
            if (!MayEmbed(ctx.Runtime!.Realm, sc, resolved))
            {
                IFrameBindingLog.SubframeRefused(parent.Log, resolved);
                session?.DispatchEvent(sc, new Event("error") { IsTrusted = true });
                return null;
            }

            try
            {
                // A started fetch has completed by the script's turn.
                source = s_frameScriptStarts.TryGetValue(sc, out var started) && started.Url == resolved
                    ? started.Source.GetAwaiter().GetResult()
                    : FetchFrameScript(ctx, parent, frameUrl, resolved, sc, isModule ? Net.Fetch.CorsSettings.Anonymous : Net.Fetch.CorsSettings.NoCors, ct);
                label = resolved;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The frame went away or navigated, so its script does not run.
                return null;
            }
            catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
            {
                IFrameBindingLog.SubframeScriptFetchFailed(parent.Log, ex, resolved);
                // HTML "execute the script element": a script whose fetch failed fires error.
                session?.DispatchEvent(sc, new Event("error") { IsTrusted = true });
                return null;
            }
        }
        else
        {
            source = sc.ChildText;
            label = InlineFrameLabel(frameUrl);
            if (!isModule && !InlineCsp.AllowsScript(sc, source))
            {
                return null;
            }
        }

        if (session is not null)
        {
            try
            {
                if (isModule)
                {
                    // The session checks an inline module's CSP.
                    return src is not null
                        ? new Js.Hosting.ModuleScriptBody.External(ParseUrl(resolved ?? "") ?? throw new IOException($"'{src}' is not a URL."), source)
                        : new Js.Hosting.ModuleScriptBody.Inline(sc.OwnerDocument?.BaseUrl ?? throw new IOException("The frame script has no document."), source);
                }
                else
                {
                    void RunClassic()
                    {
                        if (TakeStartedCompile(sc, source, label) is { } compile)
                        {
                            session.RunClassicScript(new Backend.StarlingPreparedClassicScript(compile, label), sc, mutedErrors: false);
                        }
                        else
                        {
                            session.RunClassicScript(source, label, sc);
                        }
                    }

                    if (src is null)
                    {
                        RunClassic();
                    }
                    else
                    {
                        using var external = markup.EnterExternalScript();
                        RunClassic();
                    }

                    if (src is not null)
                    {
                        session.DispatchEvent(sc, new Event("load") { IsTrusted = true });
                    }
                }
            }
            catch (Js.Hosting.ScriptThrow ex)
            {
                IFrameBindingLog.SubframeScriptError(parent.Log, ex, label);
                if (!isModule && src is not null)
                {
                    session.DispatchEvent(sc, new Event("load") { IsTrusted = true });
                }
            }
            catch (IOException ex)
            {
                IFrameBindingLog.SubframeScriptError(parent.Log, ex, label);
            }

            return null;
        }

        try
        {
            using DynamicMarkupInsertion.ExternalScriptScope? external = src is null ? null : markup.EnterExternalScript();
            var program = ctx.Runtime!.SourceCache.ParseScript(source);
            var chunk = JsCompiler.Compile(program);
            ctx.Runtime!.WithActiveVm(() =>
            {
                var vm = ctx.Runtime.Realm.ActiveVm!;
                vm.Run(chunk);
            });
        }
        catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
        {
            IFrameBindingLog.SubframeScriptError(parent.Log, ex, label);
        }

        return null;
    }

    /// <summary>HTML "process the iframe attributes" for a frame the parser inserted,
    /// once the parent has fired <c>DOMContentLoaded</c>. The load runs like a src
    /// change: the fetch runs off the page thread and its completion is a task on
    /// the page's event loop. The parent's settle phase waits for it, so the frame
    /// fires <c>load</c> before the parent does. The load ends with the page.</summary>
    public static void LoadSubframeNow(JsRealm parentRealm, Element frame)
    {
        ArgumentNullException.ThrowIfNull(parentRealm);
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.LocalName is "object" or "embed")
        {
            QueueEmbeddedUpdate(parentRealm, frame, replace: false);
            return;
        }
        LoadSubframe(parentRealm, frame, capturedBlob: null);
    }

    private static void LoadSubframe(JsRealm parentRealm, Element frame, BlobUrlEntry? capturedBlob)
    {
        // Script that set src or srcdoc first has processed the frame's attributes already.
        if ((!IsFrameElement(frame) && !HtmlIFrameElements.CanLoadEmbeddedResource(frame)) || TryGetContext(frame) is { Context.AttributesProcessed: true })
        {
            return;
        }

        EnsureContext(frame).Context.AttributesProcessed = true;
        if (TryLoadSrcdoc(parentRealm, frame))
        {
            return;
        }

        var src = FrameSource(frame);
        var parentEnv = Parents.GetValue(parentRealm, static _ => throw new InvalidOperationException("The parent window has not been installed."));
        if (string.IsNullOrEmpty(src))
        {
            // HTML "shared attribute processing steps": an iframe without a src shows
            // about:blank, and its initial insertion runs the iframe load event steps.
            if (frame.LocalName == "iframe")
            {
                ShowAboutBlank(parentRealm, frame, parentEnv, initialInsertion: true);
            }

            return;
        }

        var resolved = ResolveAgainstDocument(frame, src);
        if (frame.LocalName is "object" or "embed")
        {
            var target = ParseUrl(resolved);
            if (target is not null && HtmlNavigation.MatchesAboutBlank(target))
            {
                ShowAboutBlank(parentRealm, frame, parentEnv, initialInsertion: false, url: resolved);
                return;
            }
            if (target is not { Scheme: "http" or "https" or "file" or "blob" or "data" })
            {
                if (frame.LocalName == "object")
                {
                    QueueLoad(parentRealm, frame);
                }
                return;
            }
        }
        if (TryNavigateWithoutFetch(parentRealm, frame, parentEnv, resolved, initialInsertion: true))
        {
            return;
        }

        if (parentEnv.Http is null)
        {
            return; // no HTTP client → nothing to fetch through
        }

        // [URL] Parsing a blob: URL resolves its entry, so a later revocation does not stop the load.
        var blob = capturedBlob ?? (ParseUrl(resolved) is { IsBlob: true } blobUrl ? FileApiBinding.Resolve(parentRealm, blobUrl) : null);
        NavigateFrame(parentRealm, frame, parentEnv, resolved, blob, post: null, FrameClient(parentRealm, parentEnv, frame),
            () => RetryLoad(parentRealm, frame, src), completed: null);
    }

    /// <summary>A change to a frame's <c>name</c> attribute sets its navigable's target name.</summary>
    public static void OnNameChanged(Element frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (TryGetContext(frame) is not { } ctx)
        {
            return;
        }

        ctx.Context.TargetName = frame.GetAttribute("name") ?? "";
        if (ctx.WindowObject is { } window)
        {
            SetWindowName(window, ctx.Context.TargetName);
        }
    }

    private static void SetWindowName(JsObject window, string name) =>
        window.DefineOwnProperty("name", PropertyDescriptor.Data(JsValue.String(name), writable: true, enumerable: true, configurable: true));

    /// <summary>HTML iframe attribute change steps for <c>srcdoc</c>: the frame shows
    /// its srcdoc document, or its <c>src</c> once the attribute is gone.</summary>
    public static void OnSrcdocChanged(JsRealm parentRealm, Element frame)
    {
        ArgumentNullException.ThrowIfNull(parentRealm);
        ArgumentNullException.ThrowIfNull(frame);
        EnsureContext(frame).Context.AttributesProcessed = true;
        if (!TryLoadSrcdoc(parentRealm, frame))
        {
            AbortFrameFetch(frame);
            if (string.IsNullOrEmpty(FrameSource(frame)) && Parents.TryGetValue(parentRealm, out var parent))
            {
                ShowAboutBlank(parentRealm, frame, parent, initialInsertion: false);
                return;
            }

            OnSrcSet(parentRealm, frame);
        }
    }

    private static bool HasSrcdoc(Element frame) => frame.LocalName == "iframe" && frame.HasAttribute("srcdoc");

    private static readonly Url.Url AboutBlank = Url.UrlParser.Parse("about:blank").Value;

    // HTML "navigate": about:blank and javascript: URLs load without a fetch, so
    // frame-src does not apply to them.
    private static bool TryNavigateWithoutFetch(JsRealm parentRealm, Element frame, ParentEnv parent, string url, bool initialInsertion,
        Js.Hosting.SessionHistory? pending = null)
    {
        if (ParseUrl(url) is not { } parsed)
        {
            return false;
        }

        if (HtmlNavigation.MatchesAboutBlank(parsed))
        {
            ShowAboutBlank(parentRealm, frame, parent, initialInsertion, pending, url);
            return true;
        }

        if (parsed.Scheme == "javascript")
        {
            NavigateToJavaScriptUrl(parentRealm, frame, url);
            return true;
        }

        return false;
    }

    // HTML "process the iframe attributes": a frame on its initial about:blank keeps
    // it for an about:blank src. A navigation, or any other frame, shows a new
    // about:blank document, which takes its container's origin, base URL and policies.
    private static void ShowAboutBlank(JsRealm parentRealm, Element frame, ParentEnv parent, bool initialInsertion,
        Js.Hosting.SessionHistory? pending = null, string url = "about:blank")
    {
        var ctx = EnsureContext(frame);
        if (!initialInsertion || !ctx.Context.ShowsInitialDocument || url != "about:blank")
        {
            var content = new NavigationContent.Html(new DecodedHtml("", WhatwgEncodingLabels.Canonical.Utf8));
            LoadThenFireLoad(parentRealm, frame, parent, url,
                loaded => LoadIntoFrame(ctx, parent, url, content, [], Js.Hosting.DocumentEmbedderPolicies.Of(frame.OwnerDocument!),
                    PermissionsPolicyHeader.None, requestsOriginAgentCluster: false, DocumentSandboxing.CreationFlags(frame), creatorOrigin: null,
                    input: null, LifetimeOf(parentRealm), loaded, pending));
            return;
        }

        FireLoad(parentRealm, frame);
    }

    private static CancellationToken LifetimeOf(JsRealm parentRealm) =>
        Backend.StarlingScriptSession.ForRealm(parentRealm)?.Lifetime ?? default;

    // Runs a frame document load and fires the frame element's load once, when the
    // document has fired its own, which can be from a later task, or when the load fails.
    private static void LoadThenFireLoad(JsRealm parentRealm, Element frame, ParentEnv parent, string url, Action<Action> load)
    {
        var settled = false;
        void Loaded()
        {
            if (!settled)
            {
                settled = true;
                QueueLoad(parentRealm, frame);
            }
        }

        try
        {
            load(Loaded);
        }
        catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
        {
            IFrameBindingLog.SubframeLoadFailed(parent.Log, ex, url);
            Loaded();
        }
    }

    // HTML "navigate to a javascript: URL" with the container document as the
    // source. The script runs in the frame's current document, which must be same
    // origin with the container, and a string result replaces that document.
    private static void NavigateToJavaScriptUrl(JsRealm parentRealm, Element frame, string url)
    {
        var ctx = EnsureContext(frame);
        EnsureContentWindow(parentRealm, ctx);
        if (NavigationBindings.For(ctx.Document) is not { } navigation || frame.OwnerDocument is not { } container)
        {
            return;
        }

        var initiator = NavigationContext.InitiatorOf(
            WindowProxies.OriginOf(parentRealm), container, WindowBinding.UrlFor(parentRealm, container), null, UserInvolvement.None);
        navigation.Run(() => navigation.Navigate(url, initiator, NavigationHistoryBehavior.Replace, UserInvolvement.None, null, null, null, null));
    }

    /// <summary>The host that loads the documents <paramref name="ctx"/>'s own page
    /// navigates to.</summary>
    internal static Action<Js.Hosting.DocumentNavigationRequest> NavigatorFor(BrowsingContext ctx) =>
        request => OnFrameNavigationRequested(ctx, request);

    private static void OnFrameNavigationRequested(BrowsingContext ctx, Js.Hosting.DocumentNavigationRequest request)
    {
        var frame = ctx.Frame;
        if (ContainerRealm(ctx) is not { } parentRealm || !Parents.TryGetValue(parentRealm, out var parent))
        {
            request.Complete(null);
            return;
        }

        switch (request)
        {
            case Js.Hosting.DocumentNavigationRequest.Load or Js.Hosting.DocumentNavigationRequest.Reload or Js.Hosting.DocumentNavigationRequest.Traverse:
                var pending = request.PlanHistory(ctx.Context.History);
                var initiator = (request as Js.Hosting.DocumentNavigationRequest.Load)?.Initiator;
                BeforeUnload(ctx);
                PostToContainer(parentRealm, () => NavigateFrameFromScript(parentRealm, ctx, parent, pending, initiator, request));
                break;
            case Js.Hosting.DocumentNavigationRequest.JavaScriptResult result:
                var shown = ctx.Document;
                var replacement = request.PlanHistory(ctx.Context.History);
                var url = replacement.Reload();
                PostToContainer(parentRealm, () =>
                {
                    // A later navigation of the frame replaced the document the script ran in.
                    if (request.IsCanceled || !ReferenceEquals(ctx.Document, shown) || TryGetContext(frame) != ctx)
                    {
                        return;
                    }

                    var content = new NavigationContent.Html(new DecodedHtml(result.Html, WhatwgEncodingLabels.Canonical.Utf8));
                    LoadThenFireLoad(parentRealm, frame, parent, url,
                        loaded => LoadIntoFrame(ctx, parent, url, content, [], Js.Hosting.DocumentEmbedderPolicies.Of(ctx.Document),
                            PermissionsPolicyHeader.None, requestsOriginAgentCluster: false, DocumentSandboxing.CreationFlags(frame), result.Creator.Origin,
                            input: null, LifetimeOf(parentRealm), loaded, replacement));
                });
                break;
        }
    }

    // A navigation the frame's own page, or script or a link with access to it,
    // starts. It ends any load in flight, as a new src does. initiator is the
    // document that started it, or null for a reload.
    private static void NavigateFrameFromScript(
        JsRealm parentRealm, BrowsingContext ctx, ParentEnv parent, Js.Hosting.SessionHistory pending,
        Js.Hosting.NavigationInitiator? initiator, Js.Hosting.DocumentNavigationRequest request)
    {
        var frame = ctx.Frame;
        if (request.IsCanceled || !frame.IsConnected || TryGetContext(frame) != ctx)
        {
            initiator?.NavigationCompleted?.Invoke(null);
            return;
        }

        var url = pending.Reload();
        AbortFrameFetch(frame);
        if (TryNavigateWithoutFetch(parentRealm, frame, parent, url, initialInsertion: false, pending))
        {
            initiator?.NavigationCompleted?.Invoke(ctx.Document);
            return;
        }

        var page = pending.CurrentEntry.Request as Js.Hosting.DocumentRequest.Page;
        var post = page?.Post is { } body ? new DocumentPost(body.Body, body.ContentType) : null;
        var source = initiator ?? (page is null ? null : new Js.Hosting.NavigationInitiator(
            page.Origin, page.Referrer, page.ReferrerPolicy, UserActivation: false) { Creator = page.Creator });
        var client = source is null
            ? FrameClient(parentRealm, parent, frame, initiatedByContainer: false)
            : InitiatorClient(parentRealm, frame, source);
        NavigateFrame(parentRealm, frame, parent, url, page?.Blob, post, client,
            () => NavigateFrameFromScript(parentRealm, ctx, parent, pending, initiator, request), initiator?.NavigationCompleted, pending);
    }

    // A task on the event loop of the frame's container.
    private static void PostToContainer(JsRealm parentRealm, Action task)
    {
        if (WindowEventLoop.For(parentRealm) is { } loop)
        {
            loop.Post(task);
        }
        else if (WindowBinding.RuntimeForRealm(parentRealm) is { } runtime)
        {
            parentRealm.Microtasks.Enqueue(() => runtime.WithActiveVm(task));
        }
        else
        {
            parentRealm.Microtasks.Enqueue(task);
        }
    }

    // HTML "process the iframe attributes": an iframe with a srcdoc attribute
    // shows about:srcdoc, whose body is the attribute's value, whatever its src.
    // The load ends any src load in flight.
    private static bool TryLoadSrcdoc(JsRealm parentRealm, Element frame)
    {
        if (frame.LocalName != "iframe" || frame.GetAttribute("srcdoc") is not { } srcdoc)
        {
            return false;
        }

        var parentEnv = Parents.GetValue(parentRealm, static _ => throw new InvalidOperationException("The parent window has not been installed."));
        // Navigation runs in a task. The inserting script can still observe
        // the initial document, remove the frame or replace the pending source.
        var lifetime = LifetimeOf(parentRealm);
        if (TryGetContext(frame) is { } ctx)
        {
            ctx.NavigatingFrom = ctx.Document;
        }

        var pending = BeginFrameFetch(frame, lifetime);
        var token = pending.Token;
        var delay = WindowBinding.RuntimeForRealm(parentRealm) is { } runtime ? FetchBinding.DelayLoad(runtime) : null;
        var release = delay is null ? default : token.Register(delay.Dispose);
        var settled = false;
        PostToContainer(parentRealm, Navigate);
        return true;

        void Navigate()
        {
            if (token.IsCancellationRequested || !frame.IsConnected)
            {
                Finish();
                return;
            }

            try
            {
                LoadSrcdocIntoFrame(EnsureContext(frame), parentEnv, frame, srcdoc, token, Finish);
            }
            catch (OperationCanceledException)
            {
                Settle(fireLoad: false);
                throw;
            }
            catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
            {
                IFrameBindingLog.SubframeLoadFailed(parentEnv.Log, ex, "about:srcdoc");
                Finish();
            }
        }

        void Finish() => Settle(fireLoad: true);

        void Settle(bool fireLoad)
        {
            if (settled)
            {
                return;
            }
            settled = true;
            try
            {
                if (fireLoad && !token.IsCancellationRequested && frame.IsConnected)
                {
                    FireLoad(parentRealm, frame);
                }
            }
            finally
            {
                release.Dispose();
                delay?.Dispose();
                EndFrameFetch(frame, pending);
            }
        }
    }

    // An iframe srcdoc document: no-quirks whatever its doctype, with a copy of its
    // container's policy container, and its container's URL as its referrer.
    private static void LoadSrcdocIntoFrame(BrowsingContext ctx, ParentEnv parent, Element frame, string srcdoc, CancellationToken lifetime, Action loaded)
    {
        var sandboxingFlags = DocumentSandboxing.CreationFlags(frame);
        var document = sandboxingFlags.Has(SandboxingFlag.Scripts)
            ? FrameDocumentParser.ParseIframeSrcdoc(srcdoc, sandboxingFlags)
            : NavigatedDocuments.ParseScriptedHtml(new DecodedHtml(srcdoc, "UTF-8"), isIframeSrcdoc: true);
        AssignDocument(ctx, document, "about:srcdoc", sandboxingFlags, opaqueOrigin: null, PermissionsPolicyHeader.None);
        EnvironmentPolicies.OpenInherited(document, "about:srcdoc");
        var container = frame.OwnerDocument ?? throw new InvalidOperationException("The frame has no document.");
        Js.Hosting.DocumentEmbedderPolicies.Open(document, Js.Hosting.DocumentEmbedderPolicies.Of(container));
        Js.Hosting.DocumentReferrers.Open(document, Js.Hosting.DocumentReferrers.PolicyOf(container), WindowBinding.ReferrerSource(parent.Realm, container)?.ToString());
        RunFrameDocument(ctx, parent, "about:srcdoc", input: null, lifetime, loaded);
    }

    /// <summary>HTML "completely finish loading" for a document that did
    /// not come from a navigation, such as one that <c>document.open()</c>
    /// reopened: fires <c>load</c> at <paramref name="frame"/> when it still
    /// shows <paramref name="document"/>.</summary>
    internal static void FireLoadAtContainer(JsRealm parentRealm, Element frame, Document document)
    {
        if (Contexts.TryGetValue(frame, out var context) && ReferenceEquals(context.Document, document))
        {
            FireLoad(parentRealm, frame);
        }
    }

    // HTML "completely finish loading": the container's load fires from a queued element task, so a
    // script that inserts the frame can still add its listener. The frame delays its container
    // document's load event until that task has run.
    private static void QueueLoad(JsRealm parentRealm, Element frame)
    {
        if (WindowEventLoop.For(parentRealm) is not { } loop)
        {
            FireLoad(parentRealm, frame);
            return;
        }

        var delay = WindowBinding.RuntimeForRealm(parentRealm) is { } runtime ? FetchBinding.DelayLoad(runtime) : null;
        loop.Post(() =>
        {
            using (delay)
            {
                FireLoad(parentRealm, frame);
            }
        });
    }

    private static void FireLoad(JsRealm parentRealm, Element frame)
    {
        var fallback = frame.LocalName == "object" && !frame.ShowsObjectDocument && HtmlEmbeddedImages.Current(frame) is null;
        var context = fallback ? TryGetContext(frame) : null;
        try
        {
            // The IDL event handler and addEventListener share the host target.
            frame.DispatchEvent(new Event(fallback ? "error" : "load") { IsTrusted = true });
        }
        catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
        {
            IFrameBindingLog.LoadEventDispatchFailed(NullLogger.Instance, ex);
        }

        // The listener may have replaced the resource or removed the element.
        if (fallback && frame.IsConnected && ReferenceEquals(context, TryGetContext(frame)))
        {
            StartObjectFallback(parentRealm, frame);
        }
    }

    private static void StartObjectFallback(JsRealm parentRealm, Element frame)
    {
        if (!HtmlIFrameElements.ShowFallback(frame))
        {
            return;
        }
        foreach (var child in frame.DescendantElements().ToList())
        {
            if (child.IsConnected && HtmlIFrameElements.CanLoadEmbeddedResource(child))
            {
                LoadSubframeNow(parentRealm, child);
            }
        }
    }

    public static Document BuildBlankDocument() => FrameContext.BuildBlankDocument();

    // A URL that does not parse stays as written, and the fetch refuses it.
    private static string ResolveAgainstDocument(Element element, string url) =>
        element.OwnerDocument?.ResolveUrl(url)?.ToString() ?? url;
}

internal static partial class IFrameBindingLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Frame document {Url} not loaded: {Reason}")]
    public static partial void SubframeNotLoaded(ILogger logger, string url, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "subframe fetch failed: {Url}")]
    public static partial void SubframeFetchFailed(ILogger logger, Exception ex, string url);

    [LoggerMessage(Level = LogLevel.Error, Message = "subframe load failed: {Url}")]
    public static partial void SubframeLoadFailed(ILogger logger, Exception ex, string url);

    [LoggerMessage(Level = LogLevel.Error, Message = "subframe script fetch failed: {Url}")]
    public static partial void SubframeScriptFetchFailed(ILogger logger, Exception ex, string url);

    [LoggerMessage(Level = LogLevel.Error, Message = "subframe script error in {Label}")]
    public static partial void SubframeScriptError(ILogger logger, Exception ex, string label);

    [LoggerMessage(Level = LogLevel.Warning, Message = "X-Frame-Options refused framing {Url}")]
    public static partial void SubframeRefused(ILogger logger, string url);

    [LoggerMessage(Level = LogLevel.Debug, Message = "load event dispatch failed on iframe element (fail-soft)")]
    public static partial void LoadEventDispatchFailed(ILogger logger, Exception ex);
}
