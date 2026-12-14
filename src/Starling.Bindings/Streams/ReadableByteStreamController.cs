// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Bindings.Streams;

internal enum ReaderType
{
    None = 0,
    Default = 1,
    Byob = 2,
}

/// <summary>A pull-into descriptor (<see href="https://streams.spec.whatwg.org/#pull-into-descriptor"/>).
/// <see cref="ViewKind"/> is null when the view constructor is DataView.</summary>
internal sealed class PullIntoDescriptor(JsArrayBuffer buffer, int byteOffset, int byteLength, int minimumFill, int elementSize,
    JsTypedArrayKind? viewKind, ReaderType readerType)
{
    public JsArrayBuffer Buffer { get; set; } = buffer;

    public int BufferByteLength { get; } = buffer.ByteLength;

    public int ByteOffset { get; } = byteOffset;

    public int ByteLength { get; } = byteLength;

    public int BytesFilled { get; set; }

    public int MinimumFill { get; } = minimumFill;

    public int ElementSize { get; } = elementSize;

    public JsTypedArrayKind? ViewKind { get; } = viewKind;

    public ReaderType ReaderType { get; set; } = readerType;
}

/// <summary>A readable byte stream queue entry.</summary>
internal sealed class ByteQueueEntry(JsArrayBuffer buffer, int byteOffset, int byteLength)
{
    public JsArrayBuffer Buffer { get; } = buffer;

    public int ByteOffset { get; set; } = byteOffset;

    public int ByteLength { get; set; } = byteLength;
}

/// <summary><see href="https://streams.spec.whatwg.org/#rbs-controller-class"/>.</summary>
internal sealed class ReadableByteStreamController(JsRealm realm) : ReadableStreamController
{
    private ReadableStream? _stream;

    public JsRealm Realm { get; } = realm;

    public ReadableStream Stream
    {
        get => _stream ?? throw new InvalidOperationException("The controller is not set up.");
        set => _stream = value;
    }

    public int? AutoAllocateChunkSize { get; set; }

    public ReadableStreamBYOBRequest? ByobRequest { get; set; }

    public bool CloseRequested { get; set; }

    public bool PullAgain { get; set; }

    public bool Pulling { get; set; }

    public Queue<PullIntoDescriptor> PendingPullIntos { get; } = new();

    public Queue<ByteQueueEntry> Queue { get; } = new();

    public double QueueTotalSize { get; set; }

    public bool Started { get; set; }

    public double StrategyHighWaterMark { get; set; }

    public PromiseAlgorithm? PullAlgorithm { get; set; }

    public PromiseAlgorithmWithArgument? CancelAlgorithm { get; set; }

    /// <summary>The <c>byobRequest</c> getter.</summary>
    public ReadableStreamBYOBRequest? GetByobRequest() => ReadableStreamOps.ReadableByteStreamControllerGetBYOBRequest(this);

    /// <summary>The <c>desiredSize</c> getter.</summary>
    public double? DesiredSize => ReadableStreamOps.ReadableByteStreamControllerGetDesiredSize(this);

    /// <summary>The <c>close()</c> method.</summary>
    public void Close()
    {
        if (CloseRequested)
        {
            throw StreamSupport.TypeError(Realm, "The stream is already closing.");
        }

        if (Stream.State != ReadableStreamState.Readable)
        {
            throw StreamSupport.TypeError(Realm, "The stream is not readable and cannot be closed.");
        }

        ReadableStreamOps.ReadableByteStreamControllerClose(this);
    }

    /// <summary>The <c>enqueue(chunk)</c> method, after argument conversion.</summary>
    public void Enqueue(JsObject chunk)
    {
        var (buffer, _, byteLength) = ByteStreamSupport.ViewParts(chunk);
        if (byteLength == 0)
        {
            throw StreamSupport.TypeError(Realm, "The chunk must have a non-zero byteLength.");
        }

        if (buffer.ByteLength == 0)
        {
            throw StreamSupport.TypeError(Realm, "The chunk's buffer must have a non-zero byteLength.");
        }

        if (CloseRequested)
        {
            throw StreamSupport.TypeError(Realm, "The stream is closed or draining.");
        }

        if (Stream.State != ReadableStreamState.Readable)
        {
            throw StreamSupport.TypeError(Realm, "The stream is not readable and cannot be enqueued to.");
        }

        ReadableStreamOps.ReadableByteStreamControllerEnqueue(this, chunk);
    }

