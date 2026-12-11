namespace Starling.Js.Bytecode;

/// <summary>
/// wp:M3-72 — compile-time description of the caller's variable environment at
/// a direct-eval call site. Emitted into the constant pool and referenced by
/// the <see cref="Opcode.DirectEval"/> instruction; the VM consults it together
/// with the live frame state (locals array + upvalue cells) to build the
/// runtime <c>EvalScope</c> that the eval'd code resolves caller bindings
/// against.
/// </summary>
public sealed class EvalScopeDescriptor
{
    /// <summary>How a caller binding is stored in the caller frame.</summary>
    public enum Kind
    {
        /// <summary>Plain local: live in the caller's locals[Slot] as a raw value.</summary>
        LocalSlot,
        /// <summary>Captured local: the caller's locals[Slot] holds a shared Cell.</summary>
        LocalCell,
        /// <summary>Captured outer binding: the caller's upvalues[Index] is a Cell.</summary>
        Upvalue,
    }

    public readonly record struct Binding(string Name, Kind Kind, int Index, bool IsLexical, bool IsConst)
    {
        /// <summary>A function-expression self-name: a strict write throws
        /// TypeError and a sloppy write does nothing.</summary>
        public required bool IsFnSelfName { get; init; }

        /// <summary>The <see cref="Chunk.FunctionDepth"/> of the function that
        /// declares the binding. An eval var of a deeper function is nearer.</summary>
        public required int FunctionDepth { get; init; }

        /// <summary>The binding is in a scope of the calling function between
        /// the eval and that function's variable environment: a let, const,
        /// class or block-level function. False for a parameter, a var, a
        /// top-level function, a catch parameter (§B.3.4), a function
        /// self-name and an upvalue.</summary>
        public required bool InCallerBlockScope { get; init; }

        /// <summary>A catch parameter, with no binding of the name in the
        /// calling function's variable environment: an eval <c>var</c> of the
        /// name still creates that binding (§B.3.4).</summary>
        public bool IsCatchParameter { get; init; }
    }

    public IReadOnlyList<Binding> Bindings { get; }

    /// <summary>The call site is inside non-arrow function code, perhaps
    /// through enclosing arrows (§19.2.1.1 step 6), so the eval code may use
    /// <c>new.target</c>.</summary>
    public required bool InFunctionCode { get; init; }

    /// <summary>The private names visible at the call site, name to mangled
    /// key, or null when there are none. A computed key or decorator is
    /// compiled into the enclosing chunk, so its chunk's
    /// <see cref="Chunk.PrivateNameScope"/> lacks the class's names.</summary>
    public required IReadOnlyDictionary<string, string>? PrivateNameScope { get; init; }

    /// <summary>The caller is direct eval code itself, not a function it
    /// created, so it shares the variable environment of the eval's
    /// caller.</summary>
    public required bool IsEvalCode { get; init; }

    public EvalScopeDescriptor(IReadOnlyList<Binding> bindings) => Bindings = bindings;
}
