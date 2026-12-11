// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Starling.Js.Kernel;

// The heap: cells of one size per 64 KiB block, larger cells one by one, and
// a mark-and-sweep collector. Cells never move.
public sealed unsafe partial class KernelVm
{
    private const int BlockSize = 1 << 16;
    private const int BlockHeader = 16;
    private const int Granule = 16;
    private const int MaxSmallSize = 512;
    private const int SizeClassCount = (MaxSmallSize / Granule) + 1;

    // A large cell follows a header that holds its size.
    private const int LargeHeader = 16;

    // No array holds more elements than this.
    internal const int MaxElements = 1 << 26;

    private readonly List<nint> _blocks = [];
    private readonly List<nint> _largeCells = [];
    private readonly bool _stress;
    private readonly nuint _floor;

    // Per size class: the first free cell. A free cell links to the next at offset 8.
    private byte** _free;
    private nuint _allocatedSinceCollection;
    private nuint _collectionThreshold;
    private nuint _allocatedTotal;
    private nuint _liveBytes;
    private long _collections;
    private byte** _markStack;
    private int _markCount;
    private int _markCapacity;
    private HashSet<ulong>? _freedPrototypes;
    private bool _collecting;

    private void InitializeHeap()
    {
        _free = (byte**)AllocateNative((nuint)SizeClassCount * (nuint)sizeof(byte*));
        new Span<nint>(_free, SizeClassCount).Clear();
        _markCapacity = 1024;
        _markStack = (byte**)NativeMemory.Alloc((nuint)_markCapacity, (nuint)sizeof(byte*));
    }

    private void ReleaseHeap()
    {
        // The VM is going away: its host objects lose their cells without a collection.
        ReleaseAllPeers();
        foreach (var block in _blocks)
        {
            NativeMemory.AlignedFree((void*)block);
        }

        foreach (var cell in _largeCells)
        {
            NativeMemory.Free((byte*)cell - LargeHeader);
        }

        _blocks.Clear();
        _largeCells.Clear();
        NativeMemory.Free(_markStack);
        _markStack = null;
        _free = null;
    }

