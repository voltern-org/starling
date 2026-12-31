// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Runtime.CompilerServices;
using Starling.Bindings.Streams;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net.Fetch;

namespace Starling.Bindings;

/// <summary>
/// A body of the Fetch Standard (§2.2.7): a <c>ReadableStream</c> and, when the
/// body came from bytes, those bytes as its source. A body from bytes creates
/// its stream on first use. Members run on the script thread.
/// </summary>
internal sealed class FetchBody
{
    private ReadableStream? _stream;

    // The reader a proxy body pulls from, and whether a later proxy took it over.
    private ReadableStreamDefaultReader? _upstream;
    private bool _upstreamUsed;

    private FetchBody(ReadOnlyMemory<byte>? source, ReadableStream? stream)
    {
        Source = source;
        _stream = stream;
    }

    /// <summary>The bytes a redirect or a clone can send again; null for a
    /// body that is only a stream.</summary>
    public ReadOnlyMemory<byte>? Source { get; }

    public static FetchBody FromBytes(ReadOnlyMemory<byte> bytes) => new(bytes, null);

    public static FetchBody FromStream(ReadableStream stream) => new(null, stream);

    /// <summary>The body's stream, created from <see cref="Source"/> on first use.</summary>
    public ReadableStream Stream(JsRealm realm) => _stream ??= BytesStream(realm, Source!.Value);

    /// <summary>The stream is disturbed: script or a reader read from it.</summary>
    public bool Disturbed => _stream is { Disturbed: true };

    /// <summary>"Unusable": disturbed or locked.</summary>
    public bool Unusable => _stream is { } stream && (stream.Disturbed || stream.Locked);

    /// <summary>"Clone a body". A body from bytes gives the clone its own
    /// stream of the same bytes. Otherwise the stream is teed: this body keeps
    /// one branch and the clone gets the other.</summary>
    public FetchBody Clone(JsRealm realm)
    {
        if (_stream is null || Source is not null)
        {
            return new FetchBody(Source, null);
        }

        var (branch1, branch2) = ReadableStreamOps.ReadableStreamTee(_stream);
        _stream = branch1;
        return new FetchBody(Source, branch2);
    }

    /// <summary>Moves the body to a new <c>Request</c>, as <c>new Request(input)</c>
    /// does: this body's stream becomes locked and disturbed, and the new body
    /// reads what it would have read.</summary>
    public FetchBody Transfer(JsRealm realm)
    {
        var stream = Stream(realm);
        var reader = ReadableStreamOps.AcquireReadableStreamDefaultReader(stream);
        stream.Disturbed = true;
        if (Source is { } source)
        {
            return FromBytes(source);
        }

        // An unread proxy has nothing queued, so the new proxy reads from the
        // same upstream reader. A chain of new Request(r) calls stays one proxy
        // deep instead of nesting one read per call.
        if (_upstream is { } upstream && !_upstreamUsed)
        {
            _upstreamUsed = true;
            reader = upstream;
        }

        ReadableStream? proxy = null;
        proxy = ReadableStreamOps.CreateReadableStream(realm, static () => JsValue.Undefined, () =>
        {
            var controller = (ReadableStreamDefaultController)proxy!.Controller;
            var pulled = StreamPromises.New(realm);
            ReadableStreamOps.ReadableStreamDefaultReaderRead(reader, new ReadRequest(
                chunk =>
                {
                    ReadableStreamOps.ReadableStreamDefaultControllerEnqueue(controller, chunk);
                    StreamPromises.Resolve(realm, pulled, JsValue.Undefined);
                },
                () =>
                {
                    ReadableStreamOps.ReadableStreamDefaultControllerClose(controller);
                    StreamPromises.Resolve(realm, pulled, JsValue.Undefined);
                },
                error =>
                {
                    ReadableStreamOps.ReadableStreamDefaultControllerError(controller, error);
                    StreamPromises.Resolve(realm, pulled, JsValue.Undefined);
                }));
            return pulled;
        }, reason => ReadableStreamOps.ReadableStreamReaderGenericCancel(reader, reason), highWaterMark: 0);
        return new FetchBody(null, proxy) { _upstream = reader };
    }

    /// <summary>Cancels the stream when it is still readable, as aborting a
    /// fetch does to the request body.</summary>
    public void Cancel(JsValue reason)
    {
        if (_stream is { State: ReadableStreamState.Readable } stream && !stream.Locked)
        {
            StreamPromises.MarkAsHandled(ReadableStreamOps.ReadableStreamCancel(stream, reason));
        }
    }

