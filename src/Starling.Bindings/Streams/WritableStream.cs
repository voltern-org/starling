// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Bindings.Streams;

internal enum WritableStreamState
{
    Writable = 0,
    Erroring = 1,
    Closed = 2,
    Errored = 3,
}

/// <summary>A pending abort request (<see href="https://streams.spec.whatwg.org/#pending-abort-request"/>).</summary>
internal sealed record PendingAbortRequest(JsPromise Promise, JsValue Reason, bool WasAlreadyErroring);

/// <summary>A writable stream (<see href="https://streams.spec.whatwg.org/#ws-class"/>).
/// The abstract operations are in <see cref="WritableStreamOps"/>.</summary>
internal sealed class WritableStream(JsRealm realm)
{
    private WritableStreamDefaultController? _controller;

    public JsRealm Realm { get; } = realm;

    public bool Backpressure { get; set; }

    public JsPromise? CloseRequest { get; set; }

    /// <summary>Set once, by SetUpWritableStreamDefaultController.</summary>
    public WritableStreamDefaultController Controller
    {
        get => _controller ?? throw new InvalidOperationException("The stream has no controller yet.");
        set => _controller = _controller is null ? value : throw new InvalidOperationException("The stream already has a controller.");
    }

    public JsPromise? InFlightWriteRequest { get; set; }

    public JsPromise? InFlightCloseRequest { get; set; }

    public PendingAbortRequest? PendingAbortRequest { get; set; }

    public WritableStreamState State { get; set; }

    public JsValue StoredError { get; set; } = JsValue.Undefined;

    public WritableStreamDefaultWriter? Writer { get; set; }

    public Queue<JsPromise> WriteRequests { get; } = new();

    /// <summary>The <c>locked</c> getter.</summary>
    public bool Locked => WritableStreamOps.IsWritableStreamLocked(this);

    /// <summary>The <c>abort(reason)</c> method.</summary>
    public JsPromise Abort(JsValue reason) =>
        WritableStreamOps.IsWritableStreamLocked(this)
            ? StreamPromises.RejectedWith(Realm, Realm.NewTypeError("Cannot abort a stream that already has a writer."))
            : WritableStreamOps.WritableStreamAbort(this, reason);

    /// <summary>The <c>close()</c> method.</summary>
    public JsPromise Close()
    {
        if (WritableStreamOps.IsWritableStreamLocked(this))
        {
            return StreamPromises.RejectedWith(Realm, Realm.NewTypeError("Cannot close a stream that already has a writer."));
        }

        if (WritableStreamOps.WritableStreamCloseQueuedOrInFlight(this))
        {
            return StreamPromises.RejectedWith(Realm, Realm.NewTypeError("Cannot close an already-closing stream."));
        }

        return WritableStreamOps.WritableStreamClose(this);
    }

    /// <summary>The <c>getWriter()</c> method.</summary>
    public WritableStreamDefaultWriter GetWriter() => WritableStreamOps.AcquireWritableStreamDefaultWriter(this);
}

/// <summary><see href="https://streams.spec.whatwg.org/#default-writer-class"/>.</summary>
internal sealed class WritableStreamDefaultWriter(JsRealm realm)
{
    private JsPromise? _closedPromise;
    private JsPromise? _readyPromise;

    public JsRealm Realm { get; } = realm;

    /// <summary>Null once the writer is released.</summary>
    public WritableStream? Stream { get; set; }

    public JsPromise ClosedPromise
    {
        get => _closedPromise ?? throw new InvalidOperationException("The writer is not set up.");
        set => _closedPromise = value;
    }

    public JsPromise ReadyPromise
    {
        get => _readyPromise ?? throw new InvalidOperationException("The writer is not set up.");
        set => _readyPromise = value;
    }

    /// <summary>The <c>desiredSize</c> getter.</summary>
    public double? DesiredSize =>
        Stream is null
            ? throw StreamSupport.TypeError(Realm, "Cannot get the desired size of a stream using a released writer.")
            : WritableStreamOps.WritableStreamDefaultWriterGetDesiredSize(this);

    /// <summary>The <c>abort(reason)</c> method.</summary>
    public JsPromise Abort(JsValue reason) =>
        Stream is null
            ? StreamPromises.RejectedWith(Realm, Realm.NewTypeError("Cannot abort a stream using a released writer."))
            : WritableStreamOps.WritableStreamDefaultWriterAbort(this, reason);

    /// <summary>The <c>close()</c> method.</summary>
    public JsPromise Close()
    {
        var stream = Stream;
        if (stream is null)
        {
            return StreamPromises.RejectedWith(Realm, Realm.NewTypeError("Cannot close a stream using a released writer."));
        }

        if (WritableStreamOps.WritableStreamCloseQueuedOrInFlight(stream))
        {
            return StreamPromises.RejectedWith(Realm, Realm.NewTypeError("Cannot close an already-closing stream."));
        }

        return WritableStreamOps.WritableStreamDefaultWriterClose(this);
    }

    /// <summary>The <c>releaseLock()</c> method.</summary>
    public void ReleaseLock()
    {
        if (Stream is null)
        {
            return;
        }

        WritableStreamOps.WritableStreamDefaultWriterRelease(this);
    }

    /// <summary>The <c>write(chunk)</c> method.</summary>
    public JsPromise Write(JsValue chunk) =>
        Stream is null
            ? StreamPromises.RejectedWith(Realm, Realm.NewTypeError("Cannot write to a stream using a released writer."))
            : WritableStreamOps.WritableStreamDefaultWriterWrite(this, chunk);
}

/// <summary><see href="https://streams.spec.whatwg.org/#ws-default-controller-class"/>.</summary>
internal sealed class WritableStreamDefaultController(JsRealm realm, AbortSignalObject signal)
{
    private WritableStream? _stream;

    public JsRealm Realm { get; } = realm;

    /// <summary>The signal of [[abortController]].</summary>
    public AbortSignalObject Signal { get; } = signal;

    public WritableStream Stream
    {
        get => _stream ?? throw new InvalidOperationException("The controller is not set up.");
        set => _stream = value;
    }

    /// <summary>Holds chunks and the close sentinel.</summary>
    public QueueWithSizes Queue { get; } = new();

    public bool Started { get; set; }

    public double StrategyHighWaterMark { get; set; }

    /// <summary>Null once WritableStreamDefaultControllerClearAlgorithms runs.</summary>
    public SizeAlgorithm? StrategySizeAlgorithm { get; set; }

    public PromiseAlgorithmWithArgument? WriteAlgorithm { get; set; }

    public PromiseAlgorithm? CloseAlgorithm { get; set; }

    public PromiseAlgorithmWithArgument? AbortAlgorithm { get; set; }

    /// <summary>The <c>error(e)</c> method.</summary>
    public void Error(JsValue e)
    {
        if (Stream.State != WritableStreamState.Writable)
        {
            return;
        }

        WritableStreamOps.WritableStreamDefaultControllerError(this, e);
    }

    /// <summary>[[AbortSteps]].</summary>
    public JsPromise AbortSteps(JsValue reason)
    {
        var result = AbortAlgorithm!(reason);
        WritableStreamOps.WritableStreamDefaultControllerClearAlgorithms(this);
        return result;
    }

    /// <summary>[[ErrorSteps]].</summary>
    public void ErrorSteps() => Queue.Reset();
}
