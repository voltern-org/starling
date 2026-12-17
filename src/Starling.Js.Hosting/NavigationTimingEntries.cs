// SPDX-License-Identifier: Apache-2.0
using Starling.Dom;
using Starling.Net.Http;

namespace Starling.Js.Hosting;

/// <summary>Navigation Timing 2 §3: the navigation entry of a document. Times
/// are milliseconds after the time origin. A document milestone reads 0 until
/// the script session records it.</summary>
public sealed class PerformanceNavigationTiming : PerformanceEntry
{
    private readonly bool _secure;
    private double? _domLoading;
    private double? _domInteractive;
    private double? _domContentLoadedEventStart;
    private double? _domContentLoadedEventEnd;
    private double? _domComplete;
    private double? _loadEventStart;
    private double? _loadEventEnd;

    internal PerformanceNavigationTiming(string url, NavigationTiming navigation, long navigationId)
        : base(url, "navigation", 0, 0, null, navigationId)
    {
        Navigation = navigation;
        _secure = url.StartsWith("https:", StringComparison.OrdinalIgnoreCase);
    }

    public NavigationTiming Navigation { get; }

    public override double Duration => LoadEventEnd;

    // Starling unloads the previous document after the new one loads, so no
    // unload runs inside this navigation.
    public double UnloadEventStart => 0;
    public double UnloadEventEnd => 0;
    public double DomInteractive => _domInteractive ?? 0;
    public double DomContentLoadedEventStart => _domContentLoadedEventStart ?? 0;
    public double DomContentLoadedEventEnd => _domContentLoadedEventEnd ?? 0;
    public double DomComplete => _domComplete ?? 0;
    public double LoadEventStart => _loadEventStart ?? 0;
    public double LoadEventEnd => _loadEventEnd ?? 0;
    public NavigationTimingType Type => Navigation.Type;
    public int RedirectCount => Navigation.Fetch?.Redirects?.Count ?? 0;

    // Starling never restarts a navigation for critical client hints.
    public double CriticalCHRestart => 0;

    internal double? DomLoadingTime => _domLoading;
    internal double? DomInteractiveTime => _domInteractive;
    internal double? DomContentLoadedEventStartTime => _domContentLoadedEventStart;
    internal double? DomContentLoadedEventEndTime => _domContentLoadedEventEnd;
    internal double? DomCompleteTime => _domComplete;
    internal double? LoadEventStartTime => _loadEventStart;
    internal double? LoadEventEndTime => _loadEventEnd;

    private ConnectionTiming? Connection => Navigation.Fetch?.Response.Connection;

    internal double FetchStart => At(Navigation.Fetch?.FetchStart);
    internal double? RedirectStart => Navigation.Fetch?.Redirects is { } r ? Navigation.Since(r.Start) : null;
    internal double? RedirectEnd => Navigation.Fetch?.Redirects is { } r ? Navigation.Since(r.End) : null;

    // Resource Timing 2: a reused connection reports the fetch start.
    internal double DomainLookupStart => Connection is { } c ? Navigation.Since(c.DomainLookupStart) : FetchStart;
    internal double DomainLookupEnd => Connection is { } c ? Navigation.Since(c.DomainLookupEnd) : FetchStart;
    internal double ConnectStart => Connection is { } c ? Navigation.Since(c.ConnectStart) : FetchStart;
    internal double ConnectEnd => Connection is { } c ? Navigation.Since(c.ConnectEnd) : FetchStart;

    internal double? SecureConnectionStart => !_secure ? null
        : Connection?.SecureConnectionStart is { } start ? Navigation.Since(start)
        : FetchStart;

    internal double RequestStart => At(Navigation.Fetch?.Response.RequestStart);
    internal double ResponseStart => At(Navigation.Fetch?.Response.ResponseStart);
    internal double? ResponseEndTime => Navigation.Fetch?.Response.ResponseEnd is 0 ? null : At(Navigation.Fetch?.Response.ResponseEnd);
    internal double ResponseEnd => ResponseEndTime ?? 0;

    // A document without a fetch has every fetch milestone at its time origin.
    private double At(long? timestamp) => timestamp is { } value ? Navigation.Since(value) : 0;

    /// <summary>Records the time the document's readiness changed. Each state
    /// keeps its first time.</summary>
    public void RecordReadiness(DocumentReadyState readiness, double time)
    {
        switch (readiness)
        {
            case DocumentReadyState.Loading:
                _domLoading ??= time;
                break;
            case DocumentReadyState.Interactive:
                _domInteractive ??= time;
                break;
            case DocumentReadyState.Complete:
                _domComplete ??= time;
                break;
        }
    }

