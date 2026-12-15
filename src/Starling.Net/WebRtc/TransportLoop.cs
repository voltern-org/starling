// SPDX-License-Identifier: Apache-2.0
using System.Threading.Channels;

namespace Starling.Net.WebRtc;

/// <summary>
/// Runs the protocol state machines of one peer connection one action at a
/// time. Socket reads, timers and script calls post work here, so ICE, DTLS
/// and SCTP state needs no locks.
/// </summary>
internal sealed class TransportLoop : IDisposable
{
    private readonly Channel<Action> _queue = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop;
    private readonly Action<Exception> _fault;

    public TransportLoop(TimeProvider time, CancellationToken lifetime, Action<Exception> fault)
    {
        Time = time;
        _fault = fault;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Stopping = _stop.Token;
        _ = Task.Run(RunAsync, CancellationToken.None);
    }

    public TimeProvider Time { get; }

    /// <summary>Canceled when the loop stops.</summary>
    public CancellationToken Stopping { get; }

    public void Post(Action action) => _queue.Writer.TryWrite(action);

    /// <summary>Posts <paramref name="action"/> after <paramref name="delay"/>. Dispose the result to cancel it.</summary>
    public ITimer Schedule(TimeSpan delay, Action action) =>
        Time.CreateTimer(_ => Post(action), null, delay, Timeout.InfiniteTimeSpan);

    public void Dispose()
    {
        if (_queue.Writer.TryComplete())
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var action in _queue.Reader.ReadAllAsync(Stopping).ConfigureAwait(false))
            {
                try
                {
                    action();
                }
                catch (Exception error)
                {
                    _fault(error);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
