// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Bindings.Streams;

/// <summary>
/// Abstract operations of writable streams
/// (<see href="https://streams.spec.whatwg.org/#ws-abstract-ops"/>), named as in
/// the standard.
/// </summary>
internal static class WritableStreamOps
{
    /// <summary>The close sentinel. Script never sees this object.</summary>
    private static readonly JsValue CloseSentinel = JsValue.Object(new JsObject(null));

    public static WritableStreamDefaultWriter AcquireWritableStreamDefaultWriter(WritableStream stream)
    {
        var writer = new WritableStreamDefaultWriter(stream.Realm);
        SetUpWritableStreamDefaultWriter(writer, stream);
        return writer;
    }

    public static WritableStream CreateWritableStream(JsRealm realm, StartAlgorithm startAlgorithm, PromiseAlgorithmWithArgument writeAlgorithm,
        PromiseAlgorithm closeAlgorithm, PromiseAlgorithmWithArgument abortAlgorithm, double highWaterMark, SizeAlgorithm sizeAlgorithm)
    {
        var stream = new WritableStream(realm);
        var controller = new WritableStreamDefaultController(realm, AbortSignalObject.Create(realm));
        SetUpWritableStreamDefaultController(stream, controller, startAlgorithm, writeAlgorithm, closeAlgorithm, abortAlgorithm,
            highWaterMark, sizeAlgorithm);
        return stream;
    }

    public static bool IsWritableStreamLocked(WritableStream stream) => stream.Writer is not null;

    public static JsPromise WritableStreamAbort(WritableStream stream, JsValue reason)
    {
        var realm = stream.Realm;
        if (stream.State is WritableStreamState.Closed or WritableStreamState.Errored)
        {
            return StreamPromises.ResolvedWithUndefined(realm);
        }

        stream.Controller.Signal.SignalAbort(realm, reason);
        var state = stream.State;
        if (state is WritableStreamState.Closed or WritableStreamState.Errored)
        {
            return StreamPromises.ResolvedWithUndefined(realm);
        }

        if (stream.PendingAbortRequest is { } pending)
        {
            return pending.Promise;
        }

        bool wasAlreadyErroring = false;
        if (state == WritableStreamState.Erroring)
        {
            wasAlreadyErroring = true;
            reason = JsValue.Undefined;
        }

        var promise = StreamPromises.New(realm);
        stream.PendingAbortRequest = new PendingAbortRequest(promise, reason, wasAlreadyErroring);
        if (!wasAlreadyErroring)
        {
            WritableStreamStartErroring(stream, reason);
        }

        return promise;
    }

    public static JsPromise WritableStreamClose(WritableStream stream)
    {
        var realm = stream.Realm;
        var state = stream.State;
        if (state is WritableStreamState.Closed or WritableStreamState.Errored)
        {
            return StreamPromises.RejectedWith(realm, realm.NewTypeError("The stream is not in the writable state and cannot be closed."));
        }

        var promise = StreamPromises.New(realm);
        stream.CloseRequest = promise;
        var writer = stream.Writer;
        if (writer is not null && stream.Backpressure && state == WritableStreamState.Writable)
        {
            StreamPromises.Resolve(realm, writer.ReadyPromise, JsValue.Undefined);
        }

        WritableStreamDefaultControllerClose(stream.Controller);
        return promise;
    }

    public static JsPromise WritableStreamAddWriteRequest(WritableStream stream)
    {
        var promise = StreamPromises.New(stream.Realm);
        stream.WriteRequests.Enqueue(promise);
        return promise;
    }

    public static bool WritableStreamCloseQueuedOrInFlight(WritableStream stream) =>
        stream.CloseRequest is not null || stream.InFlightCloseRequest is not null;

    public static void WritableStreamDealWithRejection(WritableStream stream, JsValue error)
    {
        if (stream.State == WritableStreamState.Writable)
        {
            WritableStreamStartErroring(stream, error);
            return;
        }

        WritableStreamFinishErroring(stream);
    }

