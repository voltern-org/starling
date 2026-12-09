// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;

namespace Starling.Wasm;

static class Decoder
{
    static readonly FuncType EmptyType = new();
    static readonly VTy[] NoTypes = [];

    public static ModuleImage Decode(ReadOnlyMemory<byte> binary, WasmEdition edition = WasmEdition.Core10)
    {
        var reader = new Reader(binary);
        if (reader.ReadByte() != 0x00 || reader.ReadByte() != (byte)'a' ||
            reader.ReadByte() != (byte)'s' || reader.ReadByte() != (byte)'m')
        {
            throw new MalformedException("magic header not detected");
        }

        if (reader.ReadFixedU32() != 1)
        {
            throw new MalformedException("unknown binary version");
        }

        var ctx = new Context { Edition = edition };
        var imports = new List<ImportDesc>();
        var definedTypes = new List<int>();
        var definedGlobals = new List<GlobalInit>();
        var exports = new List<ExportDesc>();
        var exportNames = new HashSet<string>(StringComparer.Ordinal);
        var bodies = new List<Compiled>();
        var data = new List<DataSegment>();
        int? start = null;
        int funcImports = 0, tableImports = 0, memoryImports = 0, globalImports = 0, tagImports = 0;
        int tables = 0, memories = 0;
        int orderAt = 0;
        ReadOnlySpan<byte> order = edition switch
        {
            WasmEdition.Core30 => [1, 2, 3, 4, 5, 13, 6, 7, 8, 9, 12, 10, 11],
            WasmEdition.Core20 => [1, 2, 3, 4, 5, 6, 7, 8, 9, 12, 10, 11],
            _ => [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11],
        };

        while (!reader.Eof)
        {
            byte id = reader.ReadByte();
            uint size = reader.ReadU32();
            if (id == 0)
            {
                reader.Section(size, () =>
                {
                    reader.ReadName();
                    reader.SkipRest();
                });
                continue;
            }
            int found = -1;
            for (int i = orderAt; i < order.Length; i++)
            {
                if (order[i] == id) { found = i; break; }
            }
            if (found < 0)
            {
                throw new MalformedException("malformed section id");
            }

            orderAt = found + 1;

            reader.Section(size, () =>
            {
                switch (id)
                {
                    case 1:
                        int typeCount = Count(reader);
                        for (int i = 0; i < typeCount; i++)
                        {
                            if (edition < WasmEdition.Core30)
                            {
                                if (reader.ReadByte() != 0x60)
                                {
                                    throw new MalformedException("malformed function type");
                                }

                                var parameters = ReadValTypes(reader, ctx);
                                var results = ReadValTypes(reader, ctx);
                                if (edition == WasmEdition.Core10 && results.Length > 1)
                                {
                                    ctx.Soft("multiple results");
                                }

                                ctx.Types.Add(new CompType
                                {
                                    Kind = CompKind.Func,
                                    RecStart = ctx.Types.Count,
                                    Func = new FuncType { Params = parameters, Results = results },
                                });
                            }
                            else
                            {
                                ReadRecType(reader, ctx);
                            }
                        }
                        break;
                    case 2:
                        int importCount = Count(reader);
                        for (int i = 0; i < importCount; i++)
                        {
                            string module = reader.ReadName();
                            string name = reader.ReadName();
                            byte kind = reader.ReadByte();
                            int typeIndex = 0;
                            Limits limits = default;
                            GlobalType globalType = default;
                            ValType elemType = default;
                            VTy elemValue = default;
                            switch (kind)
                            {
                                case 0:
                                    uint rawType = reader.ReadU32();
                                    typeIndex = (int)rawType;
                                    ctx.Funcs.Add(ResolveType(ctx, rawType));
                                    ctx.FuncTypeIds.Add(rawType < (uint)ctx.Types.Count ? (int)rawType : -1);
                                    funcImports++;
                                    break;
                                case 1:
                                    if (edition >= WasmEdition.Core30)
                                    {
                                        elemValue = ReadRefV(reader, ctx);
                                        elemType = WasmTypes.Concrete(elemValue);
                                    }
                                    else
                                    {
                                        elemType = ReadTableElem(reader, edition);
                                        elemValue = ToStack(elemType);
                                    }
                                    limits = ReadLimits(reader, ctx, memory: false);
                                    tableImports++;
                                    NoteTable(ref tables, ctx, limits.Index64);
                                    ctx.TableTypes.Add(elemType);
                                    ctx.TableValues.Add(elemValue);
                                    break;
                                case 2:
                                    limits = ReadLimits(reader, ctx, memory: true);
                                    memoryImports++;
                                    NoteMemory(ref memories, ctx, limits.Index64);
                                    break;
                                case 3:
                                    globalType = ReadGlobalType(reader, ctx);
                                    ctx.Globals.Add(globalType);
                                    globalImports++;
                                    break;
                                case 4 when edition >= WasmEdition.Core30:
                                    typeIndex = ReadTagType(reader, ctx);
                                    ctx.Tags.Add(typeIndex);
                                    tagImports++;
                                    break;
                                default:
                                    throw new MalformedException("malformed import kind");
                            }
                            imports.Add(new ImportDesc
                            {
                                Module = module,
                                Name = name,
                                Kind = (ExternalKind)kind,
                                TypeIndex = typeIndex,
                                Limits = limits,
                                Global = globalType,
                                Elem = elemType,
                                ElemValue = elemValue,
                            });
                        }
                        ctx.GlobalImports = globalImports;
                        break;
                    case 3:
                        int functions = Count(reader);
                        for (int i = 0; i < functions; i++)
                        {
                            uint typeIndex = reader.ReadU32();
                            definedTypes.Add((int)typeIndex);
                            ctx.Funcs.Add(ResolveType(ctx, typeIndex));
                            ctx.FuncTypeIds.Add(typeIndex < (uint)ctx.Types.Count ? (int)typeIndex : -1);
                        }
                        break;
                    case 4:
                        int tableCount = Count(reader);
                        for (int i = 0; i < tableCount; i++)
                        {
                            ReadTable(reader, ctx, edition, ref tables);
                        }

                        break;
                    case 5:
                        int memoryCount = Count(reader);
                        for (int i = 0; i < memoryCount; i++)
                        {
                            var limits = ReadLimits(reader, ctx, memory: true);
                            ctx.DefinedMemories.Add(limits);
                            if (ctx.DefinedMemories.Count == 1)
                            {
                                ctx.DefinedMemory = limits;
                            }

                            NoteMemory(ref memories, ctx, limits.Index64);
                        }
                        break;
                    case 13:
                        int tagCount = Count(reader);
                        for (int i = 0; i < tagCount; i++)
                        {
                            ctx.Tags.Add(ReadTagType(reader, ctx));
                        }

                        break;
                    case 6:
                        int globalCount = Count(reader);
                        for (int i = 0; i < globalCount; i++)
                        {
                            var type = ReadGlobalType(reader, ctx);
                            var expr = new Compiler(reader, ctx).Compile([], 0, [type.Value], constMode: true);
                            definedGlobals.Add(new GlobalInit { Type = type, Expr = expr });
                            ctx.Globals.Add(type);
                        }
                        break;
                    case 7:
                        int exportCount = Count(reader);
                        for (int i = 0; i < exportCount; i++)
                        {
                            string name = reader.ReadName();
                            byte kind = reader.ReadByte();
                            if (kind > (edition >= WasmEdition.Core30 ? 4 : 3))
                            {
                                throw new MalformedException("malformed export kind");
                            }

                            uint index = reader.ReadU32();
                            if (!exportNames.Add(name))
                            {
                                ctx.Soft("duplicate export name");
                            }

                            switch ((ExternalKind)kind)
                            {
                                case ExternalKind.Func when index >= (uint)ctx.Funcs.Count:
                                case ExternalKind.Global when index >= (uint)ctx.Globals.Count:
                                case ExternalKind.Table when index >= (uint)ctx.TableTypes.Count:
                                case ExternalKind.Memory when index >= (uint)ctx.MemoryIndex64.Count:
                                case ExternalKind.Tag when index >= (uint)ctx.Tags.Count:
                                    ctx.Soft("unknown export");
                                    break;
                                case ExternalKind.Func:
                                    // An export declares the function for ref.func. The start function does not.
                                    ctx.Refs.Add((int)index);
                                    break;
                            }
                            exports.Add(new ExportDesc { Name = name, Kind = (ExternalKind)kind, Index = (int)index });
                        }
                        break;
                    case 8:
                        uint startIndex = reader.ReadU32();
                        if (startIndex >= (uint)ctx.Funcs.Count)
                        {
                            ctx.Soft("unknown function");
                        }
                        else
                        {
                            var type = ctx.Funcs[(int)startIndex];
                            if (type.Params.Length != 0 || type.Results.Length != 0)
                            {
                                ctx.Soft("start function");
                            }
                        }
                        start = (int)startIndex;
                        break;
                    case 9:
                        int elementCount = Count(reader);
                        for (int i = 0; i < elementCount; i++)
                        {
                            ctx.Elements.Add(ReadElement(reader, ctx));
                        }

                        break;
                    case 12:
                        ctx.DataCount = reader.ReadU32();
                        break;
                    case 10:
                        int bodyCount = Count(reader);
                        for (int i = 0; i < bodyCount; i++)
                        {
                            uint bodySize = reader.ReadU32();
                            reader.Section(bodySize, () =>
                            {
                                var funcType = i < definedTypes.Count
                                    ? ctx.Funcs[funcImports + i]
                                    : EmptyType;
                                var locals = new List<VTy>(funcType.Params);
                                ulong total = (ulong)funcType.Params.Length;
                                int groups = Count(reader);
                                for (int g = 0; g < groups; g++)
                                {
                                    uint count = reader.ReadU32();
                                    var type = ReadVTy(reader, ctx);
                                    total += count;
                                    if (total > uint.MaxValue || total > 1_000_000)
                                    {
                                        throw new MalformedException("too many locals");
                                    }

                                    for (int n = 0; n < count; n++)
                                    {
                                        locals.Add(type);
                                    }
                                }
                                var compiled = new Compiler(reader, ctx).Compile(
                                    locals.ToArray(), funcType.Params.Length, funcType.Results, constMode: false);
                                bodies.Add(compiled);
                            });
                        }
                        break;
                    case 11:
                        ctx.SawData = true;
                        int dataCount = Count(reader);
                        for (int i = 0; i < dataCount; i++)
                        {
                            data.Add(ReadData(reader, ctx));
                        }

                        break;
                    default:
                        throw new MalformedException("malformed section id");
                }
            });
        }

        if (definedTypes.Count != bodies.Count)
        {
            throw new MalformedException("function and code section have inconsistent lengths");
        }

        if (ctx.DataCount is uint declared && declared != (uint)data.Count)
        {
            throw new MalformedException("data count and data section have inconsistent lengths");
        }

        if (ctx.DataIndexUsed && ctx.DataCount is null && ctx.SawData)
        {
            throw new MalformedException("data count section required");
        }

        if (edition >= WasmEdition.Core20)
        {
            if (ctx.DataIndexUsed && ctx.DataCount is null && !ctx.SawData)
            {
                ctx.Soft("unknown data segment");
            }

            foreach (int use in ctx.RefUses)
            {
                if (!ctx.Refs.Contains(use))
                {
                    ctx.Soft("undeclared function reference");
                }
            }
        }
        if (ctx.Reject is string reason)
        {
            throw new InvalidException(reason);
        }

        return new ModuleImage
        {
            Types = ctx.Types.ToArray(),
            Imports = imports.ToArray(),
            FuncImports = funcImports,
            TableImports = tableImports,
            MemoryImports = memoryImports,
            GlobalImports = globalImports,
            DefinedFuncTypes = definedTypes.ToArray(),
            Edition = edition,
            TableTypes = ctx.TableTypes.ToArray(),
            TableValues = ctx.TableValues.ToArray(),
            DefinedTables = ctx.DefinedTables.ToArray(),
            DefinedTableTypes = ctx.DefinedTableTypes.ToArray(),
            DefinedTableValues = ctx.DefinedTableValues.ToArray(),
            DefinedTable = ctx.DefinedTables.Count > 0 ? ctx.DefinedTables[0] : null,
            DefinedMemory = ctx.DefinedMemory,
            DefinedMemories = ctx.DefinedMemories.ToArray(),
            DefinedTableInits = ctx.DefinedTableInits.ToArray(),
            TagTypes = ctx.Tags.ToArray(),
            TagImports = tagImports,
            DefinedGlobals = definedGlobals.ToArray(),
            Exports = exports.ToArray(),
            Start = start,
            Elements = ctx.Elements.ToArray(),
            Bodies = bodies.ToArray(),
            Data = data.ToArray(),
            FuncTypes = ctx.Funcs.ToArray(),
            Globals = ctx.Globals.ToArray(),
            HasTable = ctx.HasTable,
            HasMemory = ctx.HasMemory,
        };
    }

