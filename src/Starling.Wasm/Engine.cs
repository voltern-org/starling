// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Starling.Wasm;

public sealed class WasmStore : IDisposable
{
    readonly Dictionary<string, WasmInstance> modules = new(StringComparer.Ordinal);

    public void Dispose() { }

    public void Register(string name, WasmInstance instance) => modules[name] = instance;

    /// <summary>
    /// Makes <paramref name="functions"/> importable as the exports of a module named <paramref name="name"/>.
    /// A later registration of the same name replaces this one for modules instantiated after it.
    /// </summary>
    /// <exception cref="ArgumentException">Two functions have the same name.</exception>
    public void RegisterHost(string name, params ReadOnlySpan<WasmHostFunction> functions)
    {
        var types = new CompType[functions.Length];
        var funcTypes = new FuncType[functions.Length];
        var typeIndexes = new int[functions.Length];
        var exports = new ExportDesc[functions.Length];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < functions.Length; i++)
        {
            if (!names.Add(functions[i].Name))
            {
                throw new ArgumentException($"Host module {name} defines {functions[i].Name} twice.", nameof(functions));
            }

            funcTypes[i] = functions[i].Type;
            types[i] = new CompType { Kind = CompKind.Func, RecStart = i, Func = funcTypes[i] };
            typeIndexes[i] = i;
            exports[i] = new ExportDesc { Name = functions[i].Name, Kind = ExternalKind.Func, Index = i };
        }

        var image = new ModuleImage
        {
            Types = types,
            FuncTypes = funcTypes,
            DefinedFuncTypes = typeIndexes,
            Exports = exports,
            Edition = WasmEdition.Core30,
        };
        var funcs = new FuncObj[functions.Length];
        var instance = new WasmInstance(image, funcs, [], [], [], []);
        for (int i = 0; i < funcs.Length; i++)
        {
            funcs[i] = new HostFunc
            {
                Instance = instance,
                TypeIndex = i,
                Type = funcTypes[i],
                Callback = functions[i].Callback,
            };
        }

        modules[name] = instance;
    }

    public WasmModule Define(ReadOnlyMemory<byte> binary, WasmEdition edition = WasmEdition.Core10) =>
        new(this, Decoder.Decode(binary, edition));

    public WasmInstance Instantiate(ReadOnlyMemory<byte> binary, WasmEdition edition = WasmEdition.Core10) =>
        Define(binary, edition).Instantiate();

    object Resolve(ImportDesc import)
    {
        if (!modules.TryGetValue(import.Module, out var source) ||
            !source.Exports.TryGetValue(import.Name, out var export) || export.Kind != import.Kind)
        {
            throw new UnlinkableException("unknown import");
        }

        return export.Kind switch
        {
            ExternalKind.Func => source.Funcs[export.Index],
            ExternalKind.Table => source.Tables[export.Index],
            ExternalKind.Memory => source.Memories[export.Index],
            ExternalKind.Global => source.Globals[export.Index],
            ExternalKind.Tag => source.Tags[export.Index],
            _ => throw new UnlinkableException("unknown import"),
        };
    }

    // Script resolves imports in declaration order, including duplicate names with distinct getters.
    internal WasmInstance Link(ModuleImage image, object[]? imports = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (imports is not null && imports.Length != image.Imports.Length)
        {
            throw new UnlinkableException("wrong number of imports");
        }

        var funcs = new FuncObj[image.FuncTypes.Length];
        var globals = new GlobalInst[image.Globals.Length];
        var tables = new TableInst[image.TableTypes.Length];
        var memories = new MemoryInst[image.MemoryImports + image.DefinedMemories.Length];
        var tags = new TagObj[image.TagTypes.Length];
        int func = 0, tableIndex = 0, memoryIndex = 0, global = 0, tag = 0;

        for (int i = 0; i < image.Imports.Length; i++)
        {
            var import = image.Imports[i];
            var value = imports is null ? Resolve(import) : imports[i];
            switch (import.Kind)
            {
                case ExternalKind.Func when value is FuncObj imported:
                    bool funcMatch = image.Edition >= WasmEdition.Core30
                        ? WasmTypes.Canonical(imported.Instance.Module.Types, imported.TypeIndex, image.Types, import.TypeIndex)
                        : image.FuncTypes[func].Equals(imported.Type);
                    if (!funcMatch)
                    {
                        throw new UnlinkableException("incompatible import type");
                    }

                    funcs[func++] = imported;
                    break;
                case ExternalKind.Table when value is TableInst importedTable:
                    if (!WasmTypes.Equivalent(importedTable.Types, importedTable.ElemValue, image.Types, import.ElemValue) ||
                        importedTable.Index64 != import.Limits.Index64 ||
                        !Compatible(importedTable.Min, importedTable.Max, import.Limits))
                    {
                        throw new UnlinkableException("incompatible import type");
                    }

                    tables[tableIndex++] = importedTable;
                    break;
                case ExternalKind.Memory when value is MemoryInst importedMemory:
                    if (importedMemory.Index64 != import.Limits.Index64 ||
                        !Compatible(importedMemory.Min, importedMemory.Max, import.Limits))
                    {
                        throw new UnlinkableException("incompatible import type");
                    }

                    memories[memoryIndex++] = importedMemory;
                    break;
                case ExternalKind.Global when value is GlobalInst importedGlobal:
                    if (importedGlobal.Mutable != import.Global.Mutable ||
                        !(importedGlobal.Mutable
                            ? WasmTypes.Equivalent(importedGlobal.Types, importedGlobal.ValueType, image.Types, import.Global.Value)
                            : WasmTypes.Assignable(importedGlobal.Types, importedGlobal.ValueType, image.Types, import.Global.Value)))
                    {
                        throw new UnlinkableException("incompatible import type");
                    }

                    globals[global++] = importedGlobal;
                    break;
                case ExternalKind.Tag when value is TagObj importedTag:
                    if (!WasmTypes.Canonical(importedTag.Types, importedTag.TypeIndex, image.Types, import.TypeIndex))
                    {
                        throw new UnlinkableException("incompatible import type");
                    }

                    tags[tag++] = importedTag;
                    break;
                default:
                    throw new UnlinkableException("incompatible import type");
            }
        }

        for (int i = tag; i < tags.Length; i++)
        {
            int typeIndex = image.TagTypes[i];
            tags[i] = new TagObj
            {
                Type = typeIndex >= 0 && typeIndex < image.Types.Length && image.Types[typeIndex].Kind == CompKind.Func
                    ? image.Types[typeIndex].Func
                    : new FuncType(),
                TypeIndex = typeIndex,
                Types = image.Types,
            };
        }

        for (int i = 0; i < image.DefinedTables.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tableLimits = image.DefinedTables[i];
            var elems = TableInst.Allocate(tableLimits.Min);
            var bottom = WasmTypes.NullBottom(image.Types, image.DefinedTableValues[i]);
            Array.Fill(elems, new Slot { NullHeap = bottom });
            tables[tableIndex++] = new TableInst
            {
                Types = image.Types,
                Elems = elems,
                ElemType = image.DefinedTableTypes[i],
                ElemValue = image.DefinedTableValues[i],
                Min = tableLimits.Min,
                Max = tableLimits.Max,
                Index64 = tableLimits.Index64,
            };
        }

        for (int i = 0; i < image.DefinedMemories.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var memoryLimits = image.DefinedMemories[i];
            memories[memoryIndex++] = new MemoryInst
            {
                Data = Allocate(memoryLimits.Min),
                Min = memoryLimits.Min,
                Max = memoryLimits.Max,
                Index64 = memoryLimits.Index64,
            };
        }

        var instance = new WasmInstance(image, funcs, tables, memories, globals, tags);
        for (int i = image.FuncImports; i < funcs.Length; i++)
        {
            funcs[i] = new GuestFunc
            {
                Instance = instance,
                Index = i,
                Type = image.FuncTypes[i],
                TypeIndex = image.DefinedFuncTypes[i - image.FuncImports],
            };
        }

        for (int i = 0; i < image.DefinedGlobals.Length; i++)
        {
            var init = image.DefinedGlobals[i];
            globals[image.GlobalImports + i] = new GlobalInst
            {
                Types = image.Types,
                Type = init.Type.Type,
                Mutable = init.Type.Mutable,
                ValueType = init.Type.Value,
                Value = Eval(instance, init.Expr, cancellationToken),
            };
        }

        for (int i = 0; i < image.DefinedTableInits.Length; i++)
        {
            if (image.DefinedTableInits[i] is not Compiled init)
            {
                continue;
            }

            var fill = Eval(instance, init, cancellationToken);
            Array.Fill(tables[image.TableImports + i].Elems, fill);
        }

        var elemSlots = new Slot[image.Elements.Length][];
        var elemAt = new ulong[image.Elements.Length];
        for (int i = 0; i < image.Elements.Length; i++)
        {
            var segment = image.Elements[i];
            // Declarative segments only contribute to the ref.func set.
            if (segment.Mode == 2)
            {
                elemSlots[i] = [];
                continue;
            }
            elemSlots[i] = ResolveElems(instance, funcs, segment, cancellationToken);
            if (segment.Mode == 0)
            {
                elemAt[i] = Eval(instance, segment.Offset, cancellationToken).Lo;
            }
        }
        var dataAt = new ulong[image.Data.Length];
        for (int i = 0; i < image.Data.Length; i++)
        {
            if (image.Data[i].Mode == 0)
            {
                dataAt[i] = Eval(instance, image.Data[i].Offset, cancellationToken).Lo;
            }
        }

        if (image.Edition == WasmEdition.Core10)
        {
            // Core 1.0 rejects the instance before any segment is written.
            for (int i = 0; i < image.Elements.Length; i++)
            {
                var segment = image.Elements[i];
                if (segment.Mode != 0)
                {
                    continue;
                }

                if (!Fits((uint)elemAt[i], elemSlots[i].Length, tables[segment.Table].Elems.Length))
                {
                    SegmentBounds(image, memory: false);
                }
            }
            var memory = instance.Memory;
            if (memory is not null)
            {
                for (int i = 0; i < image.Data.Length; i++)
                {
                    if (image.Data[i].Mode != 0)
                    {
                        continue;
                    }

                    if (!Fits((uint)dataAt[i], image.Data[i].Bytes.Length, memory.Data.Length))
                    {
                        SegmentBounds(image, memory: true);
                    }
                }
            }
            WriteActive(image, tables, memory, elemSlots, elemAt, dataAt);
        }
        else
        {
            // Core 2.0 writes each segment before checking the next, so an
            // out-of-bounds segment leaves earlier writes on imported objects.
            for (int i = 0; i < image.Elements.Length; i++)
            {
                var segment = image.Elements[i];
                if (segment.Mode != 0)
                {
                    continue;
                }

                var items = tables[segment.Table].Elems;
                var slots = elemSlots[i];
                if (!FitsLong(elemAt[i], slots.Length, items.Length))
                {
                    SegmentBounds(image, memory: false);
                }

                for (int n = 0; n < slots.Length; n++)
                {
                    items[(int)(elemAt[i] + (uint)n)] = slots[n];
                }

                elemSlots[i] = [];
            }
            for (int i = 0; i < image.Data.Length; i++)
            {
                if (image.Data[i].Mode != 0)
                {
                    continue;
                }

                var bytes = image.Data[i].Bytes;
                var memory = memories[image.Data[i].Memory];
                if (!FitsLong(dataAt[i], bytes.Length, memory.Data.Length))
                {
                    SegmentBounds(image, memory: true);
                }

                if (bytes.Length > 0)
                {
                    bytes.CopyTo(memory.Data, (int)dataAt[i]);
                }
            }
        }
        var dataSegs = new byte[image.Data.Length][];
        for (int i = 0; i < image.Data.Length; i++)
        {
            dataSegs[i] = image.Edition >= WasmEdition.Core20 && image.Data[i].Mode == 0
                ? []
                : image.Data[i].Bytes;
        }

        instance.ElemSegs = elemSlots;
        instance.DataSegs = dataSegs;

        if (image.Start is int start)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var exec = new Exec(instance, cancellationToken, script: imports is not null) { Initializing = true };
            exec.Call(funcs[start]);
            exec.Run();
        }

        return instance;
    }

    static bool Compatible(ulong min, ulong? max, Limits required)
    {
        if (min < required.Min)
        {
            return false;
        }

        if (required.Max is not ulong need)
        {
            return true;
        }

        return max is ulong have && have <= need;
    }

    static bool Fits(uint offset, int length, int space) =>
        (ulong)offset + (ulong)length <= (ulong)space;

    static bool FitsLong(ulong offset, int length, int space) =>
        length <= space && offset <= (ulong)space - (ulong)length;

    static void WriteActive(ModuleImage image, TableInst[] tables, MemoryInst? memory, Slot[][] elemSlots, ulong[] elemAt, ulong[] dataAt)
    {
        for (int i = 0; i < image.Elements.Length; i++)
        {
            var segment = image.Elements[i];
            if (segment.Mode != 0)
            {
                continue;
            }

            var items = tables[segment.Table].Elems;
            var slots = elemSlots[i];
            for (int n = 0; n < slots.Length; n++)
            {
                items[(int)(elemAt[i] + (uint)n)] = slots[n];
            }
        }
        if (memory is null)
        {
            return;
        }

        for (int i = 0; i < image.Data.Length; i++)
        {
            if (image.Data[i].Mode != 0)
            {
                continue;
            }

            var bytes = image.Data[i].Bytes;
            if (bytes.Length > 0)
            {
                bytes.CopyTo(memory.Data, (int)dataAt[i]);
            }
        }
    }

    static void SegmentBounds(ModuleImage image, bool memory)
    {
        if (image.Edition != WasmEdition.Core10)
        {
            throw new TrapException(memory ? TrapCode.MemoryBounds : TrapCode.TableBounds, duringInit: true);
        }

        throw new UnlinkableException(memory ? "data segment does not fit" : "elements segment does not fit");
    }

    static Slot[] ResolveElems(WasmInstance instance, FuncObj[] funcs, ElementSegment segment, CancellationToken cancellationToken)
    {
        if (segment.Exprs.Length > 0)
        {
            var slots = new Slot[segment.Exprs.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = Eval(instance, segment.Exprs[i], cancellationToken);
            }

            return slots;
        }
        var indexed = new Slot[segment.Funcs.Length];
        for (int i = 0; i < indexed.Length; i++)
        {
            indexed[i] = new Slot { Ref = funcs[segment.Funcs[i]] };
        }

        return indexed;
    }

    internal static Slot Eval(WasmInstance instance, Compiled code, CancellationToken cancellationToken = default)
    {
        var exec = new Exec(instance, cancellationToken);
        exec.Enter(instance, code);
        exec.Run();
        return exec.PopSlot();
    }

    internal static byte[] Allocate(ulong pages)
    {
        if (pages == 0)
        {
            return [];
        }

        if (pages > (ulong)Array.MaxLength / 65536)
        {
            throw new UnlinkableException("out of memory");
        }

        try { return new byte[(int)(pages * 65536UL)]; }
        catch (OutOfMemoryException) { throw new UnlinkableException("out of memory"); }
    }
}