    /// <summary>
    /// Allocates a cell and writes its kind. The caller writes every value
    /// field before the next allocation, because the collector reads them. A
    /// cell that only a C# local refers to does not survive a collection, so
    /// the caller roots it before the next allocation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal byte* AllocateCell(int size, CellKind kind)
    {
        if (size <= MaxSmallSize)
        {
            var sizeClass = (size + (Granule - 1)) >> 4;
            var used = _allocatedSinceCollection + (nuint)(sizeClass << 4);

            // Stress mode keeps the threshold at zero, so every allocation takes the slow path and collects.
            if (used <= _collectionThreshold)
            {
                var cell = _free[sizeClass];
                if (cell != null)
                {
                    _free[sizeClass] = *(byte**)(cell + 8);
                    _allocatedSinceCollection = used;
                    *(ulong*)cell = (ulong)kind | ((ulong)sizeClass << 16);
                    return cell;
                }
            }
        }

        return AllocateCellSlow(size, kind);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte* AllocateCellSlow(int size, CellKind kind)
    {
        if (size <= 0)
        {
            throw new InvalidOperationException("A cell needs a positive size.");
        }

        ThrowIfCollecting();

        if (_stress || _allocatedSinceCollection + (nuint)size > _collectionThreshold)
        {
            Collect();
        }

        byte* cell;
        if (size <= MaxSmallSize)
        {
            var sizeClass = (size + (Granule - 1)) >> 4;
            cell = _free[sizeClass];
            if (cell == null)
            {
                cell = AddBlock(sizeClass);
            }

            _free[sizeClass] = *(byte**)(cell + 8);
            *(ulong*)cell = (ulong)kind | ((ulong)sizeClass << 16);
            size = sizeClass << 4;
        }
        else
        {
            var memory = (byte*)NativeMemory.Alloc((nuint)size + LargeHeader);
            *(nuint*)memory = (nuint)size;
            cell = memory + LargeHeader;
            _largeCells.Add((nint)cell);

            // Size class zero marks a large cell.
            *(ulong*)cell = (ulong)kind;
        }

        _allocatedSinceCollection += (nuint)size;
        return cell;
    }

    /// <summary>Adds a block of free cells of one size class and returns the first.</summary>
    private byte* AddBlock(int sizeClass)
    {
        var block = (byte*)NativeMemory.AlignedAlloc(BlockSize, BlockSize);
        var cellSize = sizeClass << 4;
        *(int*)block = cellSize;
        _blocks.Add((nint)block);

        var first = block + BlockHeader;
        var count = (BlockSize - BlockHeader) / cellSize;
        byte* next = null;
        for (var i = count - 1; i >= 0; i--)
        {
            var cell = first + ((nint)i * cellSize);
            *(ulong*)cell = 0;
            *(byte**)(cell + 8) = next;
            next = cell;
        }

        _free[sizeClass] = first;
        return first;
    }

    internal static int CellSize(byte* cell)
    {
        var sizeClass = cell[Cell.SizeClassOffset];
        return sizeClass != 0 ? sizeClass << 4 : (int)*(nuint*)(cell - LargeHeader);
    }

    /// <summary>The number of values a Values cell holds: all of its cell.</summary>
    internal static int ValuesCapacity(byte* values) => (CellSize(values) - Cell.ValuesItems) >> 3;

    /// <summary>Allocates a Values cell for at least <paramref name="minimum"/>
    /// values and fills it with <paramref name="fill"/>.</summary>
    internal byte* AllocateValues(int minimum, Value fill)
    {
        if ((uint)minimum > MaxElements)
        {
            throw new KernelUnsupportedException("An array of this size is outside the kernel subset.");
        }

        var cell = AllocateCell(Cell.ValuesItems + (Math.Max(minimum, 1) << 3), CellKind.Values);
        new Span<Value>(cell + Cell.ValuesItems, ValuesCapacity(cell)).Fill(fill);
        return cell;
    }

    /// <summary>Frees every cell that no root reaches.</summary>
    public void Collect()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfCollecting();
        _collecting = true;

        // No allocation takes the fast path while the collector runs.
        _allocatedTotal += _allocatedSinceCollection;
        _allocatedSinceCollection = 0;
        _collectionThreshold = 0;
        try
        {
            _collections++;
            var marker = new Marker(this);
            VisitRoots(ref marker);
            while (_markCount > 0)
            {
                VisitCell(_markStack[--_markCount], ref marker);
            }

            Sweep();
            if (_stress)
            {
                VerifyHeap();
            }

        }
        finally
        {
            _collecting = false;
            _collectionThreshold = _stress ? 0 : (_liveBytes > _floor ? _liveBytes : _floor);
        }
    }

    private interface ICellVisitor
    {
        /// <summary>What a host object's visit method does for this visitor.</summary>
        static abstract MemberVisit Mode { get; }

        void Visit(Value value);
    }

    private readonly struct Marker(KernelVm vm) : ICellVisitor
    {
        public static MemberVisit Mode => MemberVisit.Mark;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Visit(Value value)
        {
            if (value.IsCell)
            {
                vm.Mark(value.AsCell);
            }
        }
    }

    private void Mark(byte* cell)
    {
        if (cell == null)
        {
            throw new InvalidOperationException("A traced slot holds no value.");
        }

        var flags = cell[Cell.FlagsOffset];
        if ((flags & Cell.MarkFlag) != 0)
        {
            return;
        }

        cell[Cell.FlagsOffset] = (byte)(flags | Cell.MarkFlag);
        if (Cell.Kind(cell) == CellKind.String)
        {
            return;
        }

        if (_markCount == _markCapacity)
        {
            _markCapacity *= 2;
            _markStack = (byte**)NativeMemory.Realloc(_markStack, (nuint)_markCapacity * (nuint)sizeof(byte*));
        }

        _markStack[_markCount++] = cell;
    }

