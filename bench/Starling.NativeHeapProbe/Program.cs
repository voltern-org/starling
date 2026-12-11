// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Starling.NativeHeapProbe;

internal static class Program
{
    private const int SmallCount = 1 << 12;
    private const int LargeCount = 1 << 19;

    private static int Main()
    {
        using var small = new ProbeHeap(SmallCount);
        using var large = new ProbeHeap(LargeCount);
        var inOrder = Order(SmallCount, shuffle: false);
        var shuffled = Order(LargeCount, shuffle: true);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{RuntimeInformation.FrameworkDescription}, {(RuntimeFeature.IsDynamicCodeSupported ? "CoreCLR" : "Native AOT")}, {RuntimeInformation.RuntimeIdentifier}"));
        Console.WriteLine();
        Console.WriteLine($"| layout | bytes per object | {SmallCount} objects in order, ns per read | {LargeCount} objects shuffled, ns per read |");
        Console.WriteLine("|---|--:|--:|--:|");
        Row("loop with no read", 0, small.NoRead, large.NoRead, ProbeHeap.ExpectedNoReadSum);
        Row("managed, slot array, bounds checks", small.SlotArrayBytes, small.SlotArrayChecked, large.SlotArrayChecked, ProbeHeap.ExpectedSum);
        Row("managed, slot array, no bounds checks", small.SlotArrayBytes, small.SlotArrayUnchecked, large.SlotArrayUnchecked, ProbeHeap.ExpectedSum);
        Row("managed, slots in the object", small.InlineSlotBytes, small.InlineSlots, large.InlineSlots, ProbeHeap.ExpectedSum);
        Row("native, 16-byte tagged slots", ProbeHeap.TaggedBytes, small.NativeTagged, large.NativeTagged, ProbeHeap.ExpectedSum);
        Row("native, 8-byte NaN-boxed slots", ProbeHeap.NanBoxedBytes, small.NativeNanBoxed, large.NativeNanBoxed, ProbeHeap.ExpectedSum);
        return 0;

        void Row(string layout, long bytes, Func<int[], ulong> onSmall, Func<int[], ulong> onLarge, Func<int, ulong> expected)
        {
            var smallNs = Measure(onSmall, inOrder, expected(SmallCount), passes: 2000);
            var largeNs = Measure(onLarge, shuffled, expected(LargeCount), passes: 12);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {layout} | {(bytes == 0 ? "" : bytes.ToString(CultureInfo.InvariantCulture))} | {smallNs:F2} | {largeNs:F2} |"));
        }
    }

    /// <summary>The least time for one read, in nanoseconds, over the rounds.</summary>
    private static double Measure(Func<int[], ulong> read, int[] order, ulong expected, int passes)
    {
        // Long enough for CoreCLR to replace the first compilation of the loop.
        var warmUp = Stopwatch.StartNew();
        while (warmUp.ElapsedMilliseconds < 500)
        {
            Check(read(order));
        }

        var best = double.MaxValue;
        for (var round = 0; round < 9; round++)
        {
            var start = Stopwatch.GetTimestamp();
            for (var pass = 0; pass < passes; pass++)
            {
                Check(read(order));
            }

            var elapsed = Stopwatch.GetElapsedTime(start);
            best = Math.Min(best, elapsed.TotalNanoseconds / ((double)passes * order.Length));
        }

        return best;

        void Check(ulong sum)
        {
            if (sum != expected)
            {
                throw new InvalidOperationException($"The loop summed {sum}, not {expected}.");
            }
        }
    }

    private static int[] Order(int count, bool shuffle)
    {
        var order = new int[count];
        for (var i = 0; i < count; i++)
        {
            order[i] = i;
        }

        if (shuffle)
        {
            // A fixed seed gives each run and each runtime the same order.
            var state = 0x9E3779B97F4A7C15UL;
            for (var i = count - 1; i > 0; i--)
            {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                var j = (int)(state % (ulong)(i + 1));
                (order[i], order[j]) = (order[j], order[i]);
            }
        }

        return order;
    }
}

/// <summary>The identity that an inline cache compares.</summary>
internal sealed class Shape;

/// <summary>A value with the size and fields of the engine's JsValue.</summary>
internal struct Value
{
    public const byte NumberKind = 3;

    public byte Kind;
    public double Number;
    public object? Ref;
}

/// <summary>The engine's present layout: the object refers to its slots.</summary>
internal sealed class SlotArrayObject
{
    public Shape? Shape;
    public Value[] Slots = [];
}

[InlineArray(ProbeHeap.SlotCount)]
internal struct InlineValues
{
    private Value _first;
}

