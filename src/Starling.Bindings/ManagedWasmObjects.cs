// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Starling.Js.Runtime;
using Starling.Wasm;

namespace Starling.Bindings;

internal sealed partial class ManagedWasmState
{
    // An import can appear again under several export names. Keep one wrapper per
    // object without keeping the backing arrays alive for the lifetime of the page.
    private readonly ConditionalWeakTable<MemoryInst, ManagedMemory> _memories = new();
    private readonly ConditionalWeakTable<TableInst, ManagedTable> _tables = new();

    public JsObject CreateMemory(JsObject prototype, ulong initial, ulong? maximum)
    {
        if (initial > 65536 || maximum > 65536 || maximum < initial)
        {
            throw new JsThrow(Realm.NewRangeError("Invalid WebAssembly.Memory limits"));
        }

        try
        {
            return ExportMemory(new MemoryInst
            {
                Data = WasmStore.Allocate(initial),
                Min = initial,
                Max = maximum,
            }, prototype);
        }
        catch (UnlinkableException)
        {
            throw new JsThrow(Realm.NewRangeError("Could not allocate WebAssembly.Memory"));
        }
    }

    public MemoryInst ImportMemory(JsValue value, JsObject linkErrorProto)
    {
        if (!value.IsObject || value.AsObject is not ManagedMemory memory)
        {
            throw new JsThrow(WebAssemblyBinding.NewWasmError(linkErrorProto, "Expected a WebAssembly.Memory import"));
        }

        if (!ReferenceEquals(memory.Owner, this))
        {
            throw new JsThrow(WebAssemblyBinding.NewWasmError(linkErrorProto, "WebAssembly.Memory import is from another realm"));
        }

        return memory.Memory;
    }

    public JsObject ExportMemory(MemoryInst memory, JsObject prototype) =>
        _memories.GetOrAdd(memory, static (key, args) => new ManagedMemory(args.Prototype, args.Owner, key),
            (Prototype: prototype, Owner: this));

    private ManagedMemory RequireMemory(JsValue receiver) =>
        receiver.IsObject && receiver.AsObject is ManagedMemory memory
            ? memory
            : throw new JsThrow(Realm.NewTypeError("Expected WebAssembly.Memory"));

    public JsArrayBuffer MemoryBuffer(JsValue receiver) => RequireMemory(receiver).Buffer;

    public double GrowMemory(JsValue receiver, ulong delta)
    {
        var memory = RequireMemory(receiver);
        if (!memory.Memory.TryGrow(delta, out var previous))
        {
            throw new JsThrow(Realm.NewRangeError("WebAssembly.Memory could not grow"));
        }

        return previous;
    }

    public JsObject CreateTable(JsObject prototype, uint initial, uint maximum)
    {
        if (maximum < initial)
        {
            throw new JsThrow(Realm.NewRangeError("Invalid WebAssembly.Table limits"));
        }

        Slot[] elements;
        try
        {
            elements = TableInst.Allocate(initial);
        }
        catch (UnlinkableException)
        {
            throw new JsThrow(Realm.NewRangeError("Could not allocate WebAssembly.Table"));
        }

        Array.Fill(elements, new Slot { NullHeap = HeapKind.NoFunc });
        return ExportTable(new TableInst
        {
            Elems = elements,
            ElemType = ValType.FuncRef,
            ElemValue = StackType.FuncRef,
            Min = initial,
            Max = maximum == uint.MaxValue ? null : maximum,
        }, prototype);
    }

    public TableInst ImportTable(JsValue value, JsObject linkErrorProto)
    {
        if (!value.IsObject || value.AsObject is not ManagedTable table)
        {
            throw new JsThrow(WebAssemblyBinding.NewWasmError(linkErrorProto, "Expected a WebAssembly.Table import"));
        }

        if (!ReferenceEquals(table.Owner, this))
        {
            throw new JsThrow(WebAssemblyBinding.NewWasmError(linkErrorProto, "WebAssembly.Table import is from another realm"));
        }

        return table.Table;
    }

