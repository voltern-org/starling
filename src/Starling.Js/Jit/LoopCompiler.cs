// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Reflection.Emit;
using Starling.Js.Bytecode;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;

namespace Starling.Js.Jit;

/// <summary>
/// Compiles one loop region of a chunk to a <see cref="DynamicMethod"/> that
/// the interpreter enters at the loop header (on-stack replacement at the
/// back-edge).
/// </summary>
/// <remarks>
/// <para>The region is every instruction reachable from the header within
/// [header, end) through supported opcodes. An unsupported opcode, a pop below
/// the entry depth, and a jump that leaves the region become exits: the code
/// writes the live operand stack to the frame and returns the offset where the
/// interpreter resumes.</para>
/// <para>Operand-stack values live in IL locals, one set per stack depth.
/// Within a basic block a value may stay an unboxed double, an int32, a bool,
/// or a compile-time constant; at a block boundary every slot becomes a
/// <see cref="Runtime.JsValue"/> in its depth's value local, so all branches
/// into a block agree on where values are.</para>
/// <para>Plain locals of the frame and global variables that are data
/// properties of the global object live in IL locals of a representation
/// chosen from their values at compilation: int32, double or JsValue. Int32
/// arithmetic, a value that does not fit its local, and a global binding that
/// changed kind leave to the interpreter with the complemented resume offset,
/// and the region compiles again with a lower <see cref="LocalTyping"/>. A
/// helper call makes the writable cached globals stale; the code reads a
/// stale one again at its next access and every stale one before a label,
/// so all are up to date wherever control merges.</para>
/// <para>Number operands take inline paths. Anything else calls the
/// interpreter's own implementation of the opcode through a
/// <c>JsVm.Jit*</c> helper, after storing the instruction's resume offset in
/// <see cref="Runtime.CallFrame.Ip"/> so a throw reports and unwinds from the
/// right place. A numeric operator whose slow path yields a BigInt exits after
/// the instruction, so its result can stay a double.</para>
/// </remarks>
[RequiresDynamicCode("Emits IL for JS loops; callers check RuntimeFeature.IsDynamicCodeSupported.")]
internal sealed partial class LoopCompiler
{
    private readonly Chunk _chunk;
    private readonly byte[] _code;
    private readonly int _header;
    private readonly int _end;
    private readonly int _entrySp;
    private readonly int _maxStack;
    private readonly LocalTyping _typing;
    private readonly bool _allowInt32;
    private readonly Dictionary<int, Insn> _insns = [];

    /// <summary>Compiling a whole function chunk rather than a loop region.</summary>
    private readonly bool _function;

    /// <summary>The argument count a function body is compiled for.</summary>
    private readonly int _argc;

    /// <summary>Whether a throw may stop in the frame and let it read its
    /// locals again: the chunk may enter a try. A byte search over the code
    /// can also match an operand, which only costs the write-back below.
    /// Without a try, a throw unwinds the whole frame, so a helper call needs
    /// no write-back of the promoted locals.</summary>
    private readonly bool _frameMayCatch;

    /// <summary>Compiling a function body for [[Construct]] rather than [[Call]].</summary>
    private readonly bool _construct;

    /// <summary>Compiling the [[Construct]] body of a derived class constructor.</summary>
    private readonly bool _derived;

    /// <summary>Compiling a sync generator body that resumes at its yields
    /// (<see cref="TryCompileGenerator"/>) rather than a loop region.</summary>
    private readonly bool _generator;

    /// <summary>Handle slots of ForOfStep instructions whose record held a
    /// generator with the original <c>next</c> when the code compiled.</summary>
    private readonly HashSet<int> _generatorSteps = [];

    /// <summary>The offsets after the plain yields a generator body reaches,
    /// where it resumes.</summary>
    private readonly SortedSet<int> _generatorEntries = [];

    /// <summary>Where analysis starts, and the operand-stack depth there.</summary>
    private readonly int _start;
    private readonly int _startDepth;

    private LoopCompiler(Chunk chunk, int header, int end, int entrySp, int maxStack, LocalTyping typing,
        bool function = false, int argc = 0, bool construct = false, bool derived = false,
        bool generator = false, int start = -1, int startDepth = 0)
    {
        _function = function;
        _generator = generator;
        _start = start < 0 ? header : start;
        _startDepth = startDepth;
        _argc = argc;
        _construct = construct;
        _derived = derived;
        _frameMayCatch = Array.IndexOf(chunk.Code, (byte)Opcode.EnterTry) >= 0;
        _chunk = chunk;
        _code = chunk.Code;
        _header = header;
        _end = end;
        _entrySp = entrySp;
        _maxStack = maxStack;
        _typing = typing;
        _allowInt32 = typing == LocalTyping.Int32;
    }