    public static void WritableStreamFinishErroring(WritableStream stream)
    {
        var realm = stream.Realm;
        stream.State = WritableStreamState.Errored;
        stream.Controller.ErrorSteps();
        var storedError = stream.StoredError;
        foreach (var writeRequest in stream.WriteRequests)
        {
            StreamPromises.Reject(realm, writeRequest, storedError);
        }

        stream.WriteRequests.Clear();
        if (stream.PendingAbortRequest is not { } abortRequest)
        {
            WritableStreamRejectCloseAndClosedPromiseIfNeeded(stream);
            return;
        }

        stream.PendingAbortRequest = null;
        if (abortRequest.WasAlreadyErroring)
        {
            StreamPromises.Reject(realm, abortRequest.Promise, storedError);
            WritableStreamRejectCloseAndClosedPromiseIfNeeded(stream);
            return;
        }

        var promise = stream.Controller.AbortSteps(abortRequest.Reason);
        StreamPromises.Upon(realm, promise, _ =>
        {
            StreamPromises.Resolve(realm, abortRequest.Promise, JsValue.Undefined);
            WritableStreamRejectCloseAndClosedPromiseIfNeeded(stream);
        }, reason =>
        {
            StreamPromises.Reject(realm, abortRequest.Promise, reason);
            WritableStreamRejectCloseAndClosedPromiseIfNeeded(stream);
        });
    }

    public static void WritableStreamFinishInFlightClose(WritableStream stream)
    {
        var realm = stream.Realm;
        StreamPromises.Resolve(realm, stream.InFlightCloseRequest!, JsValue.Undefined);
        stream.InFlightCloseRequest = null;
        if (stream.State == WritableStreamState.Erroring)
        {
            stream.StoredError = JsValue.Undefined;
            if (stream.PendingAbortRequest is { } pending)
            {
                StreamPromises.Resolve(realm, pending.Promise, JsValue.Undefined);
                stream.PendingAbortRequest = null;
            }
        }

        stream.State = WritableStreamState.Closed;
        if (stream.Writer is { } writer)
        {
            StreamPromises.Resolve(realm, writer.ClosedPromise, JsValue.Undefined);
        }
    }

    public static void WritableStreamFinishInFlightCloseWithError(WritableStream stream, JsValue error)
    {
        var realm = stream.Realm;
        StreamPromises.Reject(realm, stream.InFlightCloseRequest!, error);
        stream.InFlightCloseRequest = null;
        if (stream.PendingAbortRequest is { } pending)
        {
            StreamPromises.Reject(realm, pending.Promise, error);
            stream.PendingAbortRequest = null;
        }

        WritableStreamDealWithRejection(stream, error);
    }

    public static void WritableStreamFinishInFlightWrite(WritableStream stream)
    {
        StreamPromises.Resolve(stream.Realm, stream.InFlightWriteRequest!, JsValue.Undefined);
        stream.InFlightWriteRequest = null;
    }

    public static void WritableStreamFinishInFlightWriteWithError(WritableStream stream, JsValue error)
    {
        StreamPromises.Reject(stream.Realm, stream.InFlightWriteRequest!, error);
        stream.InFlightWriteRequest = null;
        WritableStreamDealWithRejection(stream, error);
    }

    public static bool WritableStreamHasOperationMarkedInFlight(WritableStream stream) =>
        stream.InFlightWriteRequest is not null || stream.InFlightCloseRequest is not null;

    public static void WritableStreamMarkCloseRequestInFlight(WritableStream stream)
    {
        stream.InFlightCloseRequest = stream.CloseRequest;
        stream.CloseRequest = null;
    }

    public static void WritableStreamMarkFirstWriteRequestInFlight(WritableStream stream)
    {
        stream.InFlightWriteRequest = stream.WriteRequests.Dequeue();
    }

    public static void WritableStreamRejectCloseAndClosedPromiseIfNeeded(WritableStream stream)
    {
        var realm = stream.Realm;
        if (stream.CloseRequest is { } closeRequest)
        {
            StreamPromises.Reject(realm, closeRequest, stream.StoredError);
            stream.CloseRequest = null;
        }

        if (stream.Writer is { } writer)
        {
            StreamPromises.Reject(realm, writer.ClosedPromise, stream.StoredError);
            StreamPromises.MarkAsHandled(writer.ClosedPromise);
        }
    }