    /// <summary>The <c>error(e)</c> method.</summary>
    public void Error(JsValue e) => ReadableStreamOps.ReadableByteStreamControllerError(this, e);

    public override JsPromise CancelSteps(JsValue reason)
    {
        ReadableStreamOps.ReadableByteStreamControllerClearPendingPullIntos(this);
        ReadableStreamOps.ResetByteQueue(this);
        var result = CancelAlgorithm!(reason);
        ReadableStreamOps.ReadableByteStreamControllerClearAlgorithms(this);
        return result;
    }

    public override void PullSteps(ReadRequest readRequest)
    {
        var stream = Stream;
        if (QueueTotalSize > 0)
        {
            ReadableStreamOps.ReadableByteStreamControllerFillReadRequestFromQueue(this, readRequest);
            return;
        }

        if (AutoAllocateChunkSize is { } chunkSize)
        {
            JsArrayBuffer buffer;
            try
            {
                buffer = new JsArrayBuffer(Realm.ArrayBufferPrototype, chunkSize);
            }
            catch (OutOfMemoryException)
            {
                readRequest.ErrorSteps(Realm.NewRangeError("Array buffer allocation failed."));
                return;
            }

            PendingPullIntos.Enqueue(new PullIntoDescriptor(buffer, 0, chunkSize, 1, 1, JsTypedArrayKind.Uint8, ReaderType.Default));
        }

        ReadableStreamOps.ReadableStreamAddReadRequest(stream, readRequest);
        ReadableStreamOps.ReadableByteStreamControllerCallPullIfNeeded(this);
    }

    public override void ReleaseSteps()
    {
        if (PendingPullIntos.Count > 0)
        {
            var firstPullInto = PendingPullIntos.Peek();
            firstPullInto.ReaderType = ReaderType.None;
            PendingPullIntos.Clear();
            PendingPullIntos.Enqueue(firstPullInto);
        }
    }
}

/// <summary><see href="https://streams.spec.whatwg.org/#rs-byob-request-class"/>.</summary>
internal sealed class ReadableStreamBYOBRequest(JsRealm realm, ReadableByteStreamController controller, JsObject view)
{
    public JsRealm Realm { get; } = realm;

    /// <summary>Null once the request is invalidated.</summary>
    public ReadableByteStreamController? Controller { get; set; } = controller;

    /// <summary>A Uint8Array, or null once the request is invalidated.</summary>
    public JsObject? View { get; set; } = view;

    /// <summary>The <c>respond(bytesWritten)</c> method, after argument conversion.</summary>
    public void Respond(ulong bytesWritten)
    {
        if (Controller is null)
        {
            throw StreamSupport.TypeError(Realm, "This BYOB request has been invalidated.");
        }

        if (ByteStreamSupport.ViewParts(View!).Buffer.IsDetached)
        {
            throw StreamSupport.TypeError(Realm, "The BYOB request's buffer has been detached.");
        }

        ReadableStreamOps.ReadableByteStreamControllerRespond(Controller, bytesWritten);
    }

    /// <summary>The <c>respondWithNewView(view)</c> method, after argument conversion.</summary>
    public void RespondWithNewView(JsObject view)
    {
        if (Controller is null)
        {
            throw StreamSupport.TypeError(Realm, "This BYOB request has been invalidated.");
        }

        if (ByteStreamSupport.ViewParts(view).Buffer.IsDetached)
        {
            throw StreamSupport.TypeError(Realm, "The view's buffer has been detached.");
        }

        ReadableStreamOps.ReadableByteStreamControllerRespondWithNewView(Controller, view);
    }
}

internal static partial class ReadableStreamOps
{
    public static void ResetByteQueue(ReadableByteStreamController controller)
    {
        controller.Queue.Clear();
        controller.QueueTotalSize = 0;
    }

