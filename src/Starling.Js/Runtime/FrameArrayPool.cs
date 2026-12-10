// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Starling.Js.Runtime;

/// <summary>
/// Per-thread pool for the operand-stack and locals arrays of call frames.
/// Every script call rents two of these. <see cref="ArrayPool{T}.Shared"/>
/// caches one array per size class per thread, so the second rent of a call
/// fell through to its locked per-core stacks. Arrays have power-of-two
/// lengths. Callers clear the region they dirtied before they return one, so a
/// rented array reads as all-Undefined.
/// </summary>
internal static class FrameArrayPool
{
    private const int MinLog = 4;
    private const int MaxLog = 12;
    private const int Depth = 256;

    [ThreadStatic] private static Bucket[]? t_buckets;

    private sealed class Bucket
    {
        public readonly JsValue[][] Items = new JsValue[Depth][];
        public int Count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue[] Rent(int minimumLength)
    {
        if (minimumLength > 1 << MaxLog)
        {
            return ArrayPool<JsValue>.Shared.Rent(minimumLength);
        }

        var log = Math.Max(MinLog, BitOperations.Log2((uint)Math.Max(minimumLength, 1) - 1) + 1);
        var bucket = (t_buckets ??= CreateBuckets())[log - MinLog];
        if (bucket.Count > 0)
        {
            var i = --bucket.Count;
            var array = bucket.Items[i];
            bucket.Items[i] = null!;
            return array;
        }

        return new JsValue[1 << log];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Return(JsValue[] array)
    {
        var length = array.Length;
        if (length > 1 << MaxLog)
        {
            ArrayPool<JsValue>.Shared.Return(array);
            return;
        }

        if (length < 1 << MinLog || !BitOperations.IsPow2(length))
        {
            return;
        }

        var bucket = (t_buckets ??= CreateBuckets())[BitOperations.Log2((uint)length) - MinLog];
        if (bucket.Count < Depth)
        {
            bucket.Items[bucket.Count++] = array;
        }
    }

    private static Bucket[] CreateBuckets()
    {
        var buckets = new Bucket[MaxLog - MinLog + 1];
        for (var i = 0; i < buckets.Length; i++)
        {
            buckets[i] = new Bucket();
        }

        return buckets;
    }
}
