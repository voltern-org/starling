// SPDX-License-Identifier: Apache-2.0
namespace Starling.Engine;

/// <summary>
/// HTML "stop loading a navigable" for one top-level document, from <c>window.stop()</c> or the host. The stop
/// cancels the document's fetches and keeps the document. A load that has not fired <c>load</c> stops: it runs no
/// further parser script, fires no <c>DOMContentLoaded</c> that had not fired, no <c>load</c> and no
/// <c>pageshow</c>, and its readiness becomes complete.
/// </summary>
internal sealed class DocumentStop
{
    private readonly CancellationTokenSource _load = new();
    private readonly Lock _lock = new();
    private Action? _abortFetches;
    private Action? _completeReadiness;

    /// <summary>Cancelled once the document's load is stopped. A load that already fired <c>load</c> ignores
    /// it.</summary>
    public CancellationToken LoadStopped => _load.Token;

    public bool IsLoadStopped => _load.IsCancellationRequested;

    /// <summary>Connects the stop to the document's fetchers once its script session exists. Both run on the
    /// page thread: <paramref name="abortFetches"/> cancels what is in flight, and
    /// <paramref name="completeReadiness"/> sets the readiness of a load that a stop ends.</summary>
    public void Attach(Action abortFetches, Action completeReadiness)
    {
        lock (_lock)
        {
            _abortFetches = abortFetches;
            _completeReadiness = completeReadiness;
        }
    }

    /// <summary>The load fired <c>load</c>, or was abandoned: a later stop only cancels fetches.</summary>
    public void LoadEnded()
    {
        lock (_lock)
        {
            _completeReadiness = null;
        }
    }

    /// <summary>A host stop, from any thread. The load applies it on the page thread at its next step, through
    /// <see cref="Apply"/>. The token's callbacks run on the thread pool, so no part of the load runs on the
    /// caller's thread.</summary>
    public void Request() => _ = _load.CancelAsync();

    /// <summary><c>window.stop()</c>, on the page thread: the stop applies at once, so the page sees its
    /// readiness change before <c>stop()</c> returns. The cancel is synchronous so that the load's linked tokens
    /// are cancelled before the script continues.</summary>
    public void StopFromPage()
    {
        _load.Cancel();
        Apply();
    }

    /// <summary>Cancels the fetches in flight and, the first time a stop ends the load, completes its
    /// readiness. Runs on the page thread.</summary>
    public void Apply()
    {
        Action? abort;
        Action? complete;
        lock (_lock)
        {
            abort = _abortFetches;
            complete = _completeReadiness;
            _completeReadiness = null;
        }

        abort?.Invoke();
        complete?.Invoke();
    }
}
