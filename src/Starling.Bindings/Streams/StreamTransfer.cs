// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;
using Value = Starling.Js.Hosting.SerializedValue;

namespace Starling.Bindings.Streams;

/// <summary>Streams §8.2 packs these tags with a structured clone of the payload.
/// Only the two internal endpoints can send or receive these messages.</summary>
internal enum StreamSignal : byte { None, Pull, Chunk, Close, Error }

/// <summary>The private message ports sent with a stream. The original
/// controllers, promises and chunk values stay on their own thread.</summary>
internal readonly record struct StreamTransfer(MessagePortHost? Readable, MessagePortHost? Writable)
{
    public static StreamTransfer[] TransferAll(JsRealm realm, List<object> sources)
    {
        var transfers = new StreamTransfer[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            var readable = source is TransformStream t ? t.Readable : source as ReadableStream;
            var writable = source is TransformStream u ? u.Writable : source as WritableStream;
            // Check both sides of a transform before locking either. Earlier
            // entries may already have transferred one of the two endpoints.
            if (readable is { Locked: true } || writable is { Locked: true })
            {
                throw DomExceptionBinding.Throw(realm, "DataCloneError", "Cannot transfer a locked stream.");
            }

            MessagePortHost? receivingSource = null;
            MessagePortHost? receivingSink = null;
            if (readable is not null)
            {
                var sink = CreateWritable(readable.Realm, CreateChannel(out receivingSource));
                Pipe(readable, sink);
            }
            if (writable is not null)
            {
                var input = CreateReadable(writable.Realm, CreateChannel(out receivingSink));
                Pipe(input, writable);
            }
            transfers[i] = new StreamTransfer(receivingSource, receivingSink);
        }

        return transfers;
    }

    public JsObject Receive(JsRealm realm)
    {
        if (Readable is not null)
        {
            var readable = CreateReadable(realm, Readable);
            if (Writable is null)
            {
                return IdlInterfaces.Wrap(realm, readable).AsObject;
            }

            var pair = new TransformStream(realm) { Readable = readable, Writable = CreateWritable(realm, Writable) };
            return IdlInterfaces.Wrap(realm, pair).AsObject;
        }

        return IdlInterfaces.Wrap(realm, CreateWritable(realm, Writable!)).AsObject;
    }

    private static MessagePortHost CreateChannel(out MessagePortHost remote)
    {
        remote = new MessagePortHost();
        var local = new MessagePortHost { Entangled = remote };
        remote.Entangled = local;
        return local;
    }

    private static void Pipe(ReadableStream source, WritableStream destination)
    {
        var promise = ReadableStreamOps.ReadableStreamPipeTo(source, destination, preventClose: false,
            preventAbort: false, preventCancel: false, signal: null);
        StreamPromises.MarkAsHandled(promise);
    }

    private static ReadableStream CreateReadable(JsRealm realm, MessagePortHost port)
    {
        JsPromise Pull()
        {
            Send(realm, port, StreamSignal.Pull, JsValue.Undefined);
            return StreamPromises.ResolvedWithUndefined(realm);
        }

        var stream = ReadableStreamOps.CreateReadableStream(realm, static () => JsValue.Undefined,
            Pull, reason => Finish(realm, port, StreamSignal.Error, reason), highWaterMark: 0);
        var controller = (ReadableStreamDefaultController)stream.Controller;
        MessagingBinding.StartStreamPort(realm, port, message =>
        {
            try
            {
                switch (message.Signal)
                {
                    case StreamSignal.Chunk:
                        ReadableStreamOps.ReadableStreamDefaultControllerEnqueue(controller,
                            StructuredClone.Deserialize(realm, message.Data));
                        return;
                    case StreamSignal.Close:
                        ReadableStreamOps.ReadableStreamDefaultControllerClose(controller);
                        break;
                    case StreamSignal.Error:
                        ReadableStreamOps.ReadableStreamDefaultControllerError(controller,
                            StructuredClone.Deserialize(realm, message.Data));
                        break;
                    default:
                        return;
                }
            }
            catch (JsThrow)
            {
                ReadableStreamOps.ReadableStreamDefaultControllerError(controller, ReceiveError(realm, port));
            }
            MessagingBinding.ClosePort(port);
        });
        return stream;
    }

    private static WritableStream CreateWritable(JsRealm realm, MessagePortHost port)
    {
        // A pull permits one write. The promise starts pending, so even
        // initial chunks are serialized only when the receiver is ready.
        JsPromise? backpressure = StreamPromises.New(realm);
        JsPromise Write(JsValue chunk) =>
            StreamPromises.Transform(realm, backpressure ?? StreamPromises.ResolvedWithUndefined(realm), _ =>
            {
                backpressure = StreamPromises.New(realm);
                Send(realm, port, StreamSignal.Chunk, chunk);
                return JsValue.Undefined;
            });

        var stream = WritableStreamOps.CreateWritableStream(realm, static () => JsValue.Undefined,
            Write, () => Finish(realm, port, StreamSignal.Close, JsValue.Undefined),
            reason => Finish(realm, port, StreamSignal.Error, reason), highWaterMark: 1, static _ => 1);
        MessagingBinding.StartStreamPort(realm, port, message =>
        {
            if (message.Signal == StreamSignal.Error)
            {
                JsValue error;
                try
                {
                    error = StructuredClone.Deserialize(realm, message.Data);
                }
                catch (JsThrow)
                {
                    error = ReceiveError(realm, port);
                }
                WritableStreamOps.WritableStreamDefaultControllerErrorIfNeeded(stream.Controller, error);
                MessagingBinding.ClosePort(port);
            }
            else if (message.Signal != StreamSignal.Pull)
            {
                return;
            }

            if (backpressure is { } pending)
            {
                StreamPromises.Resolve(realm, pending, JsValue.Undefined);
                backpressure = null;
            }
        });
        return stream;
    }

    private static JsPromise Finish(JsRealm realm, MessagePortHost port, StreamSignal signal, JsValue reason)
    {
        try
        {
            Send(realm, port, signal, reason);
            return StreamPromises.ResolvedWithUndefined(realm);
        }
        catch (JsThrow error)
        {
            return StreamPromises.RejectedWith(realm, error.Value);
        }
        finally
        {
            MessagingBinding.ClosePort(port);
        }
    }

    private static void Send(JsRealm realm, MessagePortHost port, StreamSignal signal, JsValue value)
    {
        try
        {
            Post(realm, port, signal, value);
        }
        catch (JsThrow failure)
        {
            SendError(realm, port, failure.Value);
            MessagingBinding.ClosePort(port);
            throw;
        }
    }

    private static void Post(JsRealm realm, MessagePortHost port, StreamSignal signal, JsValue value)
    {
        var data = value.IsUndefined ? new Value.Undefined() : StructuredClone.Serialize(realm, value);
        MessagingBinding.PostPortMessage(realm, port, new SerializedMessage(data, [], Signal: signal));
    }

    private static JsValue ReceiveError(JsRealm realm, MessagePortHost port)
    {
        var error = DomExceptionBinding.Make(realm, "DataCloneError", "Could not deserialize the stream message.");
        SendError(realm, port, error);
        return error;
    }

    private static void SendError(JsRealm realm, MessagePortHost port, JsValue error)
    {
        try
        {
            Post(realm, port, StreamSignal.Error, error);
        }
        catch (JsThrow)
        {
            // A getter can throw an object that is itself uncloneable.
        }
    }
}