    public static void ReadableByteStreamControllerCallPullIfNeeded(ReadableByteStreamController controller)
    {
        if (!ReadableByteStreamControllerShouldCallPull(controller))
        {
            return;
        }

        if (controller.Pulling)
        {
            controller.PullAgain = true;
            return;
        }

        controller.Pulling = true;
        StreamNesting.Run(controller.Realm, () =>
        {
            // A deferred pull finds the algorithms cleared when the stream closed or errored first.
            if (controller.PullAlgorithm is not { } pull)
            {
                controller.Pulling = false;
                return;
            }

            StreamPromises.Upon(controller.Realm, pull(), _ =>
            {
                controller.Pulling = false;
                if (controller.PullAgain)
                {
                    controller.PullAgain = false;
                    ReadableByteStreamControllerCallPullIfNeeded(controller);
                }
            }, e => ReadableByteStreamControllerError(controller, e));
        });
    }

    public static void ReadableByteStreamControllerClearAlgorithms(ReadableByteStreamController controller)
    {
        controller.PullAlgorithm = null;
        controller.CancelAlgorithm = null;
    }

    public static void ReadableByteStreamControllerClearPendingPullIntos(ReadableByteStreamController controller)
    {
        ReadableByteStreamControllerInvalidateBYOBRequest(controller);
        controller.PendingPullIntos.Clear();
    }

    public static void ReadableByteStreamControllerClose(ReadableByteStreamController controller)
    {
        var stream = controller.Stream;
        if (controller.CloseRequested || stream.State != ReadableStreamState.Readable)
        {
            return;
        }

        if (controller.QueueTotalSize > 0)
        {
            controller.CloseRequested = true;
            return;
        }

        if (controller.PendingPullIntos.Count > 0)
        {
            var firstPendingPullInto = controller.PendingPullIntos.Peek();
            if (firstPendingPullInto.BytesFilled % firstPendingPullInto.ElementSize != 0)
            {
                var e = controller.Realm.NewTypeError("Insufficient bytes to fill elements in the given buffer.");
                ReadableByteStreamControllerError(controller, e);
                throw new JsThrow(e);
            }
        }

        ReadableByteStreamControllerClearAlgorithms(controller);
        ReadableStreamClose(stream);
    }

    public static void ReadableByteStreamControllerCommitPullIntoDescriptor(ReadableStream stream, PullIntoDescriptor pullIntoDescriptor)
    {
        bool done = stream.State == ReadableStreamState.Closed;
        var filledView = ReadableByteStreamControllerConvertPullIntoDescriptor(stream.Realm, pullIntoDescriptor);
        if (pullIntoDescriptor.ReaderType == ReaderType.Default)
        {
            ReadableStreamFulfillReadRequest(stream, JsValue.Object(filledView), done);
        }
        else
        {
            ReadableStreamFulfillReadIntoRequest(stream, JsValue.Object(filledView), done);
        }
    }

    public static JsObject ReadableByteStreamControllerConvertPullIntoDescriptor(JsRealm realm, PullIntoDescriptor pullIntoDescriptor)
    {
        int bytesFilled = pullIntoDescriptor.BytesFilled;
        int elementSize = pullIntoDescriptor.ElementSize;
        var buffer = ByteStreamSupport.TransferArrayBuffer(realm, pullIntoDescriptor.Buffer);
        return ByteStreamSupport.CreateView(realm, pullIntoDescriptor.ViewKind, buffer, pullIntoDescriptor.ByteOffset,
            bytesFilled / elementSize);
    }