public sealed class WasmModule
{
    readonly WasmStore store;
    readonly ModuleImage image;

    internal WasmModule(WasmStore store, ModuleImage image)
    {
        this.store = store;
        this.image = image;
    }

    public WasmInstance Instantiate() => store.Link(image);
}

public sealed class WasmInstance
{
    internal readonly ModuleImage Module;
    internal readonly FuncObj[] Funcs;
    internal readonly TableInst[] Tables;
    internal readonly MemoryInst[] Memories;
    internal MemoryInst? Memory => Memories.Length > 0 ? Memories[0] : null;
    internal readonly GlobalInst[] Globals;
    internal readonly TagObj[] Tags;
    internal Slot[][] ElemSegs = [];
    internal byte[][] DataSegs = [];
    internal readonly Dictionary<string, ExportDesc> Exports = new(StringComparer.Ordinal);

    internal WasmInstance(ModuleImage module, FuncObj[] funcs, TableInst[] tables, MemoryInst[] memories, GlobalInst[] globals, TagObj[] tags)
    {
        Module = module;
        Funcs = funcs;
        Tables = tables;
        Memories = memories;
        Globals = globals;
        Tags = tags;
        foreach (var export in module.Exports)
        {
            Exports[export.Name] = export;
        }
    }

    public WasmValue[] Invoke(string name, params WasmValue[] args)
    {
        var function = GetFunction(name) ?? throw new InvalidOperationException($"unknown function export {name}");

        return function.Invoke(args);
    }

    /// <summary>The exported function <paramref name="name"/>, or null when the module exports no function of that name.</summary>
    public WasmFunction? GetFunction(string name) =>
        Exports.TryGetValue(name, out var export) && export.Kind == ExternalKind.Func
            ? new WasmFunction(this, Funcs[export.Index])
            : null;

    /// <summary>The exported memory <paramref name="name"/>, or null when the module exports no memory of that name.</summary>
    public WasmMemory? GetMemory(string name) =>
        Exports.TryGetValue(name, out var export) && export.Kind == ExternalKind.Memory
            ? new WasmMemory(Memories[export.Index])
            : null;

    internal static FuncObj HostFunction(ModuleImage image, int typeIndex, WasmHostCallback callback)
    {
        var signature = new ModuleImage { Types = image.Types, Edition = image.Edition };
        return new HostFunc
        {
            Instance = new WasmInstance(signature, [], [], [], [], []),
            Type = image.Types[typeIndex].Func,
            TypeIndex = typeIndex,
            Callback = callback,
            CatchWasmExceptions = true,
        };
    }

