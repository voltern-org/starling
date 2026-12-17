using System.Runtime.CompilerServices;
using Starling.Css.Geometry;
using Starling.Dom;
using Starling.Js.Runtime;
using Starling.Js.Hosting;

namespace Starling.Bindings.Observers;

public static class IntersectionObserverBinding
{
    // Per-runtime registry so the backend can drive delivery without holding
    // a reference to every observer the page constructs. Keyed weakly on the
    // runtime; the list keeps observers alive for as long as the page can still
    // reach (and fire) them.
    private static readonly ConditionalWeakTable<JsRuntime, ObserverRegistry> Registries = new();

    private sealed class ObserverRegistry
    {
        public ILayoutHost? LayoutHost;
        public double ViewportWidth;
        public double ViewportHeight;
        public readonly List<IntersectionObserver> Live = new();
        public bool NotificationQueued;

        public void Notify()
        {
            NotificationQueued = false;
            // A callback can drain another observer's queue or create a new observer.
            var count = Live.Count;
            for (var i = 0; i < count; i++)
            {
                var observer = Live[i];
                var state = States.GetValue(observer, static _ => throw new InvalidOperationException());
                var batch = state.TakeRecords();
                if (batch.Length != 0)
                {
                    state.Callback.InvokeAndReport(IdlInterfaces.Wrap(state.Callback.Realm, observer), batch, observer);
                }
            }
        }
    }

    public static void Install(JsRuntime runtime, Document document)
        => Install(runtime, document, layoutHost: null, viewportWidth: 0, viewportHeight: 0);

    public static void Install(JsRuntime runtime, Document document,
        ILayoutHost? layoutHost, double viewportWidth, double viewportHeight)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(document);
        var realm = runtime.Realm;

        // A relayout can rebuild the layout host; refresh the registry every call.
        var registry = Registries.GetOrCreateValue(runtime);
        registry.LayoutHost = layoutHost;
        registry.ViewportWidth = viewportWidth;
        registry.ViewportHeight = viewportHeight;