    public static void WritableStreamStartErroring(WritableStream stream, JsValue reason)
    {
        var controller = stream.Controller;
        stream.State = WritableStreamState.Erroring;
        stream.StoredError = reason;
        if (stream.Writer is { } writer)
        {
            WritableStreamDefaultWriterEnsureReadyPromiseRejected(writer, reason);
        }

        if (!WritableStreamHasOperationMarkedInFlight(stream) && controller.Started)
        {
            WritableStreamFinishErroring(stream);
        }
    }

    public static void WritableStreamUpdateBackpressure(WritableStream stream, bool backpressure)
    {
        var writer = stream.Writer;
        if (writer is not null && backpressure != stream.Backpressure)
        {
            if (backpressure)
            {
                writer.ReadyPromise = StreamPromises.New(stream.Realm);
            }
            else
            {
                StreamPromises.Resolve(stream.Realm, writer.ReadyPromise, JsValue.Undefined);
            }
        }

        stream.Backpressure = backpressure;
    }

    public static JsPromise WritableStreamDefaultWriterAbort(WritableStreamDefaultWriter writer, JsValue reason) =>
        WritableStreamAbort(writer.Stream!, reason);

    public static JsPromise WritableStreamDefaultWriterClose(WritableStreamDefaultWriter writer) => WritableStreamClose(writer.Stream!);

    public static JsPromise WritableStreamDefaultWriterCloseWithErrorPropagation(WritableStreamDefaultWriter writer)
    {
        var stream = writer.Stream!;
        var state = stream.State;
        if (WritableStreamCloseQueuedOrInFlight(stream) || state == WritableStreamState.Closed)
        {
            return StreamPromises.ResolvedWithUndefined(stream.Realm);
        }

        if (state == WritableStreamState.Errored)
        {
            return StreamPromises.RejectedWith(stream.Realm, stream.StoredError);
        }

        return WritableStreamDefaultWriterClose(writer);
    }

    public static void WritableStreamDefaultWriterEnsureClosedPromiseRejected(WritableStreamDefaultWriter writer, JsValue error)
    {
        if (StreamPromises.IsPending(writer.ClosedPromise))
        {
            StreamPromises.Reject(writer.Realm, writer.ClosedPromise, error);
        }
        else
        {
            writer.ClosedPromise = StreamPromises.RejectedWith(writer.Realm, error);
        }

        StreamPromises.MarkAsHandled(writer.ClosedPromise);
    }

    public static void WritableStreamDefaultWriterEnsureReadyPromiseRejected(WritableStreamDefaultWriter writer, JsValue error)
    {
        if (StreamPromises.IsPending(writer.ReadyPromise))
        {
            StreamPromises.Reject(writer.Realm, writer.ReadyPromise, error);
        }
        else
        {
            writer.ReadyPromise = StreamPromises.RejectedWith(writer.Realm, error);
        }

        StreamPromises.MarkAsHandled(writer.ReadyPromise);
    }

    public static double? WritableStreamDefaultWriterGetDesiredSize(WritableStreamDefaultWriter writer)
    {
        var stream = writer.Stream!;
        return stream.State switch
        {
            WritableStreamState.Errored or WritableStreamState.Erroring => null,
            WritableStreamState.Closed => 0,
            _ => WritableStreamDefaultControllerGetDesiredSize(stream.Controller),
        };
    }

    public static void WritableStreamDefaultWriterRelease(WritableStreamDefaultWriter writer)
    {
        var stream = writer.Stream!;
        var releasedError = writer.Realm.NewTypeError("The writer was released and can no longer be used to monitor the stream's closedness.");
        WritableStreamDefaultWriterEnsureReadyPromiseRejected(writer, releasedError);
        WritableStreamDefaultWriterEnsureClosedPromiseRejected(writer, releasedError);
        stream.Writer = null;
        writer.Stream = null;
    }

