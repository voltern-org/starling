namespace Starling.Js.Runtime;

/// <summary>
/// wp:M3-73 — a function frame's "eval-introduced var store": the dynamic
/// var-environment slots created by a NON-strict direct <c>eval(...)</c> for its
/// own top-level <c>var</c>/function declarations (§19.2.1.3
/// EvalDeclarationInstantiation, the non-global branch). The VM uses fixed
/// slot-based locals, so a binding the compiler never saw cannot land in a
/// static slot; instead it lives here, keyed by name, in a shared
/// <see cref="Cell"/> so the live-binding semantics match.
/// </summary>
/// <remarks>
/// <para>
/// One store is owned by the caller's running frame and is created lazily the
/// first time that frame performs a direct eval that needs to inject. The same
/// store instance is also threaded into the eval'd code's frame so the eval body
/// resolves the very bindings it just created. After eval returns, the caller's
/// own already-compiled code resolves a free identifier through this store
/// before the global object (spec order: local slot -&gt; upvalue -&gt; this
/// store -&gt; global), which is how a <c>var</c>/function the eval introduced
/// becomes visible to the caller.
/// </para>
/// <para>
/// Bindings here are deletable (configurable): an eval-introduced binding may be
/// removed with <c>delete</c> (§19.2.1.3 leaves them configurable), unlike an
/// ordinary <c>var</c>. <see cref="Delete"/> removes the entry.
/// </para>
/// <para>This is never reachable from user JS; only the eval-aware and
/// global-fallback opcodes consult it.</para>
/// </remarks>
internal sealed class EvalVarStore
{
    private readonly Dictionary<string, Cell> _byName = new(StringComparer.Ordinal);

    /// <summary>wp:M3-73 — an enclosing function's eval-introduced var store
    /// (captured by this frame's function via
    /// <see cref="JsFunction.CapturedEvalVarStore"/>). A read that misses this
    /// store walks the parent chain (spec scope chain) before reaching the global
    /// object. Declarations and sets always target THIS level (the running
    /// function's own variable environment). Null at the outermost level.</summary>
    public EvalVarStore? Parent { get; init; }

    /// <summary>The <see cref="Bytecode.Chunk.FunctionDepth"/> of the function
    /// whose variable environment this store extends. Parents have smaller
    /// depths.</summary>
    public required int FunctionDepth { get; init; }

    /// <summary>§9.1.2.1 — resolve <paramref name="name"/> in the stores of
    /// functions nested more deeply than <paramref name="functionDepth"/>: an
    /// eval var there is nearer than a binding declared at that depth.</summary>
    public bool TryGetAbove(string name, int functionDepth, out Cell cell)
    {
        for (var s = this; s is not null && s.FunctionDepth > functionDepth; s = s.Parent)
        {
            if (s._byName.TryGetValue(name, out cell!))
            {
                return true;
            }
        }

        cell = null!;
        return false;
    }

    /// <summary>Delete <paramref name="name"/> from the nearest store nested
    /// more deeply than <paramref name="functionDepth"/>. Returns false when no
    /// such store has it.</summary>
    public bool DeleteAbove(string name, int functionDepth)
    {
        for (var s = this; s is not null && s.FunctionDepth > functionDepth; s = s.Parent)
        {
            if (s.Delete(name))
            {
                return true;
            }
        }

        return false;
    }

    private Dictionary<Cell, string>? _deleted;

    /// <summary>§9.1.1.1.5 — a Reference resolved to <paramref name="cell"/>
    /// before its binding was deleted still names the store and the binding
    /// name, so a later write goes to the binding that has that name now.
    /// Finds the store that deleted <paramref name="cell"/>; the record stays
    /// because other References can still hold the cell.</summary>
    public bool TryGetDeleted(Cell cell, out EvalVarStore owner, out string name)
    {
        for (var s = this; s is not null; s = s.Parent)
        {
            if (s._deleted is { } deleted && deleted.TryGetValue(cell, out name!))
            {
                owner = s;
                return true;
            }
        }

        owner = null!;
        name = null!;
        return false;
    }

    /// <summary>Resolve a binding at this level only.</summary>
    public bool TryGetOwn(string name, out Cell cell) => _byName.TryGetValue(name, out cell!);

    /// <summary>§9.1.1.1.5 step 1.c — recreate a deleted binding with its
    /// original cell.</summary>
    public void Recreate(string name, Cell cell) => _byName[name] = cell;

    /// <summary>True if a binding of this name exists at this level (own only).</summary>
    public bool Has(string name) => _byName.ContainsKey(name);

    /// <summary>Resolve a binding through this store, then its parent chain.</summary>
    public bool TryGet(string name, out Cell cell)
    {
        for (var s = this; s is not null; s = s.Parent)
        {
            if (s._byName.TryGetValue(name, out cell!))
            {
                return true;
            }
        }

        cell = null!;
        return false;
    }

    /// <summary>§19.2.1.3 — idempotent var/function pre-declaration: create the
    /// binding (initialized to <c>undefined</c>) if it does not already exist;
    /// a re-declaration of an existing binding has no effect. Returns the live
    /// cell either way.</summary>
    public Cell Declare(string name)
    {
        if (_byName.TryGetValue(name, out var existing))
        {
            return existing;
        }

        var cell = new Cell(JsValue.Undefined);
        _byName[name] = cell;
        return cell;
    }

    /// <summary>Set an existing binding's value (the binding must have been
    /// declared first). Used for a var initializer and for a function
    /// declaration's hoisted function object.</summary>
    public void Set(string name, JsValue value)
    {
        if (_byName.TryGetValue(name, out var cell))
        {
            cell.Value = value;
        }
        else
        {
            _byName[name] = new Cell(value);
        }
    }

    /// <summary>Remove the binding (eval-introduced bindings are
    /// configurable). Returns true if one was present.</summary>
    public bool Delete(string name)
    {
        if (!_byName.Remove(name, out var cell))
        {
            return false;
        }

        (_deleted ??= new Dictionary<Cell, string>(ReferenceEqualityComparer.Instance))[cell] = name;
        return true;
    }

    private Dictionary<Cell, JsValue>? _varsOverSelfName;

    /// <summary>§19.2.1.4 — an eval <c>var</c> or function declaration of the
    /// function-expression name creates a mutable binding in the function's
    /// variable environment that shadows the immutable self-name. The binding
    /// shares the self-name's cell, so this record tells writes apart and keeps
    /// the self-name's value for a later <c>delete</c>.</summary>
    public void MarkVarOverSelfName(Cell selfName)
        => (_varsOverSelfName ??= new Dictionary<Cell, JsValue>(ReferenceEqualityComparer.Instance))
            .TryAdd(selfName, selfName.Value);

    /// <summary>Has an eval declared a <c>var</c> over the self-name stored in
    /// <paramref name="selfName"/>? The owning function's store is this one or
    /// an enclosing one.</summary>
    public bool HasVarOverSelfName(Cell selfName)
    {
        for (var s = this; s is not null; s = s.Parent)
        {
            if (s._varsOverSelfName is { } map && map.ContainsKey(selfName))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Delete the eval <c>var</c> over the self-name stored in
    /// <paramref name="selfName"/> and restore the self-name's value. Returns
    /// false when no such var exists.</summary>
    public bool DeleteVarOverSelfName(Cell selfName)
    {
        for (var s = this; s is not null; s = s.Parent)
        {
            if (s._varsOverSelfName is { } map && map.Remove(selfName, out var original))
            {
                selfName.Value = original;
                return true;
            }
        }

        return false;
    }
}