    /// <summary>A byte stream that yields <paramref name="bytes"/> on the first read and closes.</summary>
    private static ReadableStream BytesStream(JsRealm realm, ReadOnlyMemory<byte> bytes)
    {
        ReadableStream? stream = null;
        stream = ReadableStreamOps.CreateReadableByteStream(realm, static () => JsValue.Undefined, () =>
        {
            var controller = (ReadableByteStreamController)stream!.Controller;
            if (!bytes.IsEmpty)
            {
                ReadableStreamOps.ReadableByteStreamControllerEnqueue(controller, TypedArrayCtors.CreateUint8Array(realm, bytes.Span));
            }

            Close(controller);
            return StreamPromises.ResolvedWithUndefined(realm);
        }, _ => StreamPromises.ResolvedWithUndefined(realm));
        return stream;
    }

    /// <summary>"Close" a byte stream on behalf of a source, answering a
    /// pending BYOB read with zero bytes.</summary>
    internal static void Close(ReadableByteStreamController controller)
    {
        ReadableStreamOps.ReadableByteStreamControllerClose(controller);
        if (controller.PendingPullIntos.Count > 0)
        {
            ReadableStreamOps.ReadableByteStreamControllerRespond(controller, 0);
        }
    }
}

/// <summary>The bodies and signals of script <c>Request</c> and
/// <c>Response</c> objects, keyed by their implementation.</summary>
internal static class FetchBodies
{
    private static readonly ConditionalWeakTable<object, FetchBody> Bodies = [];

    public static FetchBody? Of(object message) => Bodies.TryGetValue(message, out var body) ? body : null;

    public static void Set(object message, FetchBody? body)
    {
        if (body is not null)
        {
            Bodies.AddOrUpdate(message, body);
        }
    }

    /// <summary>The <c>body</c> getter.</summary>
    public static JsValue BodyValue(JsRealm realm, object message) =>
        Of(message) is { } body ? IdlInterfaces.Wrap(realm, body.Stream(realm)) : JsValue.Null;

    /// <summary>The <c>bodyUsed</c> getter.</summary>
    public static bool Used(object message) => Of(message) is { Disturbed: true };

    /// <summary>A completed read. A body from bytes yields one private copy through
    /// its stream. Script can take that copy, while clones retain the source.</summary>
    internal readonly ref struct ConsumedBytes(ReadOnlyMemory<byte> bytes, JsTypedArray? privateChunk)
    {
        public ReadOnlySpan<byte> Span => bytes.Span;

        public JsArrayBuffer ToBuffer(JsRealm realm) => privateChunk?.Buffer ?? ArrayBufferCtor.FromBytes(realm, Span);

        public JsTypedArray ToUint8Array(JsRealm realm) => privateChunk ?? TypedArrayCtors.CreateUint8Array(realm, Span);

        public ReadOnlyMemory<byte> Retain() => privateChunk is null ? bytes.ToArray() : bytes;
    }

    /// <summary>"Consume body": reads every byte, then converts them. The
    /// promise rejects with a TypeError when the body is unusable or a chunk is
    /// not a <c>Uint8Array</c>, and with what <paramref name="convert"/> throws.</summary>
    public static JsPromise Consume(JsRealm realm, object message, Func<ConsumedBytes, JsValue> convert)
    {
        var promise = StreamPromises.New(realm);
        IMemoryOwner<byte>? owner = null;
        void Release()
        {
            owner?.Dispose();
            owner = null;
        }

        void Finish(ConsumedBytes bytes)
        {
            try
            {
                StreamPromises.Resolve(realm, promise, convert(bytes));
            }
            catch (JsThrow ex)
            {
                StreamPromises.Reject(realm, promise, ex.Value);
            }
            finally
            {
                Release();
            }
        }

        void Reject(JsValue reason)
        {
            Release();
            StreamPromises.Reject(realm, promise, reason);
        }

        var body = Of(message);
        if (body is null)
        {
            Finish(default);
            return promise;
        }

        if (body.Unusable)
        {
            StreamPromises.Reject(realm, promise, realm.NewTypeError("Body already consumed"));
            return promise;
        }

        var reader = ReadableStreamOps.AcquireReadableStreamDefaultReader(body.Stream(realm));
        var source = body.Source;
        int count = 0;
        JsTypedArray? privateChunk = null;
        ReadRequest? request = null;
        Action next = () => ReadableStreamOps.ReadableStreamDefaultReaderRead(reader, request!);
        request = new ReadRequest(chunk =>
        {
            if (chunk.IsObject && chunk.AsObject is JsTypedArray { Kind: JsTypedArrayKind.Uint8 } array)
            {
                if (source.HasValue)
                {
                    privateChunk = array;
                }
                else if (!array.IsOutOfBounds && array.ByteLength is > 0 and var length)
                {
                    // The producer can reuse its view before the next read.
                    var buffer = owner?.Memory ?? default;
                    if (length > buffer.Length - count)
                    {
                        var larger = MemoryPool<byte>.Shared.Rent(checked(count + length));
                        buffer.Span[..count].CopyTo(larger.Memory.Span);
                        owner?.Dispose();
                        owner = larger;
                        buffer = owner.Memory;
                    }

                    array.Buffer.GetSpan(array.ByteOffset, length).CopyTo(buffer.Span[count..]);
                    count += length;
                }

                // The Streams Standard warns that reading the next chunk from
                // these steps recurses once per queued chunk.
                realm.Microtasks.Enqueue(next);
                return;
            }

            var error = realm.NewTypeError("A body chunk is not a Uint8Array.");
            StreamPromises.MarkAsHandled(ReadableStreamOps.ReadableStreamReaderGenericCancel(reader, error));
            Reject(error);
        }, () => Finish(new ConsumedBytes(source ?? owner?.Memory[..count] ?? default, privateChunk)), Reject);
        next();
        return promise;
    }

