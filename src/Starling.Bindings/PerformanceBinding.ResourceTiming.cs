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
        private volatile Delivery? _owner;

        public void Attach(JsRealm realm, PerformanceTimeline timeline)
        {
            var owner = new Delivery(this, realm, timeline);
            timeline.CollectResourceTimings = owner.Drain;
            _owner = owner;
            owner.Drain();
        }

        public void Report(ResourceTimingInfo entry)
        {
            _completed.Enqueue(entry);
            _owner?.Schedule();
        }

        private sealed class Delivery(ResourceTimingInbox inbox, JsRealm realm, PerformanceTimeline timeline)
        {
            private int _posted;

            public void Schedule()
            {
                if (Interlocked.Exchange(ref _posted, 1) == 0)
                {
                    // The timeline queues observer and overflow events as
                    // tasks. Stage their entries before load handlers add timers.
                    WindowEventLoop.QueueMicrotask(realm, Deliver);
                }
            }

            private void Deliver()
            {
                Volatile.Write(ref _posted, 0);
                Drain();
            }

            public void Drain()
            {
                if (!ReferenceEquals(inbox._owner, this)
                    || !RealmTimings.TryGetValue(realm, out var active) || !ReferenceEquals(active, inbox))
                {
                    return;
                }

                while (inbox._completed.TryDequeue(out var entry))
                {
                    timeline.QueueResourceTiming(entry);
                }
            }
        }
    }
}
