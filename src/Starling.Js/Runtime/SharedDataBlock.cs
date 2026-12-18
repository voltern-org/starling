// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

/// <summary>The Shared Data Block of a SharedArrayBuffer. Buffer
/// objects in several agents, each on its own thread, can view one block.
/// A growable block holds its maximum length from the start, so growth only
/// publishes a longer length and a write from another agent cannot land in
/// an array that growth replaced.</summary>
internal sealed class SharedDataBlock : IJsArrayBufferStorage
{
    private readonly byte[] _bytes;

    private int _length;

    /// <summary>Throws <see cref="OutOfMemoryException"/> when the bytes cannot be allocated.</summary>
    public SharedDataBlock(int byteLength, int maxByteLength)
    {
        _bytes = new byte[Math.Max(byteLength, maxByteLength)];
        _length = byteLength;
        MaxByteLength = maxByteLength;
    }

    /// <summary>-1 for a fixed-length block.</summary>
    public int MaxByteLength { get; }

    /// <summary>The WaiterList records of this block, by byte index. Guarded by
    /// the Atomics critical section.</summary>
    public Dictionary<int, List<AtomicsWaiter>> Waiters { get; } = [];

    public int ByteLength => Volatile.Read(ref _length);

    public Span<byte> GetSpan() => _bytes.AsSpan(0, ByteLength);

    /// <summary>Caller holds the lock on this block and has checked the range.</summary>
    public void Grow(int newByteLength) => Volatile.Write(ref _length, newByteLength);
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

    // Only the waiting agent can change its event loop's timers.
    public Action? CancelTimeout { get; set; }
}