    internal WasmValue[] Invoke(FuncObj func, ReadOnlySpan<WasmValue> args, CancellationToken cancellationToken = default, bool script = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var type = func.Type;
        if (args.Length != type.Params.Length)
        {
            throw new InvalidOperationException("argument count");
        }

        var exec = new Exec(this, cancellationToken, script);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Type != WasmTypes.Concrete(type.Params[i]))
            {
                throw new InvalidOperationException("argument type");
            }

            exec.PushSlot(Arg(args[i]));
        }
        exec.Call(func);
        exec.Run();
        var results = new WasmValue[type.Results.Length];
        for (int i = results.Length - 1; i >= 0; i--)
        {
            results[i] = Box(type.Results[i], exec.PopSlot(), Module.Types);
        }

        return results;
    }

    public WasmValue GetGlobal(string name)
    {
        if (!Exports.TryGetValue(name, out var export) || export.Kind != ExternalKind.Global)
        {
            throw new InvalidOperationException($"unknown global export {name}");
        }

        var global = Globals[export.Index];
        return Box(global.ValueType, global.Value, Module.Types);
    }

    internal static Slot Arg(WasmValue value)
    {
        if (value.Type is ValType.FuncRef or ValType.ExternRef)
        {
            if (value.Null)
            {
                return new Slot
                {
                    NullHeap = value.Shape ?? (value.Type == ValType.ExternRef ? HeapKind.NoExtern : HeapKind.NoFunc),
                };
            }

            return new Slot { Lo = value.Bits, Ref = value.Ref ?? new ExternId(value.Bits) };
        }
        ulong bits = value.Bits;
        if (value.Type is ValType.I32 or ValType.F32)
        {
            bits &= 0xFFFF_FFFF;
        }

        return new Slot { Lo = bits, Hi = value.High };
    }

    internal static WasmValue Box(VTy type, Slot slot, IReadOnlyList<CompType>? defined = null)
    {
        var boxed = Box(WasmTypes.Concrete(type), slot);
        if (!type.IsRef)
        {
            return boxed;
        }

        var heap = type.Kind == StackType.Ref
            ? type.Ref.Heap
            : type.Kind == StackType.ExternRef ? HeapKind.Extern : HeapKind.Func;
        if (heap == HeapKind.Def && defined is not null &&
            (uint)type.Ref.Index < (uint)defined.Count)
        {
            heap = defined[type.Ref.Index].Kind switch
            {
                CompKind.Struct => HeapKind.Struct,
                CompKind.Array => HeapKind.Array,
                _ => HeapKind.Func,
            };
        }
        else if (heap == HeapKind.Def)
        {
            heap = HeapKind.Func;
        }

        return boxed with { Shape = heap };
    }

    internal static WasmValue Box(ValType type, Slot slot)
    {
        if (type is ValType.I32 or ValType.F32)
        {
            return new(type, slot.Lo & 0xFFFF_FFFF);
        }

        if (type == ValType.V128)
        {
            return new(type, slot.Lo, slot.Hi);
        }

        if (type is ValType.FuncRef or ValType.ExternRef)
        {
            if (slot.Ref is null)
            {
                return new(type, 0, Null: true);
            }

            if (slot.Ref is ExternId ext)
            {
                return new(type, ext.Id) { Ref = ext };
            }

            return new(type, 0) { Ref = slot.Ref };
        }
        return new(type, slot.Lo);
    }
}

abstract class FuncObj
{
    // For a host function, the synthetic instance that holds its type.
    public required WasmInstance Instance;
    public int TypeIndex;
    public required FuncType Type;
}

sealed class GuestFunc : FuncObj
{
    public int Index;
}

sealed class HostFunc : FuncObj
{
    public required WasmHostCallback Callback;
    // Public plugin callbacks propagate exceptions to their caller, including nested wasm calls.
    public bool CatchWasmExceptions;
}

sealed class TagObj
{
    public required FuncType Type;
    public int TypeIndex;
    public CompType[] Types = [];
}

sealed class ExnObj(TagObj tag, Slot[] args)
{
    public TagObj Tag { get; } = tag;
    public Slot[] Args { get; } = args;
}

sealed class GlobalInst
{
    public CompType[] Types = [];
    public ValType Type;
    public bool Mutable;
    public VTy ValueType;
    public Slot Value;
}

sealed class TableInst
{
    public CompType[] Types = [];
    public required Slot[] Elems;
    public ValType ElemType;
    public VTy ElemValue;
    public ulong Min;
    public ulong? Max;
    public bool Index64;

    public static Slot[] Allocate(ulong size)
    {
        // Use the same byte limit as linear memory. Each element holds a complete slot.
        if (size > (ulong)(Array.MaxLength / Unsafe.SizeOf<Slot>()))
        {
            throw new UnlinkableException("out of memory");
        }

        try
        {
            return new Slot[(int)size];
        }
        catch (OutOfMemoryException)
        {
            throw new UnlinkableException("out of memory");
        }
    }

    public bool TryGrow(ulong delta, Slot value, out ulong previous)
    {
        previous = (ulong)Elems.Length;
        if (delta == 0)
        {
            return true;
        }

        ulong size = previous + delta;
        if (size < previous || Max is ulong max && size > max)
        {
            return false;
        }

        Slot[] grown;
        try
        {
            grown = Allocate(size);
        }
        catch (UnlinkableException)
        {
            return false;
        }

        Elems.CopyTo(grown, 0);
        grown.AsSpan(Elems.Length).Fill(value);
        Elems = grown;
        Min = size;
        return true;
    }
}

sealed class MemoryInst
{
    public required byte[] Data;
    public ulong Min;
    public ulong? Max;
    public bool Index64;
    public ulong Pages => (ulong)Data.Length / 65536;
    public Action? Grew { get; set; }

    public bool TryGrow(ulong delta, out ulong previous)
    {
        previous = Pages;
        if (delta != 0)
        {
            ulong pages = previous + delta;
            ulong cap = Index64 ? 1UL << 48 : 65536;
            if (pages < previous || pages > cap || Max is ulong max && pages > max)
            {
                return false;
            }

            byte[] next;
            try
            {
                next = WasmStore.Allocate(pages);
            }
            catch (UnlinkableException)
            {
                return false;
            }

            Data.CopyTo(next, 0);
            Data = next;
            Min = pages;
        }

        // JavaScript also detaches the old buffer after a successful grow by zero.
        Grew?.Invoke();
        return true;
    }
}

sealed partial class Exec(WasmInstance entry, CancellationToken cancellationToken = default, bool script = false)
{
    // A frame costs 32 units plus 8 for each local. Frames live on the heap, so this
    // bounds the memory that guest recursion can take, not the CLR stack.
    // Script can re-enter a different realm. Charge every suspended caller to the same
    // thread until its callback returns. Standalone plugin calls keep their own limit.
    [ThreadStatic]
    static int suspendedCost;

    readonly int callBudget = script ? 4 * 1024 * 1024 - suspendedCost : 512 * 1024;
    const ulong CanonF32 = 0x7FC0_0000;
    const ulong CanonF64 = 0x7FF8_0000_0000_0000;

    readonly List<Frame> frames = new();
    Slot[] stack = new Slot[64];
    int sp;
    int fp = -1;
    int pc;
    int used;
    public bool Initializing;

    public void Push(ulong value) => PushSlot(new Slot(value));

    public ulong Pop() => PopSlot().Lo;

    public void PushSlot(Slot value)
    {
        if (sp == stack.Length)
        {
            Array.Resize(ref stack, stack.Length * 2);
        }

        stack[sp++] = value;
    }

    public Slot PopSlot() => stack[--sp];

    public void Enter(WasmInstance instance, Compiled code)
    {
        fp = 0;
        frames.Add(new Frame
        {
            Inst = instance,
            Code = code.Code,
            Branches = code.Branches,
            Handlers = code.Handlers,
            Locals = [],
            SpBase = 0,
            Cost = 0,
        });
        pc = 0;
    }

    // Runs a host function in place: it takes its arguments from the stack and leaves its results there.
    void CallHost(HostFunc func, bool tail = false)
    {
        // A callback can re-enter the interpreter on the same native stack.
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new ExhaustionException();
        }

        var type = func.Type;
        var arguments = new WasmValue[type.Params.Length];
        for (int i = arguments.Length - 1; i >= 0; i--)
        {
            arguments[i] = WasmInstance.Box(WasmTypes.Concrete(type.Params[i]), PopSlot());
        }

        var results = new WasmValue[type.Results.Length];
        var caller = fp >= 0 ? frames[fp].Inst : entry;
        if (tail)
        {
            // A tail call also removes the caller's exception handlers.
            Return(frames[fp], 0);
        }