    public void RecordDomContentLoadedEventStart(double time) => _domContentLoadedEventStart ??= time;

    public void RecordDomContentLoadedEventEnd(double time) => _domContentLoadedEventEnd ??= time;

    public void RecordLoadEventStart(double time) => _loadEventStart ??= time;

    public void RecordLoadEventEnd(double time) => _loadEventEnd ??= time;
}

/// <summary>Navigation Timing 2 §6.1, the legacy <c>performance.timing</c>:
/// whole milliseconds since the Unix epoch, 0 for a milestone that has not
/// happened.</summary>
public sealed class PerformanceTiming(PerformanceNavigationTiming entry, double timeOrigin)
{
    public long NavigationStart => Epoch(0);
    public long UnloadEventStart => 0;
    public long UnloadEventEnd => 0;
    public long RedirectStart => Epoch(entry.RedirectStart);
    public long RedirectEnd => Epoch(entry.RedirectEnd);
    public long FetchStart => Epoch(entry.FetchStart);
    public long DomainLookupStart => Epoch(entry.DomainLookupStart);
    public long DomainLookupEnd => Epoch(entry.DomainLookupEnd);
    public long ConnectStart => Epoch(entry.ConnectStart);
    public long ConnectEnd => Epoch(entry.ConnectEnd);
    public long SecureConnectionStart => Epoch(entry.SecureConnectionStart);
    public long RequestStart => Epoch(entry.RequestStart);
    public long ResponseStart => Epoch(entry.ResponseStart);
    public long ResponseEnd => Epoch(entry.ResponseEndTime);
    public long DomLoading => Epoch(entry.DomLoadingTime);
    public long DomInteractive => Epoch(entry.DomInteractiveTime);
    public long DomContentLoadedEventStart => Epoch(entry.DomContentLoadedEventStartTime);
    public long DomContentLoadedEventEnd => Epoch(entry.DomContentLoadedEventEndTime);
    public long DomComplete => Epoch(entry.DomCompleteTime);
    public long LoadEventStart => Epoch(entry.LoadEventStartTime);
    public long LoadEventEnd => Epoch(entry.LoadEventEndTime);

    /// <summary>The attribute named <paramref name="name"/>, or null for a name
    /// that is not a <c>PerformanceTiming</c> attribute.</summary>
    public long? this[string name] => name switch
    {
        "navigationStart" => NavigationStart,
        "unloadEventStart" => UnloadEventStart,
        "unloadEventEnd" => UnloadEventEnd,
        "redirectStart" => RedirectStart,
        "redirectEnd" => RedirectEnd,
        "fetchStart" => FetchStart,
        "domainLookupStart" => DomainLookupStart,
        "domainLookupEnd" => DomainLookupEnd,
        "connectStart" => ConnectStart,
        "connectEnd" => ConnectEnd,
        "secureConnectionStart" => SecureConnectionStart,
        "requestStart" => RequestStart,
        "responseStart" => ResponseStart,
        "responseEnd" => ResponseEnd,
        "domLoading" => DomLoading,
        "domInteractive" => DomInteractive,
        "domContentLoadedEventStart" => DomContentLoadedEventStart,
        "domContentLoadedEventEnd" => DomContentLoadedEventEnd,
        "domComplete" => DomComplete,
        "loadEventStart" => LoadEventStart,
        "loadEventEnd" => LoadEventEnd,
        _ => null,
    };

    /// <summary>The attribute names in IDL order.</summary>
    public static IReadOnlyList<string> AttributeNames { get; } =
    [
        "navigationStart", "unloadEventStart", "unloadEventEnd", "redirectStart", "redirectEnd",
        "fetchStart", "domainLookupStart", "domainLookupEnd", "connectStart", "connectEnd",
        "secureConnectionStart", "requestStart", "responseStart", "responseEnd",
        "domLoading", "domInteractive", "domContentLoadedEventStart", "domContentLoadedEventEnd",
        "domComplete", "loadEventStart", "loadEventEnd",
    ];

    private long Epoch(double relative) => (long)Math.Floor(timeOrigin + relative);

    private long Epoch(double? relative) => relative is { } value ? Epoch(value) : 0;
}

/// <summary>Navigation Timing 2 §6.2, the legacy <c>performance.navigation</c>.</summary>
public sealed class PerformanceNavigation(NavigationTiming navigation)
{
    public int Type => navigation.Type switch
    {
        NavigationTimingType.Navigate => 0,
        NavigationTimingType.Reload => 1,
        NavigationTimingType.BackForward => 2,
        _ => 255,
    };

    public int RedirectCount => navigation.Fetch?.Redirects?.Count ?? 0;
}
