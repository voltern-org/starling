// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Kernel;

/// <summary>
/// The opcodes the kernel interpreter runs, numbered without gaps. Each one
/// has the operands and the meaning of the <see cref="Opcode"/> of the same
/// name; the verifier writes this number over the opcode byte in the kernel's
/// copy of the code.
/// </summary>
internal enum Op : byte
{
    Halt,
    LoadConst,
    LoadFunction,
    MakeClosure,
    LoadTrue,
    LoadFalse,
    LoadNull,
    LoadUndefined,
    LoadZero,
    LoadLocal,
    StoreLocal,
    DeclareLocal,
    InitCellLocal,
    InitCellLocalTdz,
    LoadCellLocal,
    LoadCellLocalChecked,
    StoreCellLocal,
    PromoteParamCell,
    LoadUpvalue,
    LoadUpvalueChecked,
    StoreUpvalue,
    LoadGlobalChecked,
    StoreGlobal,
    DeclareGlobalVar,
    GlobalDeclInstantiation,
    Pop,
    Dup,
    Add,
    Sub,
    Mul,
    Neg,
    Inc,
    Dec,
    BitAnd,
    BitOr,
    BitXor,
    Shl,
    Ushr,
    Lt,
    LtEq,
    Gt,
    StrictEq,
    LoadProperty,
    StoreProperty,
    DefineDataProperty,
    LoadComputed,
    StoreComputed,
    NewObject,
    NewArray,
    ArrayAppend,
    Call,
    CallMethod,
    New,
    Return,
    ReturnUndefined,
    Jump,
    JumpIfTrue,
    JumpIfFalse,
    EnterTry,
    LeaveTry,
    EndFinally,
    GetIterator,
    ForOfStep,
    IteratorCloseFinally,
    LoadThisChecked,
    BuildClass,
    EnterClassDefinition,
    ExitClassDefinition,
}

internal enum InlineCacheKind : byte
{
    Empty,

    /// <summary>Read a data slot of the receiver.</summary>
    OwnSlot,

    /// <summary>Read a data slot of an object on the prototype chain.</summary>
    ProtoSlot,

    /// <summary>Call the getter of an accessor on the prototype chain.</summary>
    ProtoGetter,

    /// <summary>Read the length of an array.</summary>
    ArrayLength,

    /// <summary>Write a writable data slot of the receiver.</summary>
    StoreSlot,

    /// <summary>Add a property through [[Set]]: no object on the prototype
    /// chain has a setter or a read-only property of the name.</summary>
    StoreAdd,

    /// <summary>Add a property through CreateDataProperty.</summary>
    DefineAdd,
}

/// <summary>
/// One inline cache. An entry applies only to a receiver whose shape id is
/// <see cref="ShapeId"/>. The prototype kinds and <see cref="InlineCacheKind.StoreAdd"/>
/// also need the VM's prototype epoch to equal <see cref="Epoch"/>: a shape
/// fixes the receiver's prototype, and the epoch changes when any object used
/// as a prototype gains or redefines a property or is freed. So the chain
/// walked when the entry was filled is the chain now, and <see cref="Slot"/>
/// still points into a live object on it.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct InlineCache
{
    public uint ShapeId;
    public InlineCacheKind Kind;

    /// <summary>Own slot: a byte offset in the receiver when zero or more,
    /// else the complement of an index into its aux cell.</summary>
    public int Offset;
    public uint Epoch;
    public uint NextShapeId;

    /// <summary>The slot of the holder, for the prototype kinds and for a global.</summary>
    public Value* Slot;
}

/// <summary>The kernel's verified copy of one <see cref="Chunk"/>, for one VM.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CodeBlock
{
    public byte* Code;
    public int CodeLength;

    /// <summary>The number constants by constant index. Undefined elsewhere.</summary>
    public Value* Constants;

    /// <summary>The atom of each string constant by constant index. -1 elsewhere.</summary>
    public int* Atoms;

    /// <summary>The <see cref="FunctionInfo"/> of each function constant by constant index. Null elsewhere.</summary>
    public FunctionInfo** Functions;
    public int ConstantCount;
    public InlineCache* Caches;
    public int CacheCount;

    /// <summary>One cache per constant index, for the global-name opcodes.</summary>
    public InlineCache* GlobalCaches;
    public int LocalCount;

    /// <summary>Operand stack slots a frame needs above its locals.</summary>
    public int MaxStack;

    /// <summary>The largest upvalue index the code reads. -1 when it reads none.</summary>
    public int MaxUpvalue;
    public bool IsStrict;

    /// <summary>Index of the chunk in the VM's list, for the managed constants.</summary>
    public int ChunkIndex;
}