        if (realm.IntersectionObserverConstructor is not null)
        {
            return;
        }
        IntersectionObservationBindings.Install(realm);
        realm.IntersectionObserverConstructor = realm.GlobalObject.Get("IntersectionObserver").AsObject;
        realm.IntersectionObserverPrototype = IdlInterfaces.ExistingPrototype(realm, "IntersectionObserver");
    }

    /// <summary>True when an observer has a target awaiting its first
    /// evaluation, or geometry moved since its last update. Reads no layout,
    /// so the backend can poll it to decide whether the page has settled.</summary>
    public static bool HasPending(JsRuntime runtime)
    {
        if (!Registries.TryGetValue(runtime, out var reg) || reg.Live.Count == 0)
        {
            return false;
        }

        var host = HostFor(runtime, reg);
        var (width, height) = Viewport(reg, host);
        foreach (var obs in reg.Live)
        {
            if (obs.NeedsUpdate(host, width, height))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Intersection Observer §3.2.8 "run the update intersection
    /// observations steps" for every observer of the realm, at
    /// <paramref name="time"/> ms since the time origin. Returns true when
    /// the update queued entries.</summary>
    public static bool RunPending(JsRuntime runtime, double time)
    {
        if (!Registries.TryGetValue(runtime, out var reg) || reg.Live.Count == 0)
        {
            return false;
        }

        var host = HostFor(runtime, reg);
        var (width, height) = Viewport(reg, host);
        var queued = false;
        foreach (var observer in reg.Live)
        {
            var entries = observer.Update(host, width, height, time);
            if (entries.Count > 0)
            {
                QueueEntries(observer, entries);
                queued = true;
            }
        }

        if (queued && !reg.NotificationQueued)
        {
            reg.NotificationQueued = true;
            if (!MessagingBinding.TryQueueTask(runtime.Realm, reg.Notify) && !WindowEventLoop.TryPost(runtime.Realm, reg.Notify))
            {
                // Standalone runtimes have no task pump.
                reg.Notify();
            }
        }

        return queued;
    }

    private static ILayoutHost? HostFor(JsRuntime runtime, ObserverRegistry reg)
        => reg.LayoutHost ?? WindowBinding.LayoutHostForRealm(runtime.Realm);

    // The root scroller's scrollport is the viewport; a host without scroll
    // state falls back to the window's inner size.
    private static (double Width, double Height) Viewport(ObserverRegistry reg, ILayoutHost? host)
    {
        var root = host?.GetRootScrollMetrics() ?? default;
        return root.ClientWidth > 0 || root.ClientHeight > 0
            ? (root.ClientWidth, root.ClientHeight)
            : (reg.ViewportWidth, reg.ViewportHeight);
    }

    private static (IntersectionRoot Root, IntersectionMargin RootMargin, IntersectionMargin ScrollMargin, IReadOnlyList<double> Thresholds) ParseOptions(JsRealm realm, JsValue raw)
    {
        IntersectionRoot root = IntersectionRoot.Implicit.Instance;
        var rootMargin = IntersectionMargin.Zero;
        var scrollMargin = IntersectionMargin.Zero;
        IReadOnlyList<double> thresholds = [0.0];

        if (raw.IsUndefined || raw.IsNull)
        {
            return (root, rootMargin, scrollMargin, thresholds);
        }

        if (!raw.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("IntersectionObserver: options must be an object"));
        }

        var o = raw.AsObject;

        // Web IDL (Element or Document)? root.
        var rootV = AbstractOperations.Get(realm.ActiveVm, o, "root");
        if (!rootV.IsUndefined && !rootV.IsNull)
        {
            root = DomWrappers.UnwrapElement(rootV) is { } element ? new IntersectionRoot.OfElement(element)
                : DomWrappers.UnwrapDocument(rootV) is { } document ? new IntersectionRoot.OfDocument(document)
                : throw new JsThrow(realm.NewTypeError("IntersectionObserver: root must be an Element or a Document"));
        }

        var rm = AbstractOperations.Get(realm.ActiveVm, o, "rootMargin");
        if (!rm.IsUndefined)
        {
            var text = IdlMarshal.ToDomString(realm, rm);
            if (!IntersectionMargin.TryParse(text, out rootMargin))
            {
                throw DomExceptionBinding.Throw(realm, "SyntaxError", $"'{text}' is not a valid root margin.");
            }
        }

        var sm = AbstractOperations.Get(realm.ActiveVm, o, "scrollMargin");
        if (!sm.IsUndefined)
        {
            var text = IdlMarshal.ToDomString(realm, sm);
            if (!IntersectionMargin.TryParse(text, out scrollMargin))
            {
                throw DomExceptionBinding.Throw(realm, "SyntaxError", $"'{text}' is not a valid scroll margin.");
            }
        }

        var th = AbstractOperations.Get(realm.ActiveVm, o, "threshold");
        if (!th.IsUndefined)
        {
            if (th.IsObject && th.AsObject is JsArray arr)
            {
                var list = new List<double>(arr.Length);
                for (var i = 0; i < arr.Length; i++)
                {
                    list.Add(IdlMarshal.ToDouble(realm, arr[i]));
                }
                thresholds = list;
            }
            else
            {
                thresholds = [IdlMarshal.ToDouble(realm, th)];
            }
        }

        return (root, rootMargin, scrollMargin, thresholds);
    }

    private sealed class ObserverState(IntersectionObservationBindings.IntersectionObserverCallbackAdapter callback)
    {
        public IntersectionObservationBindings.IntersectionObserverCallbackAdapter Callback { get; } = callback;
        public JsValue[] Records = [];

        public JsValue[] TakeRecords()
        {
            var records = Records;
            Records = [];
            return records;
        }
    }

    private static readonly ConditionalWeakTable<IntersectionObserver, ObserverState> States = new();

    internal static JsValue[] TakeRecords(IntersectionObserver observer) =>
        States.GetValue(observer, static _ => throw new InvalidOperationException()).TakeRecords();

    internal static Func<IntersectionObserver> Prepare(IntersectionObservationBindings.IntersectionObserverCallbackAdapter callback, JsValue options)
    {
        var (root, margin, scrollMargin, thresholds) = ParseOptions(callback.Realm, options);
        return () =>
        {
            IntersectionObserver observer;
            try
            {
                observer = new IntersectionObserver(root, margin, scrollMargin, thresholds);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                throw new JsThrow(callback.Realm.NewRangeError(ex.Message));
            }

            States.Add(observer, new ObserverState(callback));
            Registries.GetOrCreateValue(callback.Realm.OwnerRuntime!).Live.Add(observer);
            return observer;
        };
    }

    private static void QueueEntries(IntersectionObserver observer, IReadOnlyList<IntersectionEntry> entries)
    {
        var state = States.GetValue(observer, static _ => throw new InvalidOperationException());
        var realm = state.Callback.Realm;
        GeometryBindings.InstallWindow(realm);
        var offset = state.Records.Length;
        Array.Resize(ref state.Records, offset + entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            state.Records[offset + i] = IdlInterfaces.Wrap(realm, new IntersectionObserverEntry
            {
                Time = e.Time,
                RootBounds = ToRect(e.RootBounds),
                BoundingClientRect = ToRect(e.BoundingClientRect),
                IntersectionRect = ToRect(e.IntersectionRect),
                IsIntersecting = e.IsIntersecting,
                IsVisible = false,
                IntersectionRatio = e.Ratio,
                Target = e.Target,
            });
        }
    }

    private static DomRectReadOnly ToRect(ViewportRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);
}
