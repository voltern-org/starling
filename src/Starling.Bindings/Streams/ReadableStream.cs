// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Bindings.Streams;

internal enum ReadableStreamState
{
    Readable = 0,
    Closed = 1,
    Errored = 2,
}

/// <summary>A readable stream (<see href="https://streams.spec.whatwg.org/#rs-class"/>).
/// The abstract operations are in <see cref="ReadableStreamOps"/>.</summary>
internal sealed class ReadableStream
{
    private ReadableStreamController? _controller;

    /// <summary>InitializeReadableStream.</summary>
    public ReadableStream(JsRealm realm)
    {
        Realm = realm;
    }

    public JsRealm Realm { get; }

    public ReadableStreamState State { get; set; }

    public ReadableStreamGenericReader? Reader { get; set; }

    public JsValue StoredError { get; set; } = JsValue.Undefined;

    public bool Disturbed { get; set; }

    /// <summary>Set once, by the controller's set-up operation.</summary>
    public ReadableStreamController Controller
    {
        get => _controller ?? throw new InvalidOperationException("The stream has no controller yet.");
        set => _controller = _controller is null ? value : throw new InvalidOperationException("The stream already has a controller.");
    }

    /// <summary>The <c>locked</c> getter: IsReadableStreamLocked.</summary>
    public bool Locked => ReadableStreamOps.IsReadableStreamLocked(this);
}

/// <summary>The controller internal methods a readable stream calls.</summary>
internal abstract class ReadableStreamController
{
    /// <summary>[[CancelSteps]].</summary>
    public abstract JsPromise CancelSteps(JsValue reason);

    /// <summary>[[PullSteps]].</summary>
    public abstract void PullSteps(ReadRequest readRequest);

    /// <summary>[[ReleaseSteps]].</summary>
    public abstract void ReleaseSteps();
}

/// <summary>
/// Abstract operations of readable streams
/// (<see href="https://streams.spec.whatwg.org/#rs-abstract-ops"/>), named as in
/// the standard.
/// </summary>
internal static partial class ReadableStreamOps
{
    public static ReadableStreamDefaultReader AcquireReadableStreamDefaultReader(ReadableStream stream)
    {
        var reader = new ReadableStreamDefaultReader(stream.Realm);
        SetUpReadableStreamDefaultReader(reader, stream);
        return reader;
    }

    public static ReadableStreamBYOBReader AcquireReadableStreamBYOBReader(ReadableStream stream)
    {
        var reader = new ReadableStreamBYOBReader(stream.Realm);
        SetUpReadableStreamBYOBReader(reader, stream);
        return reader;
    }

    public static ReadableStream CreateReadableStream(JsRealm realm, StartAlgorithm startAlgorithm, PromiseAlgorithm pullAlgorithm,
        PromiseAlgorithmWithArgument cancelAlgorithm, double highWaterMark = 1, SizeAlgorithm? sizeAlgorithm = null)
    {
        var stream = new ReadableStream(realm);
        var controller = new ReadableStreamDefaultController(realm);
        SetUpReadableStreamDefaultController(stream, controller, startAlgorithm, pullAlgorithm, cancelAlgorithm,
            highWaterMark, sizeAlgorithm ?? (static _ => 1));
        return stream;
    }

    public static ReadableStream CreateReadableByteStream(JsRealm realm, StartAlgorithm startAlgorithm, PromiseAlgorithm pullAlgorithm,
        PromiseAlgorithmWithArgument cancelAlgorithm)
    {
        var stream = new ReadableStream(realm);
        var controller = new ReadableByteStreamController(realm);
        SetUpReadableByteStreamController(stream, controller, startAlgorithm, pullAlgorithm, cancelAlgorithm, 0, null);
        return stream;
    }

    public static bool IsReadableStreamLocked(ReadableStream stream) => stream.Reader is not null;