    public static JsPromise WritableStreamDefaultWriterWrite(WritableStreamDefaultWriter writer, JsValue chunk)
    {
        var realm = writer.Realm;
        var stream = writer.Stream!;
        var controller = stream.Controller;
        var chunkSize = WritableStreamDefaultControllerGetChunkSize(controller, chunk);
        if (!ReferenceEquals(stream, writer.Stream))
        {
            return StreamPromises.RejectedWith(realm, realm.NewTypeError("Cannot write to a stream using a released writer."));
        }

        var state = stream.State;
        if (state == WritableStreamState.Errored)
        {
            return StreamPromises.RejectedWith(realm, stream.StoredError);
        }

        if (WritableStreamCloseQueuedOrInFlight(stream) || state == WritableStreamState.Closed)
        {
            return StreamPromises.RejectedWith(realm, realm.NewTypeError("The stream is closing or closed and cannot be written to."));
        }

        if (state == WritableStreamState.Erroring)
        {
            return StreamPromises.RejectedWith(realm, stream.StoredError);
        }

        var promise = WritableStreamAddWriteRequest(stream);
        WritableStreamDefaultControllerWrite(controller, chunk, chunkSize);
        return promise;
    }

    public static void SetUpWritableStreamDefaultWriter(WritableStreamDefaultWriter writer, WritableStream stream)
    {
        var realm = writer.Realm;
        if (IsWritableStreamLocked(stream))
        {
            throw StreamSupport.TypeError(realm, "The stream is already locked to a writer.");
        }

        writer.Stream = stream;
        stream.Writer = writer;
        switch (stream.State)
        {
            case WritableStreamState.Writable:
                writer.ReadyPromise = !WritableStreamCloseQueuedOrInFlight(stream) && stream.Backpressure
                    ? StreamPromises.New(realm)
                    : StreamPromises.ResolvedWithUndefined(realm);
                writer.ClosedPromise = StreamPromises.New(realm);
                break;
            case WritableStreamState.Erroring:
                writer.ReadyPromise = StreamPromises.RejectedWith(realm, stream.StoredError);
                StreamPromises.MarkAsHandled(writer.ReadyPromise);
                writer.ClosedPromise = StreamPromises.New(realm);
                break;
            case WritableStreamState.Closed:
                writer.ReadyPromise = StreamPromises.ResolvedWithUndefined(realm);
                writer.ClosedPromise = StreamPromises.ResolvedWithUndefined(realm);
                break;
            default:
                writer.ReadyPromise = StreamPromises.RejectedWith(realm, stream.StoredError);
                StreamPromises.MarkAsHandled(writer.ReadyPromise);
                writer.ClosedPromise = StreamPromises.RejectedWith(realm, stream.StoredError);
                StreamPromises.MarkAsHandled(writer.ClosedPromise);
                break;
        }
    }

    public static void SetUpWritableStreamDefaultController(WritableStream stream, WritableStreamDefaultController controller,
        StartAlgorithm startAlgorithm, PromiseAlgorithmWithArgument writeAlgorithm, PromiseAlgorithm closeAlgorithm,
        PromiseAlgorithmWithArgument abortAlgorithm, double highWaterMark, SizeAlgorithm sizeAlgorithm)
    {
        var realm = controller.Realm;
        controller.Stream = stream;
        stream.Controller = controller;
        controller.Queue.Reset();
        controller.Started = false;
        controller.StrategySizeAlgorithm = sizeAlgorithm;
        controller.StrategyHighWaterMark = highWaterMark;
        controller.WriteAlgorithm = writeAlgorithm;
        controller.CloseAlgorithm = closeAlgorithm;
        controller.AbortAlgorithm = abortAlgorithm;
        var backpressure = WritableStreamDefaultControllerGetBackpressure(controller);
        WritableStreamUpdateBackpressure(stream, backpressure);
        var startResult = startAlgorithm();
        var startPromise = StreamPromises.ResolvedWith(realm, startResult);
        StreamPromises.Upon(realm, startPromise, _ =>
        {
            controller.Started = true;
            WritableStreamDefaultControllerAdvanceQueueIfNeeded(controller);
        }, r =>
        {
            controller.Started = true;
            WritableStreamDealWithRejection(stream, r);
        });
    }