    /// <summary>Compiles the loop of <paramref name="frame"/>'s chunk whose
    /// header is <paramref name="header"/> and whose furthest back-edge ends at
    /// <paramref name="end"/>, entered with the operand stack at
    /// <paramref name="entrySp"/>. The frame's current locals and globals
    /// choose the representation of the values the region keeps in IL locals,
    /// no narrower than <paramref name="typing"/> allows. Returns null, with
    /// the reason in <paramref name="failure"/>, when the region cannot compile.</summary>
    public static CompiledLoopBody? TryCompile(JsVm vm, CallFrame frame, int header, int end, int entrySp, int maxStack,
        LocalTyping typing, out bool hasCalls, out string? failure)
    {
        hasCalls = false;
        try
        {
            var chunk = frame.Chunk;
            var compiler = new LoopCompiler(chunk, header, end, entrySp, maxStack, typing);
            failure = compiler.Analyze();
            if (failure is not null)
            {
                return null;
            }

            foreach (var insn in compiler._insns.Values)
            {
                hasCalls |= !insn.IsExit && insn.Op is Opcode.Call or Opcode.CallMethod or Opcode.PrepareSpreadArgs;
            }

            compiler.FindGeneratorSteps(vm, frame);

            // Direct eval and a mapped arguments object read the frame's locals
            // while the loop runs; the compiled code guards LocalsEscaped again.
            if (!chunk.HasDirectEval && !frame.LocalsEscaped)
            {
                compiler.ChoosePromotedLocals(frame.Locals);
            }

            if (typing != LocalTyping.Values)
            {
                compiler.ChooseCachedGlobals(vm, frame);
            }

            compiler.WidenKinds();
            compiler.ChooseVirtualResults();

            return compiler.Emit();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            failure = ex.Message;
            return null;
        }
    }

    /// <summary>Compiles the body of the sync generator parked in
    /// <paramref name="frame"/> at a plain yield, which resumes at
    /// <see cref="CallFrame.Ip"/> with the sent value pushed on its operand
    /// stack. The code starts at every plain yield reachable from
    /// there: it reads the entry from <see cref="CallFrame.Ip"/> and the
    /// operand stack from the frame. A yield is an exit at its Suspend
    /// instruction with the yielded value on top of the written stack.
    /// <paramref name="entries"/> lists the offsets it can start at.</summary>
    public static CompiledLoopBody? TryCompileGenerator(JsVm vm, CallFrame frame, int maxStack, LocalTyping typing,
        out bool hasCalls, out int[] entries, out string? failure)
    {
        hasCalls = false;
        entries = [];
        try
        {
            var chunk = frame.Chunk;
            var compiler = new LoopCompiler(chunk, 0, chunk.Code.Length, 0, maxStack, typing,
                generator: true, start: frame.Ip, startDepth: frame.Sp + 1);
            compiler._generatorEntries.Add(frame.Ip);
            failure = compiler.Analyze();
            if (failure is not null)
            {
                return null;
            }

            foreach (var insn in compiler._insns.Values)
            {
                hasCalls |= !insn.IsExit && insn.Op is Opcode.Call or Opcode.CallMethod;
            }

            compiler.FindGeneratorSteps(vm, frame);

            if (!chunk.HasDirectEval && !frame.LocalsEscaped)
            {
                compiler.ChoosePromotedLocals(frame.Locals);
            }

            if (typing != LocalTyping.Values)
            {
                compiler.ChooseCachedGlobals(vm, frame);
            }

            compiler.WidenKinds();
            entries = [.. compiler._generatorEntries];
            return compiler.Emit();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            failure = ex.Message;
            return null;
        }
    }

    private void FindGeneratorSteps(JsVm vm, CallFrame frame)
    {
        foreach (var insn in _insns.Values)
        {
            if (!insn.IsExit && insn.Op == Opcode.ForOfStep && frame.Locals[insn.A] is { IsObject: true } value
                && value.AsObject is JsIteratorRecordHandle { Record: { Iterator: { IsObject: true } iterator, NextMethod: { IsObject: true } next } }
                && iterator.AsObject is JsGenerator && ReferenceEquals(next.AsObject, vm.JitRealm().GeneratorNext))
            {
                _generatorSteps.Add(insn.A);
            }
        }
    }

    /// <summary>A <c>yield</c> of a sync generator (Suspend with kind 0).</summary>
    private bool IsPlainYield(Insn insn) => insn.Op == Opcode.Suspend && _code[insn.Ip + 1] == 0;

    // ----- Analysis -----