    /// <summary>A byte stream fed by a response body arriving on the network.
    /// The network reads ahead of script into a bounded buffer, and each pull
    /// enqueues everything buffered as one chunk (Fetch §4.7 "HTTP-network
    /// fetch", Streams §9.1.1 "pull from bytes").
    /// <paramref name="finished"/> runs on the script thread once the body ends,
    /// errors or is canceled.</summary>
    public static NetworkBody FromNetwork(JsRuntime runtime, NetworkResponse response, Stream body, Action finished) =>
        new(runtime, response, body, finished);

    /// <summary>A body whose stream reads from the network. The connection
    /// closes when the body ends, errors, is canceled or aborted, or the page
    /// shuts down.</summary>
    internal sealed class NetworkBody
    {
        private const int ReadSize = 64 * 1024;

        // Fetch §4.7: the user agent suspends the network read while its buffer
        // holds more than an upper limit of its choosing, and resumes below a
        // lower limit. Starling uses one limit for both.
        private const int BufferLimit = 1024 * 1024;

        private readonly JsRuntime _runtime;
        private readonly NetworkResponse _response;
        private readonly Stream _source;
        private readonly Action _finished;
        private readonly ReadableStream _stream;
        private readonly CancellationTokenSource _cancel = new();
        private readonly CancellationTokenRegistration _shutdown;

        // Shared by the network reader and the script thread.
        private readonly Lock _lock = new();
        private byte[] _buffered = [];
        private int _bufferedLength;
        private NetworkEnd _end;
        private Action? _waitingPull;
        private TaskCompletionSource? _resume;

        private int _released;
        private bool _finishedRan;

        internal NetworkBody(JsRuntime runtime, NetworkResponse response, Stream source, Action finished)
        {
            _runtime = runtime;
            _response = response;
            _source = source;
            _finished = finished;
            var realm = runtime.Realm;
            ReadableStream? stream = null;
            stream = ReadableStreamOps.CreateReadableByteStream(realm, static () => JsValue.Undefined, () => Pull(stream!), reason =>
            {
                Finish();
                return StreamPromises.ResolvedWithUndefined(realm);
            });
            _stream = stream;
            Body = FetchBody.FromStream(stream);
            _shutdown = WebSocketBinding.Lifetime(runtime).Register(Release);
            var token = _cancel.Token;
            _ = Task.Run(() => ReadFromNetworkAsync(token), CancellationToken.None);
        }

        public FetchBody Body { get; }

        /// <summary>Errors the stream with <paramref name="reason"/> and closes
        /// the connection. A clone's branches see the error through the tee.</summary>
        public void Abort(JsValue reason)
        {
            if (_stream.State == ReadableStreamState.Readable)
            {
                ReadableStreamOps.ReadableByteStreamControllerError((ReadableByteStreamController)_stream.Controller, reason);
            }

            Finish();
        }

        private enum NetworkEnd
        {
            Open = 0,
            Done,
            Failed,
        }