    static ElementSegment ReadElement(Reader reader, Context ctx)
    {
        uint flags = reader.ReadU32();
        if (ctx.Edition == WasmEdition.Core10)
        {
            if (flags != 0)
            {
                throw new MalformedException("malformed element kind");
            }
        }
        else if (flags > 7)
        {
            throw new MalformedException("malformed element kind");
        }

        return flags switch
        {
            0 => ActiveFuncs(reader, ctx, table: 0, elemKind: false),
            1 => PassiveFuncs(reader, ctx, mode: 1),
            2 => ActiveFlag2(reader, ctx),
            3 => PassiveFuncs(reader, ctx, mode: 2),
            4 => ActiveExprs(reader, ctx, table: 0, type: ValType.FuncRef),
            5 => PassiveExprs(reader, ctx, mode: 1),
            6 => ActiveFlag6(reader, ctx),
            7 => PassiveExprs(reader, ctx, mode: 2),
            _ => throw new MalformedException("malformed element kind"),
        };
    }

    // Flag 2 is table index, then the offset expression, then elemkind.
    static ElementSegment ActiveFlag2(Reader reader, Context ctx)
    {
        uint table = reader.ReadU32();
        return ActiveFuncs(reader, ctx, table, elemKind: true);
    }

    static bool TableWide(Context ctx, uint table) =>
        table < (uint)ctx.TableIndex64.Count && ctx.TableIndex64[(int)table];

    // Flag 6 is table index, then the offset expression, then the reference type.
    static ElementSegment ActiveFlag6(Reader reader, Context ctx)
    {
        uint table = reader.ReadU32();
        var offset = Offset(reader, ctx, TableWide(ctx, table));
        var elem = ReadElemRef(reader, ctx);
        RequireTable(ctx, table, elem);
        return new ElementSegment
        {
            Mode = 0,
            Table = (int)table,
            Type = WasmTypes.Concrete(elem),
            Elem = elem,
            Offset = offset,
            Exprs = ReadExprs(reader, ctx, elem),
        };
    }

    static ElementSegment ActiveFuncs(Reader reader, Context ctx, uint table, bool elemKind)
    {
        var offset = Offset(reader, ctx, TableWide(ctx, table));
        // Flag 0 has no elemkind byte. Flag 2 does. Both denote non-null funcref in Core 3.0.
        if (elemKind)
        {
            ExpectKind(reader);
        }

        var elem = FuncElem(ctx, nullable: false);
        if (table != 0 || ctx.Edition >= WasmEdition.Core20)
        {
            RequireTable(ctx, table, elem);
        }
        else if (!ctx.HasTable)
        {
            ctx.Soft("unknown table");
        }

        return new ElementSegment
        {
            Mode = 0,
            Table = (int)table,
            Type = ValType.FuncRef,
            Elem = elem,
            Offset = offset,
            Funcs = ReadFuncs(reader, ctx),
        };
    }

    static ElementSegment PassiveFuncs(Reader reader, Context ctx, int mode)
    {
        ExpectKind(reader);
        return new ElementSegment
        {
            Mode = mode,
            Type = ValType.FuncRef,
            Elem = FuncElem(ctx, nullable: false),
            Funcs = ReadFuncs(reader, ctx),
        };
    }

    static ElementSegment ActiveExprs(Reader reader, Context ctx, uint table, ValType type)
    {
        var offset = Offset(reader, ctx, TableWide(ctx, table));
        var elem = FuncElem(ctx, nullable: true);
        RequireTable(ctx, table, elem);
        return new ElementSegment
        {
            Mode = 0,
            Table = (int)table,
            Type = type,
            Elem = elem,
            Offset = offset,
            Exprs = ReadExprs(reader, ctx, elem),
        };
    }

    static ElementSegment PassiveExprs(Reader reader, Context ctx, int mode)
    {
        var elem = ReadElemRef(reader, ctx);
        return new ElementSegment
        {
            Mode = mode,
            Type = WasmTypes.Concrete(elem),
            Elem = elem,
            Exprs = ReadExprs(reader, ctx, elem),
        };
    }

    static DataSegment ReadData(Reader reader, Context ctx)
    {
        uint flags = reader.ReadU32();
        if (ctx.Edition == WasmEdition.Core10)
        {
            if (flags != 0)
            {
                throw new MalformedException("malformed data kind");
            }
        }
        else if (flags > 2)
        {
            throw new MalformedException("malformed data kind");
        }

        if (flags == 1)
        {
            return new DataSegment { Mode = 1, Bytes = reader.ReadByteVec() };
        }

        uint memory = 0;
        if (flags == 2)
        {
            memory = reader.ReadU32();
        }

        if (memory >= (uint)ctx.MemoryIndex64.Count)
        {
            ctx.Soft("unknown memory");
        }

        bool wide = memory < (uint)ctx.MemoryIndex64.Count && ctx.MemoryIndex64[(int)memory];
        var offset = Offset(reader, ctx, wide);
        return new DataSegment { Mode = 0, Memory = (int)memory, Offset = offset, Bytes = reader.ReadByteVec() };
    }

    static Compiled Offset(Reader reader, Context ctx, bool index64 = false) =>
        new Compiler(reader, ctx).Compile([], 0, [index64 ? StackType.I64 : StackType.I32], constMode: true);

    static Compiled[] ReadExprs(Reader reader, Context ctx, VTy type)
    {
        int count = Count(reader);
        var exprs = new Compiled[count];
        var result = new[] { type };
        for (int i = 0; i < count; i++)
        {
            exprs[i] = new Compiler(reader, ctx, declareRefs: true).Compile([], 0, result, constMode: true);
        }

        return exprs;
    }

    static int[] ReadFuncs(Reader reader, Context ctx)
    {
        int count = Count(reader);
        var funcs = new int[count];
        for (int i = 0; i < count; i++)
        {
            uint index = reader.ReadU32();
            if (index >= (uint)ctx.Funcs.Count)
            {
                ctx.Soft("unknown function");
            }
            else
            {
                funcs[i] = (int)index;
                ctx.Refs.Add((int)index);
            }
        }
        return funcs;
    }

    static void ExpectKind(Reader reader)
    {
        if (reader.ReadByte() != 0x00)
        {
            throw new MalformedException("malformed element kind");
        }
    }

    static bool ElementFits(Context ctx, int elem, int table) =>
        ctx.Edition >= WasmEdition.Core30
            ? WasmTypes.Assignable(ctx.Types, ctx.Elements[elem].Elem, ctx.Types, ctx.TableValues[table])
            : ctx.Elements[elem].Type == ctx.TableTypes[table];

    static bool TablesMatch(Context ctx, int dst, int src) =>
        ctx.Edition >= WasmEdition.Core30
            ? WasmTypes.Assignable(ctx.Types, ctx.TableValues[src], ctx.Types, ctx.TableValues[dst])
            : ctx.TableTypes[dst] == ctx.TableTypes[src];

    static bool IndirectTable(Context ctx, int index)
    {
        if (ctx.Edition < WasmEdition.Core30)
        {
            return ctx.TableTypes[index] == ValType.FuncRef;
        }

        var funcref = VTy.FromRef(new RType { Nullable = true, Heap = HeapKind.Func });
        return WasmTypes.Assignable(ctx.Types, ctx.TableValues[index], ctx.Types, funcref);
    }

    static void RequireTable(Context ctx, uint index, VTy type)
    {
        if (index >= (uint)ctx.TableValues.Count)
        {
            ctx.Soft("unknown table");
        }
        else if (ctx.Edition >= WasmEdition.Core30)
        {
            if (!WasmTypes.Assignable(ctx.Types, type, ctx.Types, ctx.TableValues[(int)index]))
            {
                ctx.Soft("type mismatch");
            }
        }
        else if (WasmTypes.Concrete(type) != ctx.TableTypes[(int)index])
        {
            ctx.Soft("type mismatch");
        }
    }

    // Flags 0–3 are non-null funcref. Flag 4 is nullable funcref. Core 2.0 keeps both as funcref.
    static VTy FuncElem(Context ctx, bool nullable) =>
        ctx.Edition >= WasmEdition.Core30
            ? VTy.FromRef(new RType { Nullable = nullable, Heap = HeapKind.Func })
            : StackType.FuncRef;

    static VTy ReadElemRef(Reader reader, Context ctx) =>
        ctx.Edition >= WasmEdition.Core30 ? ReadRefV(reader, ctx) : ToStack(ReadRefType(reader));

    static VTy ReadRefV(Reader reader, Context ctx)
    {
        byte b = reader.ReadByte();
        if (!TryReadRef(reader, ctx, b, out var type))
        {
            throw new MalformedException("malformed reference type");
        }

        return type;
    }

    static ValType ReadRefType(Reader reader)
    {
        byte b = reader.ReadByte();
        if (b is not (0x70 or 0x6F))
        {
            throw new MalformedException("malformed reference type");
        }

        return (ValType)b;
    }

    static void NoteTable(ref int tables, Context ctx, bool index64)
    {
        tables++;
        ctx.HasTable = true;
        ctx.TableIndex64.Add(index64);
        if (ctx.Edition == WasmEdition.Core10 && tables > 1)
        {
            ctx.Soft("multiple tables");
        }
    }

    static void NoteMemory(ref int memories, Context ctx, bool index64)
    {
        memories++;
        ctx.HasMemory = true;
        ctx.MemoryIndex64.Add(index64);
        if (memories > 1 && ctx.Edition < WasmEdition.Core30)
        {
            ctx.Soft("multiple memories");
        }
    }

    static void ReadTable(Reader reader, Context ctx, WasmEdition edition, ref int tables)
    {
        Compiled? init = null;
        ValType elem;
        Limits limits;
        VTy value;
        if (edition >= WasmEdition.Core30)
        {
            byte first = reader.ReadByte();
            if (first == 0x40)
            {
                if (reader.ReadByte() != 0x00)
                {
                    throw new MalformedException("malformed table type");
                }

                value = ReadRefV(reader, ctx);
                elem = WasmTypes.Concrete(value);
                limits = ReadLimits(reader, ctx, memory: false);
                init = new Compiler(reader, ctx).Compile([], 0, [value], constMode: true);
            }
            else
            {
                if (!TryReadRef(reader, ctx, first, out value))
                {
                    throw new MalformedException("malformed reference type");
                }

                elem = WasmTypes.Concrete(value);
                limits = ReadLimits(reader, ctx, memory: false);
                // The shorthand form initializes with ref.null, which only nullable types accept.
                if (!value.Ref.Nullable)
                {
                    ctx.Soft("type mismatch");
                }
            }
        }
        else
        {
            elem = ReadTableElem(reader, edition);
            value = ToStack(elem);
            limits = ReadLimits(reader, ctx, memory: false);
        }
        ctx.DefinedTables.Add(limits);
        ctx.DefinedTableTypes.Add(elem);
        ctx.DefinedTableValues.Add(value);
        ctx.DefinedTableInits.Add(init);
        ctx.TableTypes.Add(elem);
        ctx.TableValues.Add(value);
        NoteTable(ref tables, ctx, limits.Index64);
    }

    static int ReadTagType(Reader reader, Context ctx)
    {
        if (reader.ReadByte() != 0x00)
        {
            throw new MalformedException("malformed tag attribute");
        }

        uint index = reader.ReadU32();
        if (index >= (uint)ctx.Types.Count)
        {
            ctx.Soft("unknown type");
        }
        else if (ctx.Types[(int)index].Kind != CompKind.Func)
        {
            ctx.Soft("non-function type");
        }
        else if (ctx.Types[(int)index].Func.Results.Length != 0)
        {
            ctx.Soft("non-empty tag result type");
        }

        return (int)index;
    }

    static FuncType ResolveType(Context ctx, uint index) => FunctionType(ctx, index);

    static FuncType FunctionType(Context ctx, uint index)
    {
        if (index >= (uint)ctx.Types.Count)
        {
            ctx.Soft("unknown type");
            return EmptyType;
        }
        var comp = ctx.Types[(int)index];
        if (comp.Kind != CompKind.Func)
        {
            ctx.Soft("non-function type");
            return EmptyType;
        }
        return comp.Func;
    }

    static void ReadRecType(Reader reader, Context ctx)
    {
        byte first = reader.ReadByte();
        int start = ctx.Types.Count;
        if (first == 0x4E)
        {
            int count = Count(reader);
            for (int i = 0; i < count; i++)
            {
                ctx.Types.Add(new CompType());
            }

            for (int i = 0; i < count; i++)
            {
                ctx.Types[start + i] = ReadSubType(reader, ctx, start + i, start, count);
            }

            FinishSupers(ctx, start, count);
            return;
        }
        ctx.Types.Add(new CompType());
        ctx.Types[start] = ReadSubType(reader, ctx, start, start, 1, first);
        FinishSupers(ctx, start, 1);
    }

    static CompType ReadSubType(Reader reader, Context ctx, int index, int recStart, int recCount, byte? already = null)
    {
        byte form = already ?? reader.ReadByte();
        bool final = true;
        int super = -1;
        if (form is 0x4F or 0x50)
        {
            final = form == 0x4F;
            int supers = Count(reader);
            if (supers > 1)
            {
                ctx.Soft("multiple supertypes");
            }

            if (supers >= 1)
            {
                uint raw = reader.ReadU32();
                super = raw > int.MaxValue ? -1 : (int)raw;
                if (raw >= (uint)ctx.Types.Count)
                {
                    ctx.Soft("unknown type");
                }

                for (int i = 1; i < supers; i++)
                {
                    reader.ReadU32();
                }
            }
            form = reader.ReadByte();
        }
        var comp = ReadComp(reader, ctx, form);
        comp.Final = final;
        comp.Super = super;
        comp.RecStart = recStart;
        comp.RecCount = recCount;
        return comp;
    }