    public static void SetUpWritableStreamDefaultControllerFromUnderlyingSink(WritableStream stream, JsValue underlyingSink,
        UnderlyingSink underlyingSinkDict, double highWaterMark, SizeAlgorithm sizeAlgorithm)
    {
        var realm = stream.Realm;
        var controller = new WritableStreamDefaultController(realm, AbortSignalObject.Create(realm));
        var wrapper = IdlInterfaces.Wrap(realm, controller);
        StartAlgorithm startAlgorithm = static () => JsValue.Undefined;
        PromiseAlgorithmWithArgument writeAlgorithm = _ => StreamPromises.ResolvedWithUndefined(realm);
        PromiseAlgorithm closeAlgorithm = () => StreamPromises.ResolvedWithUndefined(realm);
        PromiseAlgorithmWithArgument abortAlgorithm = _ => StreamPromises.ResolvedWithUndefined(realm);
        if (underlyingSinkDict.Start is { } start)
        {
            startAlgorithm = () => StreamSupport.Invoke(realm, start, underlyingSink, wrapper);
        }

        if (underlyingSinkDict.Write is { } write)
        {
            writeAlgorithm = chunk => StreamSupport.InvokePromise(realm, write, underlyingSink, chunk, wrapper);
        }

        if (underlyingSinkDict.Close is { } close)
        {
            closeAlgorithm = () => StreamSupport.InvokePromise(realm, close, underlyingSink);
        }

        if (underlyingSinkDict.Abort is { } abort)
        {
            abortAlgorithm = reason => StreamSupport.InvokePromise(realm, abort, underlyingSink, reason);
        }

        SetUpWritableStreamDefaultController(stream, controller, startAlgorithm, writeAlgorithm, closeAlgorithm, abortAlgorithm,
            highWaterMark, sizeAlgorithm);
    }

    public static void WritableStreamDefaultControllerAdvanceQueueIfNeeded(WritableStreamDefaultController controller)
    {
        var stream = controller.Stream;
        if (!controller.Started || stream.InFlightWriteRequest is not null)
        {
            return;
        }

        if (stream.State == WritableStreamState.Erroring)
        {
            WritableStreamFinishErroring(stream);
            return;
        }

        if (controller.Queue.Count == 0)
        {
            return;
        }

        var value = controller.Queue.Peek();
        if (value.IsObject && ReferenceEquals(value.AsObject, CloseSentinel.AsObject))
        {
            WritableStreamDefaultControllerProcessClose(controller);
        }
        else
        {
            WritableStreamDefaultControllerProcessWrite(controller, value);
        }
    }

    public static void WritableStreamDefaultControllerClearAlgorithms(WritableStreamDefaultController controller)
    {
        controller.WriteAlgorithm = null;
        controller.CloseAlgorithm = null;
        controller.AbortAlgorithm = null;
        controller.StrategySizeAlgorithm = null;
    }

    public static void WritableStreamDefaultControllerClose(WritableStreamDefaultController controller)
    {
        controller.Queue.EnqueueValueWithSize(controller.Realm, CloseSentinel, 0);
        WritableStreamDefaultControllerAdvanceQueueIfNeeded(controller);
    }

    public static void WritableStreamDefaultControllerError(WritableStreamDefaultController controller, JsValue error)
    {
        WritableStreamDefaultControllerClearAlgorithms(controller);
        WritableStreamStartErroring(controller.Stream, error);
    }

    public static void WritableStreamDefaultControllerErrorIfNeeded(WritableStreamDefaultController controller, JsValue error)
    {
        if (controller.Stream.State == WritableStreamState.Writable)
        {
            WritableStreamDefaultControllerError(controller, error);
        }
    }

    public static bool WritableStreamDefaultControllerGetBackpressure(WritableStreamDefaultController controller) =>
        WritableStreamDefaultControllerGetDesiredSize(controller) <= 0;