/// <summary>A managed object that holds its slots.</summary>
internal sealed class InlineSlotObject
{
    public Shape? Shape;
    public InlineValues Slots;
}

internal struct ManagedCache
{
    public Shape? Shape;
    public int Slot;
}

internal struct NativeCache
{
    public ulong Shape;
    public int Slot;
}

/// <summary>The same objects in each layout. Object <c>i</c> has shape
/// <c>i &amp; 3</c> and holds the number <c>i + j</c> in slot <c>j</c>. Read
/// site <c>k</c> caches shape <c>k</c> and slot <c>k</c>, so each read loads
/// its cache, compares a shape and reads a slot that the loop cannot
/// predict from the one before.</summary>
internal sealed unsafe class ProbeHeap : IDisposable
{
    public const int SlotCount = 4;
    public const int NanBoxedBytes = 8 + (SlotCount * 8);
    public const int TaggedBytes = 8 + (SlotCount * 16);

    private const int SiteCount = 4;
    private const ulong NanTag = 0xFFF8_0000_0000_0000;

    private readonly SlotArrayObject[] _slotArrayObjects;
    private readonly InlineSlotObject[] _inlineSlotObjects;
    private readonly ManagedCache[] _managedCaches = new ManagedCache[SiteCount];
    private readonly byte** _nanBoxedObjects;
    private readonly byte** _taggedObjects;
    private readonly NativeCache* _nativeCaches;
    private readonly void* _arena;

