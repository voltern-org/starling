// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Bindings.Streams;

/// <summary>The slots of the <c>ReadableStreamGenericReader</c> mixin.</summary>
internal abstract class ReadableStreamGenericReader(JsRealm realm)
{
    private JsPromise? _closedPromise;

    public JsRealm Realm { get; } = realm;

    /// <summary>Null once the reader is released.</summary>
    public ReadableStream? Stream { get; set; }

    /// <summary>Set by ReadableStreamReaderGenericInitialize.</summary>
    public JsPromise ClosedPromise
    {
        get => _closedPromise ?? throw new InvalidOperationException("The reader is not initialized.");
        set => _closedPromise = value;
    }

    /// <summary>The <c>cancel(reason)</c> method.</summary>
    public JsPromise Cancel(JsValue reason) =>
        Stream is null
            ? StreamPromises.RejectedWith(Realm, Realm.NewTypeError("Cannot cancel a stream using a released reader."))
            : ReadableStreamOps.ReadableStreamReaderGenericCancel(this, reason);
}

/// <summary><see href="https://streams.spec.whatwg.org/#default-reader-class"/>.</summary>
internal sealed class ReadableStreamDefaultReader(JsRealm realm) : ReadableStreamGenericReader(realm)
{
    public Queue<ReadRequest> ReadRequests { get; private set; } = new();

    // A callback can reenter the reader and must see an empty request queue.
    public Queue<ReadRequest> TakeReadRequests()
    {
        var pending = ReadRequests;
        if (pending.Count > 0)
        {
            ReadRequests = new();
        }

        return pending;
    }

    /// <summary>The <c>read()</c> method.</summary>
    public JsPromise Read()
    {
        var realm = Realm;
        if (Stream is null)
        {
            return StreamPromises.RejectedWith(realm, realm.NewTypeError("Cannot read from a stream using a released reader."));
        }

        var promise = StreamPromises.New(realm);
        ReadableStreamOps.ReadableStreamDefaultReaderRead(this, new ReadRequest(
            chunk => StreamPromises.Resolve(realm, promise, StreamSupport.ReadResult(realm, chunk, done: false)),
            () => StreamPromises.Resolve(realm, promise, StreamSupport.ReadResult(realm, JsValue.Undefined, done: true)),
            e => StreamPromises.Reject(realm, promise, e)));
        return promise;
    }

    /// <summary>The <c>releaseLock()</c> method.</summary>
    public void ReleaseLock()
    {
        if (Stream is null)
        {
            return;
        }

        ReadableStreamOps.ReadableStreamDefaultReaderRelease(this);
    }
}

/// <summary><see href="https://streams.spec.whatwg.org/#byob-reader-class"/>.</summary>
internal sealed class ReadableStreamBYOBReader(JsRealm realm) : ReadableStreamGenericReader(realm)
{
    public Queue<ReadIntoRequest> ReadIntoRequests { get; private set; } = new();

    // A callback can reenter the reader and must see an empty request queue.
    public Queue<ReadIntoRequest> TakeReadIntoRequests()
    {
        var pending = ReadIntoRequests;
        if (pending.Count > 0)
        {
            ReadIntoRequests = new();
        }

        return pending;
    }

    /// <summary>The <c>read(view, options)</c> method, after argument conversion.</summary>
    public JsPromise Read(JsObject view, ulong min)
    {
        var realm = Realm;
        var (buffer, _, byteLength) = ByteStreamSupport.ViewParts(view);
        if (byteLength == 0)
        {
            return StreamPromises.RejectedWith(realm, realm.NewTypeError("The view must have a non-zero byteLength."));
        }

        if (buffer.ByteLength == 0)
        {
            return StreamPromises.RejectedWith(realm, realm.NewTypeError("The view's buffer must have a non-zero byteLength."));
        }

        if (buffer.IsDetached)
        {
            return StreamPromises.RejectedWith(realm, realm.NewTypeError("The view's buffer has been detached."));
        }

        if (min == 0)
        {
            return StreamPromises.RejectedWith(realm, realm.NewTypeError("options.min must be greater than 0."));
        }

        if (view is JsTypedArray typed)
        {
            if (min > (ulong)typed.Length)
            {
                return StreamPromises.RejectedWith(realm, realm.NewRangeError("options.min must not exceed the view's length."));
            }
        }
        else if (min > (ulong)byteLength)
        {
            return StreamPromises.RejectedWith(realm, realm.NewRangeError("options.min must not exceed the view's byteLength."));
        }

        if (Stream is null)
        {
            return StreamPromises.RejectedWith(realm, realm.NewTypeError("Cannot read from a stream using a released reader."));
        }

        var promise = StreamPromises.New(realm);
        ReadableStreamOps.ReadableStreamBYOBReaderRead(this, view, (int)min, new ReadIntoRequest(
            chunk => StreamPromises.Resolve(realm, promise, StreamSupport.ReadResult(realm, chunk, done: false)),
            chunk => StreamPromises.Resolve(realm, promise, StreamSupport.ReadResult(realm, chunk, done: true)),
            e => StreamPromises.Reject(realm, promise, e)));
        return promise;
    }