    /// <summary>One bytecode instruction of the region.</summary>
    private sealed class Insn(Opcode op, int ip)
    {
        public Opcode Op { get; } = op;

        public int Ip { get; } = ip;

        /// <summary>Offset of the following instruction. Unset for an exit.</summary>
        public int Next { get; set; }

        /// <summary>First operand: constant, slot, upvalue or name index, or argc.</summary>
        public int A { get; set; }

        /// <summary>Second operand: the inline-cache id of a named property access.</summary>
        public int B { get; set; }

        /// <summary>Jump target, or -1.</summary>
        public int Target { get; set; } = -1;

        /// <summary>Operand-stack depth before the instruction, relative to the entry depth.</summary>
        public int DepthIn { get; set; }

        /// <summary>Compiled as a return to the interpreter at <see cref="Ip"/>.</summary>
        public bool IsExit { get; set; }

        /// <summary>Control never reaches <see cref="Next"/> from this instruction.</summary>
        public bool Ends { get; set; }

        /// <summary>The innermost try statement part that encloses the
        /// instruction in a compiled function, or null.</summary>
        public TryContext? Context { get; set; }

        public bool IsLabel { get; set; }

        public Label Label { get; set; }
    }

    private bool InRegion(int ip) => ip >= _header && ip < _end;

    /// <summary>Plain local slots the region keeps in IL locals, mapped to the
    /// representation of every value the region stores in them: a JsValue, a
    /// Number's double, or an int32 Number other than -0.</summary>
    private readonly Dictionary<int, LocalKind> _promoted = [];

    private static LocalKind KindOf(JsValue value, bool allowInt32)
    {
        if (!value.IsNumber)
        {
            return LocalKind.Value;
        }

        return allowInt32 && JitOps.IsInt32(value.AsNumber) ? LocalKind.Int32 : LocalKind.Number;
    }

    /// <summary>The narrowest representation that holds both kinds.</summary>
    private static LocalKind Join(LocalKind a, LocalKind b)
    {
        if (a == b)
        {
            return a;
        }

        return (a is LocalKind.Int32 or LocalKind.Number) && (b is LocalKind.Int32 or LocalKind.Number)
            ? LocalKind.Number
            : LocalKind.Value;
    }

    /// <summary>Chooses the plain locals to keep in IL locals. A slot qualifies
    /// when the region touches it only through the plain local opcodes; the
    /// interpreter's own code cannot see the slot while compiled code runs,
    /// because the frame has no direct eval and no mapped arguments. A slot
    /// starts with the representation of its value in
    /// <paramref name="liveLocals"/>, and <see cref="WidenKinds"/> widens it.
    /// The entry guard checks the representation on every entry.</summary>
    private void ChoosePromotedLocals(JsValue[] liveLocals)
    {
        var excluded = new HashSet<int>();
        foreach (var insn in _insns.Values)
        {
            if (insn.IsExit)
            {
                continue;
            }

            switch (insn.Op)
            {
                case Opcode.LoadLocal:
                case Opcode.LoadLocalChecked:
                case Opcode.StoreLocal:
                    _promoted.TryAdd(insn.A, _typing == LocalTyping.Values ? LocalKind.Value : KindOf(liveLocals[insn.A], _allowInt32));
                    break;
                case Opcode.DeclareLocal:
                    _promoted[insn.A] = LocalKind.Value;
                    break;
                case Opcode.DeclareLocalTdz:
                case Opcode.InitCellLocal:
                case Opcode.InitCellLocalTdz:
                case Opcode.LoadCellLocal:
                case Opcode.LoadCellLocalChecked:
                case Opcode.StoreCellLocal:
                case Opcode.StoreCellLocalChecked:
                case Opcode.RefreshLetBinding:
                    excluded.Add(insn.A);
                    break;
            }
        }

        foreach (var slot in excluded)
        {
            _promoted.Remove(slot);
        }
    }

    /// <summary>Free identifiers, by name constant, that the region keeps in
    /// IL locals (see <see cref="JsVm.JitReadGlobalBinding"/>), mapped to
    /// their representation.</summary>
    private readonly Dictionary<int, LocalKind> _cachedGlobals = [];

    /// <summary>The binding kind each cached global had at compilation, which
    /// the code checks again on entry.</summary>
    private readonly Dictionary<int, CachedGlobalKind> _globalBindings = [];

    /// <summary>Cached globals that the region assigns.</summary>
    private readonly HashSet<int> _storedGlobals = [];