    public static void ReadableByteStreamControllerEnqueue(ReadableByteStreamController controller, JsObject chunk)
    {
        var realm = controller.Realm;
        var stream = controller.Stream;
        if (controller.CloseRequested || stream.State != ReadableStreamState.Readable)
        {
            return;
        }

        var (buffer, byteOffset, byteLength) = ByteStreamSupport.ViewParts(chunk);
        if (buffer.IsDetached)
        {
            throw StreamSupport.TypeError(realm, "The chunk's buffer is detached and cannot be enqueued.");
        }

        var transferredBuffer = ByteStreamSupport.TransferArrayBuffer(realm, buffer);
        if (controller.PendingPullIntos.Count > 0)
        {
            var firstPendingPullInto = controller.PendingPullIntos.Peek();
            if (firstPendingPullInto.Buffer.IsDetached)
            {
                throw StreamSupport.TypeError(realm, "The BYOB request's buffer has been detached and cannot be filled with an enqueued chunk.");
            }

            ReadableByteStreamControllerInvalidateBYOBRequest(controller);
            firstPendingPullInto.Buffer = ByteStreamSupport.TransferArrayBuffer(realm, firstPendingPullInto.Buffer);
            if (firstPendingPullInto.ReaderType == ReaderType.None)
            {
                ReadableByteStreamControllerEnqueueDetachedPullIntoToQueue(controller, firstPendingPullInto);
            }
        }

        if (ReadableStreamHasDefaultReader(stream))
        {
            ReadableByteStreamControllerProcessReadRequestsUsingQueue(controller);
            if (ReadableStreamGetNumReadRequests(stream) == 0)
            {
                ReadableByteStreamControllerEnqueueChunkToQueue(controller, transferredBuffer, byteOffset, byteLength);
            }
            else
            {
                if (controller.PendingPullIntos.Count > 0)
                {
                    ReadableByteStreamControllerShiftPendingPullInto(controller);
                }

                var transferredView = ByteStreamSupport.CreateUint8Array(realm, transferredBuffer, byteOffset, byteLength);
                ReadableStreamFulfillReadRequest(stream, JsValue.Object(transferredView), done: false);
            }
        }
        else if (ReadableStreamHasBYOBReader(stream))
        {
            ReadableByteStreamControllerEnqueueChunkToQueue(controller, transferredBuffer, byteOffset, byteLength);
            var filledPullIntos = ReadableByteStreamControllerProcessPullIntoDescriptorsUsingQueue(controller);
            foreach (var filledPullInto in filledPullIntos)
            {
                ReadableByteStreamControllerCommitPullIntoDescriptor(stream, filledPullInto);
            }
        }
        else
        {
            ReadableByteStreamControllerEnqueueChunkToQueue(controller, transferredBuffer, byteOffset, byteLength);
        }

        ReadableByteStreamControllerCallPullIfNeeded(controller);
    }

    public static void ReadableByteStreamControllerEnqueueChunkToQueue(ReadableByteStreamController controller, JsArrayBuffer buffer,
        int byteOffset, int byteLength)
    {
        controller.Queue.Enqueue(new ByteQueueEntry(buffer, byteOffset, byteLength));
        controller.QueueTotalSize += byteLength;
    }

    public static void ReadableByteStreamControllerEnqueueClonedChunkToQueue(ReadableByteStreamController controller, JsArrayBuffer buffer,
        int byteOffset, int byteLength)
    {
        JsArrayBuffer clonedChunk;
        try
        {
            clonedChunk = ByteStreamSupport.CloneArrayBuffer(controller.Realm, buffer, byteOffset, byteLength);
        }
        catch (JsThrow ex)
        {
            ReadableByteStreamControllerError(controller, ex.Value);
            throw;
        }

        ReadableByteStreamControllerEnqueueChunkToQueue(controller, clonedChunk, 0, byteLength);
    }

    public static void ReadableByteStreamControllerEnqueueDetachedPullIntoToQueue(ReadableByteStreamController controller,
        PullIntoDescriptor firstDescriptor)
    {
        if (firstDescriptor.BytesFilled > 0)
        {
            ReadableByteStreamControllerEnqueueClonedChunkToQueue(controller, firstDescriptor.Buffer, firstDescriptor.ByteOffset,
                firstDescriptor.BytesFilled);
        }

        ReadableByteStreamControllerShiftPendingPullInto(controller);
    }

    public static void ReadableByteStreamControllerError(ReadableByteStreamController controller, JsValue e)
    {
        var stream = controller.Stream;
        if (stream.State != ReadableStreamState.Readable)
        {
            return;
        }

        ReadableByteStreamControllerClearPendingPullIntos(controller);
        ResetByteQueue(controller);
        ReadableByteStreamControllerClearAlgorithms(controller);
        ReadableStreamError(stream, e);
    }

    public static void ReadableByteStreamControllerFillHeadPullIntoDescriptor(ReadableByteStreamController controller, int size,
        PullIntoDescriptor pullIntoDescriptor) =>
        pullIntoDescriptor.BytesFilled += size;