    /// <summary>Visits every root: the operand stack, the frames, the try
    /// records, the handles, the explicit roots, the intrinsics and the
    /// thrown value in flight.</summary>
    private void VisitRoots<TVisitor>(ref TVisitor visitor)
        where TVisitor : struct, ICellVisitor
    {
        // The interpreter stores its stack top before any call that can allocate.
        for (var slot = _stackBase; slot < _sp; slot++)
        {
            visitor.Visit(*slot);
        }

        for (var frame = _frames; frame <= _frame; frame++)
        {
            if (frame->Function != null)
            {
                visitor.Visit(Value.FromCell(frame->Function));
            }

            visitor.Visit(frame->This);
        }

        for (var i = 0; i < _tryTop; i++)
        {
            visitor.Visit(_tries[i].PendingValue);
        }

        for (var slot = _handleBase; slot < _handleTop; slot++)
        {
            visitor.Visit(*slot);
        }

        for (var i = 0; i < _rootCount; i++)
        {
            visitor.Visit(_roots[i]);
        }

        for (var i = 0; i < Intrinsic.Count; i++)
        {
            visitor.Visit(_intrinsics[i]);
        }

        visitor.Visit(_pendingException);
    }

    /// <summary>Visits every value a live cell holds.</summary>
    private void VisitCell<TVisitor>(byte* cell, ref TVisitor visitor)
        where TVisitor : struct, ICellVisitor
    {
        var kind = Cell.Kind(cell);
        switch (kind)
        {
            case CellKind.Accessor:
                visitor.Visit(Cell.Field(cell, Cell.AccessorGetter));
                visitor.Visit(Cell.Field(cell, Cell.AccessorSetter));
                return;
            case CellKind.Box:
                visitor.Visit(Cell.Field(cell, Cell.BoxValue));
                return;
            case CellKind.Values:
                var items = (Value*)(cell + Cell.ValuesItems);
                var capacity = ValuesCapacity(cell);
                for (var i = 0; i < capacity; i++)
                {
                    visitor.Visit(items[i]);
                }

                return;
            case CellKind.ForOfRecord:
                visitor.Visit(Cell.Field(cell, Cell.ForOfIterator));
                visitor.Visit(Cell.Field(cell, Cell.ForOfNext));
                return;
            case CellKind.String:
                return;
            case CellKind.Array:
                visitor.Visit(Cell.Field(cell, Cell.ArrayElements));
                break;
            case CellKind.Function:
                visitor.Visit(Cell.Field(cell, Cell.FunctionUpvalues));
                break;
            case CellKind.ArrayIterator:
                visitor.Visit(Cell.Field(cell, Cell.IteratorTarget));
                break;
            case CellKind.HostObject:
                VisitPeer(*(int*)(cell + Cell.HostPeer), TVisitor.Mode);
                break;
            case CellKind.Object:
            case CellKind.NativeFunction:
                break;
            default:
                throw new InvalidOperationException($"The collector reached a cell of kind {(byte)kind}.");
        }

        // Every JS object: its prototype through the shape, its aux cell, and its inline slots.
        visitor.Visit(_shapes.PrototypeOf(Cell.ShapeId(cell)));
        visitor.Visit(Cell.Field(cell, Cell.AuxOffset));
        var slots = (Value*)(cell + Cell.SlotBase(kind));
        var inlineCapacity = cell[Cell.InlineCapacityOffset];
        for (var i = 0; i < inlineCapacity; i++)
        {
            visitor.Visit(slots[i]);
        }
    }

