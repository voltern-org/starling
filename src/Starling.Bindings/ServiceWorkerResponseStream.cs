// SPDX-License-Identifier: Apache-2.0
using Starling.Bindings.Streams;
using Starling.Js.Hosting.Workers;
using Starling.Js.Runtime;

namespace Starling.Bindings;

/// <summary>Service Workers “Handle Fetch”. Only the worker touches the reader and its JavaScript values.
/// The fetch consumer pulls one chunk at a time and owns the bytes until its next read.</summary>
internal sealed class ServiceWorkerResponseStream(WorkerThread worker, ReadableStreamDefaultReader reader, CancellationToken lifetime) : Stream
{
    private ReadOnlyMemory<byte> _remaining;
    private bool _ended;
    private int _disposed;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_ended || buffer.IsEmpty)
        {
            return 0;
        }

        while (_remaining.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var shutdown = lifetime.Register(() => next.TrySetException(new IOException("The service worker stopped.")));
            if (!worker.Post(() => Pull(next), null))
            {
                throw new IOException("The service worker stopped.");
            }

            if (await next.Task.WaitAsync(cancellationToken).ConfigureAwait(false) is not { } bytes)
            {
                _ended = true;
                return 0;
            }

            _remaining = bytes;
        }

        var length = Math.Min(buffer.Length, _remaining.Length);
        _remaining[..length].CopyTo(buffer);
        _remaining = _remaining[length..];
        return length;
    }

    private void Pull(TaskCompletionSource<byte[]?> next)
    {
        ReadableStreamOps.ReadableStreamDefaultReaderRead(reader, new ReadRequest(chunk =>
        {
            if (!chunk.IsObject || chunk.AsObject is not JsTypedArray { Kind: JsTypedArrayKind.Uint8, IsOutOfBounds: false } view)
            {
                next.TrySetException(new IOException("The service worker sent a non-byte chunk."));
                return;
            }

            var bytes = view.Buffer.GetSpan(view.ByteOffset, view.ByteLength).ToArray();
            if (!view.Buffer.IsShared && !view.Buffer.IsImmutable)
            {
                view.Buffer.Detach();
            }

            next.TrySetResult(bytes);
        }, () => next.TrySetResult(null), _ => next.TrySetException(new IOException("The service worker response body failed."))));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0 && !_ended)
        {
            worker.Post(() => StreamPromises.MarkAsHandled(ReadableStreamOps.ReadableStreamReaderGenericCancel(reader, JsValue.Undefined)), null);
        }

        base.Dispose(disposing);
    }
}