    /// <summary>Chooses the global bindings to keep in IL locals: every free
    /// identifier the region uses that is a writable data property of the
    /// global object now, or an immutable one that the region only reads.
    /// Each starts with the representation of its current value. A name held
    /// by two constants would get two locals, so it is not cached.</summary>
    private void ChooseCachedGlobals(JsVm vm, CallFrame frame)
    {
        var indexOfName = new Dictionary<string, int>(StringComparer.Ordinal);
        var aliased = new HashSet<string>(StringComparer.Ordinal);
        var stored = new HashSet<int>();
        foreach (var insn in _insns.Values)
        {
            if (insn.IsExit || insn.Op is not (Opcode.LoadGlobal or Opcode.LoadGlobalChecked or Opcode.StoreGlobal))
            {
                continue;
            }

            if (insn.Op == Opcode.StoreGlobal)
            {
                stored.Add(insn.A);
            }

            var name = (string)_chunk.Constants[insn.A]!;
            if (indexOfName.TryGetValue(name, out var seen))
            {
                if (seen != insn.A)
                {
                    aliased.Add(name);
                }

                continue;
            }

            indexOfName.Add(name, insn.A);
        }

        foreach (var (name, index) in indexOfName)
        {
            if (aliased.Contains(name))
            {
                continue;
            }

            var binding = vm.JitReadGlobalBinding(frame, index, out var value);
            if (binding == CachedGlobalKind.Writable
                || (binding is CachedGlobalKind.Immutable or CachedGlobalKind.HeldAccessor && !stored.Contains(index)))
            {
                _cachedGlobals.Add(index, KindOf(value, _allowInt32));
                _globalBindings.Add(index, binding);
                if (!_generator && _inline is null && binding == CachedGlobalKind.Writable && stored.Count == 0
                    && value.IsObject && value.AsObject is JsFunction { JitEntry: not null } fn && fn.Realm == vm.JitRealm())
                {
                    _inline = ChooseInlineCall(vm, index, fn);
                }

                if (stored.Contains(index))
                {
                    _storedGlobals.Add(index);
                }
            }
        }

        // After each helper call the code reads every writable cached global
        // again before the next label. Keep them only while those reads are
        // no more than the global accesses that caching replaces.
        var writable = 0;
        foreach (var binding in _globalBindings.Values)
        {
            writable += binding is CachedGlobalKind.Writable or CachedGlobalKind.HeldAccessor ? 1 : 0;
        }

        var helperCalls = 0;
        var cachedAccesses = 0;
        foreach (var insn in _insns.Values)
        {
            if (insn.IsExit || insn == _inline?.Call)
            {
                continue;
            }

            if (insn.Op is Opcode.LoadGlobal or Opcode.LoadGlobalChecked or Opcode.StoreGlobal)
            {
                if (_cachedGlobals.ContainsKey(insn.A))
                {
                    cachedAccesses++;
                }
                else
                {
                    helperCalls++;
                }
            }
            else if (insn.Op is Opcode.Add or Opcode.LoadProperty or Opcode.StoreProperty or Opcode.LoadComputed
                or Opcode.StoreComputed or Opcode.Call or Opcode.CallMethod or Opcode.PrepareSpreadArgs or Opcode.In or Opcode.Instanceof
                or Opcode.DeclareGlobalVar or Opcode.ForInKeyExists or Opcode.DeleteProperty or Opcode.ToStringValue
                or Opcode.Eq or Opcode.NEq)
            {
                helperCalls++;
            }
        }

        if (helperCalls * writable <= cachedAccesses)
        {
            return;
        }

        _inline = null;
        foreach (var (index, binding) in _globalBindings)
        {
            if (binding is CachedGlobalKind.Writable or CachedGlobalKind.HeldAccessor)
            {
                _cachedGlobals.Remove(index);
                _globalBindings.Remove(index);
                _storedGlobals.Remove(index);
            }
        }
    }

    /// <summary>Widens promoted locals and cached globals until each store in
    /// the region stores a value of the location's representation.</summary>
    private void WidenKinds()
    {
        if (_promoted.Count == 0 && _cachedGlobals.Count == 0)
        {
            return;
        }

        var ordered = new List<Insn>(_insns.Values);
        ordered.Sort((x, y) => x.Ip.CompareTo(y.Ip));
        while (WidenOnce(ordered))
        {
        }
    }

    private static bool Widen(Dictionary<int, LocalKind> kinds, int key, LocalKind stored)
    {
        if (!kinds.TryGetValue(key, out var kind) || Join(kind, stored) == kind)
        {
            return false;
        }

        kinds[key] = Join(kind, stored);
        return true;
    }

