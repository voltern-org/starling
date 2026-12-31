// SPDX-License-Identifier: Apache-2.0
namespace Starling.Net.Http;

/// <summary>The consumer of an optional resource timing measurement.
/// The callback can run on a network thread.</summary>
public readonly record struct ResourceTimingTarget(
    Action<ResourceTimingInfo>? Report, string InitiatorType, bool RenderBlocking = false);

/// <summary>One subresource fetch after the Fetch timing and response filters.
/// Times are ticks on the <see cref="System.Diagnostics.Stopwatch"/> clock.</summary>
public sealed record ResourceTimingInfo(string Name, string InitiatorType, long Start, long End)
{
    /// <summary>Null when the fetch does not expose its network milestones.</summary>
    public DocumentFetchTiming? Fetch { get; init; }

    public string DeliveryType { get; init; } = string.Empty;
    public string NextHopProtocol { get; init; } = string.Empty;
    public long TransferSize { get; init; }
    public long EncodedBodySize { get; init; }
    public long DecodedBodySize { get; init; }
    public int ResponseStatus { get; init; }
    public string ContentType { get; init; } = string.Empty;
    public string ContentEncoding { get; init; } = string.Empty;
    public bool RenderBlocking { get; init; }
}

internal sealed class ResourceTimingTransfer(
    ResourceTimingInfo entry, Action<ResourceTimingInfo> report,
    bool exposeBody, bool cached, bool revalidated, long? encodedLength)
{
    public void Complete(long decoded)
    {
        var end = System.Diagnostics.Stopwatch.GetTimestamp();
        var decodedSize = exposeBody ? Math.Max(0, decoded) : 0;
        var encodedSize = exposeBody ? encodedLength ?? decodedSize : 0;
        // Resource Timing §4.7 uses a fixed estimate for response headers.
        report(entry with
        {
            End = end,
            Fetch = entry.Fetch is { } timing
                ? timing with { Response = timing.Response with { ResponseEnd = end } } : null,
            DecodedBodySize = decodedSize,
            EncodedBodySize = encodedSize,
            TransferSize = entry.Fetch is null || cached ? 0
                : revalidated ? 300 : Math.Min(encodedSize, long.MaxValue - 300) + 300,
        });
    }
}
