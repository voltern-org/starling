// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Geometry;
using Starling.Bindings.Observers;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class IntersectionObservationBindings
{
    private static partial Func<IntersectionObserver> ConstructIntersectionObserver(JsRealm realm, IntersectionObserverCallbackAdapter callback, JsValue options) =>
        IntersectionObserverBinding.Prepare(callback, options);
    private static partial JsValue IntersectionObserverRoot(JsRealm realm, IntersectionObserver self, JsObject wrapper) => self.Root switch
    {
        IntersectionRoot.OfElement { Element: var element } => JsValue.Object(DomWrappers.Wrap(realm, element)),
        IntersectionRoot.OfDocument { Document: var document } => JsValue.Object(DomWrappers.Wrap(realm, document)),
        _ => JsValue.Null,
    };
    private static partial JsValue IntersectionObserverThresholds(JsRealm realm, IntersectionObserver self, JsObject wrapper) => JsValue.Object(new JsArray(realm, self.Thresholds.Select(JsValue.Number).ToArray()));
    private static partial JsValue IntersectionObserverObserve(JsRealm realm, IntersectionObserver self, JsObject wrapper, Element target)
    {
        self.Observe(target);
        return JsValue.Undefined;
    }

    private static partial JsValue IntersectionObserverTakeRecords(JsRealm realm, IntersectionObserver self, JsObject wrapper) =>
        JsValue.Object(new JsArray(realm, IntersectionObserverBinding.TakeRecords(self)));

    /// <summary>Intersection Observer §2.4 <c>IntersectionObserverEntry</c>
    /// constructor. Converts IntersectionObserverEntryInit, members in
    /// lexicographic order, every one required.</summary>
    private static partial Func<IntersectionObserverEntry> ConstructIntersectionObserverEntry(JsRealm realm, JsValue[] args)
    {
        const string type = "IntersectionObserverEntryInit";
        var init = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), type);
        var boundingClientRect = GeometryBindings.ToRectInit(realm, IdlMarshal.RequiredMember(realm, init, type, "boundingClientRect"));
        var intersectionRatio = IdlMarshal.ToDouble(realm, IdlMarshal.RequiredMember(realm, init, type, "intersectionRatio"));
        var intersectionRect = GeometryBindings.ToRectInit(realm, IdlMarshal.RequiredMember(realm, init, type, "intersectionRect"));
        var isIntersecting = JsValue.ToBoolean(IdlMarshal.RequiredMember(realm, init, type, "isIntersecting"));
        var isVisible = JsValue.ToBoolean(IdlMarshal.RequiredMember(realm, init, type, "isVisible"));
        var rootBoundsValue = IdlMarshal.RequiredMember(realm, init, type, "rootBounds");
        var rootBounds = rootBoundsValue.IsNull ? null : GeometryBindings.ToRectInit(realm, rootBoundsValue);
        var target = IdlMarshal.ToInterface<Element>(realm, IdlMarshal.RequiredMember(realm, init, type, "target"), "Element");
        var time = IdlMarshal.ToDouble(realm, IdlMarshal.RequiredMember(realm, init, type, "time"));
        GeometryBindings.InstallWindow(realm);
        return () => new IntersectionObserverEntry
        {
            Time = time,
            RootBounds = rootBounds is null ? null : DomRectReadOnly.FromRect(rootBounds),
            BoundingClientRect = DomRectReadOnly.FromRect(boundingClientRect),
            IntersectionRect = DomRectReadOnly.FromRect(intersectionRect),
            IsIntersecting = isIntersecting,
            IsVisible = isVisible,
            IntersectionRatio = intersectionRatio,
            Target = target,
        };
    }
}