    /// <summary>The representation the emitter gives the result of a numeric
    /// operator whose operands have the kinds <paramref name="a"/> and
    /// <paramref name="b"/> (<paramref name="a"/> alone for a unary one).
    /// Int32 arithmetic exits to the interpreter on overflow and on a -0
    /// result; bitwise results are always int32.</summary>
    private LocalKind ResultKind(Opcode op, LocalKind a, LocalKind b)
    {
        var ints = _allowInt32 && a == LocalKind.Int32 && b == LocalKind.Int32;
        switch (op)
        {
            case Opcode.Add:
                if (ints)
                {
                    return LocalKind.Int32;
                }

                return (a is LocalKind.Int32 or LocalKind.Number) && (b is LocalKind.Int32 or LocalKind.Number)
                    ? LocalKind.Number
                    : LocalKind.Value;
            case Opcode.Sub:
            case Opcode.Mul:
            case Opcode.Mod:
                return ints ? LocalKind.Int32 : LocalKind.Number;
            case Opcode.Inc:
            case Opcode.Dec:
                return _allowInt32 && a == LocalKind.Int32 ? LocalKind.Int32 : LocalKind.Number;
            case Opcode.UnaryPlus:
            case Opcode.ToNumeric:
                return a == LocalKind.Int32 ? LocalKind.Int32 : LocalKind.Number;
            case Opcode.BitOr:
            case Opcode.BitAnd:
            case Opcode.BitXor:
            case Opcode.Shl:
            case Opcode.Shr:
            case Opcode.BitNot:
                return LocalKind.Int32;
            default:
                return LocalKind.Number;
        }
    }

    /// <summary>One pass of <see cref="WidenKinds"/>: tracks the
    /// representation of each operand-stack slot, as the emitter will, and
    /// widens a location that receives a wider one. Returns true when it
    /// widened one.</summary>
    private bool WidenOnce(List<Insn> ordered)
    {
        var changed = false;
        var stack = new List<LocalKind>();
        var fallsThrough = false;
        foreach (var insn in ordered)
        {
            if (insn.IsLabel || !fallsThrough)
            {
                stack.Clear();
                for (var d = 0; d < insn.DepthIn; d++)
                {
                    stack.Add(LocalKind.Value);
                }
            }

            fallsThrough = !insn.IsExit && !insn.Ends && _insns.ContainsKey(insn.Next);
            if (insn.IsExit)
            {
                continue;
            }

            var top = stack.Count - 1;
            switch (insn.Op)
            {
                case Opcode.LoadConst:
                    stack.Add(_chunk.Constants[insn.A] is double d ? KindOf(JsValue.Number(d), _allowInt32) : LocalKind.Value);
                    continue;
                case Opcode.LoadZero:
                    stack.Add(_allowInt32 ? LocalKind.Int32 : LocalKind.Number);
                    continue;
                case Opcode.LoadLocal:
                case Opcode.LoadLocalChecked:
                    stack.Add(_promoted.GetValueOrDefault(insn.A, LocalKind.Value));
                    continue;
                case Opcode.StoreLocal:
                    changed |= Widen(_promoted, insn.A, stack[top]);
                    stack.RemoveAt(top);
                    continue;
                case Opcode.LoadGlobal:
                case Opcode.LoadGlobalChecked:
                    stack.Add(_cachedGlobals.GetValueOrDefault(insn.A, LocalKind.Value));
                    continue;
                case Opcode.StoreGlobal:
                    changed |= Widen(_cachedGlobals, insn.A, stack[top]);
                    stack.RemoveAt(top);
                    continue;
                case Opcode.Call when insn == _inline?.Call:
                    stack.RemoveRange(top - insn.A, insn.A + 1);
                    stack.Add(_inline.Result);
                    continue;
                case Opcode.Dup:
                    stack.Add(stack[top]);
                    continue;
                case Opcode.Dup2:
                    stack.Add(stack[top - 1]);
                    stack.Add(stack[top]);
                    continue;
                case Opcode.Swap:
                    (stack[top], stack[top - 1]) = (stack[top - 1], stack[top]);
                    continue;
                case Opcode.Add:
                case Opcode.Sub:
                case Opcode.Mul:
                case Opcode.Div:
                case Opcode.Mod:
                case Opcode.Pow:
                case Opcode.BitOr:
                case Opcode.BitAnd:
                case Opcode.BitXor:
                case Opcode.Shl:
                case Opcode.Shr:
                case Opcode.Ushr:
                    var binary = ResultKind(insn.Op, stack[top - 1], stack[top]);
                    stack.RemoveRange(top - 1, 2);
                    stack.Add(binary);
                    continue;
                case Opcode.Neg:
                case Opcode.UnaryPlus:
                case Opcode.ToNumeric:
                case Opcode.Inc:
                case Opcode.Dec:
                case Opcode.BitNot:
                    stack[top] = ResultKind(insn.Op, stack[top], LocalKind.Value);
                    continue;
            }

            var (pops, pushes) = StackEffect(insn);
            stack.RemoveRange(stack.Count - pops, pops);
            for (var i = 0; i < pushes; i++)
            {
                stack.Add(LocalKind.Value);
            }
        }

        return changed;
    }

