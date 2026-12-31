// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Runtime;
using Starling.Net.Http;

namespace Starling.Bindings;

public static partial class PerformanceBinding
{
    private static readonly ConditionalWeakTable<Document, ResourceTimingInbox> DocumentTimings = new();
    private static readonly ConditionalWeakTable<JsRealm, ResourceTimingInbox> RealmTimings = new();

    /// <summary>Collects requests for the document, including those the parser
    /// starts before its window has a script realm.</summary>
    public static ResourceTimingTarget ResourceTimingsFor(Document document, string initiatorType) =>
        new(DocumentTimings.GetOrCreateValue(document).Report, initiatorType);

    internal static ResourceTimingTarget ResourceTimingsFor(JsRealm realm, string initiatorType) =>
        RealmTimings.TryGetValue(realm, out var inbox) ? new(inbox.Report, initiatorType) : default;

    internal static void AttachResourceTimings(JsRealm realm, Document? document)
    {
        if (For(realm) is not { } performance)
        {
            return;
        }

        var inbox = document is null ? new ResourceTimingInbox() : DocumentTimings.GetOrCreateValue(document);
        RealmTimings.AddOrUpdate(realm, inbox);
        inbox.Attach(realm, performance.Timeline);
    }

    // Reports can arrive on any network thread. Only the owning global may
    // mutate its performance entry buffer or queue observer callbacks.
    private sealed class ResourceTimingInbox
    {
        private readonly ConcurrentQueue<ResourceTimingInfo> _completed = new();
        private volatile JsRealm? _realm;
        private PerformanceTimeline? _timeline;
        private int _posted;

        public void Attach(JsRealm realm, PerformanceTimeline timeline)
        {
            _timeline = timeline;
            timeline.CollectResourceTimings = Drain;
            _realm = realm;
            Drain();
        }

        public void Report(ResourceTimingInfo entry)
        {
            _completed.Enqueue(entry);
            if (_realm is { } realm && Interlocked.Exchange(ref _posted, 1) == 0)
            {
                WindowEventLoop.Post(realm, () =>
                {
                    Volatile.Write(ref _posted, 0);
                    Drain();
                });
            }
        }

        private void Drain()
        {
            if (_realm is not { } realm || !RealmTimings.TryGetValue(realm, out var active)
                || !ReferenceEquals(active, this))
            {
                return;
            }

            while (_completed.TryDequeue(out var entry))
            {
                _timeline!.QueueResourceTiming(entry);
            }
        }
    }
}