    public static void ReadableStreamAddReadIntoRequest(ReadableStream stream, ReadIntoRequest readIntoRequest) =>
        ((ReadableStreamBYOBReader)stream.Reader!).ReadIntoRequests.Enqueue(readIntoRequest);

    public static void ReadableStreamAddReadRequest(ReadableStream stream, ReadRequest readRequest) =>
        ((ReadableStreamDefaultReader)stream.Reader!).ReadRequests.Enqueue(readRequest);

    public static JsPromise ReadableStreamCancel(ReadableStream stream, JsValue reason)
    {
        var realm = stream.Realm;
        stream.Disturbed = true;
        if (stream.State == ReadableStreamState.Closed)
        {
            return StreamPromises.ResolvedWithUndefined(realm);
        }

        if (stream.State == ReadableStreamState.Errored)
        {
            return StreamPromises.RejectedWith(realm, stream.StoredError);
        }

        ReadableStreamClose(stream);
        if (stream.Reader is ReadableStreamBYOBReader reader)
        {
            foreach (var readIntoRequest in reader.TakeReadIntoRequests())
            {
                readIntoRequest.CloseSteps(JsValue.Undefined);
            }
        }

        var sourceCancelPromise = stream.Controller.CancelSteps(reason);
        return StreamPromises.TransformToUndefined(realm, sourceCancelPromise);
    }

    public static void ReadableStreamClose(ReadableStream stream)
    {
        stream.State = ReadableStreamState.Closed;
        var reader = stream.Reader;
        if (reader is null)
        {
            return;
        }

        StreamPromises.Resolve(stream.Realm, reader.ClosedPromise, JsValue.Undefined);
        if (reader is ReadableStreamDefaultReader defaultReader)
        {
            foreach (var readRequest in defaultReader.TakeReadRequests())
            {
                readRequest.CloseSteps();
            }
        }
    }

    public static void ReadableStreamError(ReadableStream stream, JsValue e)
    {
        stream.State = ReadableStreamState.Errored;
        stream.StoredError = e;
        var reader = stream.Reader;
        if (reader is null)
        {
            return;
        }

        StreamPromises.Reject(stream.Realm, reader.ClosedPromise, e);
        StreamPromises.MarkAsHandled(reader.ClosedPromise);
        if (reader is ReadableStreamDefaultReader defaultReader)
        {
            ReadableStreamDefaultReaderErrorReadRequests(defaultReader, e);
        }
        else
        {
            ReadableStreamBYOBReaderErrorReadIntoRequests((ReadableStreamBYOBReader)reader, e);
        }
    }

    public static void ReadableStreamFulfillReadIntoRequest(ReadableStream stream, JsValue chunk, bool done)
    {
        var reader = (ReadableStreamBYOBReader)stream.Reader!;
        var readIntoRequest = reader.ReadIntoRequests.Dequeue();
        if (done)
        {
            readIntoRequest.CloseSteps(chunk);
        }
        else
        {
            readIntoRequest.ChunkSteps(chunk);
        }
    }

    public static void ReadableStreamFulfillReadRequest(ReadableStream stream, JsValue chunk, bool done)
    {
        var reader = (ReadableStreamDefaultReader)stream.Reader!;
        var readRequest = reader.ReadRequests.Dequeue();
        if (done)
        {
            readRequest.CloseSteps();
        }
        else
        {
            readRequest.ChunkSteps(chunk);
        }
    }

    public static int ReadableStreamGetNumReadIntoRequests(ReadableStream stream) =>
        ((ReadableStreamBYOBReader)stream.Reader!).ReadIntoRequests.Count;

    public static int ReadableStreamGetNumReadRequests(ReadableStream stream) =>
        ((ReadableStreamDefaultReader)stream.Reader!).ReadRequests.Count;

    public static bool ReadableStreamHasBYOBReader(ReadableStream stream) => stream.Reader is ReadableStreamBYOBReader;

    public static bool ReadableStreamHasDefaultReader(ReadableStream stream) => stream.Reader is ReadableStreamDefaultReader;
}
