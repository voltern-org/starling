// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace Starling.PageReplay;

/// <summary>
/// Counts every DNS lookup and socket connect the process starts, from the runtime's own events. A replay
/// must show none. The count does not depend on the transport, so it also catches a request that went round it.
/// </summary>
internal sealed class NetworkWatch : EventListener
{
    private const string Sockets = "System.Net.Sockets";
    private const string NameResolution = "System.Net.NameResolution";

    private readonly ConcurrentQueue<string> _lookups = new();
    private readonly ConcurrentQueue<string> _connects = new();

    public IReadOnlyList<string> DnsLookups => [.. _lookups];

    public IReadOnlyList<string> SocketConnects => [.. _connects];

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name is Sockets or NameResolution)
        {
            EnableEvents(eventSource, EventLevel.Informational);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        var target = eventData.Payload is { Count: > 0 } payload ? payload[0]?.ToString() ?? "" : "";
        if (eventData.EventSource.Name == NameResolution && eventData.EventName == "ResolutionStart")
        {
            _lookups.Enqueue(target);
        }
        else if (eventData.EventSource.Name == Sockets && eventData.EventName == "ConnectStart")
        {
            _connects.Enqueue(target);
        }
    }
}