    /// <summary>Finds the region's instructions and their stack depths.
    /// Returns null on success, else why the region cannot compile.</summary>
    private string? Analyze()
    {
        var work = new Stack<Insn>();
        if (!Enqueue(work, _start, _startDepth, null))
        {
            return "inconsistent stack depth";
        }

        while (work.TryPop(out var insn))
        {
            if (insn.IsExit)
            {
                // The code after a yield is another entry of a generator body,
                // with the sent value in place of the yielded one.
                if (_generator && IsPlainYield(insn))
                {
                    if (!Enqueue(work, insn.Ip + 2, insn.DepthIn, null))
                    {
                        return "inconsistent stack depth";
                    }

                    _generatorEntries.Add(insn.Ip + 2);
                }

                continue;
            }

            var (pops, pushes) = StackEffect(insn);
            if (insn.DepthIn < pops)
            {
                insn.IsExit = true;
                continue;
            }

            var depthOut = insn.DepthIn - pops + pushes;
            if (_entrySp + depthOut > _maxStack)
            {
                return "operand stack too deep";
            }

            var next = insn.Context;
            insn.Ends = insn.Op is Opcode.Jump or Opcode.Return or Opcode.ReturnUndefined or Opcode.Throw;
            if (insn.Op is Opcode.EnterTry or Opcode.LeaveTry or Opcode.EndFinally)
            {
                var failure = AnalyzeTry(work, insn, depthOut, ref next);
                if (failure is not null)
                {
                    return failure;
                }
            }

            if (!insn.Ends && !Enqueue(work, insn.Next, depthOut, next))
            {
                return "inconsistent stack depth or try nesting";
            }

            // ForOfStep pushes its value only when it does not jump.
            var targetDepth = insn.Op == Opcode.ForOfStep ? insn.DepthIn : depthOut;
            if (insn.Target >= 0 && !Enqueue(work, insn.Target, targetDepth, insn.Op == Opcode.LeaveTry ? insn.Context!.Try.Finally : next))
            {
                return "inconsistent stack depth or try nesting";
            }
        }

        if (!_function && !_generator && (!_insns.TryGetValue(_end - 5, out var backEdge) || backEdge.IsExit || backEdge.Target != _header))
        {
            return "every path from the header exits before the back-edge";
        }

        _insns[_start].IsLabel = true;
        foreach (var entry in _generatorEntries)
        {
            _insns[entry].IsLabel = true;
        }

        foreach (var insn in _insns.Values)
        {
            if (!insn.IsExit && insn.Target >= 0 && _insns.TryGetValue(insn.Target, out var target))
            {
                target.IsLabel = true;
            }
        }

        foreach (var info in _tries)
        {
            if (info.CatchPc >= 0)
            {
                _insns[info.CatchPc].IsLabel = true;
            }

            if (info.FinallyPc >= 0)
            {
                _insns[info.FinallyPc].IsLabel = true;
            }
        }

        return null;
    }

    /// <summary>Queues the instruction at <paramref name="ip"/> with the given
    /// entry depth and try context. False when it was already reached with
    /// another depth or context.</summary>
    private bool Enqueue(Stack<Insn> work, int ip, int depth, TryContext? context)
    {
        if (!InRegion(ip))
        {
            return true;
        }

        if (_insns.TryGetValue(ip, out var seen))
        {
            return seen.DepthIn == depth && seen.Context == context;
        }

        var insn = Decode(ip);
        insn.DepthIn = depth;
        insn.Context = context;
        _insns.Add(ip, insn);
        work.Push(insn);
        return true;
    }

    private int U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(_code.AsSpan(at, 2));

    private int I32(int at) => BinaryPrimitives.ReadInt32LittleEndian(_code.AsSpan(at, 4));

