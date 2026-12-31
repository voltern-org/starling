// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>Performance Timeline 2 and User Timing 3 members that need script
/// values: <c>detail</c>, dictionaries, sequences and the observer callback.</summary>
internal static partial class PerformanceTimelineBindings
{
    private static readonly ConditionalWeakTable<JsRealm, PerformanceTimeline> Timelines = new();
    private static readonly ConditionalWeakTable<PerformanceObserver, ObserverCallback> Callbacks = new();
    private static readonly ConditionalWeakTable<JsRealm, StrongBox<JsValue>> SupportedTypes = new();

    private sealed class ObserverCallback(JsRealm realm, JsValue value) : IdlCallbackFunction(realm, value, "PerformanceObserverCallback")
    {
        internal void Invoke(JsValue observer, JsValue list, JsValue options) => Report(observer, _ => [list, observer, options]);
    }

    /// <summary>Installs the interfaces and binds <paramref name="timeline"/> as
    /// the realm's performance timeline.</summary>
    internal static void Install(JsRealm realm, PerformanceTimeline timeline)
    {
        Install(realm);
        Timelines.AddOrUpdate(realm, timeline);
        timeline.Deliver = (observer, list, dropped) =>
        {
            if (!Callbacks.TryGetValue(observer, out var callback))
            {
                return;
            }

            var options = new JsObject(realm.ObjectPrototype);
            if (dropped is { } count)
            {
                options.Set("droppedEntriesCount", JsValue.Number(count));
            }

            callback.Invoke(IdlInterfaces.Wrap(realm, observer), IdlInterfaces.Wrap(realm, list), JsValue.Object(options));
        };

        // §4.5: a [SameObject] static FrozenArray in alphabetical order.
        EventTargetBinding.DefineAccessor(realm, IdlInterfaces.InterfaceObject(realm, "PerformanceObserver"), "supportedEntryTypes",
            (_, _) => SupportedTypes.GetValue(realm, r => new StrongBox<JsValue>(
                IdlMarshal.FrozenArray(r, PerformanceTimeline.SupportedEntryTypes.Select(JsValue.String).ToArray()))).Value);
    }

    internal static PerformanceTimeline TimelineFor(JsRealm realm) =>
        Timelines.TryGetValue(realm, out var timeline) ? timeline : throw new JsThrow(realm.NewTypeError("performance is not installed."));

    internal static JsValue Entries(JsRealm realm, IReadOnlyList<PerformanceEntry> entries) =>
        NodeBindings.MakeArray(realm, entries.Select(e => IdlInterfaces.Wrap(realm, e)).ToArray());