    public static bool ReadableByteStreamControllerFillPullIntoDescriptorFromQueue(ReadableByteStreamController controller,
        PullIntoDescriptor pullIntoDescriptor)
    {
        int maxBytesToCopy = (int)Math.Min(controller.QueueTotalSize, pullIntoDescriptor.ByteLength - pullIntoDescriptor.BytesFilled);
        int maxBytesFilled = pullIntoDescriptor.BytesFilled + maxBytesToCopy;
        int totalBytesToCopyRemaining = maxBytesToCopy;
        bool ready = false;
        int remainderBytes = maxBytesFilled % pullIntoDescriptor.ElementSize;
        int maxAlignedBytes = maxBytesFilled - remainderBytes;
        if (maxAlignedBytes >= pullIntoDescriptor.MinimumFill)
        {
            totalBytesToCopyRemaining = maxAlignedBytes - pullIntoDescriptor.BytesFilled;
            ready = true;
        }

        var queue = controller.Queue;
        while (totalBytesToCopyRemaining > 0)
        {
            var headOfQueue = queue.Peek();
            int bytesToCopy = Math.Min(totalBytesToCopyRemaining, headOfQueue.ByteLength);
            int destStart = pullIntoDescriptor.ByteOffset + pullIntoDescriptor.BytesFilled;
            ByteStreamSupport.CopyDataBlockBytes(pullIntoDescriptor.Buffer, destStart, headOfQueue.Buffer, headOfQueue.ByteOffset, bytesToCopy);
            if (headOfQueue.ByteLength == bytesToCopy)
            {
                queue.Dequeue();
            }
            else
            {
                headOfQueue.ByteOffset += bytesToCopy;
                headOfQueue.ByteLength -= bytesToCopy;
            }

            controller.QueueTotalSize -= bytesToCopy;
            ReadableByteStreamControllerFillHeadPullIntoDescriptor(controller, bytesToCopy, pullIntoDescriptor);
            totalBytesToCopyRemaining -= bytesToCopy;
        }

        return ready;
    }

    public static void ReadableByteStreamControllerFillReadRequestFromQueue(ReadableByteStreamController controller, ReadRequest readRequest)
    {
        var entry = controller.Queue.Dequeue();
        controller.QueueTotalSize -= entry.ByteLength;
        ReadableByteStreamControllerHandleQueueDrain(controller);
        var view = ByteStreamSupport.CreateUint8Array(controller.Realm, entry.Buffer, entry.ByteOffset, entry.ByteLength);
        readRequest.ChunkSteps(JsValue.Object(view));
    }

    public static ReadableStreamBYOBRequest? ReadableByteStreamControllerGetBYOBRequest(ReadableByteStreamController controller)
    {
        if (controller.ByobRequest is null && controller.PendingPullIntos.Count > 0)
        {
            var firstDescriptor = controller.PendingPullIntos.Peek();
            var view = ByteStreamSupport.CreateUint8Array(controller.Realm, firstDescriptor.Buffer,
                firstDescriptor.ByteOffset + firstDescriptor.BytesFilled, firstDescriptor.ByteLength - firstDescriptor.BytesFilled);
            controller.ByobRequest = new ReadableStreamBYOBRequest(controller.Realm, controller, view);
        }

        return controller.ByobRequest;
    }

    public static double? ReadableByteStreamControllerGetDesiredSize(ReadableByteStreamController controller) =>
        controller.Stream.State switch
        {
            ReadableStreamState.Errored => null,
            ReadableStreamState.Closed => 0,
            _ => controller.StrategyHighWaterMark - controller.QueueTotalSize,
        };

    public static void ReadableByteStreamControllerHandleQueueDrain(ReadableByteStreamController controller)
    {
        if (controller.QueueTotalSize == 0 && controller.CloseRequested)
        {
            ReadableByteStreamControllerClearAlgorithms(controller);
            ReadableStreamClose(controller.Stream);
        }
        else
        {
            ReadableByteStreamControllerCallPullIfNeeded(controller);
        }
    }

    public static void ReadableByteStreamControllerInvalidateBYOBRequest(ReadableByteStreamController controller)
    {
        if (controller.ByobRequest is not { } request)
        {
            return;
        }

        request.Controller = null;
        request.View = null;
        controller.ByobRequest = null;
    }

