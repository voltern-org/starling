// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;

namespace Starling.PageReplay;

internal enum RequestOutcome
{
    Unknown = 0,

    /// <summary>A replay answered it from the snapshot.</summary>
    Replayed,

    /// <summary>The recorder sent it to the network and stored the response.</summary>
    Forwarded,

    /// <summary>The tool answered it itself, with 204.</summary>
    LocalAnswer,

    /// <summary>A replay had no response for it, so it failed as a network error.</summary>
    Unrecorded,

    /// <summary>The network gave no response during a recording.</summary>
    Failed,
}

internal sealed record LoggedRequest(int Sequence, RequestOutcome Outcome, string Method, string Url)
{
    public required long WallMs { get; init; }

    public required long PageMs { get; init; }

    public int? Status { get; init; }

    public long? Bytes { get; init; }
}

/// <summary>The page time that requests are logged at. The run sets it before each frame.</summary>
internal sealed class PageClock
{
    private long _nowMs;

    public long NowMs
    {
        get => Volatile.Read(ref _nowMs);
        set => Volatile.Write(ref _nowMs, value);
    }
}

/// <summary>Every request the page made through a transport, in arrival order.</summary>
internal sealed class RequestLog(PageClock clock)
{
    private readonly Lock _gate = new();
    private readonly List<LoggedRequest> _requests = [];
    private readonly List<UnrecordedRequest> _unrecorded = [];
    private readonly Stopwatch _wall = Stopwatch.StartNew();

    public long PageMs => clock.NowMs;

    public void Add(RequestOutcome outcome, HttpRequestMessage request, int? status, long? bytes)
    {
        lock (_gate)
        {
            _requests.Add(new LoggedRequest(_requests.Count + 1, outcome, request.Method.Method, request.RequestUri!.OriginalString)
            {
                WallMs = _wall.ElapsedMilliseconds,
                PageMs = clock.NowMs,
                Status = status,
                Bytes = bytes,
            });
            if (outcome == RequestOutcome.Unrecorded)
            {
                _unrecorded.Add(new UnrecordedRequest(request.Method.Method, request.RequestUri.OriginalString)
                {
                    Origin = Header(request, "Origin"),
                    Accept = Header(request, "Accept"),
                    Referer = Header(request, "Referer"),
                });
            }
        }
    }

    public List<LoggedRequest> Requests()
    {
        lock (_gate)
        {
            return [.. _requests];
        }
    }

    public List<UnrecordedRequest> Unrecorded()
    {
        lock (_gate)
        {
            return [.. _unrecorded];
        }
    }

    public static string? Header(HttpRequestMessage request, string name)
        => request.Headers.NonValidated.TryGetValues(name, out var values) ? values.ToString() : null;
}
