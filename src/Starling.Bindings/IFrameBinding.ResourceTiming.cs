// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Net.Http;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Bindings;

public static partial class IFrameBinding
{
    // The container learns about its own navigations only. Network details
    // require both a successful timing check and a document it may embed.
    private sealed class FrameResourceTiming(ResourceTimingTarget target, StarlingUrl url)
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private volatile ResourceTimingInfo? _entry;
        private volatile bool _committed;
        private int _published;

        public ResourceTimingTarget Receiver => new(Capture, target.InitiatorType);

        private void Capture(ResourceTimingInfo entry)
        {
            _entry = entry;
            PublishIfAllowed();
        }

        public void Commit()
        {
            _committed = true;
            PublishIfAllowed();
        }

        // Either the network reader or the event loop may reach this point
        // first. The callback only enqueues data on the owning global.
        private void PublishIfAllowed()
        {
            if (_committed && _entry is { Fetch: not null } entry
                && Interlocked.Exchange(ref _published, 1) == 0)
            {
                target.Report!(entry);
            }
        }

        // HTML iframe load event steps. A failed timing check or a navigation
        // that did not commit reports the container's own interval instead.
        public void Finish()
        {
            if (Interlocked.Exchange(ref _published, 1) == 0)
            {
                var name = (url with { Username = null, Password = null }).ToString();
                target.Report!(new ResourceTimingInfo(name, target.InitiatorType, _start, Stopwatch.GetTimestamp()));
            }
        }
    }
}