[Flags]
internal enum FunctionFlags
{
    None = 0,
    Strict = 1,

    /// <summary>A class constructor: <c>new</c> only.</summary>
    ClassConstructor = 2,

    /// <summary>A method: no <c>new</c>.</summary>
    Method = 4,
}

/// <summary>What the VM knows about one function template.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FunctionInfo
{
    /// <summary>Null until the first call, as the body compiles on first use.</summary>
    public CodeBlock* Code;
    public FunctionFlags Flags;
    public int CaptureCount;

    /// <summary>Index of the template in the VM's list.</summary>
    public int TemplateIndex;
}

/// <summary>The chunk uses a feature outside the kernel's subset.</summary>
public sealed class KernelUnsupportedException : Exception
{
    public KernelUnsupportedException()
    {
    }

    public KernelUnsupportedException(string message)
        : base(message)
    {
    }

    public KernelUnsupportedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Copies a chunk into native memory and proves what the interpreter then
/// assumes without a check: every opcode is in the subset, every operand
/// names a local, constant or cache that exists and has the right type, every
/// jump lands on an instruction, and the operand stack stays between zero and
/// <see cref="CodeBlock.MaxStack"/> on every path.
/// </summary>
internal static unsafe class CodeBlockBuilder
{
    private enum Operand : byte
    {
        None,
        Local,
        Upvalue,
        Number,
        Function,
        Class,
        GlobalDecls,
        Name,
        NameAndCache,
        Count,
        Jump,
        ForOf,
        Try,
    }

    private readonly record struct Instruction(Op Op, Operand Operand, int Pops, int Pushes, bool Ends = false);

    // Slots above the verified depth that an opcode may use to root a cell while it allocates another.
    private const int ScratchSlots = 2;

    public static CodeBlock* Build(KernelVm vm, Chunk chunk, int chunkIndex)
    {
        if (chunk.HasPrologue || chunk.CapturesWith || chunk.HasDirectEval || chunk.ReadsArgumentsProperty
            || chunk.IsArrow || chunk.DerivedThisSlot != -1 || chunk.IsInitializer)
        {
            throw new KernelUnsupportedException($"Chunk '{chunk.Name}' needs a frame feature outside the kernel subset.");
        }

        var source = chunk.Code;
        var length = source.Length;
        var constants = chunk.Constants;
        var cacheCount = chunk.Caches.Length;
        var starts = new bool[length + 1];
        var maxUpvalue = -1;

        // Pass 1: decode in order, check each operand, and mark where instructions start.
        for (var at = 0; at < length;)
        {
            starts[at] = true;
            var info = Describe((Opcode)source[at], chunk, at);
            var operandAt = at + 1;
            var size = OperandSize(info.Operand);
            if (operandAt + size > length)
            {
                throw Invalid(chunk, at, "the operand runs past the end of the code");
            }

            var operands = source.AsSpan(operandAt, size);
            switch (info.Operand)
            {
                case Operand.Local:
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(operands) < chunk.LocalCount, chunk, at, "the local slot is out of range");
                    break;
                case Operand.Upvalue:
                    maxUpvalue = Math.Max(maxUpvalue, BinaryPrimitives.ReadUInt16LittleEndian(operands));
                    break;
                case Operand.Number:
                    Require(Constant(chunk, at, operands) is double, chunk, at, "the constant is not a number");
                    break;
                case Operand.Function:
                    Require(Constant(chunk, at, operands) is JsFunction, chunk, at, "the constant is not a function");
                    break;
                case Operand.Class:
                    // A base class would be one more operand on the stack.
                    Require(Constant(chunk, at, operands) is ClassTemplate { HasExtends: false }, chunk, at, "the constant is not a class without a base class");
                    break;
                case Operand.GlobalDecls:
                    Require(Constant(chunk, at, operands) is GlobalDecls, chunk, at, "the constant is not a declaration list");
                    break;
                case Operand.Name:
                    Require(Constant(chunk, at, operands) is string, chunk, at, "the constant is not a name");
                    break;
                case Operand.NameAndCache:
                    Require(Constant(chunk, at, operands) is string, chunk, at, "the constant is not a name");
                    var cacheId = BinaryPrimitives.ReadUInt16LittleEndian(operands[2..]);
                    Require(cacheId == 0xFFFF || cacheId < cacheCount, chunk, at, "the cache id is out of range");
                    break;
                case Operand.ForOf:
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(operands) < chunk.LocalCount, chunk, at, "the local slot is out of range");
                    break;
                default:
                    break;
            }