    /// <summary>The <c>releaseLock()</c> method.</summary>
    public void ReleaseLock()
    {
        if (Stream is null)
        {
            return;
        }

        ReadableStreamOps.ReadableStreamBYOBReaderRelease(this);
    }
}

internal static partial class ReadableStreamOps
{
    public static JsPromise ReadableStreamReaderGenericCancel(ReadableStreamGenericReader reader, JsValue reason) =>
        ReadableStreamCancel(reader.Stream!, reason);

    public static void ReadableStreamReaderGenericInitialize(ReadableStreamGenericReader reader, ReadableStream stream)
    {
        var realm = reader.Realm;
        reader.Stream = stream;
        stream.Reader = reader;
        switch (stream.State)
        {
            case ReadableStreamState.Readable:
                reader.ClosedPromise = StreamPromises.New(realm);
                break;
            case ReadableStreamState.Closed:
                reader.ClosedPromise = StreamPromises.ResolvedWithUndefined(realm);
                break;
            default:
                reader.ClosedPromise = StreamPromises.RejectedWith(realm, stream.StoredError);
                StreamPromises.MarkAsHandled(reader.ClosedPromise);
                break;
        }
    }

    public static void ReadableStreamReaderGenericRelease(ReadableStreamGenericReader reader)
    {
        var realm = reader.Realm;
        var stream = reader.Stream!;
        var released = realm.NewTypeError("The reader was released and can no longer be used to monitor the stream's closedness.");
        if (stream.State == ReadableStreamState.Readable)
        {
            StreamPromises.Reject(realm, reader.ClosedPromise, released);
        }
        else
        {
            reader.ClosedPromise = StreamPromises.RejectedWith(realm, released);
        }

        StreamPromises.MarkAsHandled(reader.ClosedPromise);
        stream.Controller.ReleaseSteps();
        stream.Reader = null;
        reader.Stream = null;
    }

    public static void ReadableStreamBYOBReaderRead(ReadableStreamBYOBReader reader, JsObject view, int min, ReadIntoRequest readIntoRequest)
    {
        var stream = reader.Stream!;
        stream.Disturbed = true;
        if (stream.State == ReadableStreamState.Errored)
        {
            readIntoRequest.ErrorSteps(stream.StoredError);
        }
        else
        {
            ReadableByteStreamControllerPullInto((ReadableByteStreamController)stream.Controller, view, min, readIntoRequest);
        }
    }

    public static void ReadableStreamBYOBReaderRelease(ReadableStreamBYOBReader reader)
    {
        ReadableStreamReaderGenericRelease(reader);
        var e = reader.Realm.NewTypeError("The reader was released.");
        ReadableStreamBYOBReaderErrorReadIntoRequests(reader, e);
    }

    public static void ReadableStreamBYOBReaderErrorReadIntoRequests(ReadableStreamBYOBReader reader, JsValue e)
    {
        foreach (var readIntoRequest in reader.TakeReadIntoRequests())
        {
            readIntoRequest.ErrorSteps(e);
        }
    }

    public static void ReadableStreamDefaultReaderRead(ReadableStreamDefaultReader reader, ReadRequest readRequest)
    {
        var stream = reader.Stream!;
        stream.Disturbed = true;
        switch (stream.State)
        {
            case ReadableStreamState.Closed:
                readRequest.CloseSteps();
                break;
            case ReadableStreamState.Errored:
                readRequest.ErrorSteps(stream.StoredError);
                break;
            default:
                stream.Controller.PullSteps(readRequest);
                break;
        }
    }

    public static void ReadableStreamDefaultReaderRelease(ReadableStreamDefaultReader reader)
    {
        ReadableStreamReaderGenericRelease(reader);
        var e = reader.Realm.NewTypeError("The reader was released.");
        ReadableStreamDefaultReaderErrorReadRequests(reader, e);
    }

    public static void ReadableStreamDefaultReaderErrorReadRequests(ReadableStreamDefaultReader reader, JsValue e)
    {
        foreach (var readRequest in reader.TakeReadRequests())
        {
            readRequest.ErrorSteps(e);
        }
    }

    public static void SetUpReadableStreamBYOBReader(ReadableStreamBYOBReader reader, ReadableStream stream)
    {
        if (IsReadableStreamLocked(stream))
        {
            throw StreamSupport.TypeError(reader.Realm, "The stream is already locked to a reader.");
        }

        if (stream.Controller is not ReadableByteStreamController)
        {
            throw StreamSupport.TypeError(reader.Realm, "A BYOB reader requires a readable byte stream.");
        }

        ReadableStreamReaderGenericInitialize(reader, stream);
        reader.ReadIntoRequests.Clear();
    }

    public static void SetUpReadableStreamDefaultReader(ReadableStreamDefaultReader reader, ReadableStream stream)
    {
        if (IsReadableStreamLocked(stream))
        {
            throw StreamSupport.TypeError(reader.Realm, "The stream is already locked to a reader.");
        }

        ReadableStreamReaderGenericInitialize(reader, stream);
        reader.ReadRequests.Clear();
    }
}
