// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Kernel;

/// <summary>How a VM collects.</summary>
public sealed record KernelOptions
{
    /// <summary>The collector runs when this many bytes were allocated since
    /// the last collection, or as many as survived it if that is more. The
    /// default is the size of one heap block.</summary>
    public int CollectionFloorBytes { get; init; } = 1 << 16;

    /// <summary>Collect before every allocation, overwrite freed cells, and
    /// check after each collection that no live cell or root refers to a freed
    /// cell. The interpreter also checks its stack bounds on every instruction.</summary>
    public bool Stress { get; init; }
}

/// <summary>One activation in the native frame stack.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Frame
{
    public CodeBlock* Code;

    /// <summary>Where this frame continues after a call or a caught throw.</summary>
    public byte* Ip;
    public Value* Locals;

    /// <summary>Where the caller reads the result. The caller's operand stack ends just above it.</summary>
    public Value* ResultSlot;

    /// <summary>The function cell. Null for a program.</summary>
    public byte* Function;
    public Value This;

    /// <summary>The captured boxes of the function. Null when it captures none.</summary>
    public Value* Upvalues;

    /// <summary>The try-record count when the frame started. Its own records are above.</summary>
    public int TryBase;
    public FrameFlags Flags;

    /// <summary>Open class definitions, whose code is strict.</summary>
    public int ClassDepth;
}

[Flags]
internal enum FrameFlags
{
    None = 0,

    /// <summary>C# code started this frame; its return leaves the interpreter.</summary>
    Entry = 1,

    /// <summary>Started by <c>new</c>: a result that is not an object becomes <c>this</c>.</summary>
    Construct = 2,
}

internal enum TryPhase
{
    Body,
    Catch,
    Finally,
}

internal enum Completion
{
    None,
    Normal,
    Throw,
    Return,
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct TryRecord
{
    public byte* CatchIp;
    public byte* FinallyIp;

    /// <summary>The operand stack top when the try block started.</summary>
    public Value* StackBase;
    public TryPhase Phase;
    public Completion Pending;
    public Value PendingValue;

    /// <summary>The handle stack top when the try block started.</summary>
    public Value* Handles;
}

/// <summary>
/// A JS virtual machine whose objects live in native memory. It runs the
/// bytecode of <see cref="Starling.Js"/> for the opcodes in <see cref="Op"/>.
/// One thread uses a VM at a time.
/// </summary>
public sealed unsafe partial class KernelVm : IDisposable
{
    private const int StackSlots = 1 << 19;
    private const int MaxFrames = 10_000;
    private const int MaxTryRecords = 1 << 16;
    private const int HandleSlots = 1 << 16;

    private readonly List<nint> _nativeAllocations = [];
    private readonly List<Chunk> _chunks = [];
    private readonly Dictionary<Chunk, nint> _codeBlocks = [];
    private readonly List<JsFunction> _templates = [];
    private readonly Dictionary<JsFunction, nint> _functionInfos = [];
    private readonly ShapeTable _shapes = new();

    private Value* _stackBase;
    private Value* _stackLimit;
    private Value* _sp;
    private Frame* _frames;
    private Frame* _frameLimit;
    private Frame* _frame;
    private TryRecord* _tries;
    private int _tryTop;
    private Value* _handleBase;
    private Value* _handleLimit;
    private Value* _handleTop;
    private Value* _intrinsics;
    private InlineCache* _uncached;
    private Value _pendingException;
    private uint _epoch = 1;
    private bool _disposed;

    public KernelVm()
        : this(new KernelOptions())
    {
    }

    public KernelVm(KernelOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _stress = options.Stress;
        _floor = (nuint)Math.Max(options.CollectionFloorBytes, 0);
        _collectionThreshold = _stress ? 0 : _floor;

        _stackBase = (Value*)AllocateNative((nuint)StackSlots * (nuint)sizeof(Value));
        _stackLimit = _stackBase + StackSlots;
        _sp = _stackBase;

        // Frame 0 is never run. It stands for the C# caller of the outermost entry frame.
        _frames = (Frame*)AllocateNative((nuint)(MaxFrames + 1) * (nuint)sizeof(Frame));
        _frameLimit = _frames + MaxFrames;
        *_frames = default;
        _frames->This = Value.Undefined;
        _frame = _frames;

        _tries = (TryRecord*)AllocateNative((nuint)MaxTryRecords * (nuint)sizeof(TryRecord));
        _handleBase = (Value*)AllocateNative((nuint)HandleSlots * (nuint)sizeof(Value));
        _handleLimit = _handleBase + HandleSlots;
        _handleTop = _handleBase;

        _intrinsics = (Value*)AllocateNative((nuint)Intrinsic.Count * (nuint)sizeof(Value));
        new Span<Value>(_intrinsics, Intrinsic.Count).Fill(Value.Undefined);

        _uncached = (InlineCache*)AllocateNative((nuint)sizeof(InlineCache));
        *_uncached = default;
        _uncached->ShapeId = ShapeTable.NoShape;

        _pendingException = Value.Undefined;
        InitializeHeap();
        InitializeIntrinsics();
    }