    public static List<PullIntoDescriptor> ReadableByteStreamControllerProcessPullIntoDescriptorsUsingQueue(ReadableByteStreamController controller)
    {
        var filledPullIntos = new List<PullIntoDescriptor>();
        while (controller.PendingPullIntos.Count > 0)
        {
            if (controller.QueueTotalSize == 0)
            {
                break;
            }

            var pullIntoDescriptor = controller.PendingPullIntos.Peek();
            if (ReadableByteStreamControllerFillPullIntoDescriptorFromQueue(controller, pullIntoDescriptor))
            {
                ReadableByteStreamControllerShiftPendingPullInto(controller);
                filledPullIntos.Add(pullIntoDescriptor);
            }
        }

        return filledPullIntos;
    }

    public static void ReadableByteStreamControllerProcessReadRequestsUsingQueue(ReadableByteStreamController controller)
    {
        var reader = (ReadableStreamDefaultReader)controller.Stream.Reader!;
        while (reader.ReadRequests.Count > 0)
        {
            if (controller.QueueTotalSize == 0)
            {
                return;
            }

            var readRequest = reader.ReadRequests.Dequeue();
            ReadableByteStreamControllerFillReadRequestFromQueue(controller, readRequest);
        }
    }

    public static void ReadableByteStreamControllerPullInto(ReadableByteStreamController controller, JsObject view, int min,
        ReadIntoRequest readIntoRequest)
    {
        var realm = controller.Realm;
        var stream = controller.Stream;
        int elementSize = ByteStreamSupport.ElementSize(view);
        var viewKind = ByteStreamSupport.ViewKind(view);
        int minimumFill = min * elementSize;
        var (viewBuffer, byteOffset, byteLength) = ByteStreamSupport.ViewParts(view);
        JsArrayBuffer buffer;
        try
        {
            buffer = ByteStreamSupport.TransferArrayBuffer(realm, viewBuffer);
        }
        catch (JsThrow ex)
        {
            readIntoRequest.ErrorSteps(ex.Value);
            return;
        }

        var pullIntoDescriptor = new PullIntoDescriptor(buffer, byteOffset, byteLength, minimumFill, elementSize, viewKind, ReaderType.Byob);
        if (controller.PendingPullIntos.Count > 0)
        {
            controller.PendingPullIntos.Enqueue(pullIntoDescriptor);
            ReadableStreamAddReadIntoRequest(stream, readIntoRequest);
            return;
        }

        if (stream.State == ReadableStreamState.Closed)
        {
            var emptyView = ByteStreamSupport.CreateView(realm, viewKind, pullIntoDescriptor.Buffer, pullIntoDescriptor.ByteOffset, 0);
            readIntoRequest.CloseSteps(JsValue.Object(emptyView));
            return;
        }

        if (controller.QueueTotalSize > 0)
        {
            if (ReadableByteStreamControllerFillPullIntoDescriptorFromQueue(controller, pullIntoDescriptor))
            {
                var filledView = ReadableByteStreamControllerConvertPullIntoDescriptor(realm, pullIntoDescriptor);
                ReadableByteStreamControllerHandleQueueDrain(controller);
                readIntoRequest.ChunkSteps(JsValue.Object(filledView));
                return;
            }

            if (controller.CloseRequested)
            {
                var e = realm.NewTypeError("Insufficient bytes to fill elements in the given buffer.");
                ReadableByteStreamControllerError(controller, e);
                readIntoRequest.ErrorSteps(e);
                return;
            }
        }

        controller.PendingPullIntos.Enqueue(pullIntoDescriptor);
        ReadableStreamAddReadIntoRequest(stream, readIntoRequest);
        ReadableByteStreamControllerCallPullIfNeeded(controller);
    }

    public static void ReadableByteStreamControllerRespond(ReadableByteStreamController controller, ulong bytesWritten)
    {
        var realm = controller.Realm;
        var firstDescriptor = controller.PendingPullIntos.Peek();
        var state = controller.Stream.State;
        if (state == ReadableStreamState.Closed)
        {
            if (bytesWritten != 0)
            {
                throw StreamSupport.TypeError(realm, "bytesWritten must be 0 when calling respond() on a closed stream.");
            }
        }
        else
        {
            if (bytesWritten == 0)
            {
                throw StreamSupport.TypeError(realm, "bytesWritten must be greater than 0 when calling respond() on a readable stream.");
            }

            if ((ulong)firstDescriptor.BytesFilled + bytesWritten > (ulong)firstDescriptor.ByteLength)
            {
                throw StreamSupport.RangeError(realm, "bytesWritten is out of range.");
            }
        }

        firstDescriptor.Buffer = ByteStreamSupport.TransferArrayBuffer(realm, firstDescriptor.Buffer);
        ReadableByteStreamControllerRespondInternal(controller, (int)bytesWritten);
    }

