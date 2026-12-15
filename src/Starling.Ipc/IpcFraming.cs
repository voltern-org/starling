// SPDX-License-Identifier: Apache-2.0

using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Starling.Ipc;

public static class IpcFraming
{
    private const int HeaderSize = sizeof(int);
    private const int InitialCapacity = 1024;

    public static IpcEnvelope CreateEnvelope<TPayload>(
        long messageId,
        string? sessionId,
        string kind,
        TPayload payload)
    {
        var element = JsonSerializer.SerializeToElement(payload, TypeInfo<TPayload>());
        return new IpcEnvelope(IpcProtocol.Version, messageId, sessionId, kind, element);
    }

    public static TPayload ReadPayload<TPayload>(this IpcEnvelope envelope)
    {
        if (envelope.ProtocolVersion != IpcProtocol.Version)
        {
            throw new InvalidOperationException(
                $"Unsupported IPC protocol version {envelope.ProtocolVersion}.");
        }

        return envelope.Payload.Deserialize(TypeInfo<TPayload>())
            ?? throw new InvalidOperationException($"IPC payload for {envelope.Kind} was null.");
    }

    // The source-generated context resolves every payload type without reflection, which native AOT requires. A type
    // outside the context throws NotSupportedException.
    private static JsonTypeInfo<TPayload> TypeInfo<TPayload>() =>
        (JsonTypeInfo<TPayload>)IpcJson.Options.GetTypeInfo(typeof(TPayload));

    public static async ValueTask WriteAsync(
        Stream stream,
        IpcEnvelope envelope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var frame = new FrameBuffer();
        using (var writer = new Utf8JsonWriter(frame))
        {
            JsonSerializer.Serialize(writer, envelope, IpcJsonContext.Default.IpcEnvelope);
        }

        await stream.WriteAsync(frame.Finish(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async ValueTask<IpcEnvelope?> ReadAsync(
        Stream stream,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var buffer = ArrayPool<byte>.Shared.Rent(InitialCapacity);
        try
        {
            var read = await stream.ReadAtLeastAsync(buffer.AsMemory(0, HeaderSize), HeaderSize, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            if (read != HeaderSize)
            {
                throw new EndOfStreamException("IPC stream ended in the middle of a message header.");
            }

            var length = BinaryPrimitives.ReadInt32LittleEndian(buffer);
            if (length <= 0 || length > IpcProtocol.DefaultMaxMessageBytes)
            {
                throw new InvalidDataException($"Invalid IPC message length: {length}.");
            }

            if (length > buffer.Length)
            {
                var small = buffer;
                buffer = ArrayPool<byte>.Shared.Rent(length);
                ArrayPool<byte>.Shared.Return(small);
            }

            var payload = buffer.AsMemory(0, length);
            if (await stream.ReadAtLeastAsync(payload, length, throwOnEndOfStream: false, ct).ConfigureAwait(false) != length)
            {
                throw new EndOfStreamException("IPC stream ended in the middle of a message payload.");
            }

            // Deserialize copies the JsonElement data that must outlive this frame.
            return JsonSerializer.Deserialize(payload.Span, IpcJsonContext.Default.IpcEnvelope)
                ?? throw new InvalidDataException("IPC message did not contain an envelope.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Reserve the length before the JSON so that the stream receives one contiguous frame.
    private sealed class FrameBuffer : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(InitialCapacity);
        private int _written = HeaderSize;

        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _buffer.Length - _written);
            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
            if (Math.Max(1, sizeHint) > _buffer.Length - _written)
            {
                var capacity = Math.Max(checked(_written + sizeHint), checked(_buffer.Length * 2));
                var larger = ArrayPool<byte>.Shared.Rent(capacity);
                _buffer.AsSpan(HeaderSize, _written - HeaderSize).CopyTo(larger.AsSpan(HeaderSize));
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = larger;
            }

            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public ReadOnlyMemory<byte> Finish()
        {
            var length = _written - HeaderSize;
            if (length > IpcProtocol.DefaultMaxMessageBytes)
            {
                throw new InvalidOperationException($"IPC message is too large: {length} bytes.");
            }

            BinaryPrimitives.WriteInt32LittleEndian(_buffer, length);
            return _buffer.AsMemory(0, _written);
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);
    }
}