    static CompType ReadComp(Reader reader, Context ctx, byte form)
    {
        switch (form)
        {
            case 0x60:
                return new CompType
                {
                    Kind = CompKind.Func,
                    Func = new FuncType { Params = ReadValTypes(reader, ctx), Results = ReadValTypes(reader, ctx) },
                };
            case 0x5F:
                int fields = Count(reader);
                var structFields = new FieldType[fields];
                for (int i = 0; i < fields; i++)
                {
                    structFields[i] = ReadField(reader, ctx);
                }

                return new CompType { Kind = CompKind.Struct, Fields = structFields };
            case 0x5E:
                return new CompType { Kind = CompKind.Array, Fields = [ReadField(reader, ctx)] };
            default:
                throw new MalformedException("malformed function type");
        }
    }

    static FieldType ReadField(Reader reader, Context ctx)
    {
        byte storage = reader.ReadByte();
        var field = storage is 0x77 or 0x78
            ? new FieldType { Pack = storage == 0x78 ? 8 : 16, Type = StackType.I32 }
            : new FieldType { Type = ParseVTy(reader, ctx, storage) };
        byte mut = reader.ReadByte();
        if (mut > 1)
        {
            throw new MalformedException("malformed mutability");
        }

        field.Mutable = mut == 1;
        return field;
    }