    /// <summary>Decodes a supported instruction. Any other opcode becomes an exit.</summary>
    private Insn Decode(int ip)
    {
        var op = (Opcode)_code[ip];
        var insn = new Insn(op, ip);
        switch (op)
        {
            case Opcode.Nop:
            case Opcode.LoadTrue:
            case Opcode.LoadFalse:
            case Opcode.LoadNull:
            case Opcode.LoadUndefined:
            case Opcode.LoadZero:
            case Opcode.LoadThis:
            case Opcode.NewObject:
            case Opcode.NewArray:
            case Opcode.Pop:
            case Opcode.Dup:
            case Opcode.Dup2:
            case Opcode.Swap:
            case Opcode.Add:
            case Opcode.Sub:
            case Opcode.Mul:
            case Opcode.Div:
            case Opcode.Mod:
            case Opcode.Pow:
            case Opcode.Neg:
            case Opcode.UnaryPlus:
            case Opcode.ToNumeric:
            case Opcode.ToStringValue:
            case Opcode.Inc:
            case Opcode.Dec:
            case Opcode.BitOr:
            case Opcode.BitAnd:
            case Opcode.BitXor:
            case Opcode.BitNot:
            case Opcode.Shl:
            case Opcode.Shr:
            case Opcode.Ushr:
            case Opcode.Not:
            case Opcode.Eq:
            case Opcode.NEq:
            case Opcode.StrictEq:
            case Opcode.StrictNEq:
            case Opcode.Lt:
            case Opcode.LtEq:
            case Opcode.Gt:
            case Opcode.GtEq:
            case Opcode.TypeOf:
            case Opcode.Instanceof:
            case Opcode.In:
            case Opcode.LoadComputed:
            case Opcode.StoreComputed:
            case Opcode.ForInKeyExists:
            case Opcode.DeleteProperty:
            case Opcode.ArrayAppend:
            case Opcode.ArrayAppendHole:
                insn.Next = ip + 1;
                break;

            // Function bodies only: each needs the activation's own state.
            case Opcode.Throw:
            case Opcode.LeaveTry:
            case Opcode.EndFinally:
            case Opcode.LoadThisChecked:
            case Opcode.LoadNewTarget:
            case Opcode.BindThis:
            case Opcode.LoadSuperConstructor:
            case Opcode.CallSuperCtor:
            case Opcode.RunFieldInits:
            case Opcode.LoadCallerArgs:
            case Opcode.LoadArgumentCount:
                insn.Next = ip + 1;
                insn.IsExit = !_function;
                break;

            case Opcode.EnterTry:
                insn.Next = ip + 9;
                insn.A = I32(ip + 1) is var catchOffset && catchOffset == -1 ? -1 : insn.Next + catchOffset;
                insn.B = I32(ip + 5) is var finallyOffset && finallyOffset == -1 ? -1 : insn.Next + finallyOffset;
                insn.IsExit = !_function;
                break;

            case Opcode.MakeClosure:
            case Opcode.LoadFunction:
            case Opcode.PromoteParamCell:
            case Opcode.SetFunctionName:
                insn.A = U16(ip + 1);
                insn.Next = ip + 3;
                insn.IsExit = !_function;
                break;

            case Opcode.New:
                insn.A = _code[ip + 1];
                insn.Next = ip + 2;
                insn.IsExit = !_function;
                break;

            case Opcode.LoadConst:
                insn.A = U16(ip + 1);
                insn.Next = ip + 3;
                insn.IsExit = _chunk.Constants[insn.A] is JsBigIntPlaceholder;
                break;

            case Opcode.DeclareGlobalVar:
                insn.A = U16(ip + 1);
                insn.Next = ip + 3;
                insn.IsExit = _function;
                break;

            case Opcode.BindCallee:
                insn.A = U16(ip + 1);
                insn.Next = ip + 3;
                insn.IsExit = !_function;
                break;

            case Opcode.Return:
            case Opcode.ReturnUndefined:
                insn.Next = ip + 1;
                insn.IsExit = !_function;
                break;

            case Opcode.LoadLocal:
            case Opcode.StoreLocal:
            case Opcode.DeclareLocal:
            case Opcode.DeclareLocalTdz:
            case Opcode.LoadLocalChecked:
            case Opcode.InitCellLocal:
            case Opcode.InitCellLocalTdz:
            case Opcode.LoadCellLocal:
            case Opcode.LoadCellLocalChecked:
            case Opcode.StoreCellLocal:
            case Opcode.StoreCellLocalChecked:
            case Opcode.RefreshLetBinding:
            case Opcode.LoadUpvalue:
            case Opcode.LoadUpvalueChecked:
            case Opcode.LoadUpvalueCell:
            case Opcode.StoreUpvalue:
            case Opcode.StoreUpvalueChecked:
            case Opcode.LoadGlobal:
            case Opcode.LoadGlobalChecked:
            case Opcode.StoreGlobal:
                insn.A = U16(ip + 1);
                insn.Next = ip + 3;
                break;

            case Opcode.LoadProperty:
            case Opcode.StoreProperty:
            case Opcode.DefineDataProperty:
                insn.A = U16(ip + 1);
                insn.B = U16(ip + 3);
                insn.Next = ip + 5;
                break;

            case Opcode.Jump:
            case Opcode.JumpIfTrue:
            case Opcode.JumpIfFalse:
            case Opcode.JumpIfNotNullish:
                insn.Next = ip + 5;
                insn.Target = insn.Next + I32(ip + 1);
                break;

            case Opcode.ForOfStep:
                insn.A = U16(ip + 1);
                insn.Next = ip + 7;
                insn.Target = insn.Next + I32(ip + 3);
                break;

            case Opcode.PrepareSpreadArgs when !_function && !_generator && ip + 1 < _end
                && (Opcode)_code[ip + 1] is Opcode.CallApply or Opcode.CallApplyMethod:
                // Fuse the pair so an exit resumes before iteration, with the original operand.
                insn.Next = ip + 2;
                insn.A = (Opcode)_code[ip + 1] == Opcode.CallApplyMethod ? 3 : 2;
                break;

            case Opcode.Call:
            case Opcode.CallMethod:
                insn.A = _code[ip + 1];
                insn.Next = ip + 2;
                break;

            default:
                insn.IsExit = true;
                break;
        }

        return insn;
    }

