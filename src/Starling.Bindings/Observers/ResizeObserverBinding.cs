// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings.Observers;

public static class ResizeObserverBinding
{
    private const string LoopErrorMessage = "ResizeObserver loop completed with undelivered notifications.";

    private sealed class Registry
    {
        public readonly List<ResizeObserver> Live = [];
        public HtmlImageElements.AutoSizeUpdates? Images;
        public double? LastFrame;
    }

    // The document's [[resizeObservers]] slot, keyed on the runtime that owns the window.
    private static readonly ConditionalWeakTable<JsRuntime, Registry> Registries = new();

    public static void Install(JsRuntime runtime, Document document)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(document);
        var realm = runtime.Realm;
        if (realm.ResizeObserverConstructor is not null)
        {
            return;
        }
        ResizeObservationBindings.Install(realm);
        realm.ResizeObserverConstructor = realm.GlobalObject.Get("ResizeObserver").AsObject;
        realm.ResizeObserverPrototype = IdlInterfaces.ExistingPrototype(realm, "ResizeObserver");
        realm.ResizeObserverEntryPrototype = IdlInterfaces.ExistingPrototype(realm, "ResizeObserverEntry");
    }

    internal static void Register(JsRealm realm, ResizeObserver observer)
    {
        var registry = Registries.GetOrCreateValue(realm.OwnerRuntime!);
        registry.Live.Add(observer);
        registry.Images = HtmlImageElements.ObserveAutoSizes(WindowBinding.AssociatedDocument(realm));
    }

    /// <summary>True when a target needs its initial observation or an
    /// image awaits the rendering update to choose a source.</summary>
    public static bool HasUnreported(JsRuntime runtime) =>
        Registries.TryGetValue(runtime, out var registry)
        && (registry.Images?.Pending is not null || registry.Live.Exists(o => o.HasUnreported));

    /// <summary>
    /// The resize-observer part of HTML "update the rendering" (Resize Observer 1
    /// §3.4) for the frame at <paramref name="frameTime"/>. Runs at most once per
    /// frame. Without <paramref name="settling"/> it runs only when the layout host
    /// already holds a current layout, so it never starts a layout pass; when
    /// settling, the first read may lay out once. A callback that leaves the layout
    /// stale ends the loop: its changes wait for the next frame. Returns true when
    /// a callback ran.
    /// </summary>
    public static bool Update(JsRuntime runtime, double frameTime, bool settling)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!Registries.TryGetValue(runtime, out var registry) || registry.Live.Count == 0 || registry.LastFrame == frameTime)
        {
            return false;
        }

        var realm = runtime.Realm;
        var host = WindowBinding.LayoutHostForRealm(realm);
        if (!settling && host is { IsLayoutCurrent: false })
        {
            return false;
        }

        registry.LastFrame = frameTime;
        host?.SnapshotIntrinsicSizes();
        var dpr = realm.GlobalObject.Get("devicePixelRatio") is { IsNumber: true } v && v.AsNumber > 0 ? v.AsNumber : 1;
        BoxSizes Measure(Element target) => host is not null && host.TryGetBoxSizes(target, out var sizes) ? sizes : default;

        var observers = registry.Live.ToArray();
        var delivered = false;
        var depth = 0;
        foreach (var observer in observers)
        {
            observer.Gather(depth, Measure, dpr);
        }

        while (Array.Exists(observers, o => o.HasActive))
        {
            // §3.4.5: broadcast, keeping the shallowest delivered depth.
            depth = int.MaxValue;
            foreach (var observer in observers)
            {
                if (!observer.HasActive)
                {
                    continue;
                }

                var entries = observer.TakeActive(dpr, out var shallowest);
                depth = Math.Min(depth, shallowest);
                ResizeObservationBindings.Deliver(observer, entries);
                delivered = true;
            }

            if (host is { IsLayoutCurrent: false })
            {
                return delivered;
            }

            foreach (var observer in observers)
            {
                observer.Gather(depth, Measure, dpr);
            }
        }

        if (Array.Exists(observers, o => o.HasSkipped))
        {
            // §3.4.6 deliver resize loop error notification.
            runtime.WithActiveVm(() => ErrorReporting.ReportMessage(realm, LoopErrorMessage));
        }

        return registry.Images?.Run() == true || delivered;
    }
}