            at = operandAt + size;
        }

        // Pass 2: follow every path with the operand stack depth.
        var depths = new int[length];
        Array.Fill(depths, -1);
        var work = new Stack<int>();
        var maxDepth = 0;
        Visit(0, 0);
        while (work.Count > 0)
        {
            var at = work.Pop();
            var info = Describe((Opcode)source[at], chunk, at);
            var operandAt = at + 1;
            var next = operandAt + OperandSize(info.Operand);
            var operands = source.AsSpan(operandAt, next - operandAt);
            var pops = info.Pops;
            if (info.Operand == Operand.Count)
            {
                pops += operands[0];
            }

            var depth = depths[at] - pops;
            Require(depth >= 0, chunk, at, "the operand stack would underflow");
            depth += info.Pushes;
            maxDepth = Math.Max(maxDepth, depth);

            switch (info.Operand)
            {
                case Operand.Jump:
                    Visit(Target(chunk, at, next, BinaryPrimitives.ReadInt32LittleEndian(operands)), depth);
                    break;
                case Operand.ForOf:
                    // The jump is the exit, which pushes nothing; the fall-through holds the next value.
                    Visit(Target(chunk, at, next, BinaryPrimitives.ReadInt32LittleEndian(operands[2..])), depth);
                    depth++;
                    maxDepth = Math.Max(maxDepth, depth);
                    break;
                case Operand.Try:
                    var catchOffset = BinaryPrimitives.ReadInt32LittleEndian(operands);
                    var finallyOffset = BinaryPrimitives.ReadInt32LittleEndian(operands[4..]);
                    if (catchOffset != -1)
                    {
                        // A catch block starts with the thrown value on the stack.
                        maxDepth = Math.Max(maxDepth, depth + 1);
                        Visit(Target(chunk, at, next, catchOffset), depth + 1);
                    }

                    if (finallyOffset != -1)
                    {
                        Visit(Target(chunk, at, next, finallyOffset), depth);
                    }

                    break;
                default:
                    break;
            }

            if (!info.Ends && info.Op != Op.Jump)
            {
                Require(next < length, chunk, at, "the code runs past its end");
                Visit(next, depth);
            }
        }

        var block = (CodeBlock*)vm.AllocateNative((nuint)sizeof(CodeBlock));
        *block = default;
        block->CodeLength = length;
        block->Code = (byte*)vm.AllocateNative((nuint)Math.Max(length, 1));
        source.CopyTo(new Span<byte>(block->Code, length));
        for (var at = 0; at < length;)
        {
            var info = Describe((Opcode)source[at], chunk, at);
            block->Code[at] = (byte)info.Op;
            at += 1 + OperandSize(info.Operand);
        }

        var count = constants.Count;
        block->ConstantCount = count;
        block->Constants = (Value*)vm.AllocateNative((nuint)Math.Max(count, 1) * (nuint)sizeof(Value));
        block->Atoms = (int*)vm.AllocateNative((nuint)Math.Max(count, 1) * sizeof(int));
        block->Functions = (FunctionInfo**)vm.AllocateNative((nuint)Math.Max(count, 1) * (nuint)sizeof(FunctionInfo*));
        block->GlobalCaches = AllocateCaches(vm, count);
        for (var i = 0; i < count; i++)
        {
            var constant = constants[i];
            block->Constants[i] = constant is double number ? Value.FromNumber(number) : Value.Undefined;
            block->Atoms[i] = constant is string name ? vm.Atoms.Intern(name) : -1;
            block->Functions[i] = constant is JsFunction template ? vm.FunctionInfoFor(template) : null;
        }

        block->CacheCount = cacheCount;
        block->Caches = AllocateCaches(vm, cacheCount);
        block->LocalCount = chunk.LocalCount;
        block->MaxStack = maxDepth + ScratchSlots;
        block->MaxUpvalue = maxUpvalue;
        block->IsStrict = chunk.IsStrict;
        block->ChunkIndex = chunkIndex;
        return block;

