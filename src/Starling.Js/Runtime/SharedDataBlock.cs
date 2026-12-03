// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

/// <summary>The Shared Data Block of a SharedArrayBuffer. Buffer
/// objects in several agents, each on its own thread, can view one block.
/// Growth lengthens the block in place, so every view sees it.</summary>
internal sealed class SharedDataBlock : IJsArrayBufferStorage
{
    private byte[] _bytes;

    private int _length;

    public SharedDataBlock(int byteLength, int maxByteLength)
    {
        _bytes = new byte[byteLength];
        _length = byteLength;
        MaxByteLength = maxByteLength;
    }

    /// <summary>-1 for a fixed-length block.</summary>
    public int MaxByteLength { get; }

    /// <summary>The WaiterList records of this block, by byte index. Guarded by
    /// the Atomics critical section.</summary>
    public Dictionary<int, List<AtomicsWaiter>> Waiters { get; } = [];

    public int ByteLength => Volatile.Read(ref _length);

    public Span<byte> GetSpan()
    {
        // Grow publishes the new array before the new length, so reading the
        // length first keeps the span inside the array.
        var length = ByteLength;
        return Volatile.Read(ref _bytes).AsSpan(0, length);
    }

    /// <summary>Caller holds the lock on this block and has checked the range.
    /// Throws <see cref="OutOfMemoryException"/> when the bytes cannot be allocated.</summary>
    public void Grow(int newByteLength)
    {
        if (newByteLength > _bytes.Length)
        {
            var next = new byte[newByteLength];
            _bytes.AsSpan(0, _length).CopyTo(next);
            Volatile.Write(ref _bytes, next);
        }

        Volatile.Write(ref _length, newByteLength);
    }
}

/// <summary>A waiter record: a blocked agent, or the promise of a
/// <c>waitAsync</c> call with the runtime that settles it.</summary>
internal sealed class AtomicsWaiter
{
    public required JsRuntime Agent { get; init; }

    /// <summary>Null for an agent blocked in <c>Atomics.wait</c>.</summary>
    public required JsPromise? Promise { get; init; }

    /// <summary>Set by <c>notify</c> under the Atomics critical section.</summary>
    public bool Notified { get; set; }
}
