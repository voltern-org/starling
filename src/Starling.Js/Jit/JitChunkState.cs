// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Bytecode;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

/// <summary>Runs a compiled loop region from its header. The low 32 bits of
/// the result are the bytecode offset where the interpreter resumes, after the
/// code wrote the live operand stack to <see cref="CallFrame.Stack"/> and
/// <see cref="CallFrame.Sp"/>; the high 32 bits count the loop back-edges
/// taken. The complement (<c>~offset</c>) of the offset means the code met a
/// value its representations cannot hold, such as a local whose type changed
/// since compilation or an int32 result out of range.</summary>
/// <remarks>Returning the count rather than writing it through a reference
/// leaves the compiled method one more callee-saved register.
/// <paramref name="frames"/> is the thread's compiled-frame stack, which
/// call sites use, or null when the region makes no calls.</remarks>
internal delegate long CompiledLoopBody(JsVm vm, CallFrame frame, JitFrameStack? frames);

/// <summary>How narrowly a region's compiled code represents values. A failed
/// assumption recompiles the region one level lower.</summary>
internal enum LocalTyping
{
    /// <summary>Promoted locals are JsValues.</summary>
    Values = 0,

    /// <summary>A promoted local that held a Number at compilation is a double.</summary>
    Doubles,

    /// <summary>A promoted local that held an int32 is an int, and arithmetic
    /// on int32 values stays int32 until it overflows or yields -0.</summary>
    Int32,
}

/// <summary>Whether compiled code may keep a global binding in a local.</summary>
internal enum CachedGlobalKind
{
    /// <summary>Every access goes through the interpreter's global helpers.</summary>
    Unavailable = 0,

    /// <summary>A writable data property: valid until code that can run
    /// script, after which compiled code reads it again.</summary>
    Writable,

    /// <summary>A non-writable, non-configurable data property, which never changes.</summary>
    Immutable,

    /// <summary>A non-configurable accessor whose native getter holds its result
    /// (<see cref="Runtime.JsGetterValue"/>): read-only, and valid until code
    /// that can run script, as <see cref="Writable"/> is.</summary>
    HeldAccessor,
}

/// <summary>How a loop region runs.</summary>
internal abstract class LoopTier
{
    /// <summary>Counting back-edges in the interpreter.</summary>
    public static LoopTier Interpreted { get; } = new Marker();

    /// <summary>Interpreter only for the rest of the chunk's life.</summary>
    public static LoopTier Disabled { get; } = new Marker();

    private sealed class Marker : LoopTier;
}

/// <summary>Compiled code for a loop region. It holds only offsets, constants
/// and cache ids of its chunk, so any realm or VM that runs the chunk can run it.</summary>
internal sealed class CompiledLoop(CompiledLoopBody body, int entrySp, int end, bool hasCalls) : LoopTier
{
    public CompiledLoopBody Body { get; } = body;

    /// <summary>Whether the region has call sites, which may run compiled functions.</summary>
    public bool HasCalls { get; } = hasCalls;

    /// <summary>The interpreter's operand-stack depth at the loop header that
    /// the code was compiled for. Other depths stay in the interpreter.</summary>
    public int EntrySp { get; } = entrySp;

    /// <summary>Exclusive end offset of the region: the end of its furthest back-edge.</summary>
    public int End { get; } = end;
}

/// <summary>A loop of a chunk, keyed by its header offset (the back-edge target).</summary>
internal sealed class JitRegion(int header)
{
    /// <summary>Compiles a region at most this often. A later back-edge to the
    /// same header past <see cref="CompiledLoop.End"/> recompiles it wider, and
    /// a failed assumption recompiles it with a lower <see cref="Typing"/>.</summary>
    public const int MaxCompilations = 6;

    /// <summary>Consecutive entries that took no back-edge before the region
    /// stops entering compiled code.</summary>
    public const int MaxEmptyEntries = 8;

    public int Header { get; } = header;

    public LoopTier Tier { get; set; } = LoopTier.Interpreted;

    /// <summary>Back-edges counted while the region runs in the interpreter.</summary>
    public int BackEdges { get; set; }

    public int Compilations { get; set; }

    public LocalTyping Typing { get; set; } = LocalTyping.Int32;

    /// <summary>Entries into compiled code, for diagnostics and tests.</summary>
    public int Entries { get; set; }

    public int EmptyEntries { get; set; }
}

/// <summary>Per-chunk JIT state: one <see cref="JitRegion"/> per loop header
/// that has run a back-edge. Chunks may run on several threads, so the region
/// list is copied on write.</summary>
internal sealed class JitChunkState
{
    private readonly Lock _gate = new();
    private JitRegion[] _regions = [];

    public IReadOnlyList<JitRegion> Regions => Volatile.Read(ref _regions);

    /// <summary>State of the chunk as a compiled function, or null before its
    /// first counted call.</summary>
    public JitFunctionState? Function;

    public JitFunctionState FunctionState()
    {
        if (Volatile.Read(ref Function) is { } state)
        {
            return state;
        }

        var created = new JitFunctionState();
        return Interlocked.CompareExchange(ref Function, created, null) ?? created;
    }

    public static JitChunkState For(Chunk chunk)
    {
        if (chunk.JitState is { } state)
        {
            return state;
        }

        var created = new JitChunkState();
        return Interlocked.CompareExchange(ref chunk.JitState, created, null) ?? created;
    }

    public JitRegion GetOrAdd(int header)
    {
        var region = Find(Volatile.Read(ref _regions), header);
        if (region is not null)
        {
            return region;
        }

        lock (_gate)
        {
            var regions = _regions;
            region = Find(regions, header);
            if (region is not null)
            {
                return region;
            }

            region = new JitRegion(header);
            var grown = new JitRegion[regions.Length + 1];
            regions.CopyTo(grown, 0);
            grown[^1] = region;
            Volatile.Write(ref _regions, grown);
            return region;
        }
    }

    private static JitRegion? Find(JitRegion[] regions, int header)
    {
        foreach (var region in regions)
        {
            if (region.Header == header)
            {
                return region;
            }
        }

        return null;
    }
}
