// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Net.Http;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

/// <summary>The element side of <see cref="Starling.Net.GuardedFetch"/>, which
/// fetches a document's style sheets, scripts and fonts.</summary>
internal static class SubresourceFetch
{
    public const string CspBlocked = CspList.BlockedMessage;

    // A parser consumer can join a preload before the response arrives. Keep
    // the link as initiator while reflecting that the request now blocks paint.
    internal sealed class Pending<T> where T : class
    {
        private readonly Lazy<Task<(T? Resource, bool PolicyBlocked)>> _fetch;
        private readonly Action<ResourceTimingInfo>? _report;
        private volatile bool _renderBlocking;

        public Pending(FetchClient client, Func<FetchClient, Task<(T? Resource, bool PolicyBlocked)>> fetch)
        {
            _report = client.Timing.Report;
            _fetch = new Lazy<Task<(T?, bool)>>(() => fetch(_report is null
                ? client : client with { Timing = client.Timing with { Report = Report } }));
        }

        public Task<(T? Resource, bool PolicyBlocked)> JoinAsync(bool renderBlocking, CancellationToken ct)
        {
            if (renderBlocking)
            {
                _renderBlocking = true;
            }
            return _fetch.Value.WaitAsync(ct);
        }

        private void Report(ResourceTimingInfo entry) =>
            _report!(_renderBlocking && !entry.RenderBlocking ? entry with { RenderBlocking = true } : entry);
    }

    /// <summary>The metadata of a request an element starts: its nonce, and
    /// <see cref="ParserMetadata.None"/>, which only scripts read.</summary>
    public static RequestMetadata MetadataOf(Element element, RequestDestination destination) =>
        new(destination, ReflectedAttributes.GetNonce(element), ParserMetadata.None)
        {
            InitiatorType = element.LocalName,
            IntegrityMetadata = element.GetAttribute("integrity"),
            RenderBlocking = destination == RequestDestination.Style && LinkResourceLoader.IsBlockingSheet(element),
        };

    /// <summary>The policies that govern a request <paramref name="element"/> starts: the
    /// element's CSP list and its <c>referrerpolicy</c> attribute over the document's.</summary>
    public static FetchClient ClientFor(FetchClient client, Element element)
    {
        if (Js.Hosting.DocumentCsp.ForElement(element) is { } csp && !ReferenceEquals(csp, client.Csp))
        {
            client = client with { Csp = csp };
        }

        var policy = Js.Hosting.DocumentReferrers.ForElement(element);
        return policy == client.ReferrerPolicy.Value ? client : client with { ReferrerPolicy = new LiveReferrerPolicy(policy) };
    }

    /// <summary>The state of an element's <c>crossorigin</c> attribute.</summary>
    public static CorsSettings ModeOf(Element element) => CorsSettingsAttribute.Parse(element.GetAttribute("crossorigin"));

    /// <summary>The Content Security Policy request check for a response that
    /// a fetcher's cache already holds: the request URL, then the cached
    /// response URL as the target of a redirect.</summary>
    public static bool BlockedForCachedResponse(FetchClient client, RequestMetadata metadata, StarlingUrl url, StarlingUrl responseUrl) =>
        client.Csp.BlocksRequest(metadata, metadata.IntegrityMetadata ?? "", url, url, 0)
        || (responseUrl != url && client.Csp.BlocksRequest(metadata, metadata.IntegrityMetadata ?? "", url, responseUrl, 1));
}