    public static void ReadableByteStreamControllerRespondInClosedState(ReadableByteStreamController controller, PullIntoDescriptor firstDescriptor)
    {
        if (firstDescriptor.ReaderType == ReaderType.None)
        {
            ReadableByteStreamControllerShiftPendingPullInto(controller);
        }

        var stream = controller.Stream;
        if (ReadableStreamHasBYOBReader(stream))
        {
            var filledPullIntos = new List<PullIntoDescriptor>();
            while (filledPullIntos.Count < ReadableStreamGetNumReadIntoRequests(stream))
            {
                filledPullIntos.Add(ReadableByteStreamControllerShiftPendingPullInto(controller));
            }

            foreach (var filledPullInto in filledPullIntos)
            {
                ReadableByteStreamControllerCommitPullIntoDescriptor(stream, filledPullInto);
            }
        }
    }

    public static void ReadableByteStreamControllerRespondInReadableState(ReadableByteStreamController controller, int bytesWritten,
        PullIntoDescriptor pullIntoDescriptor)
    {
        ReadableByteStreamControllerFillHeadPullIntoDescriptor(controller, bytesWritten, pullIntoDescriptor);
        if (pullIntoDescriptor.ReaderType == ReaderType.None)
        {
            ReadableByteStreamControllerEnqueueDetachedPullIntoToQueue(controller, pullIntoDescriptor);
            var filled = ReadableByteStreamControllerProcessPullIntoDescriptorsUsingQueue(controller);
            foreach (var filledPullInto in filled)
            {
                ReadableByteStreamControllerCommitPullIntoDescriptor(controller.Stream, filledPullInto);
            }

            return;
        }

        if (pullIntoDescriptor.BytesFilled < pullIntoDescriptor.MinimumFill)
        {
            return;
        }

        ReadableByteStreamControllerShiftPendingPullInto(controller);
        int remainderSize = pullIntoDescriptor.BytesFilled % pullIntoDescriptor.ElementSize;
        if (remainderSize > 0)
        {
            int end = pullIntoDescriptor.ByteOffset + pullIntoDescriptor.BytesFilled;
            ReadableByteStreamControllerEnqueueClonedChunkToQueue(controller, pullIntoDescriptor.Buffer, end - remainderSize, remainderSize);
        }

        pullIntoDescriptor.BytesFilled -= remainderSize;
        var filledPullIntos = ReadableByteStreamControllerProcessPullIntoDescriptorsUsingQueue(controller);
        ReadableByteStreamControllerCommitPullIntoDescriptor(controller.Stream, pullIntoDescriptor);
        foreach (var filledPullInto in filledPullIntos)
        {
            ReadableByteStreamControllerCommitPullIntoDescriptor(controller.Stream, filledPullInto);
        }
    }

    public static void ReadableByteStreamControllerRespondInternal(ReadableByteStreamController controller, int bytesWritten)
    {
        var firstDescriptor = controller.PendingPullIntos.Peek();
        ReadableByteStreamControllerInvalidateBYOBRequest(controller);
        if (controller.Stream.State == ReadableStreamState.Closed)
        {
            ReadableByteStreamControllerRespondInClosedState(controller, firstDescriptor);
        }
        else
        {
            ReadableByteStreamControllerRespondInReadableState(controller, bytesWritten, firstDescriptor);
        }

        ReadableByteStreamControllerCallPullIfNeeded(controller);
    }