        void Visit(int target, int depth)
        {
            if (depths[target] == -1)
            {
                depths[target] = depth;
                work.Push(target);
            }
            else
            {
                Require(depths[target] == depth, chunk, target, "two paths reach it with different stack depths");
            }
        }

        int Target(Chunk owner, int at, int next, int offset)
        {
            var target = (long)next + offset;
            Require(target >= 0 && target < length && starts[(int)target], owner, at, "the jump does not land on an instruction");
            return (int)target;
        }
    }

    private static InlineCache* AllocateCaches(KernelVm vm, int count)
    {
        var caches = (InlineCache*)vm.AllocateNative((nuint)Math.Max(count, 1) * (nuint)sizeof(InlineCache));
        for (var i = 0; i < count; i++)
        {
            caches[i] = default;
            caches[i].ShapeId = ShapeTable.NoShape;
        }

        return caches;
    }

    private static object? Constant(Chunk chunk, int at, ReadOnlySpan<byte> operands)
    {
        var index = BinaryPrimitives.ReadUInt16LittleEndian(operands);
        Require(index < chunk.Constants.Count, chunk, at, "the constant index is out of range");
        return chunk.Constants[index];
    }

    private static int OperandSize(Operand operand) => operand switch
    {
        Operand.None => 0,
        Operand.Count => 1,
        Operand.NameAndCache or Operand.Jump => 4,
        Operand.ForOf => 6,
        Operand.Try => 8,
        _ => 2,
    };

    private static void Require(bool condition, Chunk chunk, int at, string problem)
    {
        if (!condition)
        {
            throw Invalid(chunk, at, problem);
        }
    }

    private static KernelUnsupportedException Invalid(Chunk chunk, int at, string problem) =>
        new($"Chunk '{chunk.Name}', offset {at}: {problem}.");

    private static Instruction Describe(Opcode opcode, Chunk chunk, int at) => opcode switch
    {
        Opcode.Halt => new(Op.Halt, Operand.None, 0, 0, Ends: true),
        Opcode.LoadConst => new(Op.LoadConst, Operand.Number, 0, 1),
        Opcode.LoadFunction => new(Op.LoadFunction, Operand.Function, 0, 1),
        Opcode.MakeClosure => new(Op.MakeClosure, Operand.Function, 0, 1),
        Opcode.LoadTrue => new(Op.LoadTrue, Operand.None, 0, 1),
        Opcode.LoadFalse => new(Op.LoadFalse, Operand.None, 0, 1),
        Opcode.LoadNull => new(Op.LoadNull, Operand.None, 0, 1),
        Opcode.LoadUndefined => new(Op.LoadUndefined, Operand.None, 0, 1),
        Opcode.LoadZero => new(Op.LoadZero, Operand.None, 0, 1),
        Opcode.LoadLocal => new(Op.LoadLocal, Operand.Local, 0, 1),
        Opcode.StoreLocal => new(Op.StoreLocal, Operand.Local, 1, 0),
        Opcode.DeclareLocal => new(Op.DeclareLocal, Operand.Local, 0, 0),
        Opcode.InitCellLocal => new(Op.InitCellLocal, Operand.Local, 0, 0),
        Opcode.InitCellLocalTdz => new(Op.InitCellLocalTdz, Operand.Local, 0, 0),
        Opcode.LoadCellLocal => new(Op.LoadCellLocal, Operand.Local, 0, 1),
        Opcode.LoadCellLocalChecked => new(Op.LoadCellLocalChecked, Operand.Local, 0, 1),
        Opcode.StoreCellLocal => new(Op.StoreCellLocal, Operand.Local, 1, 0),
        Opcode.PromoteParamCell => new(Op.PromoteParamCell, Operand.Local, 0, 0),
        Opcode.LoadUpvalue => new(Op.LoadUpvalue, Operand.Upvalue, 0, 1),
        Opcode.LoadUpvalueChecked => new(Op.LoadUpvalueChecked, Operand.Upvalue, 0, 1),
        Opcode.StoreUpvalue => new(Op.StoreUpvalue, Operand.Upvalue, 1, 0),
        Opcode.LoadGlobalChecked => new(Op.LoadGlobalChecked, Operand.Name, 0, 1),
        Opcode.StoreGlobal => new(Op.StoreGlobal, Operand.Name, 1, 0),
        Opcode.DeclareGlobalVar => new(Op.DeclareGlobalVar, Operand.Name, 0, 0),
        Opcode.GlobalDeclInstantiation => new(Op.GlobalDeclInstantiation, Operand.GlobalDecls, 0, 0),
        Opcode.Pop => new(Op.Pop, Operand.None, 1, 0),
        Opcode.Dup => new(Op.Dup, Operand.None, 1, 2),
        Opcode.Add => new(Op.Add, Operand.None, 2, 1),
        Opcode.Sub => new(Op.Sub, Operand.None, 2, 1),
        Opcode.Mul => new(Op.Mul, Operand.None, 2, 1),
        Opcode.Neg => new(Op.Neg, Operand.None, 1, 1),
        Opcode.Inc => new(Op.Inc, Operand.None, 1, 1),
        Opcode.Dec => new(Op.Dec, Operand.None, 1, 1),
        Opcode.BitAnd => new(Op.BitAnd, Operand.None, 2, 1),
        Opcode.BitOr => new(Op.BitOr, Operand.None, 2, 1),
        Opcode.BitXor => new(Op.BitXor, Operand.None, 2, 1),
        Opcode.Shl => new(Op.Shl, Operand.None, 2, 1),
        Opcode.Ushr => new(Op.Ushr, Operand.None, 2, 1),
        Opcode.Lt => new(Op.Lt, Operand.None, 2, 1),
        Opcode.LtEq => new(Op.LtEq, Operand.None, 2, 1),
        Opcode.Gt => new(Op.Gt, Operand.None, 2, 1),
        Opcode.StrictEq => new(Op.StrictEq, Operand.None, 2, 1),
        Opcode.LoadProperty => new(Op.LoadProperty, Operand.NameAndCache, 1, 1),
        Opcode.StoreProperty => new(Op.StoreProperty, Operand.NameAndCache, 2, 1),
        Opcode.DefineDataProperty => new(Op.DefineDataProperty, Operand.NameAndCache, 2, 1),
        Opcode.LoadComputed => new(Op.LoadComputed, Operand.None, 2, 1),
        Opcode.StoreComputed => new(Op.StoreComputed, Operand.None, 3, 1),
        Opcode.NewObject => new(Op.NewObject, Operand.None, 0, 1),
        Opcode.NewArray => new(Op.NewArray, Operand.None, 0, 1),
        Opcode.ArrayAppend => new(Op.ArrayAppend, Operand.None, 2, 1),

        // The count operand adds one pop per argument.
        Opcode.Call => new(Op.Call, Operand.Count, 1, 1),
        Opcode.CallMethod => new(Op.CallMethod, Operand.Count, 2, 1),
        Opcode.New => new(Op.New, Operand.Count, 1, 1),
        Opcode.Return => new(Op.Return, Operand.None, 1, 0, Ends: true),
        Opcode.ReturnUndefined => new(Op.ReturnUndefined, Operand.None, 0, 0, Ends: true),
        Opcode.Jump => new(Op.Jump, Operand.Jump, 0, 0),
        Opcode.JumpIfTrue => new(Op.JumpIfTrue, Operand.Jump, 1, 0),
        Opcode.JumpIfFalse => new(Op.JumpIfFalse, Operand.Jump, 1, 0),
        Opcode.EnterTry => new(Op.EnterTry, Operand.Try, 0, 0),
        Opcode.LeaveTry => new(Op.LeaveTry, Operand.None, 0, 0),
        Opcode.EndFinally => new(Op.EndFinally, Operand.None, 0, 0),
        Opcode.GetIterator => new(Op.GetIterator, Operand.None, 1, 1),
        Opcode.ForOfStep => new(Op.ForOfStep, Operand.ForOf, 0, 0),
        Opcode.IteratorCloseFinally => new(Op.IteratorCloseFinally, Operand.None, 1, 0),
        Opcode.LoadThisChecked => new(Op.LoadThisChecked, Operand.None, 0, 1),
        Opcode.BuildClass => new(Op.BuildClass, Operand.Class, 0, 1),
        Opcode.EnterClassDefinition => new(Op.EnterClassDefinition, Operand.None, 0, 0),
        Opcode.ExitClassDefinition => new(Op.ExitClassDefinition, Operand.None, 0, 0),
        _ => throw new KernelUnsupportedException($"Chunk '{chunk.Name}', offset {at}: opcode {opcode} is outside the kernel subset."),
    };
}
