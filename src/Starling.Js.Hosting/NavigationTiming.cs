// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Starling.Net.Http;

namespace Starling.Js.Hosting;

// The Navigation Timing enum has no unknown state; a new load is "navigate".
public enum NavigationTimingType
{
    Navigate = 0,
    Reload = 1,
    BackForward = 2,
}

/// <summary>What a navigation measured before its document was created.
/// <see cref="Start"/> is the document's time origin on the
/// <see cref="Stopwatch.GetTimestamp"/> clock.</summary>
public sealed record NavigationTiming(long Start, NavigationTimingType Type)
{
    /// <summary>Null for a document created without a fetch, such as a frame or
    /// a document a host builds directly.</summary>
    public DocumentFetchTiming? Fetch { get => _fetch; init => _fetch = value; }
    private DocumentFetchTiming? _fetch;

    /// <summary>Records the last byte of a response that continued after script started.</summary>
    public void FinishResponse()
    {
        if (_fetch is { } fetch)
        {
            _fetch = fetch with { Response = fetch.Response with { ResponseEnd = Stopwatch.GetTimestamp() } };
        }
    }

    public static NavigationTiming StartNow(NavigationTimingType type) => new(Stopwatch.GetTimestamp(), type);

    /// <summary>Milliseconds from <see cref="Start"/> to <paramref name="timestamp"/>.</summary>
    public double Since(long timestamp) => Stopwatch.GetElapsedTime(Start, timestamp).TotalMilliseconds;
}