    internal AtomTable Atoms { get; } = new();

    /// <summary>Stops a running script. The interpreter reads it once in
    /// 1,024 backward jumps and then throws <see cref="OperationCanceledException"/>
    /// to the C# code that entered the VM.</summary>
    public CancellationToken AbortToken { get; set; }

    /// <summary>Collections since the VM started.</summary>
    public long CollectionCount => _collections;

    /// <summary>Bytes of cells allocated since the VM started.</summary>
    public long AllocatedBytes => (long)(_allocatedTotal + _allocatedSinceCollection);

    /// <summary>Native memory that lives as long as the VM and that the collector does not manage.</summary>
    internal void* AllocateNative(nuint bytes)
    {
        var memory = NativeMemory.Alloc(bytes);
        _nativeAllocations.Add((nint)memory);
        return memory;
    }

    internal CodeBlock* CodeBlockFor(Chunk chunk)
    {
        if (_codeBlocks.TryGetValue(chunk, out var existing))
        {
            return (CodeBlock*)existing;
        }

        var index = _chunks.Count;
        _chunks.Add(chunk);
        try
        {
            var block = CodeBlockBuilder.Build(this, chunk, index);
            _codeBlocks.Add(chunk, (nint)block);
            return block;
        }
        catch
        {
            _chunks.RemoveAt(index);
            throw;
        }
    }

    internal FunctionInfo* FunctionInfoFor(JsFunction template)
    {
        if (_functionInfos.TryGetValue(template, out var existing))
        {
            return (FunctionInfo*)existing;
        }

        if (template.IsArrow || template.CapturesWith || template.ConstructorKind == ClassConstructorKind.Derived
            || template.Kind != JsFunctionKind.Normal)
        {
            throw new KernelUnsupportedException($"Function '{template.Name}' is of a kind outside the kernel subset.");
        }

        var info = (FunctionInfo*)AllocateNative((nuint)sizeof(FunctionInfo));
        *info = default;
        info->Flags = (template.IsStrict ? FunctionFlags.Strict : FunctionFlags.None)
            | (template.ConstructorKind == ClassConstructorKind.Base ? FunctionFlags.ClassConstructor : FunctionFlags.None)
            | (template.IsMethodDefinition ? FunctionFlags.Method : FunctionFlags.None);
        info->CaptureCount = template.Captures.Length;
        info->TemplateIndex = _templates.Count;
        _templates.Add(template);
        _functionInfos.Add(template, (nint)info);
        return info;
    }

    /// <summary>Builds the code of a function at its first call, as the engine compiles the body then.</summary>
    private CodeBlock* Link(FunctionInfo* info)
    {
        var block = CodeBlockFor(_templates[info->TemplateIndex].Code.Chunk);

        // The interpreter reads an upvalue without a bounds check.
        if (block->MaxUpvalue >= info->CaptureCount)
        {
            throw new KernelUnsupportedException(
                $"Function '{_templates[info->TemplateIndex].Name}' reads upvalue {block->MaxUpvalue} but captures {info->CaptureCount}.");
        }

        info->Code = block;
        return block;
    }

    /// <summary>Makes every inline cache that depends on a prototype miss.</summary>
    private void BumpEpoch()
    {
        // A wrapped epoch could match a cache that points into a freed object.
        if (_epoch == uint.MaxValue)
        {
            throw new InvalidOperationException("The VM is out of prototype epochs.");
        }

        _epoch++;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_collecting || _frame != _frames)
        {
            throw new InvalidOperationException("The VM is running. Dispose it after its last call returns.");
        }

        _disposed = true;
        ReleaseHeap();
        NativeMemory.Free(_roots);
        _roots = null;
        _rootCount = 0;
        foreach (var memory in _nativeAllocations)
        {
            NativeMemory.Free((void*)memory);
        }

        _nativeAllocations.Clear();
        _shapes.Dispose();
        _stackBase = _stackLimit = _sp = null;
        _frames = _frameLimit = _frame = null;
        _tries = null;
        _handleBase = _handleLimit = _handleTop = null;
        _intrinsics = null;
        _uncached = null;
    }
}