    private void Sweep()
    {
        new Span<nint>(_free, SizeClassCount).Clear();
        nuint live = 0;

        // Blocks and cells go from high to low, so each free list runs from low addresses to high.
        for (var b = _blocks.Count - 1; b >= 0; b--)
        {
            var block = (byte*)_blocks[b];
            var cellSize = *(int*)block;
            var sizeClass = cellSize >> 4;
            var first = block + BlockHeader;
            var count = (BlockSize - BlockHeader) / cellSize;
            var head = _free[sizeClass];
            for (var i = count - 1; i >= 0; i--)
            {
                var cell = first + ((nint)i * cellSize);
                var kind = Cell.Kind(cell);
                if (kind != CellKind.Free)
                {
                    var flags = cell[Cell.FlagsOffset];
                    if ((flags & Cell.MarkFlag) != 0)
                    {
                        cell[Cell.FlagsOffset] = (byte)(flags & ~Cell.MarkFlag);
                        live += (nuint)cellSize;
                        continue;
                    }

                    Release(cell, kind, flags);
                    *(ulong*)cell = 0;
                    if (_stress)
                    {
                        new Span<Value>(cell + Cell.HeaderSize, (cellSize - Cell.HeaderSize) >> 3).Fill(Value.Poison);
                    }
                }

                *(byte**)(cell + 8) = head;
                head = cell;
            }

            _free[sizeClass] = head;
        }

        for (var i = _largeCells.Count - 1; i >= 0; i--)
        {
            var cell = (byte*)_largeCells[i];
            var flags = cell[Cell.FlagsOffset];
            if ((flags & Cell.MarkFlag) != 0)
            {
                cell[Cell.FlagsOffset] = (byte)(flags & ~Cell.MarkFlag);
                live += *(nuint*)(cell - LargeHeader);
                continue;
            }

            Release(cell, Cell.Kind(cell), flags);
            NativeMemory.Free(cell - LargeHeader);
            _largeCells[i] = _largeCells[^1];
            _largeCells.RemoveAt(_largeCells.Count - 1);
        }

        _liveBytes = live;
        if (_freedPrototypes is { Count: > 0 } freed)
        {
            _shapes.RemoveRoots(freed);
            freed.Clear();

            // An inline cache may point into a freed prototype. See InlineCache.
            BumpEpoch();
        }
    }

    /// <summary>What a cell needs when the collector frees it.</summary>
    private void Release(byte* cell, CellKind kind, byte flags)
    {
        if (kind == CellKind.HostObject)
        {
            ReleasePeer(*(int*)(cell + Cell.HostPeer));
        }

        if ((flags & Cell.PrototypeFlag) != 0)
        {
            (_freedPrototypes ??= []).Add((ulong)cell);
        }
    }

    private readonly struct Verifier(KernelVm vm) : ICellVisitor
    {
        public static MemberVisit Mode => MemberVisit.Verify;

        public void Visit(Value value) => vm.VerifyTraced(value);
    }

    private void VerifyTraced(Value value)
    {
        if (value.Bits == 0 || value.Bits == Value.PoisonBits)
        {
            throw new InvalidOperationException("A traced slot holds no value or the content of a freed cell.");
        }

        if (value.IsCell && !_verifyLive!.Contains((nint)value.AsCell))
        {
            throw new InvalidOperationException("A live cell or a root refers to a freed cell.");
        }
    }

    /// <summary>Checks that every value the collector can reach is a number, a
    /// constant or the address of an allocated cell.</summary>
    private void VerifyHeap()
    {
        var live = new HashSet<nint>();
        foreach (var blockAddress in _blocks)
        {
            var block = (byte*)blockAddress;
            var cellSize = *(int*)block;
            var end = block + BlockHeader + ((BlockSize - BlockHeader) / cellSize * cellSize);
            for (var cell = block + BlockHeader; cell < end; cell += cellSize)
            {
                if (Cell.Kind(cell) != CellKind.Free)
                {
                    live.Add((nint)cell);
                }
            }
        }

        foreach (var cell in _largeCells)
        {
            live.Add(cell);
        }

        _verifyLive = live;
        try
        {
            var verifier = new Verifier(this);
            VisitRoots(ref verifier);
            foreach (var cell in live)
            {
                VisitCell((byte*)cell, ref verifier);
            }
        }
        finally
        {
            _verifyLive = null;
        }
    }
}