    /// <summary>User Timing 3 §3.1.1 and §4.1: name and options of a mark.</summary>
    private static PerformanceMark Mark(JsRealm realm, PerformanceTimeline timeline, JsValue[] args, bool queue)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "Performance", "mark");
        var name = IdlMarshal.ToDomString(realm, args[0]);
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 1), "PerformanceMarkOptions");
        var detail = IdlMarshal.DictionaryMember(realm, options, "detail");
        var start = IdlMarshal.DictionaryMember(realm, options, "startTime");
        double? startTime = start.IsUndefined ? null : IdlMarshal.ToDouble(realm, start);
        if (startTime < 0)
        {
            // The constructor path does not translate host exceptions, so reject here.
            throw new JsThrow(realm.NewTypeError("PerformanceMark: startTime must not be negative."));
        }

        return queue
            ? timeline.Mark(name, startTime, CloneDetail(realm, detail))
            : timeline.CreateMark(name, startTime, CloneDetail(realm, detail));
    }

    /// <summary>User Timing 3 §3.1.3 steps 1–2 and the argument conversions.</summary>
    private static PerformanceMeasure Measure(JsRealm realm, PerformanceTimeline timeline, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "Performance", "measure");
        var name = IdlMarshal.ToDomString(realm, args[0]);
        var startOrOptions = IdlMarshal.Argument(args, 1);
        var endArg = IdlMarshal.Argument(args, 2);
        string? endMark = endArg.IsUndefined ? null : IdlMarshal.ToDomString(realm, endArg);

        PerformanceTimeline.TimePoint? start = null, end = null;
        double? duration = null;
        object? detail = null;
        if (startOrOptions.IsNullish || startOrOptions.IsObject)
        {
            // Dictionary members in lexicographic order.
            var options = IdlMarshal.ToDictionary(realm, startOrOptions, "PerformanceMeasureOptions");
            var detailValue = IdlMarshal.DictionaryMember(realm, options, "detail");
            var durationValue = IdlMarshal.DictionaryMember(realm, options, "duration");
            var endValue = IdlMarshal.DictionaryMember(realm, options, "end");
            var startValue = IdlMarshal.DictionaryMember(realm, options, "start");
            duration = durationValue.IsUndefined ? null : IdlMarshal.ToDouble(realm, durationValue);
            start = TimePoint(realm, startValue);
            end = TimePoint(realm, endValue);
            if (!detailValue.IsUndefined || duration is not null || start is not null || end is not null)
            {
                if (endMark is not null)
                {
                    throw new JsThrow(realm.NewTypeError("performance.measure: endMark cannot be combined with measure options."));
                }
                if (start is null && end is null)
                {
                    throw new JsThrow(realm.NewTypeError("performance.measure: the options need start or end."));
                }
                if (start is not null && end is not null && duration is not null)
                {
                    throw new JsThrow(realm.NewTypeError("performance.measure: start, end and duration cannot all be present."));
                }
            }

            detail = CloneDetail(realm, detailValue);
        }
        else
        {
            start = PerformanceTimeline.TimePoint.Mark(IdlMarshal.ToDomString(realm, startOrOptions));
        }

        if (endMark is not null)
        {
            end = PerformanceTimeline.TimePoint.Mark(endMark);
        }

        return timeline.Measure(name, start, end, duration, detail);
    }

    // (DOMString or DOMHighResTimeStamp): a number converts to the timestamp.
    private static PerformanceTimeline.TimePoint? TimePoint(JsRealm realm, JsValue value) =>
        value.IsUndefined ? null
        : value.IsNumber ? PerformanceTimeline.TimePoint.At(IdlMarshal.ToDouble(realm, value))
        : PerformanceTimeline.TimePoint.Mark(IdlMarshal.ToDomString(realm, value));

    // The entry stores its own structured clone; null and undefined store null.
    private static JsValue? CloneDetail(JsRealm realm, JsValue detail) =>
        detail.IsNullish ? null : StructuredClone.Deserialize(realm, StructuredClone.Serialize(realm, detail));

    private static JsValue Detail(PerformanceEntry entry) => entry.Detail is JsValue value ? value : JsValue.Null;

    private static partial JsValue PerformanceEntryToJSON(JsRealm realm, PerformanceEntry self, JsObject wrapper) =>
        JsValue.Object(EntryJson(realm, self));

    // Web IDL default toJSON: the attributes of PerformanceEntry that Starling exposes.
    private static JsObject EntryJson(JsRealm realm, PerformanceEntry self)
    {
        var json = new JsObject(realm.ObjectPrototype);
        json.Set("name", JsValue.String(self.Name));
        json.Set("entryType", JsValue.String(self.EntryType));
        json.Set("startTime", JsValue.Number(self.StartTime));
        json.Set("duration", JsValue.Number(self.Duration));
        json.Set("navigationId", JsValue.Number(self.NavigationId));
        return json;
    }

    private static partial JsValue PerformanceResourceTimingRenderBlockingStatus(JsRealm realm, PerformanceResourceTiming self, JsObject wrapper)
        => JsValue.String(self.RenderBlockingStatus);

    private static partial JsValue PerformanceResourceTimingToJSON(JsRealm realm, PerformanceResourceTiming self, JsObject wrapper)
        => JsValue.Object(ResourceJson(realm, self));

    private static JsObject ResourceJson(JsRealm realm, PerformanceResourceTiming self)
    {
        var json = EntryJson(realm, self);
        json.Set("initiatorType", JsValue.String(self.InitiatorType));
        json.Set("deliveryType", JsValue.String(self.DeliveryType));
        json.Set("nextHopProtocol", JsValue.String(self.NextHopProtocol));
        json.Set("workerStart", JsValue.Number(self.WorkerStart));
        json.Set("redirectStart", JsValue.Number(self.RedirectStart));
        json.Set("redirectEnd", JsValue.Number(self.RedirectEnd));
        json.Set("fetchStart", JsValue.Number(self.FetchStart));
        json.Set("domainLookupStart", JsValue.Number(self.DomainLookupStart));
        json.Set("domainLookupEnd", JsValue.Number(self.DomainLookupEnd));
        json.Set("connectStart", JsValue.Number(self.ConnectStart));
        json.Set("connectEnd", JsValue.Number(self.ConnectEnd));
        json.Set("secureConnectionStart", JsValue.Number(self.SecureConnectionStart));
        json.Set("requestStart", JsValue.Number(self.RequestStart));
        json.Set("finalResponseHeadersStart", JsValue.Number(self.FinalResponseHeadersStart));
        json.Set("firstInterimResponseStart", JsValue.Number(self.FirstInterimResponseStart));
        json.Set("responseStart", JsValue.Number(self.ResponseStart));
        json.Set("responseEnd", JsValue.Number(self.ResponseEnd));
        json.Set("workerRouterEvaluationStart", JsValue.Number(self.WorkerRouterEvaluationStart));
        json.Set("workerCacheLookupStart", JsValue.Number(self.WorkerCacheLookupStart));
        json.Set("workerMatchedRouterSource", JsValue.String(self.WorkerMatchedRouterSource));
        json.Set("workerFinalRouterSource", JsValue.String(self.WorkerFinalRouterSource));
        json.Set("transferSize", JsValue.Number(self.TransferSize));
        json.Set("encodedBodySize", JsValue.Number(self.EncodedBodySize));
        json.Set("decodedBodySize", JsValue.Number(self.DecodedBodySize));
        json.Set("responseStatus", JsValue.Number(self.ResponseStatus));
        json.Set("renderBlockingStatus", JsValue.String(self.RenderBlockingStatus));
        json.Set("contentType", JsValue.String(self.ContentType));
        json.Set("contentEncoding", JsValue.String(self.ContentEncoding));
        return json;
    }

    private static JsValue NavigationType(NavigationTimingType type) => JsValue.String(type switch
    {
        NavigationTimingType.Reload => "reload",
        NavigationTimingType.BackForward => "back_forward",
        _ => "navigate",
    });

    private static partial JsValue PerformanceNavigationTimingType(JsRealm realm, PerformanceNavigationTiming self, JsObject wrapper) =>
        NavigationType(self.Type);

    private static partial JsValue PerformanceNavigationTimingToJSON(JsRealm realm, PerformanceNavigationTiming self, JsObject wrapper)
    {
        var json = ResourceJson(realm, self);
        json.Set("unloadEventStart", JsValue.Number(self.UnloadEventStart));
        json.Set("unloadEventEnd", JsValue.Number(self.UnloadEventEnd));
        json.Set("domInteractive", JsValue.Number(self.DomInteractive));
        json.Set("domContentLoadedEventStart", JsValue.Number(self.DomContentLoadedEventStart));
        json.Set("domContentLoadedEventEnd", JsValue.Number(self.DomContentLoadedEventEnd));
        json.Set("domComplete", JsValue.Number(self.DomComplete));
        json.Set("loadEventStart", JsValue.Number(self.LoadEventStart));
        json.Set("loadEventEnd", JsValue.Number(self.LoadEventEnd));
        json.Set("type", NavigationType(self.Type));
        json.Set("redirectCount", JsValue.Number(self.RedirectCount));
        json.Set("criticalCHRestart", JsValue.Number(self.CriticalCHRestart));
        return JsValue.Object(json);
    }

    private static partial JsValue PerformanceTimingToJSON(JsRealm realm, PerformanceTiming self, JsObject wrapper)
    {
        var json = new JsObject(realm.ObjectPrototype);
        foreach (var name in PerformanceTiming.AttributeNames)
        {
            json.Set(name, JsValue.Number(self[name]!.Value));
        }

        return JsValue.Object(json);
    }

    private static partial JsValue PerformanceNavigationToJSON(JsRealm realm, PerformanceNavigation self, JsObject wrapper)
    {
        var json = new JsObject(realm.ObjectPrototype);
        json.Set("type", JsValue.Number(self.Type));
        json.Set("redirectCount", JsValue.Number(self.RedirectCount));
        return JsValue.Object(json);
    }

    private static partial JsValue PerformanceToJSON(JsRealm realm, WindowPerformance self, JsObject wrapper)
    {
        var json = new JsObject(realm.ObjectPrototype);
        json.Set("timeOrigin", JsValue.Number(self.TimeOrigin));
        // Web IDL default toJSON: only the attributes exposed in this realm.
        if (!PerformanceBinding.IsWorker(realm))
        {
            json.Set("timing", IdlInterfaces.Wrap(realm, self.Timing));
            json.Set("navigation", IdlInterfaces.Wrap(realm, self.Navigation));
        }
        return JsValue.Object(json);
    }

    private static partial JsValue PerformanceGetEntries(JsRealm realm, WindowPerformance self, JsObject wrapper) =>
        Entries(realm, self.Timeline.GetEntries());

    private static partial JsValue PerformanceGetEntriesByType(JsRealm realm, WindowPerformance self, JsObject wrapper, string type) =>
        Entries(realm, self.Timeline.GetEntriesByType(type));

    private static partial JsValue PerformanceGetEntriesByName(JsRealm realm, WindowPerformance self, JsObject wrapper, string name, string? type) =>
        Entries(realm, self.Timeline.GetEntriesByName(name, type));

    private static partial JsValue PerformanceMark(JsRealm realm, WindowPerformance self, JsValue[] args) =>
        IdlInterfaces.Wrap(realm, Mark(realm, self.Timeline, args, queue: true));

    private static partial JsValue PerformanceMeasure(JsRealm realm, WindowPerformance self, JsValue[] args) =>
        IdlInterfaces.Wrap(realm, Measure(realm, self.Timeline, args));

    private static partial JsValue PerformanceMarkDetail(JsRealm realm, PerformanceMark self, JsObject wrapper) => Detail(self);

    private static partial JsValue PerformanceMeasureDetail(JsRealm realm, PerformanceMeasure self, JsObject wrapper) => Detail(self);

    private static partial Func<PerformanceMark> ConstructPerformanceMark(JsRealm realm, JsValue[] args)
    {
        var mark = Mark(realm, TimelineFor(realm), args, queue: false);
        return () => mark;
    }

    private static partial JsValue PerformanceObserverEntryListGetEntries(JsRealm realm, PerformanceObserverEntryList self, JsObject wrapper) =>
        Entries(realm, self.GetEntries());

    private static partial JsValue PerformanceObserverEntryListGetEntriesByType(JsRealm realm, PerformanceObserverEntryList self, JsObject wrapper, string type) =>
        Entries(realm, self.GetEntriesByType(type));

    private static partial JsValue PerformanceObserverEntryListGetEntriesByName(JsRealm realm, PerformanceObserverEntryList self, JsObject wrapper, string name, string? type) =>
        Entries(realm, self.GetEntriesByName(name, type));

    private static partial Func<PerformanceObserver> ConstructPerformanceObserver(JsRealm realm, JsValue[] args)
    {
        IdlMarshal.RequireArguments(realm, args, 1, "PerformanceObserver", "constructor");
        var callback = new ObserverCallback(realm, args[0]);
        return () =>
        {
            var observer = new PerformanceObserver();
            Callbacks.Add(observer, callback);
            return observer;
        };
    }

    private static partial JsValue PerformanceObserverObserve(JsRealm realm, PerformanceObserver self, JsValue[] args)
    {
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "PerformanceObserverInit");
        var bufferedValue = IdlMarshal.DictionaryMember(realm, options, "buffered");
        var entryTypesValue = IdlMarshal.DictionaryMember(realm, options, "entryTypes");
        var typeValue = IdlMarshal.DictionaryMember(realm, options, "type");
        bool? buffered = bufferedValue.IsUndefined ? null : JsValue.ToBoolean(bufferedValue);
        var entryTypes = entryTypesValue.IsUndefined ? null : StringSequence(realm, entryTypesValue);
        string? type = typeValue.IsUndefined ? null : IdlMarshal.ToDomString(realm, typeValue);

        // §4.2 steps 2–3.
        if (entryTypes is null && type is null)
        {
            throw new JsThrow(realm.NewTypeError("PerformanceObserver.observe: entryTypes or type is required."));
        }
        if (entryTypes is not null && (type is not null || buffered is not null))
        {
            throw new JsThrow(realm.NewTypeError("PerformanceObserver.observe: entryTypes cannot be combined with other options."));
        }

        if (!self.Observe(TimelineFor(realm), entryTypes, type, buffered == true))
        {
            realm.ConsoleSink(Starling.Js.Runtime.ConsoleLevel.Warn, "PerformanceObserver.observe: no supported entry type; the observer was not registered.");
        }

        return JsValue.Undefined;
    }

    private static partial JsValue PerformanceObserverDisconnect(JsRealm realm, PerformanceObserver self, JsObject wrapper)
    {
        TimelineFor(realm).Disconnect(self);
        return JsValue.Undefined;
    }

    private static partial JsValue PerformanceObserverTakeRecords(JsRealm realm, PerformanceObserver self, JsObject wrapper) =>
        Entries(realm, self.TakeRecords());

    // Web IDL §3.2.18 sequence<DOMString>.
    private static List<string> StringSequence(JsRealm realm, JsValue value)
    {
        if (!value.IsObject)
        {
            throw new JsThrow(realm.NewTypeError("The value is not a sequence."));
        }

        var vm = realm.ActiveVm;
        var iterator = AbstractOperations.GetIterator(realm, vm, value);
        var result = new List<string>();
        while (true)
        {
            var next = AbstractOperations.IteratorNext(realm, vm, iterator);
            if (AbstractOperations.IteratorComplete(vm, next))
            {
                return result;
            }

            result.Add(IdlMarshal.ToDomString(realm, AbstractOperations.IteratorValue(vm, next)));
        }
    }
}