        cancellationToken.ThrowIfCancellationRequested();
        int previousCost = suspendedCost;
        try
        {
            if (func.CatchWasmExceptions)
            {
                suspendedCost += used;
            }

            func.Callback(caller, arguments, results);
        }
        catch (UncaughtException ex) when (func.CatchWasmExceptions && ex.Exn is not null)
        {
            Raise(ex.Exn);
            return;
        }
        finally
        {
            suspendedCost = previousCost;
        }

        for (int i = 0; i < results.Length; i++)
        {
            if (results[i].Type != WasmTypes.Concrete(type.Results[i]))
            {
                throw new InvalidOperationException(
                    $"A host function set result {i} to {results[i].Type}; its type declares {WasmTypes.Concrete(type.Results[i])}.");
            }

            PushSlot(WasmInstance.Arg(results[i]));
        }
    }

    public void Call(FuncObj func)
    {
        if (func is HostFunc host)
        {
            CallHost(host);
            return;
        }

        var guest = (GuestFunc)func;
        var module = func.Instance.Module;
        var body = module.Bodies[guest.Index - module.FuncImports];
        int cost = body.Locals * 8 + 32;
        if (cost > callBudget - used)
        {
            throw new ExhaustionException();
        }

        var locals = new Slot[body.Locals];
        StampLocals(locals, body);
        for (int i = body.Params - 1; i >= 0; i--)
        {
            locals[i] = PopSlot();
        }

        used += cost;
        var frame = new Frame
        {
            Inst = func.Instance,
            Code = body.Code,
            Branches = body.Branches,
            Handlers = body.Handlers,
            Locals = locals,
            SpBase = sp,
            ReturnPc = pc,
            Cost = cost,
        };
        fp++;
        if (fp == frames.Count)
        {
            frames.Add(frame);
        }
        else
        {
            frames[fp] = frame;
        }

        pc = 0;
    }

    public void Run()
    {
        while (fp >= 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = frames[fp];
            var ins = frame.Code[pc];
            pc++;
            switch (ins.Op)
            {
                case Op.Unreachable:
                    Trap(TrapCode.Unreachable);
                    break;
                case Op.Jump:
                    pc = ins.A;
                    break;
                case Op.If:
                    if (PopU32() == 0)
                    {
                        pc = ins.A;
                    }

                    break;
                case Op.Br:
                    Branch(frame, ins.A, ins.B, ins.D);
                    break;
                case Op.BrIf:
                    if (PopU32() != 0)
                    {
                        Branch(frame, ins.A, ins.B, ins.D);
                    }

                    break;
                case Op.BrTable:
                    uint index = PopU32();
                    int slot = index >= (uint)ins.B ? ins.B : (int)index;
                    var branch = frame.Branches[ins.A + slot];
                    Branch(frame, branch.Pc, branch.Arity, branch.Height);
                    break;
                case Op.Return:
                    Return(frame, ins.A);
                    break;
                case Op.Call:
                    Call(frame.Inst.Funcs[ins.A]);
                    break;
                case Op.CallIndirect:
                    Indirect(frame, ins.A, ins.B, tail: false);
                    break;
                case 0x12:
                    Tail(frame, frame.Inst.Funcs[ins.A]);
                    break;
                case 0x13:
                    Indirect(frame, ins.A, ins.B, tail: true);
                    break;
                case 0x14:
                    InvokeRef(frame, ins.A, tail: false);
                    break;
                case 0x15:
                    InvokeRef(frame, ins.A, tail: true);
                    break;
                case 0x08:
                    ThrowTag(frame, ins.A);
                    break;
                case 0x0A:
                    ThrowRef();
                    break;
                case Op.Drop:
                    PopSlot();
                    break;
                case Op.Select:
                    uint cond = PopU32();
                    var right = PopSlot();
                    var left = PopSlot();
                    PushSlot(cond != 0 ? left : right);
                    break;
                case Op.LocalGet:
                    PushSlot(frame.Locals[ins.A]);
                    break;
                case Op.LocalSet:
                    frame.Locals[ins.A] = PopSlot();
                    break;
                case Op.LocalTee:
                    frame.Locals[ins.A] = stack[sp - 1];
                    break;
                case Op.GlobalGet:
                    PushSlot(frame.Inst.Globals[ins.A].Value);
                    break;
                case Op.GlobalSet:
                    frame.Inst.Globals[ins.A].Value = PopSlot();
                    break;
                case 0x25:
                    TableGet(frame, ins.A);
                    break;
                case 0x26:
                    TableSet(frame, ins.A);
                    break;
                case 0xC0:
                    Push((uint)(sbyte)(byte)PopU32());
                    break;
                case 0xC1:
                    Push((uint)(short)(ushort)PopU32());
                    break;
                case 0xC2:
                    Push((ulong)(sbyte)(byte)Pop());
                    break;
                case 0xC3:
                    Push((ulong)(short)(ushort)Pop());
                    break;
                case 0xC4:
                    Push((ulong)unchecked((int)PopU32()));
                    break;
                case 0xD0:
                    PushSlot(new Slot { NullHeap = (HeapKind)ins.A });
                    break;
                case 0xFB:
                    if ((ins.Imm & (1UL << 63)) != 0)
                    {
                        CastBranch(frame, ins);
                    }
                    else
                    {
                        GcOp(frame, ins);
                    }

                    break;
                case 0xD1:
                    Push(PopSlot().Ref is null ? 1u : 0u);
                    break;
                case 0xD2:
                    PushSlot(new Slot { Ref = frame.Inst.Funcs[ins.A] });
                    break;
                case 0xD3:
                    var eqRight = PopSlot();
                    var eqLeft = PopSlot();
                    Push(RefEqual(eqLeft, eqRight) ? 1u : 0u);
                    break;
                case 0xD4:
                    var nonNull = PopSlot();
                    if (nonNull.Ref is null)
                    {
                        Trap(TrapCode.NullReference);
                    }

                    PushSlot(nonNull);
                    break;
                case 0xD5:
                    var onNull = PopSlot();
                    if (onNull.Ref is null)
                    {
                        Branch(frame, ins.A, ins.B, ins.D);
                    }
                    else
                    {
                        PushSlot(onNull);
                    }

                    break;
                case 0xD6:
                    var onNonNull = PopSlot();
                    if (onNonNull.Ref is not null)
                    {
                        PushSlot(onNonNull);
                        Branch(frame, ins.A, ins.B, ins.D);
                    }
                    break;
                case 0xFC:
                    Prefix(frame, ins);
                    break;
                case 0xFD:
                    Simd(frame, ins);
                    break;
                case >= 0x28 and <= 0x35:
                    Load(frame, ins);
                    break;
                case >= 0x36 and <= 0x3E:
                    Store(frame, ins);
                    break;
                case 0x3F:
                    Push(frame.Inst.Memories[ins.A].Pages);
                    break;
                case 0x40:
                    Grow(frame.Inst.Memories[ins.A]);
                    break;
                case 0x41 or 0x42 or 0x43 or 0x44:
                    Push(ins.Imm);
                    break;
                default:
                    Numeric(ins.Op);
                    break;
            }
        }
    }

    void Indirect(Frame frame, int typeIndex, int tableIndex, bool tail)
    {
        var table = frame.Inst.Tables[tableIndex];
        ulong index = table.Index64 ? Pop() : PopU32();
        if (index >= (ulong)table.Elems.Length)
        {
            Trap(TrapCode.TableBounds);
        }

        if (table.Elems[(int)index].Ref is not FuncObj func)
        {
            Trap(TrapCode.UninitializedElement);
            return;
        }
        if (!CallTypeOk(frame, typeIndex, func))
        {
            Trap(TrapCode.IndirectCallTypeMismatch);
        }

        if (tail)
        {
            Tail(frame, func);
        }
        else
        {
            Call(func);
        }
    }

    void InvokeRef(Frame frame, int typeIndex, bool tail)
    {
        var slot = PopSlot();
        if (slot.Ref is not FuncObj func)
        {
            Trap(slot.Ref is null ? TrapCode.NullReference : TrapCode.IndirectCallTypeMismatch);
            return;
        }
        if (!CallTypeOk(frame, typeIndex, func))
        {
            Trap(TrapCode.IndirectCallTypeMismatch);
        }

        if (tail)
        {
            Tail(frame, func);
        }
        else
        {
            Call(func);
        }
    }

    static bool CallTypeOk(Frame frame, int typeIndex, FuncObj func)
    {
        var comp = frame.Inst.Module.Types[typeIndex];
        var expect = comp.Kind == CompKind.Func ? comp.Func : new FuncType();
        if (frame.Inst.Module.Edition < WasmEdition.Core30)
        {
            return expect.Equals(func.Type);
        }

        return WasmTypes.Canonical(func.Instance.Module.Types, func.TypeIndex, frame.Inst.Module.Types, typeIndex);
    }

    static bool RefEqual(Slot left, Slot right)
    {
        if (left.Ref is null || right.Ref is null)
        {
            return left.Ref is null && right.Ref is null;
        }

        if (left.Ref is I31Obj leftI31 && right.Ref is I31Obj rightI31)
        {
            return leftI31.Value == rightI31.Value;
        }

        return ReferenceEquals(left.Ref, right.Ref);
    }

    void Tail(Frame frame, FuncObj func)
    {
        if (func is HostFunc host)
        {
            CallHost(host, tail: true);
            return;
        }

        var guest = (GuestFunc)func;
        var module = func.Instance.Module;
        var body = module.Bodies[guest.Index - module.FuncImports];
        int cost = body.Locals * 8 + 32;
        used -= frame.Cost;
        if (cost > callBudget - used)
        {
            throw new ExhaustionException();
        }

        var locals = new Slot[body.Locals];
        StampLocals(locals, body);
        for (int i = body.Params - 1; i >= 0; i--)
        {
            locals[i] = PopSlot();
        }

        used += cost;
        sp = frame.SpBase;
        frames[fp] = new Frame
        {
            Inst = func.Instance,
            Code = body.Code,
            Branches = body.Branches,
            Handlers = body.Handlers,
            Locals = locals,
            SpBase = frame.SpBase,
            ReturnPc = frame.ReturnPc,
            Cost = cost,
        };
        pc = 0;
    }

    static void StampLocals(Slot[] locals, Compiled body)
    {
        var nulls = body.LocalNulls;
        for (int i = body.Params; i < nulls.Length && i < locals.Length; i++)
        {
            locals[i].NullHeap = nulls[i];
        }
    }

    void ThrowTag(Frame frame, int tagIndex)
    {
        var tag = frame.Inst.Tags[tagIndex];
        int count = tag.Type.Params.Length;
        var args = new Slot[count];
        for (int i = count - 1; i >= 0; i--)
        {
            args[i] = PopSlot();
        }

        Raise(new ExnObj(tag, args));
    }

    void ThrowRef()
    {
        if (PopSlot().Ref is not ExnObj exn)
        {
            Trap(TrapCode.NullReference);
            return;
        }
        Raise(exn);
    }

    // Handlers are half-open instruction ranges. The saved return pc points
    // just past a call, so the call itself is the site that must sit in the range.
    void Raise(ExnObj exn)
    {
        while (fp >= 0)
        {
            var frame = frames[fp];
            int site = pc - 1;
            for (int h = frame.Handlers.Length - 1; h >= 0; h--)
            {
                var region = frame.Handlers[h];
                if (site < region.Start || site >= region.End)
                {
                    continue;
                }

                foreach (var clause in region.Catches)
                {
                    if (clause.Kind < 2 && !ReferenceEquals(frame.Inst.Tags[clause.Tag], exn.Tag))
                    {
                        continue;
                    }

                    var branch = frame.Branches[clause.Branch];
                    sp = frame.SpBase + branch.Height;
                    if (clause.Kind != 2)
                    {
                        if (clause.Kind != 3)
                        {
                            foreach (var arg in exn.Args)
                            {
                                PushSlot(arg);
                            }
                        }

                        if (clause.Kind is 1 or 3)
                        {
                            PushSlot(new Slot { Ref = exn });
                        }
                    }
                    pc = branch.Pc;
                    return;
                }
            }
            used -= frame.Cost;
            int back = frame.ReturnPc;
            sp = frame.SpBase;
            fp--;
            if (fp >= 0)
            {
                pc = back;
            }
        }
        throw new UncaughtException(exn);
    }

    void Branch(Frame frame, int target, int arity, int height)
    {
        var saved = new Slot[arity];
        for (int i = arity - 1; i >= 0; i--)
        {
            saved[i] = PopSlot();
        }

        sp = frame.SpBase + height;
        for (int i = 0; i < arity; i++)
        {
            PushSlot(saved[i]);
        }

        pc = target;
    }

    void Return(Frame frame, int arity)
    {
        var saved = new Slot[arity];
        for (int i = arity - 1; i >= 0; i--)
        {
            saved[i] = PopSlot();
        }

        used -= frame.Cost;
        int back = frame.ReturnPc;
        sp = frame.SpBase;
        for (int i = 0; i < arity; i++)
        {
            PushSlot(saved[i]);
        }

        fp--;
        if (fp >= 0)
        {
            pc = back;
        }
    }

    void Load(Frame frame, Instr ins)
    {
        int size = ins.Op switch
        {
            0x29 or 0x2B or 0x37 => 8,
            0x28 or 0x2A or 0x34 or 0x35 => 4,
            0x2E or 0x2F or 0x32 or 0x33 => 2,
            _ => 1,
        };
        var data = frame.Inst.Memories[ins.A].Data;
        int addr = MemAddress(frame, ins.A, ins.Imm, size);
        Push(ins.Op switch
        {
            0x28 => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(addr)),
            0x29 => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(addr)),
            0x2A => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(addr)),
            0x2B => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(addr)),
            0x2C => unchecked((uint)(sbyte)data[addr]),
            0x2D => data[addr],
            0x2E => unchecked((uint)BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(addr))),
            0x2F => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(addr)),
            0x30 => unchecked((ulong)(sbyte)data[addr]),
            0x31 => data[addr],
            0x32 => unchecked((ulong)BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(addr))),
            0x33 => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(addr)),
            0x34 => unchecked((ulong)BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(addr))),
            0x35 => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(addr)),
            _ => 0,
        });
    }

    void Store(Frame frame, Instr ins)
    {
        ulong value = Pop();
        int size = ins.Op switch
        {
            0x37 or 0x39 => 8,
            0x36 or 0x38 or 0x3E => 4,
            0x3B or 0x3D => 2,
            _ => 1,
        };
        var data = frame.Inst.Memories[ins.A].Data;
        int addr = MemAddress(frame, ins.A, ins.Imm, size);
        switch (ins.Op)
        {
            case 0x36 or 0x38: BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(addr), (uint)value); break;
            case 0x37 or 0x39: BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(addr), value); break;
            case 0x3A or 0x3C: data[addr] = (byte)value; break;
            case 0x3B or 0x3D: BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(addr), (ushort)value); break;
            case 0x3E: BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(addr), (uint)value); break;
        }
    }

    int MemAddress(Frame frame, int index, ulong offset, int size)
    {
        var memory = frame.Inst.Memories[index];
        ulong baseAddr = memory.Index64 ? Pop() : PopU32();
        ulong start = baseAddr + offset;
        ulong end = start + (ulong)size;
        if (start < baseAddr || end < start || end > (ulong)memory.Data.Length)
        {
            Trap(TrapCode.MemoryBounds);
        }

        return (int)start;
    }

    void Grow(MemoryInst memory)
    {
        ulong delta = memory.Index64 ? Pop() : PopU32();
        ulong fail = memory.Index64 ? ulong.MaxValue : uint.MaxValue;
        Push(memory.TryGrow(delta, out ulong previous) ? previous : fail);
    }

    void Numeric(byte op)
    {
        switch (op)
        {
            case 0x45: Push(PopU32() == 0 ? 1u : 0u); return;
            case 0x46: { uint b = PopU32(), a = PopU32(); Push(a == b ? 1u : 0u); return; }
            case 0x47: { uint b = PopU32(), a = PopU32(); Push(a != b ? 1u : 0u); return; }
            case 0x48: { int b = PopI32(), a = PopI32(); Push(a < b ? 1u : 0u); return; }
            case 0x49: { uint b = PopU32(), a = PopU32(); Push(a < b ? 1u : 0u); return; }
            case 0x4A: { int b = PopI32(), a = PopI32(); Push(a > b ? 1u : 0u); return; }
            case 0x4B: { uint b = PopU32(), a = PopU32(); Push(a > b ? 1u : 0u); return; }
            case 0x4C: { int b = PopI32(), a = PopI32(); Push(a <= b ? 1u : 0u); return; }
            case 0x4D: { uint b = PopU32(), a = PopU32(); Push(a <= b ? 1u : 0u); return; }
            case 0x4E: { int b = PopI32(), a = PopI32(); Push(a >= b ? 1u : 0u); return; }
            case 0x4F: { uint b = PopU32(), a = PopU32(); Push(a >= b ? 1u : 0u); return; }
            case 0x50: Push(Pop() == 0 ? 1u : 0u); return;
            case 0x51: { ulong b = Pop(), a = Pop(); Push(a == b ? 1u : 0u); return; }
            case 0x52: { ulong b = Pop(), a = Pop(); Push(a != b ? 1u : 0u); return; }
            case 0x53: { long b = PopI64(), a = PopI64(); Push(a < b ? 1u : 0u); return; }
            case 0x54: { ulong b = Pop(), a = Pop(); Push(a < b ? 1u : 0u); return; }
            case 0x55: { long b = PopI64(), a = PopI64(); Push(a > b ? 1u : 0u); return; }
            case 0x56: { ulong b = Pop(), a = Pop(); Push(a > b ? 1u : 0u); return; }
            case 0x57: { long b = PopI64(), a = PopI64(); Push(a <= b ? 1u : 0u); return; }
            case 0x58: { ulong b = Pop(), a = Pop(); Push(a <= b ? 1u : 0u); return; }
            case 0x59: { long b = PopI64(), a = PopI64(); Push(a >= b ? 1u : 0u); return; }
            case 0x5A: { ulong b = Pop(), a = Pop(); Push(a >= b ? 1u : 0u); return; }
            case 0x5B: { float b = PopF32(), a = PopF32(); Push(a == b ? 1u : 0u); return; }
            case 0x5C: { float b = PopF32(), a = PopF32(); Push(a != b ? 1u : 0u); return; }
            case 0x5D: { float b = PopF32(), a = PopF32(); Push(a < b ? 1u : 0u); return; }
            case 0x5E: { float b = PopF32(), a = PopF32(); Push(a > b ? 1u : 0u); return; }
            case 0x5F: { float b = PopF32(), a = PopF32(); Push(a <= b ? 1u : 0u); return; }
            case 0x60: { float b = PopF32(), a = PopF32(); Push(a >= b ? 1u : 0u); return; }
            case 0x61: { double b = PopF64(), a = PopF64(); Push(a == b ? 1u : 0u); return; }
            case 0x62: { double b = PopF64(), a = PopF64(); Push(a != b ? 1u : 0u); return; }
            case 0x63: { double b = PopF64(), a = PopF64(); Push(a < b ? 1u : 0u); return; }
            case 0x64: { double b = PopF64(), a = PopF64(); Push(a > b ? 1u : 0u); return; }
            case 0x65: { double b = PopF64(), a = PopF64(); Push(a <= b ? 1u : 0u); return; }
            case 0x66: { double b = PopF64(), a = PopF64(); Push(a >= b ? 1u : 0u); return; }
            case 0x67: Push((uint)BitOperations.LeadingZeroCount(PopU32())); return;
            case 0x68: Push((uint)BitOperations.TrailingZeroCount(PopU32())); return;
            case 0x69: Push((uint)BitOperations.PopCount(PopU32())); return;
            case 0x6A: { uint b = PopU32(), a = PopU32(); Push(unchecked(a + b)); return; }
            case 0x6B: { uint b = PopU32(), a = PopU32(); Push(unchecked(a - b)); return; }
            case 0x6C: { uint b = PopU32(), a = PopU32(); Push(unchecked(a * b)); return; }
            case 0x6D: { int b = PopI32(), a = PopI32(); Push(unchecked((uint)DivS(a, b))); return; }
            case 0x6E: { uint b = PopU32(), a = PopU32(); Push(DivU(a, b)); return; }
            case 0x6F: { int b = PopI32(), a = PopI32(); Push(unchecked((uint)RemS(a, b))); return; }
            case 0x70: { uint b = PopU32(), a = PopU32(); Push(RemU(a, b)); return; }
            case 0x71: { uint b = PopU32(), a = PopU32(); Push(a & b); return; }
            case 0x72: { uint b = PopU32(), a = PopU32(); Push(a | b); return; }
            case 0x73: { uint b = PopU32(), a = PopU32(); Push(a ^ b); return; }
            case 0x74: { uint b = PopU32(), a = PopU32(); Push(a << (int)b); return; }
            case 0x75: { int b = PopI32(), a = PopI32(); Push(unchecked((uint)(a >> b))); return; }
            case 0x76: { uint b = PopU32(), a = PopU32(); Push(a >> (int)b); return; }
            case 0x77: { uint b = PopU32(), a = PopU32(); Push(BitOperations.RotateLeft(a, (int)b)); return; }
            case 0x78: { uint b = PopU32(), a = PopU32(); Push(BitOperations.RotateRight(a, (int)b)); return; }
            case 0x79: Push((ulong)BitOperations.LeadingZeroCount(Pop())); return;
            case 0x7A: Push((ulong)BitOperations.TrailingZeroCount(Pop())); return;
            case 0x7B: Push((ulong)BitOperations.PopCount(Pop())); return;
            case 0x7C: { ulong b = Pop(), a = Pop(); Push(unchecked(a + b)); return; }
            case 0x7D: { ulong b = Pop(), a = Pop(); Push(unchecked(a - b)); return; }
            case 0x7E: { ulong b = Pop(), a = Pop(); Push(unchecked(a * b)); return; }
            case 0x7F: { long b = PopI64(), a = PopI64(); Push(unchecked((ulong)DivS(a, b))); return; }
            case 0x80: { ulong b = Pop(), a = Pop(); Push(DivU(a, b)); return; }
            case 0x81: { long b = PopI64(), a = PopI64(); Push(unchecked((ulong)RemS(a, b))); return; }
            case 0x82: { ulong b = Pop(), a = Pop(); Push(RemU(a, b)); return; }
            case 0x83: { ulong b = Pop(), a = Pop(); Push(a & b); return; }
            case 0x84: { ulong b = Pop(), a = Pop(); Push(a | b); return; }
            case 0x85: { ulong b = Pop(), a = Pop(); Push(a ^ b); return; }
            case 0x86: { ulong b = Pop(), a = Pop(); Push(a << (int)b); return; }
            case 0x87: { long b = PopI64(), a = PopI64(); Push(unchecked((ulong)(a >> (int)b))); return; }
            case 0x88: { ulong b = Pop(), a = Pop(); Push(a >> (int)b); return; }
            case 0x89: { ulong b = Pop(), a = Pop(); Push(BitOperations.RotateLeft(a, (int)b)); return; }
            case 0x8A: { ulong b = Pop(), a = Pop(); Push(BitOperations.RotateRight(a, (int)b)); return; }
            case 0x8B: Push(Pop() & 0x7FFF_FFFF); return;
            case 0x8C: Push(Pop() ^ 0x8000_0000); return;
            case 0x8D: Push(RoundF32(Pop(), MathF.Ceiling)); return;
            case 0x8E: Push(RoundF32(Pop(), MathF.Floor)); return;
            case 0x8F: Push(RoundF32(Pop(), MathF.Truncate)); return;
            case 0x90: Push(RoundF32(Pop(), static v => MathF.Round(v, MidpointRounding.ToEven))); return;
            case 0x91: Push(SqrtF32(Pop())); return;
            case 0x92: F32Bin(static (a, b) => a + b); return;
            case 0x93: F32Bin(static (a, b) => a - b); return;
            case 0x94: F32Bin(static (a, b) => a * b); return;
            case 0x95: F32Bin(static (a, b) => a / b); return;
            case 0x96: Push(MinF32(Pop(), Pop())); return;
            case 0x97: Push(MaxF32(Pop(), Pop())); return;
            case 0x98: { ulong b = Pop(), a = Pop(); Push((a & 0x7FFF_FFFF) | (b & 0x8000_0000)); return; }
            case 0x99: Push(Pop() & 0x7FFF_FFFF_FFFF_FFFF); return;
            case 0x9A: Push(Pop() ^ 0x8000_0000_0000_0000); return;
            case 0x9B: Push(RoundF64(Pop(), Math.Ceiling)); return;
            case 0x9C: Push(RoundF64(Pop(), Math.Floor)); return;
            case 0x9D: Push(RoundF64(Pop(), Math.Truncate)); return;
            case 0x9E: Push(RoundF64(Pop(), static v => Math.Round(v, MidpointRounding.ToEven))); return;
            case 0x9F: Push(SqrtF64(Pop())); return;
            case 0xA0: F64Bin(static (a, b) => a + b); return;
            case 0xA1: F64Bin(static (a, b) => a - b); return;
            case 0xA2: F64Bin(static (a, b) => a * b); return;
            case 0xA3: F64Bin(static (a, b) => a / b); return;
            case 0xA4: Push(MinF64(Pop(), Pop())); return;
            case 0xA5: Push(MaxF64(Pop(), Pop())); return;
            case 0xA6: { ulong b = Pop(), a = Pop(); Push((a & 0x7FFF_FFFF_FFFF_FFFF) | (b & 0x8000_0000_0000_0000)); return; }
            case 0xA7: Push(Pop() & 0xFFFF_FFFF); return;
            case 0xA8: Push(TruncI32S(PopF32())); return;
            case 0xA9: Push(TruncI32U(PopF32())); return;
            case 0xAA: Push(TruncI32S(PopF64())); return;
            case 0xAB: Push(TruncI32U(PopF64())); return;
            case 0xAC: Push(unchecked((ulong)PopI32())); return;
            case 0xAD: Push(Pop() & 0xFFFF_FFFF); return;
            case 0xAE: Push(TruncI64S(PopF32())); return;
            case 0xAF: Push(TruncI64U(PopF32())); return;
            case 0xB0: Push(TruncI64S(PopF64())); return;
            case 0xB1: Push(TruncI64U(PopF64())); return;
            case 0xB2: PushF32(PopI32()); return;
            case 0xB3: PushF32(PopU32()); return;
            case 0xB4: PushF32(PopI64()); return;
            case 0xB5: PushF32(Pop()); return;
            case 0xB6: Demote(); return;
            case 0xB7: PushF64(PopI32()); return;
            case 0xB8: PushF64(PopU32()); return;
            case 0xB9: PushF64(PopI64()); return;
            case 0xBA: PushF64(Pop()); return;
            case 0xBB: Promote(); return;
            case 0xBC or 0xBD or 0xBE or 0xBF: return;
            default: throw new InvalidOperationException($"bad opcode 0x{op:X2}");
        }
    }

    void F32Bin(Func<float, float, float> op)
    {
        float b = PopF32(), a = PopF32();
        float value = op(a, b);
        Push(float.IsNaN(value) ? CanonF32 : BitConverter.SingleToUInt32Bits(value));
    }

    void F64Bin(Func<double, double, double> op)
    {
        double b = PopF64(), a = PopF64();
        double value = op(a, b);
        Push(double.IsNaN(value) ? CanonF64 : BitConverter.DoubleToUInt64Bits(value));
    }

    static ulong MinF32(ulong bBits, ulong aBits)
    {
        float a = BitConverter.UInt32BitsToSingle((uint)aBits);
        float b = BitConverter.UInt32BitsToSingle((uint)bBits);
        if (float.IsNaN(a) || float.IsNaN(b))
        {
            return CanonF32;
        }

        if (a == 0 && b == 0)
        {
            return (aBits | bBits) & 0x8000_0000;
        }

        return (a < b ? aBits : bBits) & 0xFFFF_FFFF;
    }

    static ulong MaxF32(ulong bBits, ulong aBits)
    {
        float a = BitConverter.UInt32BitsToSingle((uint)aBits);
        float b = BitConverter.UInt32BitsToSingle((uint)bBits);
        if (float.IsNaN(a) || float.IsNaN(b))
        {
            return CanonF32;
        }

        if (a == 0 && b == 0)
        {
            return (aBits & bBits) & 0x8000_0000;
        }

        return (a > b ? aBits : bBits) & 0xFFFF_FFFF;
    }

    static ulong MinF64(ulong bBits, ulong aBits)
    {
        double a = BitConverter.UInt64BitsToDouble(aBits);
        double b = BitConverter.UInt64BitsToDouble(bBits);
        if (double.IsNaN(a) || double.IsNaN(b))
        {
            return CanonF64;
        }

        if (a == 0 && b == 0)
        {
            return (aBits | bBits) & 0x8000_0000_0000_0000;
        }

        return a < b ? aBits : bBits;
    }

    static ulong MaxF64(ulong bBits, ulong aBits)
    {
        double a = BitConverter.UInt64BitsToDouble(aBits);
        double b = BitConverter.UInt64BitsToDouble(bBits);
        if (double.IsNaN(a) || double.IsNaN(b))
        {
            return CanonF64;
        }

        if (a == 0 && b == 0)
        {
            return (aBits & bBits) & 0x8000_0000_0000_0000;
        }

        return a > b ? aBits : bBits;
    }

    static ulong RoundF32(ulong bits, Func<float, float> round)
    {
        float value = BitConverter.UInt32BitsToSingle((uint)bits);
        if (float.IsNaN(value))
        {
            return CanonF32;
        }

        float rounded = round(value);
        if (rounded == 0)
        {
            return bits & 0x8000_0000;
        }

        return BitConverter.SingleToUInt32Bits(rounded);
    }

    static ulong RoundF64(ulong bits, Func<double, double> round)
    {
        double value = BitConverter.UInt64BitsToDouble(bits);
        if (double.IsNaN(value))
        {
            return CanonF64;
        }

        double rounded = round(value);
        if (rounded == 0)
        {
            return bits & 0x8000_0000_0000_0000;
        }

        return BitConverter.DoubleToUInt64Bits(rounded);
    }

    static ulong SqrtF32(ulong bits)
    {
        float value = BitConverter.UInt32BitsToSingle((uint)bits);
        if (float.IsNaN(value) || value < 0)
        {
            return CanonF32;
        }

        if (value == 0)
        {
            return bits & 0x8000_0000;
        }

        return BitConverter.SingleToUInt32Bits(MathF.Sqrt(value));
    }

    static ulong SqrtF64(ulong bits)
    {
        double value = BitConverter.UInt64BitsToDouble(bits);
        if (double.IsNaN(value) || value < 0)
        {
            return CanonF64;
        }

        if (value == 0)
        {
            return bits & 0x8000_0000_0000_0000;
        }

        return BitConverter.DoubleToUInt64Bits(Math.Sqrt(value));
    }

    void Demote()
    {
        float value = (float)PopF64();
        Push(float.IsNaN(value) ? CanonF32 : BitConverter.SingleToUInt32Bits(value));
    }

    void Promote()
    {
        float value = PopF32();
        Push(float.IsNaN(value) ? CanonF64 : BitConverter.DoubleToUInt64Bits(value));
    }

    ulong TruncI32S(double value)
    {
        if (value > -2147483649.0 && value < 2147483648.0)
        {
            return unchecked((uint)(int)value);
        }

        Trap(double.IsNaN(value) ? TrapCode.InvalidConversion : TrapCode.IntegerOverflow);
        return 0;
    }

    ulong TruncI32U(double value)
    {
        if (value > -1.0 && value < 4294967296.0)
        {
            if (value >= 2147483648.0)
            {
                return (uint)(value - 2147483648.0) + 2147483648u;
            }

            return (uint)value;
        }
        Trap(double.IsNaN(value) ? TrapCode.InvalidConversion : TrapCode.IntegerOverflow);
        return 0;
    }

    ulong TruncI64S(double value)
    {
        if (value >= -9223372036854775808.0 && value < 9223372036854775808.0)
        {
            return unchecked((ulong)(long)value);
        }

        Trap(double.IsNaN(value) ? TrapCode.InvalidConversion : TrapCode.IntegerOverflow);
        return 0;
    }

    ulong TruncI64U(double value)
    {
        if (value > -1.0 && value < 18446744073709551616.0)
        {
            if (value >= 9223372036854775808.0)
            {
                return unchecked((ulong)(long)(value - 9223372036854775808.0)) + (1UL << 63);
            }

            return unchecked((ulong)(long)value);
        }
        Trap(double.IsNaN(value) ? TrapCode.InvalidConversion : TrapCode.IntegerOverflow);
        return 0;
    }

    int DivS(int left, int right)
    {
        if (right == 0)
        {
            Trap(TrapCode.DivideByZero);
        }

        if (left == int.MinValue && right == -1)
        {
            Trap(TrapCode.IntegerOverflow);
        }

        return unchecked(left / right);
    }

    long DivS(long left, long right)
    {
        if (right == 0)
        {
            Trap(TrapCode.DivideByZero);
        }

        if (left == long.MinValue && right == -1)
        {
            Trap(TrapCode.IntegerOverflow);
        }

        return unchecked(left / right);
    }

    uint DivU(uint left, uint right)
    {
        if (right == 0)
        {
            Trap(TrapCode.DivideByZero);
        }

        return left / right;
    }

    ulong DivU(ulong left, ulong right)
    {
        if (right == 0)
        {
            Trap(TrapCode.DivideByZero);
        }

        return left / right;
    }

    int RemS(int left, int right)
    {
        if (right == 0)
        {
            Trap(TrapCode.DivideByZero);
        }

        if (left == int.MinValue && right == -1)
        {
            return 0;
        }

        return unchecked(left % right);
    }

    long RemS(long left, long right)
    {
        if (right == 0)
        {
            Trap(TrapCode.DivideByZero);
        }

        if (left == long.MinValue && right == -1)
        {
            return 0;
        }

        return unchecked(left % right);
    }

    uint RemU(uint left, uint right)
    {
        if (right == 0)
        {
            Trap(TrapCode.DivideByZero);
        }

        return left % right;
    }

    ulong RemU(ulong left, ulong right)
    {
        if (right == 0)
        {
            Trap(TrapCode.DivideByZero);
        }

        return left % right;
    }

    void TableGet(Frame frame, int index)
    {
        var table = frame.Inst.Tables[index];
        ulong at = table.Index64 ? Pop() : PopU32();
        if (at >= (ulong)table.Elems.Length)
        {
            Trap(TrapCode.TableBounds);
        }

        PushSlot(table.Elems[(int)at]);
    }

    void TableSet(Frame frame, int index)
    {
        var value = PopSlot();
        var table = frame.Inst.Tables[index];
        ulong at = table.Index64 ? Pop() : PopU32();
        if (at >= (ulong)table.Elems.Length)
        {
            Trap(TrapCode.TableBounds);
        }

        table.Elems[(int)at] = value;
    }

    void Prefix(Frame frame, Instr ins)
    {
        switch (ins.A)
        {
            case 0: Push(SatI32S(PopF32())); return;
            case 1: Push(SatI32U(PopF32())); return;
            case 2: Push(SatI32S(PopF64())); return;
            case 3: Push(SatI32U(PopF64())); return;
            case 4: Push(SatI64S(PopF32())); return;
            case 5: Push(SatI64U(PopF32())); return;
            case 6: Push(SatI64S(PopF64())); return;
            case 7: Push(SatI64U(PopF64())); return;
            case 8: MemoryInit(frame, ins.B, ins.D); return;
            case 9: frame.Inst.DataSegs[ins.B] = []; return;
            case 10: MemoryCopy(frame, ins.B, ins.D); return;
            case 11: MemoryFill(frame, ins.B); return;
            case 12: TableInit(frame, ins.B, ins.D); return;
            case 13: frame.Inst.ElemSegs[ins.B] = []; return;
            case 14: TableCopy(frame, ins.B, ins.D); return;
            case 15: TableGrow(frame, ins.B); return;
            case 16:
                var sized = frame.Inst.Tables[ins.B];
                Push((ulong)sized.Elems.Length);
                return;
            case 17: TableFill(frame, ins.B); return;
            default: Trap(TrapCode.Unreachable); return;
        }
    }

    static bool Fits(uint offset, uint length, int space) =>
        (ulong)offset + length <= (ulong)space;

    void MemoryInit(Frame frame, int index, int memIndex)
    {
        var memory = frame.Inst.Memories[memIndex];
        ulong len = memory.Index64 ? Pop() : PopU32();
        uint src = PopU32();
        ulong dest = memory.Index64 ? Pop() : PopU32();
        var data = memory.Data;
        var seg = frame.Inst.DataSegs[index];
        if (!Range(dest, len, (ulong)data.Length) || !Range(src, len, (ulong)seg.Length))
        {
            Trap(TrapCode.MemoryBounds);
        }

        if (len > 0)
        {
            seg.AsSpan((int)src, (int)len).CopyTo(data.AsSpan((int)dest));
        }
    }

    void MemoryCopy(Frame frame, int dstIndex, int srcIndex)
    {
        var dst = frame.Inst.Memories[dstIndex];
        var srcMem = frame.Inst.Memories[srcIndex];
        ulong len = dst.Index64 ? Pop() : PopU32();
        ulong src = srcMem.Index64 ? Pop() : PopU32();
        ulong dest = dst.Index64 ? Pop() : PopU32();
        if (!Range(dest, len, (ulong)dst.Data.Length) || !Range(src, len, (ulong)srcMem.Data.Length))
        {
            Trap(TrapCode.MemoryBounds);
        }

        if (len == 0)
        {
            return;
        }

        if (ReferenceEquals(dst.Data, srcMem.Data))
        {
            Buffer.BlockCopy(dst.Data, (int)src, dst.Data, (int)dest, (int)len);
        }
        else
        {
            srcMem.Data.AsSpan((int)src, (int)len).CopyTo(dst.Data.AsSpan((int)dest));
        }
    }

    void MemoryFill(Frame frame, int memIndex)
    {
        var memory = frame.Inst.Memories[memIndex];
        ulong len = memory.Index64 ? Pop() : PopU32();
        byte value = (byte)PopU32();
        ulong dest = memory.Index64 ? Pop() : PopU32();
        var data = memory.Data;
        if (!Range(dest, len, (ulong)data.Length))
        {
            Trap(TrapCode.MemoryBounds);
        }

        if (len > 0)
        {
            data.AsSpan((int)dest, (int)len).Fill(value);
        }
    }

    static bool Range(ulong offset, ulong length, ulong space) =>
        length <= space && offset <= space - length;

    void TableInit(Frame frame, int segment, int tableIndex)
    {
        var table = frame.Inst.Tables[tableIndex];
        ulong len = table.Index64 ? Pop() : PopU32();
        uint src = PopU32();
        ulong dest = table.Index64 ? Pop() : PopU32();
        var items = frame.Inst.ElemSegs[segment];
        if (!Range(dest, len, (ulong)table.Elems.Length) || !Range(src, len, (ulong)items.Length))
        {
            Trap(TrapCode.TableBounds);
        }

        for (ulong n = 0; n < len; n++)
        {
            table.Elems[dest + n] = items[src + n];
        }
    }

    void TableCopy(Frame frame, int dstIndex, int srcIndex)
    {
        var dst = frame.Inst.Tables[dstIndex];
        var from = frame.Inst.Tables[srcIndex];
        ulong len = dst.Index64 ? Pop() : PopU32();
        ulong src = from.Index64 ? Pop() : PopU32();
        ulong dest = dst.Index64 ? Pop() : PopU32();
        if (!Range(dest, len, (ulong)dst.Elems.Length) || !Range(src, len, (ulong)from.Elems.Length))
        {
            Trap(TrapCode.TableBounds);
        }

        var saved = new Slot[len];
        for (ulong n = 0; n < len; n++)
        {
            saved[n] = from.Elems[src + n];
        }

        for (ulong n = 0; n < len; n++)
        {
            dst.Elems[dest + n] = saved[n];
        }
    }

    void TableGrow(Frame frame, int index)
    {
        var table = frame.Inst.Tables[index];
        ulong delta = table.Index64 ? Pop() : PopU32();
        ulong fail = table.Index64 ? ulong.MaxValue : uint.MaxValue;
        Push(table.TryGrow(delta, PopSlot(), out ulong previous) ? previous : fail);
    }

    void TableFill(Frame frame, int index)
    {
        var table = frame.Inst.Tables[index];
        ulong len = table.Index64 ? Pop() : PopU32();
        var value = PopSlot();
        ulong dest = table.Index64 ? Pop() : PopU32();
        if (!Range(dest, len, (ulong)table.Elems.Length))
        {
            Trap(TrapCode.TableBounds);
        }

        for (ulong n = 0; n < len; n++)
        {
            table.Elems[dest + n] = value;
        }
    }

    ulong SatI32S(double value)
    {
        if (double.IsNaN(value))
        {
            return 0;
        }

        if (value > -2147483649.0 && value < 2147483648.0)
        {
            return unchecked((uint)(int)value);
        }

        return value > 0 ? 0x7FFF_FFFFu : 0x8000_0000u;
    }

    ulong SatI32U(double value)
    {
        if (double.IsNaN(value))
        {
            return 0;
        }

        if (value > -1.0 && value < 4294967296.0)
        {
            if (value >= 2147483648.0)
            {
                return (uint)(value - 2147483648.0) + 2147483648u;
            }

            return (uint)value;
        }
        return value > 0 ? 0xFFFF_FFFFu : 0;
    }

    ulong SatI64S(double value)
    {
        if (double.IsNaN(value))
        {
            return 0;
        }

        if (value >= -9223372036854775808.0 && value < 9223372036854775808.0)
        {
            return unchecked((ulong)(long)value);
        }

        return value > 0 ? (ulong)long.MaxValue : unchecked((ulong)long.MinValue);
    }

    ulong SatI64U(double value)
    {
        if (double.IsNaN(value))
        {
            return 0;
        }

        if (value > -1.0 && value < 18446744073709551616.0)
        {
            if (value >= 9223372036854775808.0)
            {
                return unchecked((ulong)(long)(value - 9223372036854775808.0)) + (1UL << 63);
            }

            return unchecked((ulong)(long)value);
        }
        return value > 0 ? ulong.MaxValue : 0;
    }

    uint PopU32() => (uint)Pop();
    int PopI32() => unchecked((int)PopU32());
    long PopI64() => unchecked((long)Pop());
    float PopF32() => BitConverter.UInt32BitsToSingle(PopU32());
    double PopF64() => BitConverter.UInt64BitsToDouble(Pop());
    void PushF32(float value) => Push(BitConverter.SingleToUInt32Bits(value));
    void PushF64(double value) => Push(BitConverter.DoubleToUInt64Bits(value));

    [DoesNotReturn]
    void Trap(TrapCode code) => throw new TrapException(code, Initializing);

    sealed class Frame
    {
        public required WasmInstance Inst;
        public required Instr[] Code;
        public required Branch[] Branches;
        public required TryHandler[] Handlers;
        public required Slot[] Locals;
        public int SpBase;
        public int ReturnPc;
        public int Cost;
    }
}