    /// <summary>Values an instruction pops and then pushes.</summary>
    private static (int Pops, int Pushes) StackEffect(Insn insn) => insn.Op switch
    {
        Opcode.Nop or Opcode.Jump or Opcode.DeclareLocal or Opcode.DeclareLocalTdz
            or Opcode.InitCellLocal or Opcode.InitCellLocalTdz or Opcode.RefreshLetBinding
            or Opcode.DeclareGlobalVar or Opcode.BindCallee or Opcode.ReturnUndefined
            or Opcode.EnterTry or Opcode.LeaveTry or Opcode.EndFinally or Opcode.RunFieldInits
            or Opcode.PromoteParamCell => (0, 0),
        Opcode.LoadConst or Opcode.LoadTrue or Opcode.LoadFalse or Opcode.LoadNull or Opcode.LoadUndefined
            or Opcode.LoadZero or Opcode.LoadArgumentCount or Opcode.LoadThis or Opcode.NewObject or Opcode.NewArray
            or Opcode.LoadThisChecked or Opcode.LoadNewTarget or Opcode.LoadSuperConstructor or Opcode.LoadCallerArgs
            or Opcode.MakeClosure or Opcode.LoadFunction
            or Opcode.LoadLocal or Opcode.LoadLocalChecked or Opcode.LoadCellLocal or Opcode.LoadCellLocalChecked
            or Opcode.LoadUpvalue or Opcode.LoadUpvalueChecked or Opcode.LoadUpvalueCell
            or Opcode.LoadGlobal or Opcode.LoadGlobalChecked or Opcode.ForOfStep => (0, 1),
        Opcode.StoreLocal or Opcode.StoreCellLocal or Opcode.StoreCellLocalChecked or Opcode.StoreUpvalue
            or Opcode.StoreUpvalueChecked or Opcode.StoreGlobal or Opcode.Pop
            or Opcode.JumpIfTrue or Opcode.JumpIfFalse or Opcode.JumpIfNotNullish or Opcode.Return
            or Opcode.Throw or Opcode.BindThis => (1, 0),
        Opcode.Dup => (1, 2),
        Opcode.Dup2 => (2, 4),
        Opcode.Swap => (2, 2),
        Opcode.Neg or Opcode.UnaryPlus or Opcode.ToNumeric or Opcode.ToStringValue or Opcode.Inc or Opcode.Dec
            or Opcode.BitNot or Opcode.Not or Opcode.TypeOf or Opcode.LoadProperty or Opcode.ArrayAppendHole or Opcode.SetFunctionName => (1, 1),
        Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.Div or Opcode.Mod or Opcode.Pow
            or Opcode.BitOr or Opcode.BitAnd or Opcode.BitXor or Opcode.Shl or Opcode.Shr or Opcode.Ushr
            or Opcode.Eq or Opcode.NEq or Opcode.StrictEq or Opcode.StrictNEq
            or Opcode.Lt or Opcode.LtEq or Opcode.Gt or Opcode.GtEq
            or Opcode.Instanceof or Opcode.In or Opcode.LoadComputed or Opcode.StoreProperty
            or Opcode.ForInKeyExists or Opcode.DeleteProperty
            or Opcode.CallSuperCtor or Opcode.ArrayAppend or Opcode.DefineDataProperty => (2, 1),
        Opcode.StoreComputed => (3, 1),
        Opcode.PrepareSpreadArgs => (insn.A, 1),
        Opcode.Call => (insn.A + 1, 1),
        Opcode.CallMethod => (insn.A + 2, 1),
        Opcode.New => (insn.A + 1, 1),
        _ => throw new InvalidOperationException($"no stack effect for {insn.Op}"),
    };
}