    public JsObject ExportTable(TableInst table, JsObject prototype) =>
        _tables.GetOrAdd(table, static (key, args) => new ManagedTable(args.Prototype, args.Owner, key),
            (Prototype: prototype, Owner: this));

    private ManagedTable RequireTable(JsValue receiver) =>
        receiver.IsObject && receiver.AsObject is ManagedTable table
            ? table
            : throw new JsThrow(Realm.NewTypeError("Expected WebAssembly.Table"));

    private ManagedTable RequireFuncRefTable(JsValue receiver)
    {
        var table = RequireTable(receiver);
        if (WasmTypes.AsRef(table.Table.ElemValue) is not { Heap: HeapKind.Func, Nullable: true })
        {
            throw new JsThrow(Realm.NewTypeError("Starling cannot pass this WebAssembly.Table's elements to script"));
        }

        return table;
    }

    public double TableLength(JsValue receiver) => RequireTable(receiver).Table.Elems.Length;

    public JsValue TableGet(JsValue receiver, JsValue index)
    {
        var table = RequireFuncRefTable(receiver);
        var offset = WebAssemblyBinding.ToTableIndex(Realm, index, (ulong)table.Table.Elems.Length);
        return table.Table.Elems[offset].Ref is FuncObj function
            ? JsValue.Object(table.Owner.ExportFunction(function, WebAssemblyBinding.TableFunctionName))
            : JsValue.Null;
    }

    public void TableSet(JsValue receiver, JsValue index, JsValue value)
    {
        var table = RequireFuncRefTable(receiver);
        var offset = WebAssemblyBinding.ToTableIndex(Realm, index, (ulong)table.Table.Elems.Length);
        table.Table.Elems[offset] = table.Owner.ToTableSlot(value);
    }

    public double TableGrow(JsValue receiver, JsValue delta, JsValue value)
    {
        var table = RequireFuncRefTable(receiver);
        var count = WebAssemblyBinding.ToNonNegativeInt(Realm, delta, "delta", "WebAssembly.Table grow");
        var initial = table.Owner.ToTableSlot(value.IsUndefined ? JsValue.Null : value);
        if (!table.Table.TryGrow((ulong)count, initial, out var previous))
        {
            throw new JsThrow(Realm.NewRangeError("WebAssembly.Table could not grow"));
        }

        return previous;
    }

    private Slot ToTableSlot(JsValue value)
    {
        if (value.IsNull)
        {
            return new Slot { NullHeap = HeapKind.NoFunc };
        }

        if (!value.IsObject || GetFunctionRef(value.AsObject) is not { } function)
        {
            throw new JsThrow(Realm.NewTypeError("WebAssembly.Table value must be a wasm function from this realm or null"));
        }

        return new Slot { Ref = function };
    }

    private sealed class ManagedMemory : JsObject
    {
        private JsArrayBuffer? _buffer;

        public ManagedMemory(JsObject prototype, ManagedWasmState owner, MemoryInst memory) : base(prototype)
        {
            Owner = owner;
            Memory = memory;
            memory.Grew = DetachBuffer;
        }

        public ManagedWasmState Owner { get; }
        public MemoryInst Memory { get; }

        public JsArrayBuffer Buffer => _buffer ??= JsArrayBuffer.Wrap(Owner.Realm.ArrayBufferPrototype, Memory.Data);

        // Both Memory.grow and the memory.grow instruction detach even on a zero-page growth.
        private void DetachBuffer()
        {
            _buffer?.Detach();
            _buffer = null;
        }
    }

    private sealed class ManagedTable(JsObject prototype, ManagedWasmState owner, TableInst table) : JsObject(prototype)
    {
        public ManagedWasmState Owner { get; } = owner;
        public TableInst Table { get; } = table;
    }
}