        private async Task ReadFromNetworkAsync(CancellationToken token)
        {
            var end = NetworkEnd.Failed;
            long decoded = 0;
            using var owner = MemoryPool<byte>.Shared.Rent(ReadSize);
            var readBuffer = owner.Memory[..ReadSize];
            try
            {
                while (true)
                {
                    await WhenBelowLimitAsync(token).ConfigureAwait(false);
                    var read = await _source.ReadAsync(readBuffer, token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        end = NetworkEnd.Done;
                        break;
                    }

                    decoded += read;
                    Append(readBuffer.Span[..read]);
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
            {
            }

            _response.CompleteTiming(decoded);
            Action? pull;
            lock (_lock)
            {
                _end = end;
                pull = _waitingPull;
                _waitingPull = null;
            }

            pull?.Invoke();
        }

        private Task WhenBelowLimitAsync(CancellationToken token)
        {
            lock (_lock)
            {
                if (_bufferedLength < BufferLimit)
                {
                    return Task.CompletedTask;
                }

                _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _resume.Task.WaitAsync(token);
            }
        }

        private void Append(ReadOnlySpan<byte> bytes)
        {
            Action? pull;
            lock (_lock)
            {
                if (_buffered.Length - _bufferedLength < bytes.Length)
                {
                    int capacity = Math.Max(_bufferedLength + bytes.Length, Math.Min(_buffered.Length * 2, BufferLimit + ReadSize));
                    var larger = GC.AllocateUninitializedArray<byte>(capacity);
                    _buffered.AsSpan(0, _bufferedLength).CopyTo(larger);
                    _buffered = larger;
                }

                bytes.CopyTo(_buffered.AsSpan(_bufferedLength));
                _bufferedLength += bytes.Length;
                pull = _waitingPull;
                _waitingPull = null;
            }

            pull?.Invoke();
        }

        // Fetch §4.7 pullAlgorithm: wait until the buffer is not empty or the
        // network is done, then queue one task that pulls from the buffer.
        private JsPromise Pull(ReadableStream stream)
        {
            var realm = _runtime.Realm;
            var promise = StreamPromises.New(realm);
            var pending = FetchBinding.TrackFetch(_runtime);
            void QueueDelivery()
            {
                WindowEventLoop.Post(realm, () => _runtime.WithActiveVm(() => Deliver(stream, promise)));
                pending.Dispose();
            }

            bool ready;
            lock (_lock)
            {
                ready = _bufferedLength > 0 || _end != NetworkEnd.Open;
                if (!ready)
                {
                    _waitingPull = QueueDelivery;
                }
            }

            if (ready)
            {
                QueueDelivery();
            }

            return promise;
        }

        private void Deliver(ReadableStream stream, JsPromise promise)
        {
            byte[]? bytes = null;
            NetworkEnd end;
            TaskCompletionSource? resume = null;
            lock (_lock)
            {
                if (_bufferedLength > 0)
                {
                    if (_bufferedLength == _buffered.Length)
                    {
                        bytes = _buffered;
                        _buffered = [];
                    }
                    else
                    {
                        bytes = _buffered.AsSpan(0, _bufferedLength).ToArray();
                    }

                    _bufferedLength = 0;
                    resume = _resume;
                    _resume = null;
                }

                end = _end;
            }

            resume?.TrySetResult();
            var realm = _runtime.Realm;
            var controller = (ReadableByteStreamController)stream.Controller;
            if (stream.State == ReadableStreamState.Readable && Volatile.Read(ref _released) == 0)
            {
                if (bytes is not null)
                {
                    var chunk = ArrayBufferCtor.FromOwnedBytes(realm, bytes);
                    ReadableStreamOps.ReadableByteStreamControllerEnqueue(controller, ByteStreamSupport.CreateUint8Array(realm, chunk, 0, bytes.Length));
                }

                // An error empties the stream's queue, so the bytes enqueued
                // above reach script first and the next pull reports the error.
                if (end == NetworkEnd.Done)
                {
                    FetchBody.Close(controller);
                    Finish();
                }
                else if (end == NetworkEnd.Failed && bytes is null)
                {
                    ReadableStreamOps.ReadableByteStreamControllerError(controller, realm.NewTypeError("The connection closed before the body ended."));
                    Finish();
                }
            }

            StreamPromises.Resolve(realm, promise, JsValue.Undefined);
        }

        // Script thread only.
        private void Finish()
        {
            Release();
            if (!_finishedRan)
            {
                _finishedRan = true;
                _finished();
            }
        }

        private void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            _shutdown.Unregister();
            _cancel.Cancel();
            _ = _response.DisposeAsync().AsTask();
        }
    }
}