    static void FinishSupers(Context ctx, int start, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var comp = ctx.Types[start + i];
            if (comp.Super < 0)
            {
                continue;
            }

            int super = comp.Super;
            int index = start + i;
            if ((uint)super >= (uint)ctx.Types.Count)
            {
                ctx.Soft("unknown type");
            }
            else if (super >= index)
            {
                ctx.Soft("forward use of type");
            }
            else if (ctx.Types[super].Final)
            {
                ctx.Soft("sub type has final super type");
            }
            else if (!WasmTypes.Matches(ctx.Types, index, super))
            {
                ctx.Soft("sub type does not match super type");
            }
        }
    }

    static int Count(Reader reader)
    {
        uint count = reader.ReadCount();
        if (count > int.MaxValue)
        {
            throw new MalformedException("unexpected end");
        }

        return (int)count;
    }

    static VTy ReadVTy(Reader reader, Context ctx) => ParseVTy(reader, ctx, reader.ReadByte());

    static VTy ParseVTy(Reader reader, Context ctx, byte b)
    {
        if (b is 0x7C or 0x7D or 0x7E or 0x7F)
        {
            return ToStack((ValType)b);
        }

        if (ctx.Edition >= WasmEdition.Core20 && b == 0x7B)
        {
            return StackType.V128;
        }

        if (ctx.Edition == WasmEdition.Core20 && b is 0x70 or 0x6F)
        {
            return b == 0x70 ? StackType.FuncRef : StackType.ExternRef;
        }

        if (ctx.Edition >= WasmEdition.Core30 && TryReadRef(reader, ctx, b, out var type))
        {
            return type;
        }

        throw new MalformedException("malformed value type");
    }

    static bool TryReadRef(Reader reader, Context ctx, byte b, out VTy type)
    {
        if (b is >= 0x69 and <= 0x74)
        {
            type = VTy.FromRef(new RType { Nullable = true, Heap = (HeapKind)b });
            return true;
        }
        if (b is 0x63 or 0x64)
        {
            var heap = ReadHeap(reader, ctx);
            type = VTy.FromRef(new RType { Nullable = b == 0x63, Heap = heap.Heap, Index = heap.Index });
            return true;
        }
        type = default;
        return false;
    }

    static RType ReadHeap(Reader reader, Context ctx)
    {
        byte first = reader.ReadByte();
        if (first is >= 0x69 and <= 0x74)
        {
            return new RType { Heap = (HeapKind)first };
        }

        long index = ReadS33(reader, first);
        if (index < 0)
        {
            throw new MalformedException("malformed heap type");
        }

        if ((ulong)index >= (uint)ctx.Types.Count)
        {
            ctx.Soft("unknown type");
        }

        return new RType { Heap = HeapKind.Def, Index = (int)index };
    }

    static VTy[] ReadValTypes(Reader reader, Context ctx)
    {
        int n = Count(reader);
        var types = new VTy[n];
        for (int i = 0; i < n; i++)
        {
            types[i] = ReadVTy(reader, ctx);
        }

        return types;
    }

    static VTy TableV(Context ctx, ValType type) =>
        ctx.Edition >= WasmEdition.Core30 && type is ValType.FuncRef or ValType.ExternRef
            ? VTy.FromRef(WasmTypes.AsRef(ToStack(type)))
            : ToStack(type);

    static ValType ReadTableElem(Reader reader, WasmEdition edition)
    {
        byte b = reader.ReadByte();
        if (edition == WasmEdition.Core10)
        {
            if (b != 0x70)
            {
                throw new MalformedException("malformed table type");
            }

            return ValType.FuncRef;
        }
        if (b is not (0x70 or 0x6F))
        {
            throw new MalformedException("malformed table type");
        }

        return (ValType)b;
    }

    static Limits ReadLimits(Reader reader, Context ctx, bool memory)
    {
        byte flag = reader.ReadByte();
        bool index64 = false;
        if (ctx.Edition >= WasmEdition.Core30)
        {
            // Bit 0 is the maximum and bit 2 is the 64-bit index. Shared memories stay rejected.
            if ((flag & 0xFA) != 0)
            {
                throw new MalformedException("malformed limits flags");
            }

            index64 = (flag & 0x04) != 0;
        }
        else if (flag > 1)
        {
            throw new MalformedException("malformed limits");
        }

        bool hasMax = (flag & 1) != 0;
        ulong min = ctx.Edition >= WasmEdition.Core30 ? reader.ReadU64() : reader.ReadU32();
        ulong? max = null;
        if (hasMax)
        {
            max = ctx.Edition >= WasmEdition.Core30 ? reader.ReadU64() : reader.ReadU32();
        }

        if (max is ulong bound && bound < min)
        {
            ctx.Soft("size minimum must not be greater than maximum");
        }

        if (memory)
        {
            ulong cap = index64 ? 1UL << 48 : 65536;
            if (min > cap || max is ulong memoryMax && memoryMax > cap)
            {
                ctx.Soft(index64
                    ? "memory size must be at most 281474976710656 pages"
                    : "memory size must be at most 65536 pages");
            }
        }
        else if (!index64 && (min > uint.MaxValue || max is ulong tableMax && tableMax > uint.MaxValue))
        {
            ctx.Soft("table size");
        }

        return new Limits(min, max, index64);
    }

    static GlobalType ReadGlobalType(Reader reader, Context ctx)
    {
        var value = ReadVTy(reader, ctx);
        byte mut = reader.ReadByte();
        if (mut > 1)
        {
            throw new MalformedException("malformed mutability");
        }

        return new GlobalType(WasmTypes.Concrete(value), mut == 1, value);
    }

    static VTy ToStack(ValType type) => type switch
    {
        ValType.I32 => StackType.I32,
        ValType.I64 => StackType.I64,
        ValType.F32 => StackType.F32,
        ValType.F64 => StackType.F64,
        ValType.V128 => StackType.V128,
        ValType.FuncRef => StackType.FuncRef,
        ValType.ExternRef => StackType.ExternRef,
        _ => throw new MalformedException("malformed value type"),
    };

    static VTy[] ToStack(VTy[] types) => types;

    // Block types are an s33, except the empty type, which is the single byte 0x40.
    // That byte is +64 when decoded as a signed integer, so it is recognized first.
    static long ReadS33(Reader reader, byte first)
    {
        long result = first & 0x7F;
        if ((first & 0x80) == 0)
        {
            if ((result & 0x40) != 0)
            {
                result |= -1L << 7;
            }

            return result;
        }
        int shift = 7;
        while (true)
        {
            byte b = reader.ReadByte();
            if (shift == 28)
            {
                bool more = (b & 0x80) != 0;
                int payload = b & 0x7F;
                int sign = (payload >> 4) & 1;
                int unused = payload >> 5;
                if (more || unused != (sign == 1 ? 3 : 0))
                {
                    throw new MalformedException("integer too large");
                }

                result |= (long)payload << 28;
                if (sign == 1)
                {
                    result |= -1L << 33;
                }

                return result;
            }
            result |= (long)(b & 0x7F) << shift;
            shift += 7;
            if ((b & 0x80) == 0)
            {
                if ((result & (1L << (shift - 1))) != 0)
                {
                    result |= -1L << shift;
                }

                return result;
            }
            if (shift > 28)
            {
                throw new MalformedException("integer too large");
            }
        }
    }

    sealed class Context
    {
        public WasmEdition Edition;
        public readonly List<CompType> Types = new();
        public readonly List<FuncType> Funcs = new();
        public readonly List<GlobalType> Globals = new();
        public readonly List<ValType> TableTypes = new();
        public readonly List<VTy> TableValues = new();
        public readonly List<Limits> DefinedTables = new();
        public readonly List<ValType> DefinedTableTypes = new();
        public readonly List<VTy> DefinedTableValues = new();
        public readonly List<ElementSegment> Elements = new();
        public readonly HashSet<int> Refs = new();
        public readonly List<int> RefUses = new();
        public readonly List<int> FuncTypeIds = new();
        public int GlobalImports;
        public Limits? DefinedMemory;
        public readonly List<Limits> DefinedMemories = new();
        public readonly List<Compiled?> DefinedTableInits = new();
        public readonly List<bool> TableIndex64 = new();
        public readonly List<bool> MemoryIndex64 = new();
        public readonly List<int> Tags = new();
        public uint? DataCount;
        public bool DataIndexUsed;
        public bool SawData;
        public bool HasTable;
        public bool HasMemory;
        public string? Reject;
        public void Soft(string reason) => Reject ??= reason;
    }

    sealed class Compiler(Reader reader, Context ctx, bool declareRefs = false)
    {
        readonly List<Instr> code = new();
        readonly List<Branch> branches = new();
        readonly List<TryHandler> handlers = new();
        readonly List<VTy> stack = new();
        readonly List<Ctrl> ctrls = new();
        VTy[] locals = [];
        bool constMode;
        HashSet<int> init = [];

        public Compiled Compile(VTy[] localTypes, int parameters, VTy[] results, bool constMode)
        {
            locals = localTypes;
            this.constMode = constMode;
            init = [];
            for (int i = 0; i < parameters; i++)
            {
                init.Add(i);
            }

            ctrls.Add(new Ctrl
            {
                Kind = ControlKind.Func,
                Label = results,
                End = results,
                Init = new HashSet<int>(init),
            });
            while (true)
            {
                byte op = reader.ReadByte();
                if (op == Op.End)
                {
                    if (End())
                    {
                        break;
                    }

                    continue;
                }
                if (op == Op.Else)
                {
                    Else();
                    continue;
                }
                CompileOp(op);
            }
            HeapKind[] nulls = [];
            if (ctx.Edition >= WasmEdition.Core30)
            {
                for (int i = 0; i < locals.Length; i++)
                {
                    if (!locals[i].IsRef)
                    {
                        continue;
                    }

                    if (nulls.Length == 0)
                    {
                        nulls = new HeapKind[locals.Length];
                    }

                    nulls[i] = WasmTypes.NullBottom(ctx.Types, locals[i]);
                }
            }
            return new Compiled
            {
                Code = code.ToArray(),
                Branches = branches.ToArray(),
                Locals = locals.Length,
                Params = parameters,
                LocalNulls = nulls,
                Handlers = handlers.ToArray(),
            };
        }

        void CompileOp(byte op)
        {
            switch (op)
            {
                case Op.Unreachable:
                    DenyConst();
                    Unreachable();
                    Emit(Op.Unreachable);
                    return;
                case Op.Nop:
                    DenyConst();
                    return;
                case Op.Block:
                    DenyConst();
                    var blockType = ReadBlockType();
                    PushCtrl(ControlKind.Block, blockType.Inputs, blockType.Outputs, loopPc: -1, ifPc: -1);
                    return;
                case Op.Loop:
                    DenyConst();
                    var loopType = ReadBlockType();
                    PushCtrl(ControlKind.Loop, loopType.Inputs, loopType.Outputs, loopPc: code.Count, ifPc: -1);
                    return;
                case Op.If:
                    DenyConst();
                    var ifType = ReadBlockType();
                    PopExpect(StackType.I32);
                    int ifPc = code.Count;
                    Emit(Op.If);
                    PushCtrl(ControlKind.If, ifType.Inputs, ifType.Outputs, loopPc: -1, ifPc: ifPc);
                    return;
                case Op.Br:
                    DenyConst();
                    BranchTo(Op.Br, Label(reader.ReadU32()), conditional: false);
                    return;
                case Op.BrIf:
                    DenyConst();
                    BranchTo(Op.BrIf, Label(reader.ReadU32()), conditional: true);
                    return;
                case Op.BrTable:
                    BrTable();
                    return;
                case Op.Return:
                    DenyConst();
                    PopTypes(ctrls[0].Label);
                    Unreachable();
                    Emit(Op.Return, ctrls[0].Label.Length);
                    return;
                case Op.Call:
                    Call();
                    return;
                case Op.CallIndirect:
                    CallIndirect(tail: false);
                    return;
                case 0x12 when ctx.Edition >= WasmEdition.Core30:
                    ReturnCall();
                    return;
                case 0x13 when ctx.Edition >= WasmEdition.Core30:
                    CallIndirect(tail: true);
                    return;
                case 0x14 when ctx.Edition >= WasmEdition.Core30:
                    CallRef(tail: false);
                    return;
                case 0x15 when ctx.Edition >= WasmEdition.Core30:
                    CallRef(tail: true);
                    return;
                case 0x08 when ctx.Edition >= WasmEdition.Core30:
                    Throw();
                    return;
                case 0x0A when ctx.Edition >= WasmEdition.Core30:
                    ThrowRef();
                    return;
                case 0x1F when ctx.Edition >= WasmEdition.Core30:
                    TryTable();
                    return;
                case 0x1C when ctx.Edition >= WasmEdition.Core20:
                    TypedSelect();
                    return;
                case Op.Drop:
                    DenyConst();
                    Pop();
                    Emit(Op.Drop);
                    return;
                case Op.Select:
                    UntypedSelect();
                    return;
                case Op.LocalGet:
                case Op.LocalSet:
                case Op.LocalTee:
                    Local(op);
                    return;
                case Op.GlobalGet:
                case Op.GlobalSet:
                    Global(op);
                    return;
                case 0x25 when ctx.Edition >= WasmEdition.Core20:
                    TableGet();
                    return;
                case 0x26 when ctx.Edition >= WasmEdition.Core20:
                    TableSet();
                    return;
                case >= 0x28 and <= 0x3E:
                    MemoryAccess(op);
                    return;
                case 0x3F:
                    MemorySize();
                    return;
                case 0x40:
                    MemoryGrow();
                    return;
                case 0x41:
                    Const(StackType.I32, (ulong)(uint)reader.ReadI32(), op);
                    return;
                case 0x42:
                    Const(StackType.I64, (ulong)reader.ReadI64(), op);
                    return;
                case 0x43:
                    Const(StackType.F32, reader.ReadF32Bits(), op);
                    return;
                case 0x44:
                    Const(StackType.F64, reader.ReadF64Bits(), op);
                    return;
                case >= 0x45 and <= 0xBF:
                    Numeric(op);
                    return;
                case 0xC0 or 0xC1 when ctx.Edition >= WasmEdition.Core20:
                    DenyConst();
                    PopExpect(StackType.I32);
                    stack.Add(StackType.I32);
                    Emit(op);
                    return;
                case 0xC2 or 0xC3 or 0xC4 when ctx.Edition >= WasmEdition.Core20:
                    DenyConst();
                    PopExpect(StackType.I64);
                    stack.Add(StackType.I64);
                    Emit(op);
                    return;
                case 0xD0 when ctx.Edition >= WasmEdition.Core20:
                    RefNull();
                    return;
                case 0xD1 when ctx.Edition >= WasmEdition.Core20:
                    RefIsNull();
                    return;
                case 0xD2 when ctx.Edition >= WasmEdition.Core20:
                    RefFunc();
                    return;
                case 0xD3 when ctx.Edition >= WasmEdition.Core30:
                    RefEq();
                    return;
                case 0xD4 when ctx.Edition >= WasmEdition.Core30:
                    RefAsNonNull();
                    return;
                case 0xD5 when ctx.Edition >= WasmEdition.Core30:
                    BrOnRef(nonNull: false);
                    return;
                case 0xD6 when ctx.Edition >= WasmEdition.Core30:
                    BrOnRef(nonNull: true);
                    return;
                case 0xFB when ctx.Edition >= WasmEdition.Core30:
                    Gc();
                    return;
                case 0xFC when ctx.Edition >= WasmEdition.Core20:
                    Prefix();
                    return;
                case 0xFD when ctx.Edition >= WasmEdition.Core20:
                    Simd();
                    return;
                default:
                    throw new MalformedException($"unknown opcode 0x{op:X2}");
            }
        }

        void Const(StackType type, ulong bits, byte op)
        {
            stack.Add(type);
            Emit(op, imm: bits);
        }

        void UntypedSelect()
        {
            DenyConst();
            PopExpect(StackType.I32);
            var selected = Pop();
            PopExpect(selected);
            if (selected.IsRef)
            {
                ctx.Soft("type mismatch");
            }

            stack.Add(selected);
            Emit(Op.Select);
        }

        void TypedSelect()
        {
            DenyConst();
            int count = Count(reader);
            VTy chosen = StackType.Bot;
            if (count == 1)
            {
                chosen = ReadVTy(reader, ctx);
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    ReadVTy(reader, ctx);
                }

                ctx.Soft("invalid result arity");
            }
            PopExpect(StackType.I32);
            PopExpect(chosen);
            PopExpect(chosen);
            stack.Add(chosen);
            Emit(Op.Select);
        }

        void RefNull()
        {
            HeapKind bottom;
            if (ctx.Edition >= WasmEdition.Core30)
            {
                var heap = ReadHeap(reader, ctx);
                stack.Add(VTy.FromRef(new RType { Nullable = true, Heap = heap.Heap, Index = heap.Index }));
                bottom = WasmTypes.NullBottom(ctx.Types, heap);
            }
            else
            {
                byte heap = reader.ReadByte();
                if (heap is not (0x70 or 0x6F))
                {
                    throw new MalformedException("malformed reference type");
                }

                stack.Add(heap == 0x70 ? StackType.FuncRef : StackType.ExternRef);
                bottom = heap == 0x70 ? HeapKind.NoFunc : HeapKind.NoExtern;
            }
            Emit(0xD0, (int)bottom);
        }

        void RefIsNull()
        {
            DenyConst();
            var type = Pop();
            if (type.Kind != StackType.Bot && !type.IsRef)
            {
                ctx.Soft("type mismatch");
            }

            stack.Add(StackType.I32);
            Emit(0xD1);
        }

        void RefAsNonNull()
        {
            DenyConst();
            var type = Pop();
            if (type.Kind == StackType.Bot)
            {
                stack.Add(StackType.Bot);
            }
            else if (!type.IsRef)
            {
                ctx.Soft("type mismatch");
                stack.Add(StackType.Bot);
            }
            else if (type.Kind == StackType.Ref)
            {
                stack.Add(VTy.FromRef(type.Ref with { Nullable = false }));
            }
            else
            {
                stack.Add(VTy.FromRef(new RType
                {
                    Heap = type.Kind == StackType.ExternRef ? HeapKind.Extern : HeapKind.Func,
                }));
            }

            Emit(0xD4);
        }

        void RefEq()
        {
            DenyConst();
            var eq = VTy.FromRef(new RType { Nullable = true, Heap = HeapKind.Eq });
            PopExpect(eq);
            PopExpect(eq);
            stack.Add(StackType.I32);
            Emit(0xD3);
        }

        void BrOnRef(bool nonNull)
        {
            DenyConst();
            var target = Label(reader.ReadU32());
            var label = target.Label;
            if (nonNull)
            {
                if (label.Length == 0 || !label[^1].IsRef)
                {
                    ctx.Soft("type mismatch");
                    Unreachable();
                    return;
                }
                var prefix = label[..^1];
                PopExpect(VTy.FromRef(WasmTypes.AsRef(label[^1]) with { Nullable = true }));
                PopTypes(prefix);
                PushTypes(prefix);
            }
            else
            {
                var top = Pop();
                if (top.Kind != StackType.Bot && !top.IsRef)
                {
                    ctx.Soft("type mismatch");
                    top = StackType.Bot;
                }
                PopTypes(label);
                PushTypes(label);
                stack.Add(top.Kind == StackType.Bot
                    ? StackType.Bot
                    : VTy.FromRef(WasmTypes.AsRef(top) with { Nullable = false }));
            }
            int at = code.Count;
            int pc = target.Kind == ControlKind.Loop ? target.LoopPc : -1;
            Emit(nonNull ? (byte)0xD6 : (byte)0xD5, pc, label.Length, target.Height);
            if (target.Kind != ControlKind.Loop)
            {
                target.PatchIns.Add(at);
            }
        }

        void RefFunc()
        {
            uint index = reader.ReadU32();
            if (index >= (uint)ctx.Funcs.Count)
            {
                ctx.Soft("unknown function");
            }
            else if (declareRefs || constMode)
            {
                ctx.Refs.Add((int)index);
            }
            else
            {
                ctx.RefUses.Add((int)index);
            }

            if (ctx.Edition >= WasmEdition.Core30 && index < (uint)ctx.FuncTypeIds.Count && ctx.FuncTypeIds[(int)index] >= 0)
            {
                stack.Add(VTy.FromRef(new RType { Heap = HeapKind.Def, Index = ctx.FuncTypeIds[(int)index] }));
            }
            else
            {
                stack.Add(StackType.FuncRef);
            }

            Emit(0xD2, (int)index);
        }

        void TableGet()
        {
            DenyConst();
            uint index = reader.ReadU32();
            PopExpect(IndexType(ctx.TableIndex64, (int)index));
            stack.Add(TableType(index));
            Emit(0x25, (int)index);
        }

        void TableSet()
        {
            DenyConst();
            uint index = reader.ReadU32();
            PopExpect(TableType(index));
            PopExpect(IndexType(ctx.TableIndex64, (int)index));
            Emit(0x26, (int)index);
        }

        VTy TableType(uint index)
        {
            if (index >= (uint)ctx.TableTypes.Count)
            {
                ctx.Soft("unknown table");
                return StackType.Bot;
            }
            return ctx.TableValues[(int)index];
        }

        void Gc()
        {
            uint sub = reader.ReadU32();
            if (sub > 30)
            {
                throw new MalformedException("illegal opcode");
            }

            switch (sub)
            {
                case 0 or 1:
                    StructNew(reader.ReadU32(), sub == 1);
                    return;
                case 2 or 3 or 4:
                    StructGet(reader.ReadU32(), reader.ReadU32(), sub == 2 ? -1 : sub == 3 ? 0 : 1);
                    return;
                case 5:
                    StructSet(reader.ReadU32(), reader.ReadU32());
                    return;
                case 6 or 7:
                    ArrayNew(reader.ReadU32(), sub == 7);
                    return;
                case 8:
                    ArrayFixed(reader.ReadU32(), reader.ReadU32());
                    return;
                case 9:
                    ArrayFromData(reader.ReadU32(), reader.ReadU32());
                    return;
                case 10:
                    ArrayFromElem(reader.ReadU32(), reader.ReadU32());
                    return;
                case 11 or 12 or 13:
                    ArrayGet(reader.ReadU32(), sub == 11 ? -1 : sub == 12 ? 0 : 1);
                    return;
                case 14:
                    ArraySet(reader.ReadU32());
                    return;
                case 15:
                    DenyConst();
                    PopExpect(VTy.FromRef(new RType { Nullable = true, Heap = HeapKind.Array }));
                    stack.Add(StackType.I32);
                    Emit(0xFB, 15);
                    return;
                case 16:
                    ArrayFill(reader.ReadU32());
                    return;
                case 17:
                    ArrayCopy(reader.ReadU32(), reader.ReadU32());
                    return;
                case 18:
                    ArrayInitData(reader.ReadU32(), reader.ReadU32());
                    return;
                case 19:
                    ArrayInitElem(reader.ReadU32(), reader.ReadU32());
                    return;
                case 20 or 21:
                    RefCheck(sub, test: true);
                    return;
                case 22 or 23:
                    RefCheck(sub, test: false);
                    return;
                case 24 or 25:
                    BrOnCast(sub == 25);
                    return;
                case 26 or 27:
                    ExternConvert(sub == 26);
                    return;
                case 28:
                    PopExpect(StackType.I32);
                    stack.Add(VTy.FromRef(new RType { Heap = HeapKind.I31 }));
                    Emit(0xFB, 28);
                    return;
                default:
                    DenyConst();
                    PopExpect(VTy.FromRef(new RType { Nullable = true, Heap = HeapKind.I31 }));
                    stack.Add(StackType.I32);
                    Emit(0xFB, (int)sub);
                    return;
            }
        }

        void RefCheck(uint sub, bool test)
        {
            DenyConst();
            var heap = ReadHeap(reader, ctx);
            bool nullable = sub is 21 or 23;
            var top = TopHeap(heap);
            PopExpect(VTy.FromRef(new RType { Nullable = true, Heap = top.Heap, Index = top.Index }));
            if (test)
            {
                stack.Add(StackType.I32);
            }
            else
            {
                stack.Add(VTy.FromRef(new RType { Nullable = nullable, Heap = heap.Heap, Index = heap.Index }));
            }

            Emit(0xFB, (int)sub, (int)heap.Heap, heap.Index);
        }

        RType TopHeap(RType heap)
        {
            var kind = heap.Heap switch
            {
                HeapKind.Func or HeapKind.NoFunc => HeapKind.Func,
                HeapKind.Extern or HeapKind.NoExtern => HeapKind.Extern,
                HeapKind.Exn or HeapKind.NoExn => HeapKind.Exn,
                HeapKind.Def when KindAt(heap.Index) == CompKind.Func => HeapKind.Func,
                _ => HeapKind.Any,
            };
            return new RType { Heap = kind };
        }

        CompKind KindAt(int index) =>
            (uint)index < (uint)ctx.Types.Count ? ctx.Types[index].Kind : CompKind.Func;

        bool StructAt(uint index, out FieldType[] fields)
        {
            fields = [];
            if (index >= (uint)ctx.Types.Count)
            {
                ctx.Soft("unknown type");
                return false;
            }
            var comp = ctx.Types[(int)index];
            if (comp.Kind != CompKind.Struct)
            {
                ctx.Soft("non-structure type");
                return false;
            }
            fields = comp.Fields;
            return true;
        }

        bool ArrayAt(uint index, out FieldType field)
        {
            field = new FieldType();
            if (index >= (uint)ctx.Types.Count)
            {
                ctx.Soft("unknown type");
                return false;
            }
            var comp = ctx.Types[(int)index];
            if (comp.Kind != CompKind.Array || comp.Fields.Length == 0)
            {
                ctx.Soft("non-array type");
                return false;
            }
            field = comp.Fields[0];
            return true;
        }

        static VTy DefRef(uint index) =>
            VTy.FromRef(new RType { Heap = HeapKind.Def, Index = (int)index });

        static VTy NullDef(uint index) =>
            VTy.FromRef(new RType { Nullable = true, Heap = HeapKind.Def, Index = (int)index });

        void StructNew(uint index, bool useDefault)
        {
            if (!StructAt(index, out var fields))
            {
                stack.Add(StackType.Bot);
                return;
            }
            if (useDefault)
            {
                foreach (var field in fields)
                {
                    if (!Defaultable(field.Type))
                    {
                        ctx.Soft("field type is not defaultable");
                    }
                }
            }
            else
            {
                for (int i = fields.Length - 1; i >= 0; i--)
                {
                    PopExpect(fields[i].Type);
                }
            }
            stack.Add(DefRef(index));
            Emit(0xFB, useDefault ? 1 : 0, (int)index);
        }

        void StructGet(uint index, uint field, int extension)
        {
            DenyConst();
            if (!StructAt(index, out var fields) || field >= (uint)fields.Length)
            {
                if (fields.Length == 0 || field >= (uint)fields.Length)
                {
                    ctx.Soft("unknown field");
                }

                stack.Add(StackType.Bot);
                return;
            }
            var ft = fields[(int)field];
            bool packed = ft.Pack != 0;
            if ((extension >= 0) != packed)
            {
                ctx.Soft(packed ? "field is packed" : "field is unpacked");
            }

            PopExpect(NullDef(index));
            stack.Add(packed ? StackType.I32 : ft.Type);
            Emit(0xFB, extension < 0 ? 2 : extension == 0 ? 3 : 4, (int)index, (int)field);
        }

        void StructSet(uint index, uint field)
        {
            DenyConst();
            if (!StructAt(index, out var fields) || field >= (uint)fields.Length)
            {
                ctx.Soft("unknown field");
                stack.Add(StackType.Bot);
                return;
            }
            var ft = fields[(int)field];
            if (!ft.Mutable)
            {
                ctx.Soft("field is immutable");
            }

            PopExpect(ft.Type);
            PopExpect(NullDef(index));
            Emit(0xFB, 5, (int)index, (int)field);
        }

        void ArrayNew(uint index, bool useDefault)
        {
            if (!ArrayAt(index, out var field))
            {
                stack.Add(StackType.Bot);
                return;
            }
            if (useDefault && !Defaultable(field.Type))
            {
                ctx.Soft("array type is not defaultable");
            }
            // The length is on top of the repeated value.
            PopExpect(StackType.I32);
            if (!useDefault)
            {
                PopExpect(field.Type);
            }

            stack.Add(DefRef(index));
            Emit(0xFB, useDefault ? 7 : 6, (int)index);
        }

        void ArrayFixed(uint index, uint count)
        {
            if (!ArrayAt(index, out var field))
            {
                stack.Add(StackType.Bot);
                return;
            }
            if (count > 1_000_000)
            {
                ctx.Soft("type mismatch");
                stack.Add(DefRef(index));
                return;
            }
            for (uint n = 0; n < count; n++)
            {
                PopExpect(field.Type);
            }

            stack.Add(DefRef(index));
            Emit(0xFB, 8, (int)index, imm: count);
        }

        void ArrayFromData(uint index, uint data)
        {
            DenyConst();
            NoteData(data);
            if (!ArrayAt(index, out var field))
            {
                stack.Add(StackType.Bot);
                return;
            }
            if (field.Type.Kind is not (StackType.I32 or StackType.I64 or StackType.F32 or StackType.F64 or StackType.V128))
            {
                ctx.Soft("array type is not numeric or vector");
            }

            PopExpect(StackType.I32);
            PopExpect(StackType.I32);
            stack.Add(DefRef(index));
            Emit(0xFB, 9, (int)index, (int)data);
        }

        void ArrayFromElem(uint index, uint elem)
        {
            DenyConst();
            if (elem >= (uint)ctx.Elements.Count)
            {
                ctx.Soft("unknown element segment");
            }

            if (!ArrayAt(index, out var field))
            {
                stack.Add(StackType.Bot);
                return;
            }
            if (elem < (uint)ctx.Elements.Count &&
                !WasmTypes.Assignable(ctx.Types, ctx.Elements[(int)elem].Elem, ctx.Types, field.Type))
            {
                ctx.Soft("type mismatch");
            }

            PopExpect(StackType.I32);
            PopExpect(StackType.I32);
            stack.Add(DefRef(index));
            Emit(0xFB, 10, (int)index, (int)elem);
        }

        void ArrayGet(uint index, int extension)
        {
            DenyConst();
            if (!ArrayAt(index, out var field))
            {
                stack.Add(StackType.Bot);
                return;
            }
            bool packed = field.Pack != 0;
            if ((extension >= 0) != packed)
            {
                ctx.Soft(packed ? "array is packed" : "array is unpacked");
            }

            PopExpect(StackType.I32);
            PopExpect(NullDef(index));
            stack.Add(packed ? StackType.I32 : field.Type);
            Emit(0xFB, extension < 0 ? 11 : extension == 0 ? 12 : 13, (int)index);
        }

        void ArraySet(uint index)
        {
            DenyConst();
            if (!ArrayAt(index, out var field))
            {
                return;
            }

            if (!field.Mutable)
            {
                ctx.Soft("array is immutable");
            }

            PopExpect(field.Type);
            PopExpect(StackType.I32);
            PopExpect(NullDef(index));
            Emit(0xFB, 14, (int)index);
        }

        void ArrayFill(uint index)
        {
            DenyConst();
            if (!ArrayAt(index, out var field))
            {
                return;
            }

            if (!field.Mutable)
            {
                ctx.Soft("array is immutable");
            }

            PopExpect(StackType.I32);
            PopExpect(field.Type);
            PopExpect(StackType.I32);
            PopExpect(NullDef(index));
            Emit(0xFB, 16, (int)index);
        }

        void ArrayCopy(uint dest, uint src)
        {
            DenyConst();
            if (!ArrayAt(dest, out var to) || !ArrayAt(src, out var from))
            {
                return;
            }

            if (!to.Mutable)
            {
                ctx.Soft("array is immutable");
            }

            bool storage = to.Pack == from.Pack && (to.Pack != 0 || WasmTypes.Assignable(ctx.Types, from.Type, ctx.Types, to.Type));
            if (!storage)
            {
                ctx.Soft("array types do not match");
            }

            PopExpect(StackType.I32);
            PopExpect(StackType.I32);
            PopExpect(NullDef(src));
            PopExpect(StackType.I32);
            PopExpect(NullDef(dest));
            Emit(0xFB, 17, (int)dest, (int)src);
        }

        void ArrayInitData(uint index, uint data)
        {
            DenyConst();
            NoteData(data);
            if (!ArrayAt(index, out var field))
            {
                return;
            }

            if (!field.Mutable)
            {
                ctx.Soft("array is immutable");
            }

            if (field.Type.Kind is not (StackType.I32 or StackType.I64 or StackType.F32 or StackType.F64 or StackType.V128))
            {
                ctx.Soft("array type is not numeric or vector");
            }

            PopThreeI32();
            PopExpect(NullDef(index));
            Emit(0xFB, 18, (int)index, (int)data);
        }

        void ArrayInitElem(uint index, uint elem)
        {
            DenyConst();
            if (elem >= (uint)ctx.Elements.Count)
            {
                ctx.Soft("unknown element segment");
            }

            if (!ArrayAt(index, out var field))
            {
                return;
            }

            if (!field.Mutable)
            {
                ctx.Soft("array is immutable");
            }

            if (elem < (uint)ctx.Elements.Count &&
                !WasmTypes.Assignable(ctx.Types, ctx.Elements[(int)elem].Elem, ctx.Types, field.Type))
            {
                ctx.Soft("type mismatch");
            }

            PopThreeI32();
            PopExpect(NullDef(index));
            Emit(0xFB, 19, (int)index, (int)elem);
        }

        void ExternConvert(bool internalize)
        {
            var top = Pop();
            if (top.Kind == StackType.Bot)
            {
                stack.Add(StackType.Bot);
            }
            else if (!top.IsRef)
            {
                ctx.Soft("type mismatch");
                stack.Add(StackType.Bot);
            }
            else
            {
                var actual = WasmTypes.AsRef(top);
                var expect = new RType { Nullable = actual.Nullable, Heap = internalize ? HeapKind.Extern : HeapKind.Any };
                if (!WasmTypes.RefTest(ctx.Types, actual, ctx.Types, expect))
                {
                    ctx.Soft("type mismatch");
                }

                stack.Add(VTy.FromRef(new RType
                {
                    Nullable = actual.Nullable,
                    Heap = internalize ? HeapKind.Any : HeapKind.Extern,
                }));
            }
            Emit(0xFB, internalize ? 26 : 27);
        }

        void BrOnCast(bool fail)
        {
            DenyConst();
            byte flags = reader.ReadByte();
            if ((flags & 0xFC) != 0)
            {
                throw new MalformedException("malformed br_on_cast flags");
            }

            var target = Label(reader.ReadU32());
            var ht1 = ReadHeap(reader, ctx);
            var ht2 = ReadHeap(reader, ctx);
            var rt1 = new RType { Nullable = (flags & 1) != 0, Heap = ht1.Heap, Index = ht1.Index };
            var rt2 = new RType { Nullable = (flags & 2) != 0, Heap = ht2.Heap, Index = ht2.Index };
            if (!WasmTypes.RefTest(ctx.Types, rt2, ctx.Types, rt1))
            {
                ctx.Soft("type mismatch");
            }

            var label = target.Label;
            var diff = new RType { Nullable = rt2.Nullable ? false : rt1.Nullable, Heap = rt1.Heap, Index = rt1.Index };
            var needed = fail ? diff : rt2;
            if (label.Length == 0 || !label[^1].IsRef ||
                !WasmTypes.RefTest(ctx.Types, needed, ctx.Types, WasmTypes.AsRef(label[^1])))
            {
                ctx.Soft("type mismatch");
                Unreachable();
                return;
            }
            var prefix = label[..^1];
            PopExpect(VTy.FromRef(rt1));
            PopTypes(prefix);
            PushTypes(prefix);
            stack.Add(VTy.FromRef(fail ? rt2 : diff));
            int at = code.Count;
            int pc = target.Kind == ControlKind.Loop ? target.LoopPc : -1;
            // Bit 63 marks a cast branch so its patched target can live in A. Bit 62 selects the fail form.
            ulong marker = (1UL << 63) | (fail ? 1UL << 62 : 0);
            Emit(0xFB, pc, label.Length, target.Height, imm: PackHeap(rt1) | marker, immHi: PackHeap(rt2));
            if (target.Kind != ControlKind.Loop)
            {
                target.PatchIns.Add(at);
            }
        }

        static ulong PackHeap(RType type) =>
            (ulong)(uint)type.Index | ((ulong)(byte)type.Heap << 32) | (type.Nullable ? 1UL << 40 : 0);

        void Prefix()
        {
            uint sub = reader.ReadU32();
            if (sub > 17)
            {
                throw new MalformedException("illegal opcode");
            }

            DenyConst();
            switch (sub)
            {
                case 0 or 1:
                    PopExpect(StackType.F32);
                    stack.Add(StackType.I32);
                    break;
                case 2 or 3:
                    PopExpect(StackType.F64);
                    stack.Add(StackType.I32);
                    break;
                case 4 or 5:
                    PopExpect(StackType.F32);
                    stack.Add(StackType.I64);
                    break;
                case 6 or 7:
                    PopExpect(StackType.F64);
                    stack.Add(StackType.I64);
                    break;
                case 8:
                    uint init = reader.ReadU32();
                    int initMem = ReadBulkMemory();
                    NoteData(init);
                    CheckMemory(initMem);
                    PopExpect(StackType.I32);
                    PopExpect(StackType.I32);
                    PopExpect(IndexType(ctx.MemoryIndex64, initMem));
                    Emit(0xFC, 8, (int)init, initMem);
                    return;
                case 9:
                    uint drop = reader.ReadU32();
                    NoteData(drop);
                    Emit(0xFC, 9, (int)drop);
                    return;
                case 10:
                    int dstMem = ReadBulkMemory();
                    int srcMem = ReadBulkMemory();
                    CheckMemory(dstMem);
                    CheckMemory(srcMem);
                    var dstAddr = IndexType(ctx.MemoryIndex64, dstMem);
                    var srcAddr = IndexType(ctx.MemoryIndex64, srcMem);
                    PopExpect(Narrow(dstAddr, srcAddr));
                    PopExpect(srcAddr);
                    PopExpect(dstAddr);
                    Emit(0xFC, 10, dstMem, srcMem);
                    return;
                case 11:
                    int fillMem = ReadBulkMemory();
                    CheckMemory(fillMem);
                    PopExpect(IndexType(ctx.MemoryIndex64, fillMem));
                    PopExpect(StackType.I32);
                    PopExpect(IndexType(ctx.MemoryIndex64, fillMem));
                    Emit(0xFC, 11, fillMem);
                    return;
                case 12:
                    uint elem = reader.ReadU32();
                    uint table = reader.ReadU32();
                    if (table >= (uint)ctx.TableTypes.Count)
                    {
                        ctx.Soft("unknown table");
                    }

                    if (elem >= (uint)ctx.Elements.Count)
                    {
                        ctx.Soft("unknown element segment");
                    }
                    else if (table < (uint)ctx.TableValues.Count && !ElementFits(ctx, (int)elem, (int)table))
                    {
                        ctx.Soft("type mismatch");
                    }

                    var initIndex = IndexType(ctx.TableIndex64, (int)table);
                    PopExpect(StackType.I32);
                    PopExpect(StackType.I32);
                    PopExpect(initIndex);
                    Emit(0xFC, 12, (int)elem, (int)table);
                    return;
                case 13:
                    uint elemDrop = reader.ReadU32();
                    if (elemDrop >= (uint)ctx.Elements.Count)
                    {
                        ctx.Soft("unknown element segment");
                    }

                    Emit(0xFC, 13, (int)elemDrop);
                    return;
                case 14:
                    uint dst = reader.ReadU32();
                    uint src = reader.ReadU32();
                    if (dst >= (uint)ctx.TableTypes.Count || src >= (uint)ctx.TableTypes.Count)
                    {
                        ctx.Soft("unknown table");
                    }
                    else if (!TablesMatch(ctx, (int)dst, (int)src))
                    {
                        ctx.Soft("type mismatch");
                    }

                    var dstIndex = IndexType(ctx.TableIndex64, (int)dst);
                    var srcIndex = IndexType(ctx.TableIndex64, (int)src);
                    PopExpect(Narrow(dstIndex, srcIndex));
                    PopExpect(srcIndex);
                    PopExpect(dstIndex);
                    Emit(0xFC, 14, (int)dst, (int)src);
                    return;
                case 15:
                    uint grow = reader.ReadU32();
                    var growType = TableType(grow);
                    var growIndex = IndexType(ctx.TableIndex64, (int)grow);
                    PopExpect(growIndex);
                    PopExpect(growType);
                    stack.Add(growIndex);
                    Emit(0xFC, 15, (int)grow);
                    return;
                case 16:
                    uint sized = reader.ReadU32();
                    TableType(sized);
                    stack.Add(IndexType(ctx.TableIndex64, (int)sized));
                    Emit(0xFC, 16, (int)sized);
                    return;
                case 17:
                    uint fill = reader.ReadU32();
                    var fillType = TableType(fill);
                    var fillIndex = IndexType(ctx.TableIndex64, (int)fill);
                    PopExpect(fillIndex);
                    PopExpect(fillType);
                    PopExpect(fillIndex);
                    Emit(0xFC, 17, (int)fill);
                    return;
            }
            Emit(0xFC, (int)sub);
        }

        int ReadBulkMemory()
        {
            if (ctx.Edition < WasmEdition.Core30)
            {
                if (reader.ReadByte() != 0x00)
                {
                    throw new MalformedException("zero flag expected");
                }

                return 0;
            }
            uint raw = reader.ReadU32();
            return raw > int.MaxValue ? 0 : (int)raw;
        }

        void NoteData(uint index)
        {
            if (ctx.DataCount is uint count)
            {
                if (index >= count)
                {
                    ctx.Soft("unknown data segment");
                }
            }
            // Only function bodies require a data count section. A use inside a
            // constant expression is rejected as invalid, not malformed.
            else if (!constMode)
            {
                ctx.DataIndexUsed = true;
            }
        }

        void PopThreeI32()
        {
            PopExpect(StackType.I32);
            PopExpect(StackType.I32);
            PopExpect(StackType.I32);
        }

        void Simd()
        {
            uint sub = reader.ReadU32();
            if (ctx.Edition >= WasmEdition.Core30 && sub is >= 0x100 and <= 0x113)
            {
                Relaxed(sub);
                return;
            }
            if (!TryShape(sub, out var shape))
            {
                throw new MalformedException("illegal opcode");
            }

            if (shape.Kind != SimdKind.Const)
            {
                DenyConst();
            }

            int lane = 0;
            int mem = 0;
            ulong lo = 0, hi = 0;
            switch (shape.Kind)
            {
                case SimdKind.Load:
                case SimdKind.Store:
                case SimdKind.LoadLane:
                case SimdKind.StoreLane:
                    var (memory, align, offset) = ReadMemArg();
                    mem = memory;
                    lo = offset;
                    if (align > (uint)shape.Align)
                    {
                        ctx.Soft("alignment must not be larger than natural");
                    }

                    CheckMemory(mem);
                    if (shape.Lanes != 0)
                    {
                        lane = ReadLane(shape.Lanes);
                    }

                    break;
                case SimdKind.Const:
                case SimdKind.Shuffle:
                    Span<byte> raw = stackalloc byte[16];
                    for (int i = 0; i < 16; i++)
                    {
                        raw[i] = reader.ReadByte();
                        if (shape.Kind == SimdKind.Shuffle && raw[i] >= 32)
                        {
                            ctx.Soft("invalid lane index");
                        }
                    }
                    lo = BinaryPrimitives.ReadUInt64LittleEndian(raw);
                    hi = BinaryPrimitives.ReadUInt64LittleEndian(raw[8..]);
                    break;
                default:
                    if (shape.Lanes != 0)
                    {
                        lane = ReadLane(shape.Lanes);
                    }

                    break;
            }
            ApplySimd(shape, mem);
            Emit(0xFD, (int)sub, lane, mem, imm: lo, immHi: hi);
        }

        int ReadLane(int lanes)
        {
            byte lane = reader.ReadByte();
            // A lane index is one byte. A value inside that byte but past the lane count is invalid.
            if (lane >= lanes)
            {
                ctx.Soft("invalid lane index");
            }

            return lane;
        }

        void Relaxed(uint sub)
        {
            DenyConst();
            bool unary = sub is >= 0x101 and <= 0x104;
            bool ternary = sub is >= 0x105 and <= 0x10C || sub == 0x113;
            int arity = unary ? 1 : ternary ? 3 : 2;
            for (int i = 0; i < arity; i++)
            {
                PopExpect(StackType.V128);
            }

            stack.Add(StackType.V128);
            Emit(0xFD, (int)sub);
        }

        void ApplySimd(SimdShape shape, int mem)
        {
            var index = IndexType(ctx.MemoryIndex64, mem);
            switch (shape.Kind)
            {
                case SimdKind.Load:
                    PopExpect(index);
                    stack.Add(StackType.V128);
                    return;
                case SimdKind.Store:
                case SimdKind.StoreLane:
                    PopExpect(StackType.V128);
                    PopExpect(index);
                    return;
                case SimdKind.LoadLane:
                    PopExpect(StackType.V128);
                    PopExpect(index);
                    stack.Add(StackType.V128);
                    return;
                case SimdKind.Const:
                    stack.Add(StackType.V128);
                    return;
                case SimdKind.Shuffle:
                case SimdKind.Binary:
                    PopExpect(StackType.V128);
                    PopExpect(StackType.V128);
                    stack.Add(StackType.V128);
                    return;
                case SimdKind.Unary:
                    PopExpect(StackType.V128);
                    stack.Add(StackType.V128);
                    return;
                case SimdKind.Shift:
                    PopExpect(StackType.I32);
                    PopExpect(StackType.V128);
                    stack.Add(StackType.V128);
                    return;
                case SimdKind.Test:
                    PopExpect(StackType.V128);
                    stack.Add(StackType.I32);
                    return;
                case SimdKind.BitSelect:
                    PopExpect(StackType.V128);
                    PopExpect(StackType.V128);
                    PopExpect(StackType.V128);
                    stack.Add(StackType.V128);
                    return;
                case SimdKind.Splat:
                    PopExpect(shape.Scalar);
                    stack.Add(StackType.V128);
                    return;
                case SimdKind.Extract:
                    PopExpect(StackType.V128);
                    stack.Add(shape.Scalar);
                    return;
                case SimdKind.Replace:
                    PopExpect(shape.Scalar);
                    PopExpect(StackType.V128);
                    stack.Add(StackType.V128);
                    return;
            }
        }

        void Call()
        {
            DenyConst();
            uint index = reader.ReadU32();
            var type = index < (uint)ctx.Funcs.Count ? ctx.Funcs[(int)index] : EmptyType;
            if (index >= (uint)ctx.Funcs.Count)
            {
                ctx.Soft("unknown function");
            }

            PopTypes(type.Params);
            Emit(Op.Call, (int)index);
            PushTypes(type.Results);
        }

        void ReturnCall()
        {
            DenyConst();
            uint index = reader.ReadU32();
            var type = index < (uint)ctx.Funcs.Count ? ctx.Funcs[(int)index] : EmptyType;
            if (index >= (uint)ctx.Funcs.Count)
            {
                ctx.Soft("unknown function");
            }

            PopTypes(type.Params);
            MatchResults(type.Results);
            Unreachable();
            Emit(0x12, (int)index);
        }

        void CallRef(bool tail)
        {
            DenyConst();
            uint typeIndex = reader.ReadU32();
            var type = FunctionType(ctx, typeIndex);
            PopExpect(VTy.FromRef(new RType { Nullable = true, Heap = HeapKind.Def, Index = (int)typeIndex }));
            PopTypes(type.Params);
            if (tail)
            {
                MatchResults(type.Results);
                Unreachable();
            }
            Emit(tail ? (byte)0x15 : (byte)0x14, (int)typeIndex);
            if (!tail)
            {
                PushTypes(type.Results);
            }
        }

        void CallIndirect(bool tail)
        {
            DenyConst();
            uint typeIndex = reader.ReadU32();
            int tableIndex = 0;
            if (ctx.Edition == WasmEdition.Core10)
            {
                if (reader.ReadByte() != 0x00)
                {
                    throw new MalformedException("zero flag expected");
                }

                if (!ctx.HasTable)
                {
                    ctx.Soft("unknown table");
                }
            }
            else
            {
                uint raw = reader.ReadU32();
                tableIndex = raw > int.MaxValue ? 0 : (int)raw;
                if (raw >= (uint)ctx.TableTypes.Count)
                {
                    ctx.Soft("unknown table");
                }
                else if (!IndirectTable(ctx, (int)raw))
                {
                    ctx.Soft("type mismatch");
                }
            }
            var type = FunctionType(ctx, typeIndex);
            PopExpect(IndexType(ctx.TableIndex64, tableIndex));
            PopTypes(type.Params);
            if (tail)
            {
                MatchResults(type.Results);
                Unreachable();
            }
            Emit(tail ? (byte)0x13 : Op.CallIndirect, (int)typeIndex, tableIndex);
            if (!tail)
            {
                PushTypes(type.Results);
            }
        }

        void MatchResults(VTy[] actual)
        {
            var expect = ctrls[0].Label;
            if (actual.Length != expect.Length)
            {
                ctx.Soft("type mismatch");
                return;
            }
            for (int i = 0; i < actual.Length; i++)
            {
                if (!WasmTypes.Assignable(ctx.Types, actual[i], ctx.Types, expect[i]))
                {
                    ctx.Soft("type mismatch");
                }
            }
        }

        void Local(byte op)
        {
            DenyConst();
            uint index = reader.ReadU32();
            if (index >= (uint)locals.Length)
            {
                ctx.Soft("unknown local");
                if (op == Op.LocalGet)
                {
                    stack.Add(StackType.Bot);
                }
                else
                {
                    Pop();
                    if (op == Op.LocalTee)
                    {
                        stack.Add(StackType.Bot);
                    }
                }
                return;
            }
            var type = locals[(int)index];
            if (op == Op.LocalGet)
            {
                if (!Defaultable(type) && !init.Contains((int)index))
                {
                    ctx.Soft("uninitialized local");
                }

                stack.Add(type);
            }
            else
            {
                PopExpect(type);
                init.Add((int)index);
                if (op == Op.LocalTee)
                {
                    stack.Add(type);
                }
            }
            Emit(op, (int)index);
        }

        void Global(byte op)
        {
            uint index = reader.ReadU32();
            if (index >= (uint)ctx.Globals.Count)
            {
                ctx.Soft("unknown global");
                if (op == Op.GlobalGet)
                {
                    stack.Add(StackType.Bot);
                }
                else
                {
                    Pop();
                }

                if (constMode)
                {
                    ctx.Soft("constant expression required");
                }

                return;
            }
            var global = ctx.Globals[(int)index];
            if (op == Op.GlobalGet)
            {
                if (constMode && (global.Mutable ||
                    ctx.Edition < WasmEdition.Core30 && index >= (uint)ctx.GlobalImports))
                {
                    ctx.Soft("constant expression required");
                }

                stack.Add(global.Value);
            }
            else
            {
                DenyConst();
                if (!global.Mutable)
                {
                    ctx.Soft("global is immutable");
                }

                PopExpect(global.Value);
            }
            Emit(op, (int)index);
        }

        void MemoryAccess(byte op)
        {
            DenyConst();
            var (mem, align, offset) = ReadMemArg();
            if (align > NaturalAlign(op))
            {
                ctx.Soft("alignment must not be larger than natural");
            }

            CheckMemory(mem);
            var index = IndexType(ctx.MemoryIndex64, mem);
            if (op <= 0x35)
            {
                PopExpect(index);
                stack.Add(LoadResult(op));
            }
            else
            {
                PopExpect(StoreValue(op));
                PopExpect(index);
            }
            Emit(op, mem, imm: offset);
        }

        (int Mem, uint Align, ulong Offset) ReadMemArg()
        {
            if (ctx.Edition < WasmEdition.Core30)
            {
                uint align = reader.ReadU32();
                uint legacyAt = reader.ReadU32();
                if (align >= 32)
                {
                    throw new MalformedException("malformed memop flags");
                }

                return (0, align, legacyAt);
            }
            uint flags = reader.ReadU32();
            if (flags >= 0x80)
            {
                throw new MalformedException("malformed memop flags");
            }

            int mem = 0;
            if ((flags & 0x40) != 0)
            {
                uint raw = reader.ReadU32();
                mem = raw > int.MaxValue ? 0 : (int)raw;
                if (raw >= (uint)ctx.MemoryIndex64.Count)
                {
                    ctx.Soft("unknown memory");
                }
            }
            ulong at = reader.ReadU64();
            bool wide = mem >= 0 && mem < ctx.MemoryIndex64.Count && ctx.MemoryIndex64[mem];
            if (!wide && at > uint.MaxValue)
            {
                ctx.Soft("offset out of range");
            }

            return (mem, flags & 0x3F, at);
        }

        static StackType Narrow(StackType left, StackType right) =>
            left == StackType.I32 || right == StackType.I32 ? StackType.I32 : StackType.I64;

        void CheckMemory(int mem)
        {
            if (mem < 0 || mem >= ctx.MemoryIndex64.Count)
            {
                ctx.Soft("unknown memory");
            }
        }

        static StackType IndexType(List<bool> wide, int index) =>
            index >= 0 && index < wide.Count && wide[index] ? StackType.I64 : StackType.I32;

        void MemorySize()
        {
            DenyConst();
            int mem = ReadMemoryIndex();
            stack.Add(IndexType(ctx.MemoryIndex64, mem));
            Emit(0x3F, mem);
        }

        void MemoryGrow()
        {
            DenyConst();
            int mem = ReadMemoryIndex();
            var index = IndexType(ctx.MemoryIndex64, mem);
            PopExpect(index);
            stack.Add(index);
            Emit(0x40, mem);
        }

        int ReadMemoryIndex()
        {
            if (ctx.Edition < WasmEdition.Core30)
            {
                if (reader.ReadByte() != 0x00)
                {
                    throw new MalformedException("zero flag expected");
                }

                if (!ctx.HasMemory)
                {
                    ctx.Soft("unknown memory");
                }

                return 0;
            }
            uint raw = reader.ReadU32();
            int mem = raw > int.MaxValue ? 0 : (int)raw;
            CheckMemory(mem);
            return mem;
        }

        static readonly VTy ExnRef = VTy.FromRef(new RType { Nullable = false, Heap = HeapKind.Exn });
        static readonly VTy NullExnRef = VTy.FromRef(new RType { Nullable = true, Heap = HeapKind.Exn });

        void Throw()
        {
            DenyConst();
            uint index = reader.ReadU32();
            if (index >= (uint)ctx.Tags.Count)
            {
                ctx.Soft("unknown tag");
            }
            else
            {
                PopTypes(FunctionType(ctx, (uint)ctx.Tags[(int)index]).Params);
            }

            Unreachable();
            Emit(0x08, index > int.MaxValue ? 0 : (int)index);
        }

        void ThrowRef()
        {
            DenyConst();
            PopExpect(NullExnRef);
            Unreachable();
            Emit(0x0A);
        }

        void TryTable()
        {
            DenyConst();
            var blockType = ReadBlockType();
            int count = Count(reader);
            var catches = new ExnCatch[count];
            for (int i = 0; i < count; i++)
            {
                byte kind = reader.ReadByte();
                if (kind > 3)
                {
                    throw new MalformedException("malformed catch clause");
                }

                int tag = 0;
                VTy[] payload;
                if (kind >= 2)
                {
                    payload = kind == 2 ? NoTypes : [ExnRef];
                }
                else
                {
                    uint raw = reader.ReadU32();
                    if (raw >= (uint)ctx.Tags.Count)
                    {
                        ctx.Soft("unknown tag");
                        payload = NoTypes;
                    }
                    else
                    {
                        tag = (int)raw;
                        var args = FunctionType(ctx, (uint)ctx.Tags[tag]).Params;
                        if (kind == 0)
                        {
                            payload = args;
                        }
                        else
                        {
                            payload = new VTy[args.Length + 1];
                            args.CopyTo(payload, 0);
                            payload[^1] = ExnRef;
                        }
                    }
                }
                var target = Label(reader.ReadU32());
                if (payload.Length != target.Label.Length)
                {
                    ctx.Soft("type mismatch");
                }
                else
                {
                    for (int n = 0; n < payload.Length; n++)
                    {
                        if (!WasmTypes.Assignable(ctx.Types, payload[n], ctx.Types, target.Label[n]))
                        {
                            ctx.Soft("type mismatch");
                        }
                    }
                }
                catches[i] = new ExnCatch { Kind = kind, Tag = tag, Branch = AddBranch(target) };
            }
            // Catches were resolved against the labels outside this try.
            int handler = handlers.Count;
            handlers.Add(new TryHandler { Start = code.Count, Catches = catches });
            PushCtrl(ControlKind.Try, blockType.Inputs, blockType.Outputs, loopPc: -1, ifPc: -1);
            ctrls[^1].Handler = handler;
        }

        void BrTable()
        {
            DenyConst();
            int count = Count(reader);
            var labels = new uint[count];
            for (int i = 0; i < count; i++)
            {
                labels[i] = reader.ReadU32();
            }

            var defaultLabel = Label(reader.ReadU32());
            PopExpect(StackType.I32);
            var expected = defaultLabel.Label;
            for (int i = 0; i < count; i++)
            {
                var label = Label(labels[i]).Label;
                // Core 1.0 requires every br_table label to have the same type.
                // Core 2.0 matches each label against the stack, where bottom matches any type.
                if (ctx.Edition == WasmEdition.Core10 && !Same(label, expected))
                {
                    ctx.Soft("type mismatch");
                }

                CheckBranch(label, expected);
            }
            CheckBranch(expected, expected);
            PopTypes(expected);
            Unreachable();
            int start = branches.Count;
            for (int i = 0; i < count; i++)
            {
                AddBranch(Label(labels[i]));
            }

            AddBranch(defaultLabel);
            Emit(Op.BrTable, start, count);
        }

        void BranchTo(byte op, Ctrl target, bool conditional)
        {
            if (conditional)
            {
                PopExpect(StackType.I32);
                PopTypes(target.Label);
                PushTypes(target.Label);
            }
            else
            {
                PopTypes(target.Label);
                Unreachable();
            }
            int at = code.Count;
            int pc = target.Kind == ControlKind.Loop ? target.LoopPc : -1;
            Emit(op, pc, target.Label.Length, target.Height);
            if (target.Kind != ControlKind.Loop)
            {
                target.PatchIns.Add(at);
            }
        }

        int AddBranch(Ctrl target)
        {
            branches.Add(new Branch
            {
                Pc = target.Kind == ControlKind.Loop ? target.LoopPc : -1,
                Arity = target.Label.Length,
                Height = target.Height,
            });
            if (target.Kind != ControlKind.Loop)
            {
                target.PatchBr.Add(branches.Count - 1);
            }

            return branches.Count - 1;
        }

        void Else()
        {
            if (ctrls.Count == 0 || ctrls[^1].Kind != ControlKind.If)
            {
                throw new MalformedException("unexpected else");
            }

            var frame = ctrls[^1];
            PopTypes(frame.End);
            if (stack.Count != frame.Height)
            {
                ctx.Soft("type mismatch");
            }

            if (stack.Count > frame.Height)
            {
                stack.RemoveRange(frame.Height, stack.Count - frame.Height);
            }

            ctrls.RemoveAt(ctrls.Count - 1);
            init = new HashSet<int>(frame.Init);
            int jumpAt = code.Count;
            Emit(Op.Jump);
            var ifIns = code[frame.IfPc];
            ifIns.A = code.Count;
            code[frame.IfPc] = ifIns;
            PushTypes(frame.Start);
            var next = new Ctrl
            {
                Kind = ControlKind.Else,
                Height = frame.Height,
                IfPc = frame.IfPc,
                Start = frame.Start,
                Label = frame.End,
                End = frame.End,
                Init = frame.Init,
            };
            next.PatchIns.AddRange(frame.PatchIns);
            next.PatchBr.AddRange(frame.PatchBr);
            next.PatchIns.Add(jumpAt);
            ctrls.Add(next);
        }

        bool End()
        {
            if (ctrls.Count == 0)
            {
                throw new MalformedException("unexpected end");
            }

            var frame = ctrls[^1];
            PopTypes(frame.End);
            if (stack.Count != frame.Height)
            {
                ctx.Soft("type mismatch");
            }

            if (stack.Count > frame.Height)
            {
                stack.RemoveRange(frame.Height, stack.Count - frame.Height);
            }

            ctrls.RemoveAt(ctrls.Count - 1);
            init = new HashSet<int>(frame.Init);
            if (frame.Kind == ControlKind.Func)
            {
                Emit(Op.Return, frame.End.Length);
                Patch(frame, code.Count - 1);
                return true;
            }
            int target = code.Count;
            if (frame.Kind == ControlKind.Try)
            {
                handlers[frame.Handler].End = target;
            }

            if (frame.Kind == ControlKind.If && !Same(frame.Start, frame.End))
            {
                ctx.Soft("type mismatch");
            }

            if (frame.Kind == ControlKind.If)
            {
                var ifIns = code[frame.IfPc];
                ifIns.A = target;
                code[frame.IfPc] = ifIns;
            }
            Patch(frame, target);
            PushTypes(frame.End);
            return false;
        }

        (VTy[] Inputs, VTy[] Outputs) ReadBlockType()
        {
            if (ctx.Edition == WasmEdition.Core10)
            {
                byte legacy = reader.ReadByte();
                if (legacy == 0x40)
                {
                    return (NoTypes, NoTypes);
                }

                if (legacy is >= 0x7C and <= 0x7F)
                {
                    return (NoTypes, [ToStack((ValType)legacy)]);
                }

                throw new MalformedException("malformed block type");
            }
            byte first = reader.ReadByte();
            if (first == 0x40)
            {
                return (NoTypes, NoTypes);
            }
            // (ref ht) and (ref null ht) are value types, not negative type indices.
            if (ctx.Edition >= WasmEdition.Core30 && first is 0x63 or 0x64)
            {
                if (!TryReadRef(reader, ctx, first, out var refType))
                {
                    throw new MalformedException("malformed block type");
                }

                return (NoTypes, [refType]);
            }
            long value = ReadS33(reader, first);
            if (value < 0)
            {
                VTy? stacked = value switch
                {
                    -1 => StackType.I32,
                    -2 => StackType.I64,
                    -3 => StackType.F32,
                    -4 => StackType.F64,
                    -5 => StackType.V128,
                    -16 => ctx.Edition >= WasmEdition.Core30
                        ? VTy.FromRef(new RType { Nullable = true, Heap = HeapKind.Func }) : StackType.FuncRef,
                    -17 => ctx.Edition >= WasmEdition.Core30
                        ? VTy.FromRef(new RType { Nullable = true, Heap = HeapKind.Extern }) : StackType.ExternRef,
                    _ => HeapBlock(value),
                };
                if (stacked is null)
                {
                    throw new MalformedException("malformed block type");
                }

                return (NoTypes, [stacked.Value]);
            }
            if ((ulong)value >= (uint)ctx.Types.Count)
            {
                ctx.Soft("unknown type");
                return (NoTypes, NoTypes);
            }
            var type = FunctionType(ctx, (uint)value);
            return (type.Params, type.Results);
        }

        VTy? HeapBlock(long value)
        {
            if (ctx.Edition < WasmEdition.Core30)
            {
                return null;
            }

            HeapKind? heap = value switch
            {
                -12 => HeapKind.NoExn,
                -13 => HeapKind.NoFunc,
                -14 => HeapKind.NoExtern,
                -15 => HeapKind.None,
                -18 => HeapKind.Any,
                -19 => HeapKind.Eq,
                -20 => HeapKind.I31,
                -21 => HeapKind.Struct,
                -22 => HeapKind.Array,
                -23 => HeapKind.Exn,
                _ => null,
            };
            return heap is HeapKind kind ? VTy.FromRef(new RType { Nullable = true, Heap = kind }) : null;
        }

        Ctrl Label(uint index)
        {
            if (index >= (uint)ctrls.Count)
            {
                ctx.Soft("unknown label");
                return ctrls[^1];
            }
            return ctrls[ctrls.Count - 1 - (int)index];
        }

        void PushCtrl(ControlKind kind, VTy[] inputs, VTy[] outputs, int loopPc, int ifPc)
        {
            PopTypes(inputs);
            int height = stack.Count;
            PushTypes(inputs);
            ctrls.Add(new Ctrl
            {
                Kind = kind,
                Height = height,
                LoopPc = loopPc,
                IfPc = ifPc,
                Start = inputs,
                Label = kind == ControlKind.Loop ? inputs : outputs,
                End = outputs,
                Init = new HashSet<int>(init),
            });
        }

        static bool Defaultable(VTy type) =>
            type.Kind != StackType.Ref || type.Ref.Nullable;

        void Unreachable()
        {
            var frame = ctrls[^1];
            if (stack.Count > frame.Height)
            {
                stack.RemoveRange(frame.Height, stack.Count - frame.Height);
            }

            frame.Unreachable = true;
        }

        VTy Pop()
        {
            var frame = ctrls[^1];
            if (stack.Count <= frame.Height)
            {
                if (!frame.Unreachable)
                {
                    ctx.Soft("type mismatch");
                }

                return StackType.Bot;
            }
            var type = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return type;
        }

        void PopExpect(VTy expect)
        {
            var actual = Pop();
            if (actual.Kind == StackType.Bot || expect.Kind == StackType.Bot)
            {
                return;
            }

            bool match = ctx.Edition >= WasmEdition.Core30
                ? WasmTypes.Assignable(ctx.Types, actual, ctx.Types, expect)
                : actual == expect;
            if (!match)
            {
                ctx.Soft("type mismatch");
            }
        }

        void PopTypes(VTy[] types)
        {
            for (int i = types.Length - 1; i >= 0; i--)
            {
                PopExpect(types[i]);
            }
        }

        void PushTypes(VTy[] types)
        {
            foreach (var type in types)
            {
                stack.Add(type);
            }
        }

        void DenyConst()
        {
            if (constMode)
            {
                ctx.Soft("constant expression required");
            }
        }

        void Emit(byte op, int a = 0, int b = 0, int d = 0, ulong imm = 0, ulong immHi = 0) =>
            code.Add(new Instr { Op = op, A = a, B = b, D = d, Imm = imm, ImmHi = immHi });

        void Patch(Ctrl frame, int pc)
        {
            foreach (int index in frame.PatchIns)
            {
                var ins = code[index];
                ins.A = pc;
                code[index] = ins;
            }
            for (int i = 0; i < frame.PatchBr.Count; i++)
            {
                int index = frame.PatchBr[i];
                var branch = branches[index];
                branch.Pc = pc;
                branches[index] = branch;
            }
        }

        void CheckBranch(VTy[] label, VTy[] expected)
        {
            if (label.Length != expected.Length)
            {
                ctx.Soft("type mismatch");
                return;
            }
            var defined = ctx.Types;
            for (int i = 0; i < label.Length; i++)
            {
                var actual = PeekFromTop(label.Length - 1 - i);
                if (actual.Kind == StackType.Bot)
                {
                    continue;
                }

                bool match = ctx.Edition >= WasmEdition.Core30
                    ? WasmTypes.Assignable(defined, actual, defined, label[i])
                    : actual == label[i];
                if (!match)
                {
                    ctx.Soft("type mismatch");
                }
            }
        }

        VTy PeekFromTop(int depth)
        {
            int index = stack.Count - 1 - depth;
            var frame = ctrls[^1];
            if (index < frame.Height)
            {
                if (!frame.Unreachable)
                {
                    ctx.Soft("type mismatch");
                }

                return StackType.Bot;
            }
            return stack[index];
        }

        static bool Same(VTy[] left, VTy[] right)
        {
            if (left.Length != right.Length)
            {
                return false;
            }

            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                {
                    return false;
                }
            }

            return true;
        }

        void Numeric(byte op)
        {
            // Core 3.0 constant expressions may add, subtract, and multiply integers.
            bool constArith = constMode && ctx.Edition >= WasmEdition.Core30
                && op is 0x6A or 0x6B or 0x6C or 0x7C or 0x7D or 0x7E;
            if (!constArith)
            {
                DenyConst();
            }

            var (top, second, result) = Effect(op);
            PopExpect(top);
            if (second is StackType other)
            {
                PopExpect(other);
            }

            stack.Add(result);
            Emit(op);
        }

        static (StackType Top, StackType? Second, StackType Result) Effect(byte op)
        {
            if (op == 0x45)
            {
                return (StackType.I32, null, StackType.I32);
            }

            if (op <= 0x4F)
            {
                return (StackType.I32, StackType.I32, StackType.I32);
            }

            if (op == 0x50)
            {
                return (StackType.I64, null, StackType.I32);
            }

            if (op <= 0x5A)
            {
                return (StackType.I64, StackType.I64, StackType.I32);
            }

            if (op <= 0x60)
            {
                return (StackType.F32, StackType.F32, StackType.I32);
            }

            if (op <= 0x66)
            {
                return (StackType.F64, StackType.F64, StackType.I32);
            }

            if (op <= 0x69)
            {
                return (StackType.I32, null, StackType.I32);
            }

            if (op <= 0x78)
            {
                return (StackType.I32, StackType.I32, StackType.I32);
            }

            if (op <= 0x7B)
            {
                return (StackType.I64, null, StackType.I64);
            }

            if (op <= 0x8A)
            {
                return (StackType.I64, StackType.I64, StackType.I64);
            }

            if (op <= 0x91)
            {
                return (StackType.F32, null, StackType.F32);
            }

            if (op <= 0x98)
            {
                return (StackType.F32, StackType.F32, StackType.F32);
            }

            if (op <= 0x9F)
            {
                return (StackType.F64, null, StackType.F64);
            }

            if (op <= 0xA6)
            {
                return (StackType.F64, StackType.F64, StackType.F64);
            }

            return op switch
            {
                0xA7 => (StackType.I64, null, StackType.I32),
                0xA8 or 0xA9 => (StackType.F32, null, StackType.I32),
                0xAA or 0xAB => (StackType.F64, null, StackType.I32),
                0xAC or 0xAD => (StackType.I32, null, StackType.I64),
                0xAE or 0xAF => (StackType.F32, null, StackType.I64),
                0xB0 or 0xB1 => (StackType.F64, null, StackType.I64),
                0xB2 or 0xB3 => (StackType.I32, null, StackType.F32),
                0xB4 or 0xB5 => (StackType.I64, null, StackType.F32),
                0xB6 => (StackType.F64, null, StackType.F32),
                0xB7 or 0xB8 => (StackType.I32, null, StackType.F64),
                0xB9 or 0xBA => (StackType.I64, null, StackType.F64),
                0xBB => (StackType.F32, null, StackType.F64),
                0xBC => (StackType.F32, null, StackType.I32),
                0xBD => (StackType.F64, null, StackType.I64),
                0xBE => (StackType.I32, null, StackType.F32),
                0xBF => (StackType.I64, null, StackType.F64),
                _ => throw new MalformedException($"unknown opcode 0x{op:X2}"),
            };
        }

        static uint NaturalAlign(byte op) => op switch
        {
            0x28 or 0x2A or 0x36 or 0x38 => 2,
            0x29 or 0x2B or 0x37 or 0x39 => 3,
            0x2E or 0x2F or 0x32 or 0x33 or 0x3B or 0x3D => 1,
            0x34 or 0x35 or 0x3E => 2,
            _ => 0,
        };

        static StackType LoadResult(byte op) => op switch
        {
            0x29 or 0x2B or >= 0x30 and <= 0x35 => op == 0x2B ? StackType.F64 : StackType.I64,
            0x2A => StackType.F32,
            _ => StackType.I32,
        };

        static StackType StoreValue(byte op) => op switch
        {
            0x37 or 0x3C or 0x3D or 0x3E => StackType.I64,
            0x38 => StackType.F32,
            0x39 => StackType.F64,
            _ => StackType.I32,
        };

        sealed class Ctrl
        {
            public ControlKind Kind;
            public int Height;
            public int LoopPc;
            public int IfPc;
            public VTy[] Start = NoTypes;
            public VTy[] Label = NoTypes;
            public VTy[] End = NoTypes;
            public bool Unreachable;
            public int Handler;
            public HashSet<int> Init = [];
            public readonly List<int> PatchIns = new();
            public readonly List<int> PatchBr = new();
        }
    }

    enum SimdKind : byte
    {
        Bad, Load, Store, LoadLane, StoreLane, Const, Shuffle, Binary, Unary, Shift, Test, BitSelect, Splat, Extract, Replace,
    }

    readonly record struct SimdShape(SimdKind Kind, int Align = 0, int Size = 0, int Lanes = 0, StackType Scalar = StackType.I32);

    static bool TryShape(uint op, out SimdShape shape)
    {
        shape = op switch
        {
            0x00 => new(SimdKind.Load, 4, 16),
            0x01 or 0x02 or 0x03 or 0x04 or 0x05 or 0x06 => new(SimdKind.Load, 3, 8),
            0x07 => new(SimdKind.Load, 0, 1),
            0x08 => new(SimdKind.Load, 1, 2),
            0x09 => new(SimdKind.Load, 2, 4),
            0x0A => new(SimdKind.Load, 3, 8),
            0x0B => new(SimdKind.Store, 4, 16),
            0x0C => new(SimdKind.Const),
            0x0D => new(SimdKind.Shuffle),
            0x0E or (>= 0x23 and <= 0x4C) or 0x4E or 0x4F or 0x50 or 0x51 or 0x65 or 0x66
                or (>= 0x6E and <= 0x73) or (>= 0x76 and <= 0x79) or 0x7B or 0x82 or 0x85 or 0x86
                or (>= 0x8E and <= 0x93) or 0x95 or (>= 0x96 and <= 0x99) or 0x9B
                or (>= 0x9C and <= 0x9F) or 0xAE or 0xB1 or 0xB5 or (>= 0xB6 and <= 0xB9) or 0xBA
                or (>= 0xBC and <= 0xBF) or 0xCE or 0xD1 or 0xD5 or (>= 0xD6 and <= 0xDB)
                or (>= 0xDC and <= 0xDF) or (>= 0xE4 and <= 0xEB) or (>= 0xF0 and <= 0xF7)
                => new(SimdKind.Binary),
            0x0F or 0x10 or 0x11 => new(SimdKind.Splat, Scalar: StackType.I32),
            0x12 => new(SimdKind.Splat, Scalar: StackType.I64),
            0x13 => new(SimdKind.Splat, Scalar: StackType.F32),
            0x14 => new(SimdKind.Splat, Scalar: StackType.F64),
            0x15 or 0x16 => new(SimdKind.Extract, Lanes: 16, Scalar: StackType.I32),
            0x17 => new(SimdKind.Replace, Lanes: 16, Scalar: StackType.I32),
            0x18 or 0x19 => new(SimdKind.Extract, Lanes: 8, Scalar: StackType.I32),
            0x1A => new(SimdKind.Replace, Lanes: 8, Scalar: StackType.I32),
            0x1B => new(SimdKind.Extract, Lanes: 4, Scalar: StackType.I32),
            0x1C => new(SimdKind.Replace, Lanes: 4, Scalar: StackType.I32),
            0x1D => new(SimdKind.Extract, Lanes: 2, Scalar: StackType.I64),
            0x1E => new(SimdKind.Replace, Lanes: 2, Scalar: StackType.I64),
            0x1F => new(SimdKind.Extract, Lanes: 4, Scalar: StackType.F32),
            0x20 => new(SimdKind.Replace, Lanes: 4, Scalar: StackType.F32),
            0x21 => new(SimdKind.Extract, Lanes: 2, Scalar: StackType.F64),
            0x22 => new(SimdKind.Replace, Lanes: 2, Scalar: StackType.F64),
            0x4D or 0x5E or 0x5F or 0x60 or 0x61 or 0x62 or (>= 0x67 and <= 0x6A) or 0x74 or 0x75 or 0x7A
                or (>= 0x7C and <= 0x7F) or 0x80 or 0x81 or (>= 0x87 and <= 0x8A) or 0x94
                or 0xA0 or 0xA1 or (>= 0xA7 and <= 0xAA) or 0xC0 or 0xC1 or (>= 0xC7 and <= 0xCA)
                or 0xE0 or 0xE1 or 0xE3 or 0xEC or 0xED or 0xEF
                or (>= 0xF8 and <= 0xFF)
                => new(SimdKind.Unary),
            0x52 => new(SimdKind.BitSelect),
            0x53 or 0x63 or 0x64 or 0x83 or 0x84 or 0xA3 or 0xA4 or 0xC3 or 0xC4 => new(SimdKind.Test),
            0x54 => new(SimdKind.LoadLane, 0, 1, 16),
            0x55 => new(SimdKind.LoadLane, 1, 2, 8),
            0x56 => new(SimdKind.LoadLane, 2, 4, 4),
            0x57 => new(SimdKind.LoadLane, 3, 8, 2),
            0x58 => new(SimdKind.StoreLane, 0, 1, 16),
            0x59 => new(SimdKind.StoreLane, 1, 2, 8),
            0x5A => new(SimdKind.StoreLane, 2, 4, 4),
            0x5B => new(SimdKind.StoreLane, 3, 8, 2),
            0x5C => new(SimdKind.Load, 2, 4),
            0x5D => new(SimdKind.Load, 3, 8),
            0x6B or 0x6C or 0x6D or 0x8B or 0x8C or 0x8D or 0xAB or 0xAC or 0xAD or 0xCB or 0xCC or 0xCD
                => new(SimdKind.Shift),
            _ => default,
        };
        return shape.Kind != SimdKind.Bad;
    }
}
