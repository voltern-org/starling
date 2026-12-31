// SPDX-License-Identifier: Apache-2.0
using Starling.Net.Http;

namespace Starling.Js.Hosting;

/// <summary>Resource Timing §3.3. All exposed timestamps are milliseconds
/// from the document's time origin. The navigation entry shares the same
/// network milestones and can finish receiving its body after script starts.</summary>
public class PerformanceResourceTiming : PerformanceEntry
{
    private readonly NavigationTiming _navigation;
    private readonly ResourceTimingInfo? _resource;
    private readonly bool _secure;

    internal PerformanceResourceTiming(NavigationTiming navigation, string name, long navigationId, ResourceTimingInfo? resource = null)
        : base(name, resource is null ? "navigation" : "resource",
            resource is null ? 0 : At(navigation, resource.Start),
            resource is null ? 0 : Math.Max(0, At(navigation, resource.End) - At(navigation, resource.Start)),
            null, navigationId)
    {
        _navigation = navigation;
        _resource = resource;
        _secure = name.StartsWith("https:", StringComparison.OrdinalIgnoreCase);
    }

    // An opaque resource intentionally has no details. Never substitute
    // the document's own network timings for them.
    private DocumentFetchTiming? Fetch => _resource is null ? _navigation.Fetch : _resource.Fetch;
    private ConnectionTiming? Connection => Fetch?.Response.Connection;
    private double ReusedConnectionStart => Fetch is null ? 0 : FetchStart;

    public string InitiatorType => _resource?.InitiatorType ?? "navigation";
    public string DeliveryType => _resource?.DeliveryType ?? string.Empty;
    public string NextHopProtocol => _resource?.NextHopProtocol ?? string.Empty;
    public double WorkerStart => 0;
    public double WorkerRouterEvaluationStart => 0;
    public double WorkerCacheLookupStart => 0;
    public string WorkerMatchedRouterSource => string.Empty;
    public string WorkerFinalRouterSource => string.Empty;
    public long TransferSize => _resource?.TransferSize ?? 0;
    public long EncodedBodySize => _resource?.EncodedBodySize ?? 0;
    public long DecodedBodySize => _resource?.DecodedBodySize ?? 0;
    public int ResponseStatus => _resource?.ResponseStatus ?? 0;
    public string RenderBlockingStatus => _resource?.RenderBlocking == true ? "blocking" : "non-blocking";
    public string ContentType => _resource?.ContentType ?? string.Empty;
    public string ContentEncoding => _resource?.ContentEncoding ?? string.Empty;

    public double FetchStart => Fetch is { } fetch ? At(_navigation, fetch.FetchStart) : StartTime;
    public double RedirectStart => RedirectStartTime ?? 0;
    public double RedirectEnd => RedirectEndTime ?? 0;
    public double DomainLookupStart => Connection is { } c ? At(_navigation, c.DomainLookupStart) : ReusedConnectionStart;
    public double DomainLookupEnd => Connection is { } c ? At(_navigation, c.DomainLookupEnd) : ReusedConnectionStart;
    public double ConnectStart => Connection is { } c ? At(_navigation, c.ConnectStart) : ReusedConnectionStart;
    public double ConnectEnd => Connection is { } c ? At(_navigation, c.ConnectEnd) : ReusedConnectionStart;
    public double SecureConnectionStart => SecureConnectionStartTime ?? 0;
    public double RequestStart => Fetch is { } fetch ? At(_navigation, fetch.Response.RequestStart) : 0;
    public double ResponseStart => Fetch is { } fetch ? At(_navigation, fetch.Response.ResponseStart) : 0;
    public double FirstInterimResponseStart => 0;
    public double FinalResponseHeadersStart => ResponseStart;
    public double ResponseEnd => ResponseEndTime ?? 0;

    // The epoch-based PerformanceTiming reports zero for absent milestones.
    internal double? RedirectStartTime => Fetch?.Redirects is { } r ? At(_navigation, r.Start) : null;
    internal double? RedirectEndTime => Fetch?.Redirects is { } r ? At(_navigation, r.End) : null;
    internal double? SecureConnectionStartTime => !_secure || _resource is { Fetch: null } ? null
        : Connection?.SecureConnectionStart is { } start ? At(_navigation, start)
        : FetchStart;
    internal double? ResponseEndTime => _resource is not null ? At(_navigation, _resource.End)
        : _navigation.Fetch?.Response.ResponseEnd switch
        {
            0 => null,
            { } end => At(_navigation, end),
            _ => 0,
        };

    private static double At(NavigationTiming navigation, long timestamp)
        => Math.Max(0, navigation.Since(timestamp));
}