    public ProbeHeap(int count)
    {
        var shapes = new Shape[SiteCount];
        for (var k = 0; k < SiteCount; k++)
        {
            shapes[k] = new Shape();
            _managedCaches[k] = new ManagedCache { Shape = shapes[k], Slot = k };
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        _slotArrayObjects = new SlotArrayObject[count];
        for (var i = 0; i < count; i++)
        {
            var slots = new Value[SlotCount];
            for (var j = 0; j < SlotCount; j++)
            {
                slots[j] = new Value { Kind = Value.NumberKind, Number = i + j };
            }

            _slotArrayObjects[i] = new SlotArrayObject { Shape = shapes[i & 3], Slots = slots };
        }

        var between = GC.GetAllocatedBytesForCurrentThread();
        _inlineSlotObjects = new InlineSlotObject[count];
        for (var i = 0; i < count; i++)
        {
            var o = new InlineSlotObject { Shape = shapes[i & 3] };
            for (var j = 0; j < SlotCount; j++)
            {
                o.Slots[j] = new Value { Kind = Value.NumberKind, Number = i + j };
            }

            _inlineSlotObjects[i] = o;
        }

        var after = GC.GetAllocatedBytesForCurrentThread();
        var pointers = (long)count * sizeof(nint);
        SlotArrayBytes = (between - before - pointers) / count;
        InlineSlotBytes = (after - between - pointers) / count;

        // One block: the two tables of object addresses, the caches, then the objects.
        var size = (2 * (nuint)pointers) + (nuint)(SiteCount * sizeof(NativeCache))
            + ((nuint)count * (NanBoxedBytes + TaggedBytes));
        _arena = NativeMemory.AlignedAlloc(size, 64);
        _nanBoxedObjects = (byte**)_arena;
        _taggedObjects = _nanBoxedObjects + count;
        _nativeCaches = (NativeCache*)(_taggedObjects + count);
        for (var k = 0; k < SiteCount; k++)
        {
            _nativeCaches[k] = new NativeCache { Shape = ShapeId(k), Slot = k };
        }

        var next = (byte*)(_nativeCaches + SiteCount);
        for (var i = 0; i < count; i++)
        {
            var o = (ulong*)next;
            _nanBoxedObjects[i] = next;
            next += NanBoxedBytes;
            o[0] = ShapeId(i & 3);
            for (var j = 0; j < SlotCount; j++)
            {
                o[1 + j] = BitConverter.DoubleToUInt64Bits(i + j);
            }
        }

        for (var i = 0; i < count; i++)
        {
            var o = (ulong*)next;
            _taggedObjects[i] = next;
            next += TaggedBytes;
            o[0] = ShapeId(i & 3);
            for (var j = 0; j < SlotCount; j++)
            {
                o[1 + (2 * j)] = Value.NumberKind;
                o[2 + (2 * j)] = BitConverter.DoubleToUInt64Bits(i + j);
            }
        }
    }

    /// <summary>Measured bytes that one object of the slot-array layout allocates.</summary>
    public long SlotArrayBytes { get; }

    /// <summary>Measured bytes that one object with its slots inside allocates.</summary>
    public long InlineSlotBytes { get; }

    /// <summary>The sum of the bits of the number that each read loads. The
    /// loops add bits, not doubles, so that the latency of a floating-point
    /// add does not set the time of a pass.</summary>
    public static ulong ExpectedSum(int count)
    {
        var sum = 0UL;
        for (var i = 0; i < count; i++)
        {
            sum += BitConverter.DoubleToUInt64Bits(i + (i & 3));
        }

        return sum;
    }

    public static ulong ExpectedNoReadSum(int count) => (ulong)count * ((ulong)count - 1) / 2;

    public void Dispose() => NativeMemory.AlignedFree(_arena);

    /// <summary>The cost that every other loop shares: the visit order and
    /// the load of the object's address.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public ulong NoRead(int[] order)
    {
        var objects = _nanBoxedObjects;
        var sum = 0UL;
        for (var n = 0; n < order.Length; n++)
        {
            var i = order[n];
            sum += objects[i] is null ? 0UL : (ulong)i;
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public ulong SlotArrayChecked(int[] order)
    {
        var objects = _slotArrayObjects;
        var caches = _managedCaches;
        var sum = 0UL;
        for (var n = 0; n < order.Length; n++)
        {
            var i = order[n];
            var o = objects[i];
            ref readonly var cache = ref caches[i & 3];
            if (!ReferenceEquals(o.Shape, cache.Shape))
            {
                Miss();
            }

            ref readonly var value = ref o.Slots[cache.Slot];
            if (value.Kind != Value.NumberKind)
            {
                Miss();
            }

            sum += BitConverter.DoubleToUInt64Bits(value.Number);
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public ulong SlotArrayUnchecked(int[] order)
    {
        ref var objects = ref MemoryMarshal.GetArrayDataReference(_slotArrayObjects);
        ref var caches = ref MemoryMarshal.GetArrayDataReference(_managedCaches);
        var sum = 0UL;
        for (var n = 0; n < order.Length; n++)
        {
            var i = order[n];
            var o = Unsafe.Add(ref objects, i);
            ref readonly var cache = ref Unsafe.Add(ref caches, i & 3);
            if (!ReferenceEquals(o.Shape, cache.Shape))
            {
                Miss();
            }

            ref readonly var value = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(o.Slots), cache.Slot);
            if (value.Kind != Value.NumberKind)
            {
                Miss();
            }

            sum += BitConverter.DoubleToUInt64Bits(value.Number);
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public ulong InlineSlots(int[] order)
    {
        ref var objects = ref MemoryMarshal.GetArrayDataReference(_inlineSlotObjects);
        ref var caches = ref MemoryMarshal.GetArrayDataReference(_managedCaches);
        var sum = 0UL;
        for (var n = 0; n < order.Length; n++)
        {
            var i = order[n];
            var o = Unsafe.Add(ref objects, i);
            ref readonly var cache = ref Unsafe.Add(ref caches, i & 3);
            if (!ReferenceEquals(o.Shape, cache.Shape))
            {
                Miss();
            }

            ref readonly var value = ref Unsafe.Add(ref Unsafe.As<InlineValues, Value>(ref o.Slots), cache.Slot);
            if (value.Kind != Value.NumberKind)
            {
                Miss();
            }

            sum += BitConverter.DoubleToUInt64Bits(value.Number);
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public ulong NativeTagged(int[] order)
    {
        var objects = _taggedObjects;
        var caches = _nativeCaches;
        var sum = 0UL;
        for (var n = 0; n < order.Length; n++)
        {
            var i = order[n];
            var o = (ulong*)objects[i];
            var cache = caches + (i & 3);
            if (o[0] != cache->Shape)
            {
                Miss();
            }

            var value = o + 1 + (2 * cache->Slot);
            if (value[0] != Value.NumberKind)
            {
                Miss();
            }

            sum += value[1];
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public ulong NativeNanBoxed(int[] order)
    {
        var objects = _nanBoxedObjects;
        var caches = _nativeCaches;
        var sum = 0UL;
        for (var n = 0; n < order.Length; n++)
        {
            var i = order[n];
            var o = (ulong*)objects[i];
            var cache = caches + (i & 3);
            if (o[0] != cache->Shape)
            {
                Miss();
            }

            var bits = o[1 + cache->Slot];
            if ((bits & NanTag) == NanTag)
            {
                Miss();
            }

            sum += bits;
        }

        return sum;
    }

    private static ulong ShapeId(int k) => 0x1000UL + (ulong)k;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Miss() => throw new InvalidOperationException("A read missed its cache.");
}