    public static void ReadableByteStreamControllerRespondWithNewView(ReadableByteStreamController controller, JsObject view)
    {
        var realm = controller.Realm;
        var firstDescriptor = controller.PendingPullIntos.Peek();
        var (viewBuffer, viewByteOffset, viewByteLength) = ByteStreamSupport.ViewParts(view);
        if (controller.Stream.State == ReadableStreamState.Closed)
        {
            if (viewByteLength != 0)
            {
                throw StreamSupport.TypeError(realm, "The view's length must be 0 when calling respondWithNewView() on a closed stream.");
            }
        }
        else if (viewByteLength == 0)
        {
            throw StreamSupport.TypeError(realm, "The view's length must be greater than 0 when calling respondWithNewView() on a readable stream.");
        }

        if (firstDescriptor.ByteOffset + firstDescriptor.BytesFilled != viewByteOffset)
        {
            throw StreamSupport.RangeError(realm, "The region specified by view does not match byobRequest.");
        }

        if (firstDescriptor.BufferByteLength != viewBuffer.ByteLength)
        {
            throw StreamSupport.RangeError(realm, "The buffer of view has different capacity than byobRequest.");
        }

        if (firstDescriptor.BytesFilled + viewByteLength > firstDescriptor.ByteLength)
        {
            throw StreamSupport.RangeError(realm, "The region specified by view is larger than byobRequest.");
        }

        firstDescriptor.Buffer = ByteStreamSupport.TransferArrayBuffer(realm, viewBuffer);
        ReadableByteStreamControllerRespondInternal(controller, viewByteLength);
    }

    public static PullIntoDescriptor ReadableByteStreamControllerShiftPendingPullInto(ReadableByteStreamController controller)
    {
        return controller.PendingPullIntos.Dequeue();
    }

    public static bool ReadableByteStreamControllerShouldCallPull(ReadableByteStreamController controller)
    {
        var stream = controller.Stream;
        if (stream.State != ReadableStreamState.Readable || controller.CloseRequested || !controller.Started)
        {
            return false;
        }

        if (ReadableStreamHasDefaultReader(stream) && ReadableStreamGetNumReadRequests(stream) > 0)
        {
            return true;
        }

        if (ReadableStreamHasBYOBReader(stream) && ReadableStreamGetNumReadIntoRequests(stream) > 0)
        {
            return true;
        }

        return ReadableByteStreamControllerGetDesiredSize(controller) > 0;
    }

    public static void SetUpReadableByteStreamController(ReadableStream stream, ReadableByteStreamController controller,
        StartAlgorithm startAlgorithm, PromiseAlgorithm pullAlgorithm, PromiseAlgorithmWithArgument cancelAlgorithm,
        double highWaterMark, int? autoAllocateChunkSize)
    {
        var realm = controller.Realm;
        controller.Stream = stream;
        controller.PullAgain = false;
        controller.Pulling = false;
        controller.ByobRequest = null;
        ResetByteQueue(controller);
        controller.CloseRequested = false;
        controller.Started = false;
        controller.StrategyHighWaterMark = highWaterMark;
        controller.PullAlgorithm = pullAlgorithm;
        controller.CancelAlgorithm = cancelAlgorithm;
        controller.AutoAllocateChunkSize = autoAllocateChunkSize;
        controller.PendingPullIntos.Clear();
        stream.Controller = controller;
        var startResult = startAlgorithm();
        StreamPromises.Upon(realm, StreamPromises.ResolvedWith(realm, startResult), _ =>
        {
            controller.Started = true;
            ReadableByteStreamControllerCallPullIfNeeded(controller);
        }, r => ReadableByteStreamControllerError(controller, r));
    }

    public static void SetUpReadableByteStreamControllerFromUnderlyingSource(ReadableStream stream, JsValue underlyingSource,
        UnderlyingSource underlyingSourceDict, double highWaterMark)
    {
        var realm = stream.Realm;
        var controller = new ReadableByteStreamController(realm);
        var wrapper = IdlInterfaces.Wrap(realm, controller);
        var (startAlgorithm, pullAlgorithm, cancelAlgorithm) = underlyingSourceDict.Algorithms(realm, underlyingSource, wrapper);
        var autoAllocateChunkSize = underlyingSourceDict.AutoAllocateChunkSize;
        if (autoAllocateChunkSize == 0)
        {
            throw StreamSupport.TypeError(realm, "autoAllocateChunkSize must be greater than 0.");
        }

        if (autoAllocateChunkSize > int.MaxValue)
        {
            throw StreamSupport.RangeError(realm, "autoAllocateChunkSize is too large.");
        }

        SetUpReadableByteStreamController(stream, controller, startAlgorithm, pullAlgorithm, cancelAlgorithm, highWaterMark,
            (int?)autoAllocateChunkSize);
    }
}