    public static double WritableStreamDefaultControllerGetChunkSize(WritableStreamDefaultController controller, JsValue chunk)
    {
        if (controller.StrategySizeAlgorithm is not { } sizeAlgorithm)
        {
            return 1;
        }

        try
        {
            return sizeAlgorithm(chunk);
        }
        catch (JsThrow ex)
        {
            WritableStreamDefaultControllerErrorIfNeeded(controller, ex.Value);
            return 1;
        }
    }

    public static double WritableStreamDefaultControllerGetDesiredSize(WritableStreamDefaultController controller) =>
        controller.StrategyHighWaterMark - controller.Queue.TotalSize;

    public static void WritableStreamDefaultControllerProcessClose(WritableStreamDefaultController controller)
    {
        var stream = controller.Stream;
        WritableStreamMarkCloseRequestInFlight(stream);
        controller.Queue.Dequeue();
        var sinkClosePromise = controller.CloseAlgorithm!();
        WritableStreamDefaultControllerClearAlgorithms(controller);
        StreamPromises.Upon(controller.Realm, sinkClosePromise,
            _ => WritableStreamFinishInFlightClose(stream),
            reason => WritableStreamFinishInFlightCloseWithError(stream, reason));
    }

    public static void WritableStreamDefaultControllerProcessWrite(WritableStreamDefaultController controller, JsValue chunk)
    {
        var stream = controller.Stream;
        WritableStreamMarkFirstWriteRequestInFlight(stream);
        var sinkWritePromise = controller.WriteAlgorithm!(chunk);
        StreamPromises.Upon(controller.Realm, sinkWritePromise, _ =>
        {
            WritableStreamFinishInFlightWrite(stream);
            var state = stream.State;
            controller.Queue.Dequeue();
            if (!WritableStreamCloseQueuedOrInFlight(stream) && state == WritableStreamState.Writable)
            {
                var backpressure = WritableStreamDefaultControllerGetBackpressure(controller);
                WritableStreamUpdateBackpressure(stream, backpressure);
            }

            WritableStreamDefaultControllerAdvanceQueueIfNeeded(controller);
        }, reason =>
        {
            if (stream.State == WritableStreamState.Writable)
            {
                WritableStreamDefaultControllerClearAlgorithms(controller);
            }

            WritableStreamFinishInFlightWriteWithError(stream, reason);
        });
    }

    public static void WritableStreamDefaultControllerWrite(WritableStreamDefaultController controller, JsValue chunk, double chunkSize)
    {
        try
        {
            controller.Queue.EnqueueValueWithSize(controller.Realm, chunk, chunkSize);
        }
        catch (JsThrow ex)
        {
            WritableStreamDefaultControllerErrorIfNeeded(controller, ex.Value);
            return;
        }

        var stream = controller.Stream;
        if (!WritableStreamCloseQueuedOrInFlight(stream) && stream.State == WritableStreamState.Writable)
        {
            var backpressure = WritableStreamDefaultControllerGetBackpressure(controller);
            WritableStreamUpdateBackpressure(stream, backpressure);
        }

        WritableStreamDefaultControllerAdvanceQueueIfNeeded(controller);
    }
}

/// <summary>The converted <c>UnderlyingSink</c> dictionary.</summary>
internal sealed record UnderlyingSink(JsValue? Abort, JsValue? Close, JsValue? Start, JsValue? Write, bool HasType)
{
    /// <summary>Web IDL dictionary conversion. Members are read in lexicographic order.</summary>
    public static UnderlyingSink Convert(JsRealm realm, JsValue value)
    {
        var dictionary = IdlMarshal.ToDictionary(realm, value, "UnderlyingSink");
        var abort = StreamSupport.OptionalCallback(realm, dictionary, "UnderlyingSink", "abort");
        var close = StreamSupport.OptionalCallback(realm, dictionary, "UnderlyingSink", "close");
        var start = StreamSupport.OptionalCallback(realm, dictionary, "UnderlyingSink", "start");
        var type = IdlMarshal.DictionaryMember(realm, dictionary, "type");
        var write = StreamSupport.OptionalCallback(realm, dictionary, "UnderlyingSink", "write");
        return new UnderlyingSink(abort, close, start, write, !type.IsUndefined);
    }
}
