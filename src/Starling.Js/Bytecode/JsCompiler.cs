using System.Diagnostics.CodeAnalysis;
using Starling.Js.Ast;
using Starling.Js.Lex;
using Starling.Js.Runtime;

namespace Starling.Js.Bytecode;

/// <summary>
/// Walks a parsed JS <see cref="Program"/> and emits a <see cref="Chunk"/>
/// of bytecode for <see cref="JsVm"/> to execute.
/// </summary>
/// <remarks>
/// The compiler owns scope binding, Temporal Dead Zone checks, closures,
/// class bodies, modules, direct eval, control flow, and source-position
/// metadata. Runtime-only semantics stay in <see cref="JsVm"/> and the
/// intrinsic helpers.
/// </remarks>
public sealed partial class JsCompiler
{
    private readonly ChunkBuilder _b = new();
    private readonly List<ScopeFrame> _scopes = [new()];

    /// <summary>One frame of <see cref="_scopes"/>: binding name → local slot.
    /// It also answers the reverse question, which name a slot is bound under,
    /// without scanning the frame on every upvalue access.</summary>
    private sealed class ScopeFrame
    {
        private readonly Dictionary<string, int> _slots = [];

        /// <summary>Slot → the first name bound to it in insertion order.
        /// Rebuilt after a write, so it always matches a scan of
        /// <see cref="_slots"/>.</summary>
        private Dictionary<int, string>? _names;

        public int this[string name]
        {
            set
            {
                _slots[name] = value;
                _names = null;
            }
        }

        public Dictionary<string, int>.ValueCollection Values => _slots.Values;

        public bool ContainsKey(string name) => _slots.ContainsKey(name);

        public bool TryGetValue(string name, out int slot) => _slots.TryGetValue(name, out slot);

        public Dictionary<string, int>.Enumerator GetEnumerator() => _slots.GetEnumerator();

        public bool TryGetName(int slot, [NotNullWhen(true)] out string? name)
        {
            if (_names is null)
            {
                _names = [];
                foreach (var (bound, boundSlot) in _slots)
                {
                    _names.TryAdd(boundSlot, bound);
                }
            }

            return _names.TryGetValue(slot, out name);
        }
    }

    /// <summary>TDZ — names in each <see cref="_scopes"/> frame that are
    /// lexical bindings (<c>let</c>/<c>const</c>/<c>class</c>) and therefore
    /// subject to the Temporal Dead Zone. Parallel to <see cref="_scopes"/>:
    /// index <c>i</c> here is the lexical-name set for scope frame <c>i</c>.
    /// Reads/writes resolved to a name in this set emit the TDZ-checking
    /// opcode variants; <c>var</c>/param/function bindings are absent and use
    /// the plain (no-check) opcodes. A name's presence is set when the binding
    /// is instantiated in the uninitialized state and cleared (removed) once
    /// the binding has provably been initialized in straight-line code, so a
    /// declaration's own initializer store and post-declaration reads skip the
    /// check.</summary>
    private readonly List<HashSet<string>> _lexicalScopes = [new(StringComparer.Ordinal)];

    /// <summary>§13.15.2 / §16.2.1.6.2 — names in each <see cref="_scopes"/>
    /// frame that are <c>const</c> bindings, so a write (plain or compound)
    /// after initialization is a runtime TypeError. Parallel to
    /// <see cref="_scopes"/>. Unlike <see cref="_lexicalScopes"/> (which is
    /// cleared once a binding is provably initialized so post-decl reads skip the
    /// TDZ check), const-ness is permanent — a const stays read-only for its
    /// whole lifetime — so entries here are NEVER removed. A store to a name in
    /// this set emits <see cref="Opcode.ThrowConstAssignment"/> instead of the
    /// real store, EXCEPT inside the binding's own initializer
    /// (<see cref="_inLexicalDeclInit"/>), which performs the one legal write.</summary>
    private readonly List<HashSet<string>> _constScopes = [new(StringComparer.Ordinal)];

    /// <summary>TDZ — true while emitting a <c>let</c>/<c>const</c>
    /// declaration's own initializer store (including destructuring leaves).
    /// In this window a store to an in-scope lexical binding is the
    /// initialization itself, so it must use the UNCHECKED store opcode (the
    /// slot legitimately still holds the TDZ sentinel). Outside this window,
    /// assignments to a lexical binding emit the checked store so a write
    /// before initialization throws ReferenceError.</summary>
    private bool _inLexicalDeclInit;

    /// <summary>True while compiling the body of an async generator. Read by
    /// <see cref="EmitYield"/> so a <c>yield*</c> in an async generator uses
    /// the async iteration protocol (<c>@@asyncIterator</c> with the sync
    /// fallback wrapper, §27.6.3.7) instead of the sync one — without this an
    /// async <c>yield* asyncIterable</c> wrongly throws "value is not
    /// iterable".</summary>
    private bool _currentIsAsyncGenerator;

    /// <summary>True in the body of an ordinary (not async, not generator)
    /// function or arrow, where a strict <c>return</c> can make tail calls.</summary>
    private bool _tailCallsAllowed;

    /// <summary>Call and tagged-template nodes in tail position (§15.10.2
    /// HasCallInTailPosition); they compile to the tail-call opcodes.</summary>
    private HashSet<Expression>? _tailCalls;

    /// <summary>Stack of class private-name scopes — each frame maps the
    /// source-level name (e.g. <c>#x</c>) to its mangled own-property key
    /// for the active class. Resolution walks outer-to-inner so nested
    /// classes shadow correctly.</summary>
    private readonly Stack<Dictionary<string, string>> _privateScopes = new();

    /// <summary>The code around the function this compiler emits; null for
    /// script, module-root and eval code, which nothing encloses.</summary>
    private readonly Enclosure? _enclosure;

    /// <summary>Upvalue descriptors for the function this compiler is
    /// producing. Index in this list is the operand passed to
    /// <see cref="Opcode.LoadUpvalue"/> inside the body; the list becomes
    /// the function template's <see cref="Runtime.JsFunction.Captures"/>.</summary>
    private readonly List<UpvalueRef> _upvalues = [];

    /// <summary>Name → index in <see cref="_upvalues"/>, so repeated reads
    /// of the same captured name reuse one upvalue slot.</summary>
    private readonly Dictionary<string, int> _upvalueByName = new(StringComparer.Ordinal);

    /// <summary>Names declared in this compiler's function that are referenced
    /// from inside one or more nested functions. Computed by
    /// <see cref="CaptureAnalysis.Compute"/> before any bytecode is emitted.
    /// Declaration sites use this to decide whether the slot needs
    /// <see cref="Starling.Js.Runtime.Cell"/> storage.</summary>
    private HashSet<string> _capturedNames = new(StringComparer.Ordinal);

    /// <summary>Capture analysis shared with the parent compiler, so nested
    /// functions reuse the free names computed for their enclosing functions.</summary>
    private readonly CaptureAnalysis _captureAnalysis;

    /// <summary>Captured names that <see cref="RunCaptureAnalysisForScript"/>
    /// removed because they bind globally at script top.</summary>
    private HashSet<string>? _scriptGlobalCapturedNames;

    /// <summary>§10.2.1.1 / §13.2.5 — synthetic binding name for the captured
    /// lexical <c>this</c>. An arrow function resolves <c>this</c> to the
    /// nearest enclosing ordinary function's <c>this</c>; the enclosing function
    /// materializes it into a captured Cell under this name (illegal as a user
    /// identifier, so no collision) which the arrow reads as an upvalue.</summary>
    private const string LexicalThisName = "<this>";

    /// <summary>B7-followup-b — open-loop tracking for <c>break</c> /
    /// <c>continue</c>. Each entry holds the patch lists for jumps targeting
    /// the loop's continue / break sites; the loop body emits forward
    /// <see cref="Opcode.Jump"/> instructions and records the operand
    /// position so the loop's lowering pass can patch them once the
    /// continue/break PCs are known. <see cref="TryDepthAtEntry"/> records
    /// the try-frame depth at the loop's entry; a <c>break</c> /
    /// <c>continue</c> whose enclosing try-depth is greater than this would
    /// need to run intervening <c>finally</c> blocks (currently
    /// unsupported — the compiler throws).</summary>
    private sealed class LoopFrame
    {
        public List<int> BreakPatches { get; } = [];
        public List<int> ContinuePatches { get; } = [];
        public int TryDepthAtEntry { get; init; }
        /// <summary>Try-frame depth seen by a <c>continue</c> targeting this
        /// frame. For most loops this equals <see cref="TryDepthAtEntry"/>. A
        /// for-of/for-in wraps each iteration body in a synthetic
        /// <c>try { … } finally { IteratorClose }</c>: a <c>break</c> (or
        /// outward break/continue/return/throw) must run that finalizer so the
        /// iterator closes, but a <c>continue</c> to THIS loop must re-step
        /// WITHOUT closing (§14.7.5.6 LoopContinues). The two therefore see
        /// different depths — break uses <see cref="TryDepthAtEntry"/> (outer,
        /// so it crosses the synthetic finally), continue uses this (inner, so
        /// it stays within the protected region and just re-steps).
        /// Null means "same as <see cref="TryDepthAtEntry"/>" (the common case).</summary>
        public int? ContinueTryDepth { get; init; }
        /// <summary>True when this frame belongs to a switch statement rather
        /// than an iteration statement. A bare <c>continue</c> must skip switch
        /// frames and target the nearest enclosing iteration frame instead.</summary>
        public bool IsSwitch { get; init; }
        /// <summary>Optional label that directly wraps this statement; used by
        /// <c>break &lt;label&gt;</c> / <c>continue &lt;label&gt;</c> resolution.</summary>
        public string? Label { get; init; }
    }

    private readonly Stack<LoopFrame> _loops = new();

    /// <summary>B7-followup-b — depth of currently open try-frames in the
    /// emitted bytecode. Incremented on <see cref="Opcode.EnterTry"/>,
    /// decremented after the matching cleanup. Used by <c>break</c> /
    /// <c>continue</c> to detect the (currently-unsupported) cross-finally
    /// case.</summary>
    private int _tryDepth;

    /// <summary>§14.11 — number of <c>with</c> object Environment Records that
    /// lexically enclose the code currently being compiled in THIS function.
    /// While &gt; 0, every unqualified identifier reference (load / store /
    /// update / typeof / delete / call) routes through the with-aware opcodes
    /// (<see cref="Opcode.WithLoadOrMiss"/> etc.) so the with-object is consulted
    /// before the statically-resolved binding. A nested function body resets
    /// this to 0 (a <c>with</c> object never extends into a nested function's
    /// own free-identifier resolution unless it too is textually inside the
    /// <c>with</c>; that nesting is handled by the parent's upvalue capture).</summary>
    private int _withDepth;

    /// <summary>§9.1.1.2 — <see cref="_scopes"/> count when the innermost
    /// <c>with</c> body of this function began. A local declared in a later
    /// scope sits inside that body, so the with object cannot shadow it.</summary>
    private int _withScopeCount = int.MaxValue;

    /// <summary>wp:M3-72 — when this is the top-level compiler for direct-eval
    /// source, the set of binding names visible in the calling function's
    /// variable environment. A free identifier in the eval'd code that would
    /// otherwise fall through to a global load/store and whose name is in this
    /// set instead routes through the caller-scope-aware opcodes
    /// (<see cref="Opcode.LoadEvalScope"/> / <see cref="Opcode.StoreEvalScope"/>)
    /// so it resolves to the caller's live binding. Null for ordinary
    /// script/module/function compilation (no direct-eval caller scope). Nested
    /// function bodies inside the eval'd code inherit it so their own free
    /// identifiers can also reach the caller's environment.</summary>
    private IReadOnlySet<string>? _callerScopeNames;

    /// <summary>The names of the direct-eval caller's own variable
    /// environment. An eval <c>var</c> of any other caller name creates a new
    /// binding in the caller's eval var store instead of writing the outer
    /// binding (§19.2.1.4).</summary>
    private IReadOnlySet<string>? _callerVarNames;

    /// <summary>A sloppy direct eval in this function or an enclosing one may
    /// add a var that shadows an outer binding (§19.2.1.4), so an upvalue
    /// access first looks for that var at run time.</summary>
    private bool _evalVarsMayShadow;

    /// <summary>Scratch slot for an upvalue reference resolved and used at
    /// once; -1 until first needed.</summary>
    private int _evalVarScratchSlot = -1;

    /// <summary>Direct eval only: caller binding names between the eval and the
    /// caller's variable environment. Annex B §B.3.2.3 — a block function of
    /// such a name gets no var binding.</summary>
    private IReadOnlySet<string>? _callerBlockScopedNames;

    /// <summary>Local slots of catch parameters. Annex B §B.3.4 — a catch
    /// parameter does not stop a direct eval's block function from getting a
    /// var binding.</summary>
    private readonly HashSet<int> _catchParamSlots = [];

    /// <summary>Names bound by this function's formal parameters. They are in
    /// the variable environment even when a default marks them for TDZ.</summary>
    private readonly HashSet<string> _parameterNames = new(StringComparer.Ordinal);

    /// <summary>wp:M3-73 — true when compiling a NON-strict direct eval whose
    /// caller is a function: the eval body's OWN top-level var/function
    /// declarations are injected into the caller frame's eval-introduced var
    /// store (via <see cref="Opcode.DeclareEvalVar"/> / <see cref="Opcode.StoreEvalVar"/>)
    /// — or, when the name is an existing caller binding, written through
    /// <see cref="Opcode.StoreEvalScope"/> — instead of binding on the global
    /// object. Only consulted at the eval body's TOP-LEVEL (script-top of the
    /// eval chunk); nested function bodies inside the eval'd code have their own
    /// real var-environments and never inject.</summary>
    private bool _evalInjectVars;

    /// <summary>True for a direct eval chunk: top-level let/const declarations
    /// are scoped to the eval body, not installed on the global object.</summary>
    private bool _directEvalLocalLexicals;

    /// <summary>True for strict direct eval: top-level var/function declarations
    /// are scoped to the eval body, not injected into the caller/global env.</summary>
    private bool _directEvalLocalVars;

    /// <summary>The script's top-level lexical names (§16.1.7) — bindings that
    /// live in the realm's global declarative record. Set by
    /// <see cref="EmitGlobalDeclInstantiation"/>; declaration-initializer stores
    /// for these names emit <see cref="Opcode.InitGlobalLex"/> instead of
    /// <see cref="Opcode.StoreGlobal"/> (a StoreGlobal would hit the binding's
    /// own TDZ).</summary>
    private HashSet<string>? _globalLexicalNames;

    /// <summary>Annex B §B.3.3.1 — function-scope var slots synthesized for
    /// block-level FunctionDeclarations in a SLOPPY function body, keyed by
    /// name. Reserved by <see cref="HoistAnnexBBlockFunctions"/> (undefined
    /// until the block's declaration evaluates); the block's hoist store then
    /// writes through so the function is visible after the block, web-compat
    /// style.</summary>
    private Dictionary<string, int>? _annexBFnVarSlots;

    /// <summary>A block-level <c>function arguments</c> is an Annex B candidate
    /// whose var binding is the arguments object's, bound after the candidates
    /// are collected (§B.3.2.1).</summary>
    private bool _annexBArgumentsPending;

    /// <summary>The block binding slot of each sloppy block-level function
    /// declaration that may get an Annex B var copy when it evaluates.</summary>
    private Dictionary<FunctionDeclaration, int>? _blockFunctionSlots;

    /// <summary>wp:M3-80 — the local slot of each positional formal parameter, in
    /// declaration order, recorded by <see cref="BindFunctionParameters"/> and
    /// consumed by <see cref="MaybeBindArguments"/> to build the §10.4.4.6 mapped
    /// arguments object's parameter map. Only meaningful for a simple parameter
    /// list (every formal a plain identifier); <see cref="_paramsAreSimple"/>
    /// gates its use. Null until parameters are bound.</summary>
    private int[]? _paramSlots;

    /// <summary>wp:M3-80 — true when this function's parameter list is "simple"
    /// per §15.1.3 (every formal a plain <c>Identifier</c>; no defaults, rest, or
    /// destructuring). A simple list in a non-strict function gets the mapped
    /// arguments object; anything else stays unmapped.</summary>
    private bool _paramsAreSimple;

    /// <summary>True once this function created its arguments object, so the
    /// body-time binding does not create a second one after the parameter defaults.</summary>
    private bool _argumentsObjectBound;

    /// <summary>wp:M3-79 — statement completion value (§13–§14 + §13.2.13
    /// UpdateEmpty). When compiling eval / Program code (<see cref="CompileForEval"/>
    /// / <see cref="CompileForDirectEval"/>) this holds a reserved local slot that
    /// accumulates the running completion value: each statement with a NON-empty
    /// completion (an ExpressionStatement, or a construct that produces an explicit
    /// value) stores its value into it; statements with an EMPTY completion
    /// (EmptyStatement, var/let/const/function/class declarations, an empty Block)
    /// leave it untouched (UpdateEmpty keeps the prior value). Constructs that
    /// "create their own running value" (if / with / switch / loops / try) reset it
    /// to <c>undefined</c> at entry so their own completion overwrites the prior
    /// statement's value (e.g. <c>1; if (false) {}</c> → undefined). The slot's
    /// final value is what an <c>eval</c> returns. <c>null</c> for ordinary
    /// script / function-body compilation, which never observes completion values.</summary>
    private int? _completionSlot;

    public JsCompiler() : this(parent: null) { }

    private JsCompiler(JsCompiler? parent)
    {
        _enclosure = parent is null ? null : new LiveEnclosure(parent);
        _earlyErrorsChecked = parent is not null && parent._earlyErrorsChecked;
        _captureAnalysis = parent?._captureAnalysis ?? new();
        _treeFacts = parent?._treeFacts;
        _b.FunctionDepth = parent is null ? 0 : parent._b.FunctionDepth + 1;
        // A limit reached before the body's first statement, such as too many
        // hoisted locals, is reported at the function itself.
        _b.SourcePosition = parent?._b.SourcePosition ?? default;
        // wp:M3-63 — inherit the enclosing script/module source path so every
        // nested function chunk (arrow / async / generator / method / ctor /
        // field-init / static-block) carries the SAME SourcePath as the
        // top-level chunk. Dynamic import() and import.meta.url then resolve
        // relative to the active script/module, not the running function's own
        // (path-less) chunk name. The top-level entry-points overwrite this
        // with the real script/module URL before emission.
        if (parent is not null)
        {
            _b.SourcePath = parent._b.SourcePath;
        }
        // wp:M3-72 — a nested function inside direct-eval'd code can still
        // reference the original caller's bindings (they are captured as
        // upvalues through the eval top-level chunk where they resolve to the
        // caller scope), so inherit the caller-scope name set down the chain.
        if (parent is not null)
        {
            _callerScopeNames = parent._callerScopeNames;
            _b.CallerOwnNames = parent._b.CallerOwnNames;
            _b.CallerOuterWithCount = parent._b.CallerOuterWithCount;
        }
    }

    /// <summary>§14.11 / §10.2.1 — configure this (child) compiler to inherit the
    /// enclosing <c>with</c> environment. When the parent was inside a
    /// <c>with</c> (<paramref name="enclosingWithDepth"/> &gt; 0), free
    /// identifiers route through the with-aware opcodes and the chunk is
    /// flagged so the VM seeds the callee frame's with-stack from the captured
    /// snapshot. §9.1.1.2 — this holds for a strict body too: strict code
    /// cannot contain a <c>with</c> statement, but its outer environment is
    /// still the enclosing object Environment Record.</summary>
    private void ConfigureWithCapture(int enclosingWithDepth)
    {
        if (enclosingWithDepth <= 0)
        {
            return;
        }

        _withDepth = enclosingWithDepth;
        _capturedWithBase = enclosingWithDepth;
        _b.CapturesWith = true;
    }

    /// <summary>§9.1.1.2 — the number of inherited (captured) <c>with</c>
    /// environments that sit OUTSIDE this function's own variable environment.
    /// A reference to one of this function's own bindings (param / var /
    /// function / lexical local) must NOT consult those captured with-objects,
    /// since they are lexically outer to the binding. Only a <c>with</c>
    /// statement of THIS function (which pushes its env INNER to the locals at
    /// runtime) may shadow a local — i.e. when <see cref="_withDepth"/> exceeds
    /// this base.</summary>
    private int _capturedWithBase;

    /// <summary>Should a reference to <paramref name="name"/> route through the
    /// with-aware opcodes? Free identifiers (no current-function local) consult
    /// every active with-object. A name that resolves to a current-function
    /// local is only shadowable by a <c>with</c> pushed inside this function
    /// (depth above the captured base), never by an inherited/captured one.</summary>
    private bool ShouldRouteWith(string name)
    {
        if (_withDepth <= 0)
        {
            return false;
        }

        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].ContainsKey(name))
            {
                return _withDepth > _capturedWithBase && i < _withScopeCount;
            }
        }

        return true;
    }

    /// <summary>Is this name marked for shared-cell storage in the current
    /// function?</summary>
    // A script-global name dropped from _capturedNames still needs a cell when
    // a nested scope (block, case block, catch, loop head) redeclares it.
    private bool IsNameCaptured(string name)
        => _capturedNames.Contains(name)
            || (_scopes.Count > 1 && _scriptGlobalCapturedNames is { } g && g.Contains(name))
            || (_nestedEvalSeesAll && (_enclosure is not null || _scopes.Count > 1));

    /// <summary>§19.2.1.1 — a nested function names <c>eval</c>, so a direct
    /// eval there may read any binding of this function. Every local then
    /// lives in a cell that the nested function can capture. Script-top
    /// globals stay global.</summary>
    private bool _nestedEvalSeesAll;

    /// <summary>Did the compiler box the local at this slot? Used by load and
    /// store emission sites.</summary>
    private bool IsSlotCaptured(int slot) => _b.IsCaptured(slot);

    /// <summary>TDZ — is <paramref name="name"/> a lexical binding
    /// (<c>let</c>/<c>const</c>/<c>class</c>) in some currently-open scope of
    /// THIS function? Walks innermost-out, mirroring
    /// <see cref="TryResolveLocal"/>, and stops at the first frame that
    /// declares the name as a local so an inner <c>var</c> shadowing the same
    /// name (only legal across function boundaries) doesn't misfire.</summary>
    private bool IsLexicalLocal(string name)
    {
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].ContainsKey(name))
            {
                return _lexicalScopes[i].Contains(name);
            }
        }
        return false;
    }

    /// <summary>TDZ — mark <paramref name="name"/> as a lexical binding in the
    /// innermost scope frame (must already be reserved as a local there).</summary>
    private void MarkLexical(string name) => _lexicalScopes[^1].Add(name);

    /// <summary>§13.15.2 — mark <paramref name="name"/> as a <c>const</c> binding
    /// in the innermost scope frame so later writes throw TypeError.</summary>
    private void MarkConst(string name) => _constScopes[^1].Add(name);

    /// <summary>Annex B §B.3.3 promotion candidates for THIS eval/script unit:
    /// block-level function names with no lexical declaration between their
    /// block and the var scope. The per-declaration write-through consults
    /// this — a shadowed function (`{ let f; { function f(){} } }`) keeps its
    /// block binding but must NOT leak into the var environment.</summary>
    private HashSet<string>? _annexBCandidates;

    /// <summary>Annex B §B.3.3 — block-level function declarations that are not
    /// candidates even though another declaration of the same name is (an
    /// enclosing block declares the name). Their evaluation skips the
    /// var write-through.</summary>
    private readonly HashSet<FunctionDeclaration> _annexBBlocked = new(ReferenceEqualityComparer.Instance);

    /// <summary>Function-expression self-name bindings (§15.2.5) — writes are
    /// TypeError in strict code and silently ignored in sloppy code, distinct
    /// from const's always-throw.</summary>
    private readonly HashSet<string> _fnSelfNames = new(StringComparer.Ordinal);

    private bool IsFnSelfName(string name)
    {
        // Only when the resolving scope entry IS the self-binding (an inner
        // shadowing let/var/param wins normally).
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].ContainsKey(name))
            {
                return i == 0 && _fnSelfNames.Contains(name);
            }
        }

        // Not a local: a nested closure writing the enclosing function
        // expression's self-name reaches it as an UPVALUE — same immutable
        // binding, resolved through the parent chain.
        return !_fnSelfNames.Contains(name) && EnclosingBindsFnSelfName(name);
    }

    /// <summary>Parent-chain half of <see cref="IsFnSelfName"/>: does
    /// <paramref name="name"/> resolve (in THIS compiler or its parents) to a
    /// function-expression self-binding?</summary>
    private bool IsFnSelfNameResolved(string name)
    {
        Parse.NestingGuard.Ensure();
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].ContainsKey(name))
            {
                return i == 0 && _fnSelfNames.Contains(name);
            }
        }

        return EnclosingBindsFnSelfName(name);
    }

    /// <summary>§13.15.2 — is <paramref name="name"/> a <c>const</c> binding in
    /// some currently-open scope of THIS function? Mirrors
    /// <see cref="IsLexicalLocal"/>: walk innermost-out and stop at the first
    /// frame that declares the name as a local, so an inner <c>var</c> shadowing
    /// the name (only legal across function boundaries) does not misreport.</summary>
    private bool IsConstLocal(string name)
    {
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].ContainsKey(name))
            {
                return _constScopes[i].Contains(name);
            }
        }
        return false;
    }

    /// <summary>Push a fresh lexical scope frame, keeping
    /// <see cref="_scopes"/> and <see cref="_lexicalScopes"/> aligned.</summary>
    private void PushScope()
    {
        _scopes.Add(new());
        _lexicalScopes.Add(new(StringComparer.Ordinal));
        _constScopes.Add(new(StringComparer.Ordinal));
    }

    /// <summary>Pop the innermost lexical scope frame.</summary>
    private void PopScope()
    {
        _scopes.RemoveAt(_scopes.Count - 1);
        _lexicalScopes.RemoveAt(_lexicalScopes.Count - 1);
        _constScopes.RemoveAt(_constScopes.Count - 1);
    }

    private bool IsConstLocalSlot(int slot)
    {
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].TryGetName(slot, out var name))
            {
                return _constScopes[i].Contains(name);
            }
        }

        return false;
    }

    private bool IsLexicalLocalSlot(int slot)
    {
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].TryGetName(slot, out var name))
            {
                return _lexicalScopes[i].Contains(name);
            }
        }

        return false;
    }

    private string? ModuleBindingNameForUpvalue(int upIdx)
        => _moduleBindingNames is not null && _moduleBindingNames.TryGetValue(upIdx, out var name) ? name : null;

    /// <summary>TDZ — is this resolved upvalue a lexical binding? This follows
    /// the upvalue descriptor chain rather than the source name, so a function
    /// local can shadow a same-named module lexical binding.</summary>
    private bool IsLexicalUpvalue(int upIdx)
    {
        Parse.NestingGuard.Ensure();
        if (ModuleBindingNameForUpvalue(upIdx) is { } moduleName)
        {
            return _moduleLexicalBindings is not null && _moduleLexicalBindings.Contains(moduleName);
        }

        if (upIdx < 0 || upIdx >= _upvalues.Count)
        {
            return false;
        }

        var upvalue = _upvalues[upIdx];
        return _enclosure switch
        {
            LiveEnclosure live => upvalue.IsLocalCapture
                ? live.Parent.IsLexicalLocalSlot(upvalue.Index)
                : live.Parent.IsLexicalUpvalue(upvalue.Index),
            RecordedEnclosure recorded => recorded.Scope.Captures[upIdx].IsLexical,
            _ => false,
        };
    }

    /// <summary>§13.15.2 / §16.2.1.6.2 — is this resolved upvalue immutable
    /// (<c>const</c> or import)? This follows the upvalue descriptor chain rather
    /// than the source name, so a function-local <c>let o</c> is not mistaken for
    /// a shadowed module <c>const o</c>.</summary>
    private bool IsImmutableUpvalue(int upIdx)
    {
        Parse.NestingGuard.Ensure();
        if (ModuleBindingNameForUpvalue(upIdx) is { } moduleName)
        {
            return _moduleImmutableBindings is not null && _moduleImmutableBindings.Contains(moduleName);
        }

        if (upIdx < 0 || upIdx >= _upvalues.Count)
        {
            return false;
        }

        var upvalue = _upvalues[upIdx];
        return _enclosure switch
        {
            LiveEnclosure live => upvalue.IsLocalCapture
                ? live.Parent.IsConstLocalSlot(upvalue.Index)
                : live.Parent.IsImmutableUpvalue(upvalue.Index),
            RecordedEnclosure recorded => recorded.Scope.Captures[upIdx].IsImmutable,
            _ => false,
        };
    }

    /// <summary>gap:script-top-var-not-global — true when this compiler is
    /// emitting the top-level script chunk (i.e. not inside any function or
    /// arrow body). Script-top <c>var</c> / <c>let</c> / <c>const</c>
    /// declarations become properties on the global object per §16.1.7
    /// ScriptEvaluation, so they're addressed by name (LoadGlobal /
    /// StoreGlobal / DeclareGlobalVar) rather than allocated to local
    /// slots.</summary>
    private bool IsScriptTop => _enclosure is null;

    /// <summary>True only in the OUTERMOST script lexical scope, where a
    /// top-level <c>let</c>/<c>const</c>/<c>class</c> binds in the realm's
    /// global lexical record (§16.1.7 — declared in TDZ by
    /// GlobalDeclInstantiation, initialized via InitGlobalLex) rather than a
    /// local slot. A <c>let</c>/<c>const</c> inside any nested scope (block,
    /// switch, loop body, …) — even at script top — is an ordinary block-scoped
    /// lexical binding.</summary>
    private bool IsGlobalLexicalScope => IsScriptTop && !_directEvalLocalLexicals && _scopes.Count == 1;

    public static Chunk Compile(Program program, string? name = "<script>")
    {
        var c = new JsCompiler(TreeFacts.Of(program));
        c._b.IsStrict = program.Strict;
        c._b.SourcePath = name; // wp:M3-63 — referrer for dynamic import()
        c.RunCaptureAnalysisForScript(program);
        c.EmitProgram(program, keepLastExpression: false);
        return c._b.Build(name);
    }

    /// <summary>
    /// Compile in eval / REPL mode: if the last statement is an
    /// ExpressionStatement, leave its value on the stack so the caller of
    /// the VM can observe it. Used by <c>starling js</c> and by tests.
    /// </summary>
    public static Chunk CompileForEval(Program program, string? name = "<eval>")
    {
        // §19.2.1.3 EvalDeclarationInstantiation — eval code gets its OWN
        // lexical environment (a `let` inside eval is not visible after it),
        // and strict eval gets its own variable environment too. Only
        // non-strict eval vars land on the global object.
        var c = new JsCompiler
        {
            _directEvalLocalLexicals = true,
            _directEvalLocalVars = program.Strict,
        };
        c._b.IsStrict = program.Strict;
        c._b.SourcePath = name; // wp:M3-63 — referrer for dynamic import()
        // Real capture analysis (not the empty script set): the eval's
        // frame-local lexicals must be capturable by closures. Non-strict eval
        // vars stay global-object properties, so their names must NOT be
        // preallocated as frame cells — a cell would shadow the global binding
        // the initializer writes.
        var captured = c._captureAnalysis.Compute(Array.Empty<Expression>(), program.Body);
        if (!program.Strict)
        {
            foreach (var vn in Parse.JsParser.EvalVarDeclaredNames(program))
            {
                captured.Remove(vn);
            }
        }

        c._capturedNames = captured;
        c.EmitProgram(program, keepLastExpression: true);
        return c._b.Build(name);
    }

    /// <summary>Compile with full SCRIPT semantics (§16.1.7 — global lexical
    /// bindings land in the realm's persistent global declarative record) while
    /// keeping the completion value, so the caller observes the script's result.
    /// This is <c>$262.evalScript</c>'s contract — script evaluation, not eval.</summary>
    public static Chunk CompileForScriptEval(Program program, string? name = "<script>")
    {
        var c = new JsCompiler();
        c._b.IsStrict = program.Strict;
        c._b.SourcePath = name;
        c.RunCaptureAnalysisForScript(program);
        c.EmitProgram(program, keepLastExpression: true);
        return c._b.Build(name);
    }

    /// <summary>wp:M3-72 — compile direct-eval source. Identical to
    /// <see cref="CompileForEval"/> except that free identifiers whose name is in
    /// <paramref name="callerScopeNames"/> (the calling function's in-scope
    /// binding names) route through the caller-scope-aware load/store opcodes so
    /// they resolve to the caller's live binding (§19.2.1.1 PerformEval running
    /// the code in the caller's variable environment) instead of the global
    /// object. The eval body's OWN top-level var/lexical declarations still bind
    /// as usual (on the global object for non-strict eval — Starling's existing
    /// script-top behaviour — which the EvalDeclarationInstantiation conflict
    /// check in the caller guards against colliding with caller lexicals).
    /// <para>wp:M3-73 — when <paramref name="injectVars"/> is true (a non-strict
    /// direct eval whose caller is a function), the eval body's OWN top-level
    /// <c>var</c>/function declarations are instead injected into the caller's
    /// variable environment: a name that is already a caller binding writes
    /// through that live binding (<see cref="Opcode.StoreEvalScope"/>), and a
    /// brand-new name lands in the caller frame's eval-introduced var store
    /// (<see cref="Opcode.DeclareEvalVar"/> / <see cref="Opcode.StoreEvalVar"/>).
    /// The eval body's reads/writes of those new names resolve through that store
    /// at runtime (the global-fallback opcodes consult it first).</para></summary>
    public static Chunk CompileForDirectEval(Program program, string? name,
        IReadOnlySet<string> callerScopeNames, IReadOnlySet<string> callerVarNames, IReadOnlySet<string> callerBlockScopedNames,
        int callerFunctionDepth, int callerWithCount, int callerOuterWithCount,
        bool injectVars = false, IReadOnlyDictionary<string, string>? privateNameScope = null)
    {
        var c = new JsCompiler
        {
            _callerScopeNames = callerScopeNames,
            _callerVarNames = callerVarNames,
            _callerBlockScopedNames = callerBlockScopedNames,
            _evalInjectVars = injectVars,
            _directEvalLocalLexicals = true,
            _directEvalLocalVars = program.Strict
        };
        c._b.IsStrict = program.Strict;
        c._b.SourcePath = name;
        c._b.FunctionDepth = callerFunctionDepth;
        c.ConfigureWithCapture(callerWithCount);
        c._b.CallerOwnNames = callerVarNames;
        c._b.CallerOuterWithCount = callerOuterWithCount;
        // §19.2.1.1 — a direct eval inherits the caller's PrivateEnvironment, so
        // eval'd code can resolve `this.#m` against the enclosing class's private
        // names. Seed the private-name scope from the caller's chunk.
        if (privateNameScope is { Count: > 0 })
        {
            c._privateScopes.Push(new Dictionary<string, string>(privateNameScope, StringComparer.Ordinal));
        }

        c._capturedNames = c._captureAnalysis.Compute(Array.Empty<Expression>(), program.Body);
        // §19.2.1.3 — a sloppy eval at global level declares its vars on the
        // global object, so closures must reach them there, not in a cell.
        if (!injectVars && !program.Strict)
        {
            foreach (var vn in Parse.JsParser.EvalVarDeclaredNames(program))
            {
                c._capturedNames.Remove(vn);
            }
        }

        c.EmitProgram(program, keepLastExpression: true);
        return c._b.Build(name);
    }

    /// <summary>gap:script-top-var-not-global — script-top declarations
    /// (<c>var</c>, <c>let</c>, <c>const</c>, function-declarations, classes)
    /// all bind on the global object now, so nested functions resolve those
    /// through <see cref="Opcode.LoadGlobal"/> / <see cref="Opcode.StoreGlobal"/>.
    /// BLOCK-nested lexicals (and block functions) at script top DO live in
    /// frame slots, so they need real capture analysis — without it a closure
    /// snapshots the slot's value (a TDZ sentinel for a hoisted block function
    /// over a later const) instead of sharing a cell. Names that bind globally
    /// — vars, top-level function declarations, top-level lexicals — are
    /// stripped so no cell shadows the global binding.</summary>
    private void RunCaptureAnalysisForScript(Program program)
    {
        var captured = _captureAnalysis.Compute(Array.Empty<Expression>(), program.Body);
        var globalNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vn in Parse.JsParser.EvalVarDeclaredNames(program))
        {
            if (captured.Remove(vn))
            {
                globalNames.Add(vn);
            }
        }

        foreach (var ln in Parse.JsParser.EvalLexicallyDeclaredNames(program))
        {
            if (captured.Remove(ln))
            {
                globalNames.Add(ln);
            }
        }

        _nestedEvalSeesAll = captured.Contains("eval");
        _capturedNames = captured;
        _scriptGlobalCapturedNames = globalNames;
    }

    /// <summary>Populate <see cref="_capturedNames"/> for a function body. Run
    /// by the sub-compiler before any bytecode is emitted, so declaration sites
    /// can pick the right opcode.</summary>
    private void RunCaptureAnalysisForFunction(IReadOnlyList<Expression> parameters, IReadOnlyList<Statement> body)
    {
        _capturedNames = _captureAnalysis.Compute(parameters, body);
        _nestedEvalSeesAll = _capturedNames.Contains("eval");
        _evalVarsMayShadow = _enclosure switch
        {
            LiveEnclosure live => live.Parent._evalVarsMayShadow,
            RecordedEnclosure recorded => recorded.Scope.EvalVarsMayShadow,
            _ => false,
        }
            || (!_b.IsStrict && CaptureAnalysis.ReferencesFreeName("eval", parameters, body));
        // §10.2.1.1 — a nested arrow that reads `this` captures this function's
        // `this` binding. Seed the synthetic name so the prologue boxes it.
        if (CaptureAnalysis.ReferencesThisInNestedArrow(parameters, body))
        {
            _capturedNames.Add(LexicalThisName);
        }
    }

    private void EmitProgram(Program p, bool keepLastExpression)
    {
        // wp:M3-79 — eval / Program code returns the §13–§14 statement completion
        // value (with §13.2.13 UpdateEmpty). Reserve a completion register,
        // initialise it to undefined, and accumulate each statement's completion
        // into it as the body is emitted (see _completionSlot). The final value is
        // loaded onto the stack at Halt so RunEval / Run returns it. Ordinary
        // (non-eval) script compilation leaves _completionSlot null and behaves as
        // before. Reserve the slot FIRST so it is stable across the whole body.
        if (keepLastExpression)
        {
            var cv = _b.ReserveLocal();
            _completionSlot = cv;
            _b.Emit(Opcode.LoadUndefined);
            _b.EmitSlot(Opcode.StoreLocal, cv);
        }

        // wp:M3-73 — §19.2.1.3 EvalDeclarationInstantiation (non-global branch):
        // before any eval-body code runs, idempotently pre-declare every
        // top-level var-declared name (and top-level function name) that is NOT
        // already an existing caller binding into the caller frame's
        // eval-introduced var store, so a `var x` is visible (as undefined) to
        // reads that precede its textual position and a re-`var` of an existing
        // store binding is a no-op. For a name bound in the caller's own frame
        // the VM declares nothing, except over a function-expression self-name,
        // which a var shadows.
        if (_evalInjectVars)
        {
            foreach (var vn in Parse.JsParser.EvalVarDeclaredNames(p))
            {
                _b.EmitU16(Opcode.DeclareEvalVar, _b.AddConstant(vn));
            }

            // Annex B §B.3.3.3 — sloppy block-level function names join
            // declaredFunctionOrVarNames, so pre-declare them into the caller's
            // eval-introduced var store too (idempotent; a read before the
            // block evaluates yields undefined).
            if (!_b.IsStrict)
            {
                var abNames = new List<string>();
                var abPath = new List<HashSet<string>>
                {
                    new(Parse.JsParser.EvalLexicallyDeclaredNames(p), StringComparer.Ordinal),
                };
                foreach (var s in NodeLists.Each(p.Body))
                {
                    CollectAnnexBFnNames(s, abNames, topLevel: true, abPath, _annexBBlocked);
                }

                RemoveCallerBlockScopedNames(abNames);
                _annexBCandidates = new HashSet<string>(abNames, StringComparer.Ordinal);
                foreach (var vn in NodeLists.Each(abNames))
                {
                    _b.EmitU16(Opcode.DeclareEvalVar, _b.AddConstant(vn));
                }
            }
        }
        // §16.1.7 GlobalDeclarationInstantiation (and §19.2.1.3's global branch
        // for eval-compiled chunks, whose lexical lists are empty because eval
        // lexicals are frame-local). Runs all the collision early-error checks
        // and creates the script's global bindings — lexicals uninitialized
        // (TDZ) in the realm's global declarative record — before any code.
        if (IsScriptTop && !_directEvalLocalVars && !_evalInjectVars)
        {
            EmitGlobalDeclInstantiation(p);
        }
        // Captured top-level vars are pre-allocated as cells before function
        // hoisting, so a hoisted function body resolves a captured name to the
        // parent's local cell instead of falling through to LoadGlobal/StoreGlobal.
        PreallocateCapturedVarBindings(p.Body);
        // §19.2.1.3 EvalDeclarationInstantiation — strict eval code owns its
        // variable environment, so every VarDeclaredName, including for-in /
        // for-of `var` heads that have no declare site of their own, binds
        // there before the body runs.
        if (_directEvalLocalVars)
        {
            HoistVarDeclarations(p.Body);
        }
        // §10.2.1.2 — an arrow created at script or eval top level reads this
        // code's `this`, not the thisArgument it is later called with.
        if (CaptureAnalysis.ReferencesThisInNestedArrow(Array.Empty<Expression>(), p.Body))
        {
            _capturedNames.Add(LexicalThisName);
            MaybeBindLexicalThis();
        }
        // §16.1.7 GlobalDeclarationInstantiation step 18: every VarDeclaredName
        // gets a global property (value undefined) before the body runs, so a
        // read before the textual `var` sees undefined instead of throwing.
        if (IsScriptTop && !_directEvalLocalVars && !_evalInjectVars)
        {
            foreach (var vn in Parse.JsParser.EvalVarDeclaredNames(p))
            {
                _b.EmitU16(Opcode.DeclareGlobalVar, _b.AddConstant(vn));
            }
        }
        if (_directEvalLocalLexicals)
        {
            HoistLexicalDeclarations(p.Body);
        }
        // Hoist FunctionDeclarations: compile bodies, allocate locals,
        // emit StoreLocal in declaration order so they're callable before
        // their textual position (matches §10.2.11 / §13.2.1 var hoisting
        // for function declarations).
        HoistFunctionDeclarations(p.Body);

        foreach (var s in NodeLists.Each(p.Body))
        {
            if (s is FunctionDeclaration)
            {
                // Already hoisted; nothing to emit at the textual position.
                // A function declaration's completion is empty (§14.x), so it
                // leaves the completion register unchanged (UpdateEmpty).
                continue;
            }
            EmitStatement(s);
        }
        // wp:M3-79 — leave the accumulated completion value on the stack for the
        // VM's Halt to return as the eval / Program completion value.
        if (_completionSlot is int finalSlot)
        {
            _b.EmitSlot(Opcode.LoadLocal, finalSlot);
        }

        _b.Emit(Opcode.Halt);
    }

    /// <summary>Gather the §16.1.7 declaration name sets from the script body
    /// and emit one <see cref="Opcode.GlobalDeclInstantiation"/>. Lexical names
    /// (top-level <c>let</c>/<c>const</c>/<c>class</c>) are collected only for
    /// true script chunks — eval chunks keep their lexicals frame-local, so
    /// only the var/function sets ride along for the collision checks.</summary>
    private void EmitGlobalDeclInstantiation(Program p)
    {
        var letNames = new List<string>();
        var constNames = new List<string>();
        if (!_directEvalLocalLexicals)
        {
            foreach (var s in NodeLists.Each(p.Body))
            {
                switch (s)
                {
                    case VariableDeclaration vd when vd.Kind is "let" or "const":
                        var into = vd.Kind == "const" ? constNames : letNames;
                        foreach (var d in NodeLists.Each(vd.Declarations))
                        {
                            CollectBoundNames(d.Id, into);
                        }

                        break;
                    case ClassDeclaration cd:
                        letNames.Add(cd.Name.Name);
                        break;
                }
            }
        }

        var funcNames = new List<string>();
        foreach (var s in NodeLists.Each(p.Body))
        {
            var stmt = s;
            while (stmt is LabeledStatement lab)
            {
                stmt = lab.Body;
            }

            if (stmt is FunctionDeclaration fd)
            {
                funcNames.Add(fd.Name.Name);
            }
        }

        var varNames = new List<string>();
        foreach (var vn in Parse.JsParser.EvalVarDeclaredNames(p))
        {
            if (!funcNames.Contains(vn))
            {
                varNames.Add(vn);
            }
        }

        // Annex B §B.3.3.2/.3 — sloppy block-level function names are
        // pre-declared as (lenient) global vars so a read before the block
        // evaluates yields undefined.
        var annexBNames = new List<string>();
        if (!_b.IsStrict)
        {
            var blockFns = new List<string>();
            var abLexPath = new List<HashSet<string>> { new(letNames, StringComparer.Ordinal) };
            abLexPath[0].UnionWith(constNames);
            foreach (var s in NodeLists.Each(p.Body))
            {
                CollectAnnexBFnNames(s, blockFns, topLevel: true, abLexPath, _annexBBlocked);
            }

            RemoveCallerBlockScopedNames(blockFns);
            _annexBCandidates = new HashSet<string>(blockFns, StringComparer.Ordinal);
            foreach (var n in NodeLists.Each(blockFns))
            {
                if (!funcNames.Contains(n) && !varNames.Contains(n)
                    && !letNames.Contains(n) && !constNames.Contains(n)
                    && !annexBNames.Contains(n))
                {
                    annexBNames.Add(n);
                }
            }
        }

        if (letNames.Count == 0 && constNames.Count == 0 && varNames.Count == 0
            && funcNames.Count == 0 && annexBNames.Count == 0)
        {
            return;
        }

        // Eval chunks (frame-local lexicals) create deletable global bindings
        // (§19.2.1.3 CreateGlobalVarBinding(name, true)); scripts do not.
        var decls = new GlobalDecls(
            [.. letNames], [.. constNames], [.. varNames], [.. funcNames], [.. annexBNames],
            Deletable: _directEvalLocalLexicals);
        _b.EmitU16(Opcode.GlobalDeclInstantiation, _b.AddConstant(decls));

        // Pattern-leaf initializer stores for these names must route through
        // InitGlobalLex (a StoreGlobal would hit the binding's own TDZ).
        if (letNames.Count > 0 || constNames.Count > 0)
        {
            _globalLexicalNames = new HashSet<string>(letNames, StringComparer.Ordinal);
            _globalLexicalNames.UnionWith(constNames);
        }
    }

    /// <summary>BoundNames of a binding target — flattens destructuring
    /// patterns into their constituent identifier names.</summary>
    private static void CollectBoundNames(Expression target, List<string> into)
    {
        Parse.NestingGuard.Ensure(target);
        switch (target)
        {
            case Identifier id:
                into.Add(id.Name);
                break;
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement be:
                            CollectBoundNames(be.Target, into);
                            break;
                        case ArrayPatternRestElement re:
                            CollectBoundNames(re.Target, into);
                            break;
                    }
                }

                break;
            case ObjectPattern obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    CollectBoundNames(prop.Target, into);
                }

                if (obj.Rest is not null)
                {
                    CollectBoundNames(obj.Rest.Argument, into);
                }

                break;
            case AssignmentPattern ap:
                CollectBoundNames(ap.Target, into);
                break;
            case RestElement rest:
                CollectBoundNames(rest.Argument, into);
                break;
        }
    }

    /// <summary>Annex B §B.3.3.1 — in a SLOPPY function body, every block-level
    /// plain FunctionDeclaration name (not generator/async, not already a
    /// function-scope binding) gets a synthesized function-scope var slot,
    /// undefined until the block runs. <c>arguments</c> gets no new slot: the
    /// block writes the arguments object's binding (§B.3.2.1 step ii.1). Call after
    /// <see cref="HoistFunctionDeclarations"/> so top-level function names
    /// already occupy the scope.</summary>
    private void HoistAnnexBBlockFunctions(IReadOnlyList<Statement> body, IReadOnlyList<Expression> parameters,
        bool hasArgumentsObject)
    {
        if (_b.IsStrict)
        {
            return;
        }

        // §B.3.2.1 step ii — a name in parameterNames is never a candidate.
        var paramNames = new List<string>();
        foreach (var p in NodeLists.Each(parameters))
        {
            CollectBoundNames(p, paramNames);
        }

        var names = new List<string>();
        var lexPath = new List<HashSet<string>>();
        foreach (var s in NodeLists.Each(body))
        {
            CollectAnnexBFnNames(s, names, topLevel: true, lexPath, _annexBBlocked);
        }

        foreach (var name in NodeLists.Each(names))
        {
            // A function-scope LEXICAL of the same name suppresses the copy
            // entirely.
            if (IsLexicalLocal(name) || paramNames.Contains(name))
            {
                continue;
            }

            // The block function writes through to the arguments object's
            // binding. An arrow has none, so it gets a var binding.
            if (name == "arguments" && hasArgumentsObject && !_scopes[0].ContainsKey(name))
            {
                _annexBArgumentsPending = true;
                continue;
            }

            // An existing var / parameter / top-level function binding is
            // SHARED — the block's evaluation writes through to it (its value
            // is not re-initialized at entry).
            if (_scopes[0].TryGetValue(name, out var existing))
            {
                (_annexBFnVarSlots ??= new Dictionary<string, int>(StringComparer.Ordinal))[name] = existing;
                continue;
            }

            var slot = _b.ReserveLocal();
            _scopes[0][name] = slot;
            if (IsNameCaptured(name))
            {
                _b.MarkCaptured(slot);
                _b.EmitSlot(Opcode.InitCellLocal, slot);
            }

            (_annexBFnVarSlots ??= new Dictionary<string, int>(StringComparer.Ordinal))[name] = slot;
        }
    }

    /// <summary>Annex B §B.3.3 candidate collection. A block-contained PLAIN
    /// FunctionDeclaration is a candidate only when hoisting it as a var would
    /// produce no early error — i.e. no same-named LEXICAL declaration in any
    /// scope on the path from the var environment down to (and including) the
    /// function's own block. Same-named vars / sibling function declarations do
    /// NOT suppress (they share the var binding). <paramref name="lexPath"/>
    /// carries the lexical-name sets of the containers walked so far.</summary>
    private static void CollectAnnexBFnNames(Statement? s, List<string> into, bool topLevel, List<HashSet<string>> lexPath,
        HashSet<FunctionDeclaration> blocked)
    {
        Parse.NestingGuard.Ensure(s);
        switch (s)
        {
            case null:
                return;
            case FunctionDeclaration fd:
                if (!topLevel && !fd.Generator && !fd.Async)
                {
                    if (!lexPath.Any(set => set.Contains(fd.Name.Name)))
                    {
                        into.Add(fd.Name.Name);
                    }
                    else
                    {
                        // Another declaration of the same name may still be a
                        // candidate; this one must not write through.
                        blocked.Add(fd);
                    }
                }

                return; // never descend into the function's own body
            case ClassDeclaration:
                return;
            case BlockStatement b:
                WalkContainer(b.Body, into, lexPath, blocked);
                return;
            case IfStatement ifs:
                CollectAnnexBFnNames(ifs.Consequent, into, topLevel: false, lexPath, blocked);
                CollectAnnexBFnNames(ifs.Alternate, into, topLevel: false, lexPath, blocked);
                return;
            case WhileStatement w:
                CollectAnnexBFnNames(w.Body, into, topLevel: false, lexPath, blocked);
                return;
            case DoWhileStatement dw:
                CollectAnnexBFnNames(dw.Body, into, topLevel: false, lexPath, blocked);
                return;
            case WithStatement ws:
                CollectAnnexBFnNames(ws.Body, into, topLevel: false, lexPath, blocked);
                return;
            case ForStatement f:
                {
                    var head = LoopHeadLexicals(f.Init as VariableDeclaration);
                    if (head is not null) { lexPath.Add(head); }
                    CollectAnnexBFnNames(f.Body, into, topLevel: false, lexPath, blocked);
                    if (head is not null) { lexPath.RemoveAt(lexPath.Count - 1); }
                    return;
                }
            case ForInStatement fin:
                {
                    var head = LoopHeadLexicals(fin.Left as VariableDeclaration);
                    if (head is not null) { lexPath.Add(head); }
                    CollectAnnexBFnNames(fin.Body, into, topLevel: false, lexPath, blocked);
                    if (head is not null) { lexPath.RemoveAt(lexPath.Count - 1); }
                    return;
                }
            case ForOfStatement fof:
                {
                    var head = LoopHeadLexicals(fof.Left as VariableDeclaration);
                    if (head is not null) { lexPath.Add(head); }
                    CollectAnnexBFnNames(fof.Body, into, topLevel: false, lexPath, blocked);
                    if (head is not null) { lexPath.RemoveAt(lexPath.Count - 1); }
                    return;
                }
            case SwitchStatement sw:
                {
                    // The whole case list shares ONE block scope.
                    var all = new List<Statement>();
                    foreach (var c in NodeLists.Each(sw.Cases))
                    {
                        all.AddRange(c.Consequent);
                    }

                    WalkContainer(all, into, lexPath, blocked);
                    return;
                }
            case TryStatement t:
                WalkContainer(t.Block.Body, into, lexPath, blocked);
                if (t.Handler is not null)
                {
                    // §B.3.3.3 + §B.3.5 — a DESTRUCTURED catch parameter
                    // named F blocks the promotion like an intervening
                    // lexical; a simple identifier catch parameter permits it
                    // (the same web-compat carve-out that lets `var f` shadow
                    // a simple catch binding).
                    var catchNames = new HashSet<string>(StringComparer.Ordinal);
                    if (t.Handler.Param is not null and not Identifier)
                    {
                        var bound = new List<string>();
                        CollectBoundNames(t.Handler.Param, bound);
                        catchNames.UnionWith(bound);
                    }

                    lexPath.Add(catchNames);
                    WalkContainer(t.Handler.Body.Body, into, lexPath, blocked);
                    lexPath.RemoveAt(lexPath.Count - 1);
                }

                if (t.Finalizer is not null)
                {
                    WalkContainer(t.Finalizer.Body, into, lexPath, blocked);
                }

                return;
            case LabeledStatement lab:
                CollectAnnexBFnNames(lab.Body, into, topLevel, lexPath, blocked);
                return;
        }

        static void WalkContainer(IReadOnlyList<Statement> body, List<string> into, List<HashSet<string>> lexPath,
            HashSet<FunctionDeclaration> blocked)
        {
            if (body.Count == 0)
            {
                return;
            }

            var lex = ContainerLexicals(body);
            // The container's own function declarations are lexical for every
            // nested scope: `{ function f(){} { function f(){} } }` — replacing
            // the inner one with `var f` is an early error, so it is no candidate.
            HashSet<string>? withFns = null;
            foreach (var x in NodeLists.Each(body))
            {
                if (Parse.JsParser.Unlabel(x) is FunctionDeclaration cfd)
                {
                    (withFns ??= new HashSet<string>(lex, StringComparer.Ordinal)).Add(cfd.Name.Name);
                }
            }

            foreach (var x in NodeLists.Each(body))
            {
                lexPath.Add(withFns is null || Parse.JsParser.Unlabel(x) is FunctionDeclaration ? lex : withFns);
                CollectAnnexBFnNames(x, into, topLevel: false, lexPath, blocked);
                lexPath.RemoveAt(lexPath.Count - 1);
            }
        }

        // let/const/class names declared directly in this container (sibling
        // FunctionDeclarations excluded — a same-named sibling fn does not
        // suppress; the last evaluation wins).
        static HashSet<string> ContainerLexicals(IReadOnlyList<Statement> body)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var x in NodeLists.Each(body))
            {
                switch (x)
                {
                    case VariableDeclaration vd when vd.Kind is "let" or "const":
                        var names = new List<string>();
                        foreach (var d in NodeLists.Each(vd.Declarations))
                        {
                            CollectBoundNames(d.Id, names);
                        }

                        set.UnionWith(names);
                        break;
                    case ClassDeclaration cd:
                        set.Add(cd.Name.Name);
                        break;
                }
            }

            return set;
        }

        static HashSet<string>? LoopHeadLexicals(VariableDeclaration? vd)
        {
            if (vd is null || vd.Kind == "var")
            {
                return null;
            }

            var names = new List<string>();
            foreach (var d in NodeLists.Each(vd.Declarations))
            {
                CollectBoundNames(d.Id, names);
            }

            return new HashSet<string>(names, StringComparer.Ordinal);
        }
    }

    private void HoistFunctionDeclarations(IReadOnlyList<Statement> body)
    {
        Parse.NestingGuard.Ensure(body.Count > 0 ? body[0] : null);
        // At the script top there is no enclosing function, so hoisted
        // function-declarations install themselves as globals (mirroring
        // §10.2.11 host-defined global object behavior). Inside a function,
        // they bind a fresh local slot in the function's variable scope.
        // A BLOCK at script top (scope depth > 1) is NOT the script top: its
        // functions bind block-locals (§14 lexical semantics), with the Annex B
        // sloppy write-through emitted at the store below.
        var isScriptTop = IsScriptTop && !_directEvalLocalVars && _scopes.Count == 1;

        // PASS 1 — register a slot / binding for EVERY function declaration in
        // this scope BEFORE compiling any body. Without this, a body that
        // forward-references a LATER-defined sibling (e.g. `function a(){return
        // b();} function b(){…}`) compiles that reference to a (undefined)
        // global instead of capturing the sibling's slot as an upvalue. (At
        // script top, declarations are late-bound globals so order is moot, but
        // registering uniformly is harmless.)
        var hoisted = new List<(FunctionDeclaration Fd, int? Slot)>();
        foreach (var s in NodeLists.Each(body))
        {
            // §B.3.1 — a sloppy labelled function declaration binds like an unlabelled one.
            if (Parse.JsParser.Unlabel(s) is not FunctionDeclaration fd)
            {
                continue;
            }

            int? slot = null;
            if (!isScriptTop)
            {
                if (_scopes[^1].TryGetValue(fd.Name.Name, out var existing))
                {
                    slot = existing;
                }
                else
                {
                    var fresh = _b.ReserveLocal();
                    _scopes[^1][fd.Name.Name] = fresh;
                    if (IsNameCaptured(fd.Name.Name))
                    {
                        _b.MarkCaptured(fresh);
                    }

                    if (_b.IsCaptured(fresh))
                    {
                        _b.EmitSlot(Opcode.InitCellLocal, fresh);
                    }

                    slot = fresh;
                }
            }
            hoisted.Add((fd, slot));
        }

        // PASS 2 — compile each body + construct the closure + store. All
        // sibling names are registered now, so cross-references (forward and
        // backward) resolve to the right slot/upvalue.
        foreach (var (fd, slot) in NodeLists.Each(hoisted))
        {
            // Push the function value (LoadFunction or upvalues + MakeClosure),
            // then store under the function's name (global at script top, else
            // the reserved local slot).
            EmitFunctionDeclarationValue(fd);
            if (isScriptTop && _evalInjectVars)
            {
                // wp:M3-73 — §19.2.1.3 (non-global branch). The function object is
                // on the stack; bind it into the caller's variable environment:
                // an existing caller binding is updated through its live storage,
                // a new name lands in the caller frame's eval-introduced var store.
                EmitEvalInjectedStore(fd.Name.Name);
            }
            else if (isScriptTop)
            {
                // §16.1.7 GlobalDeclarationInstantiation — a hoisted function
                // declaration creates a global binding before any code runs.
                // Declare it first so the StoreGlobal is a write to an existing
                // binding (otherwise strict mode would reject it as an
                // assignment to an undeclared global).
                var nameIdx = _b.AddConstant(fd.Name.Name);
                _b.EmitU16(Opcode.DeclareGlobalVar, nameIdx);
                _b.EmitU16(Opcode.StoreGlobal, nameIdx);
            }
            else
            {
                if (!_b.IsStrict && _scopes.Count > 1 && !_annexBBlocked.Contains(fd))
                {
                    (_blockFunctionSlots ??= new(ReferenceEqualityComparer.Instance))[fd] = slot!.Value;
                }

                EmitStoreLocalSlot(slot!.Value);
            }
        }
    }

    /// <summary>Annex B §B.3.2.3 — in a direct eval, a block function whose name
    /// the caller binds between the eval and its variable environment is not
    /// var-declared: the caller binding is left unchanged and no error is
    /// thrown.</summary>
    private void RemoveCallerBlockScopedNames(List<string> names)
    {
        if (_callerBlockScopedNames is { } blocked)
        {
            names.RemoveAll(blocked.Contains);
        }
    }

    /// <summary>Annex B §B.3.2 — sloppy-mode web-compat write-through for a
    /// BLOCK-level function declaration: when the declaration statement
    /// evaluates, copy the block binding's current value into the enclosing var
    /// scope. Global scripts bind a (lenient) global var; an injected direct
    /// eval writes the caller's var environment; a function body writes the
    /// synthesized Annex B var slot.</summary>
    private void EmitAnnexBFunctionCopy(FunctionDeclaration fd)
    {
        if (_blockFunctionSlots is null || !_blockFunctionSlots.TryGetValue(fd, out var slot))
        {
            return;
        }

        var fnName = fd.Name.Name;
        if (IsScriptTop && !_directEvalLocalVars
            && (_annexBCandidates is null || _annexBCandidates.Contains(fnName)))
        {
            EmitLoadLocalSlot(slot);
            if (_evalInjectVars)
            {
                _b.EmitU16(Opcode.DeclareEvalVar, _b.AddConstant(fnName));
                EmitEvalInjectedStore(fnName);
            }
            else
            {
                _b.EmitU16(Opcode.AnnexBGlobalFnBind, _b.AddConstant(fnName));
            }
        }
        else if (_annexBFnVarSlots is { } annexB && annexB.TryGetValue(fnName, out var varSlot))
        {
            EmitLoadLocalSlot(slot);
            EmitStoreLocalSlot(varSlot);
        }
    }

    /// <summary>wp:M3-73 — store the value on top of the stack into an eval-body
    /// top-level <c>var</c>/function binding being injected into the caller's
    /// variable environment. A name that is already an existing caller binding
    /// writes through its live storage (<see cref="Opcode.StoreEvalScope"/>);
    /// a brand-new name is set in the caller frame's eval-introduced var store
    /// (the binding was pre-declared by <see cref="Opcode.DeclareEvalVar"/>).
    /// Only valid while <see cref="_evalInjectVars"/> is set.</summary>
    private void EmitEvalInjectedStore(string name)
    {
        if (_callerVarNames is { } cv && cv.Contains(name))
        {
            _b.EmitU16(Opcode.InitEvalScope, _b.AddConstant(name));
        }
        else
        {
            _b.EmitU16(Opcode.StoreEvalVar, _b.AddConstant(name));
        }
    }

    /// <summary>Emit the correct store opcode for a local slot, accounting for
    /// whether the slot was promoted to a cell.</summary>
    private void EmitStoreLocalSlot(int slot)
    {
        if (_b.IsCaptured(slot))
        {
            _b.EmitSlot(Opcode.StoreCellLocal, slot);
        }
        else
        {
            _b.EmitSlot(Opcode.StoreLocal, slot);
        }
    }

    /// <summary>Emit the correct load opcode for a local slot, accounting for
    /// whether the slot was promoted to a cell.</summary>
    private void EmitLoadLocalSlot(int slot)
    {
        if (_b.IsCaptured(slot))
        {
            _b.EmitSlot(Opcode.LoadCellLocal, slot);
        }
        else
        {
            _b.EmitSlot(Opcode.LoadLocal, slot);
        }
    }

    /// <summary>wp:M3-79 — true when this compile is tracking statement completion
    /// values (eval / Program code). See <see cref="_completionSlot"/>.</summary>
    private bool TrackCompletion => _completionSlot is not null;

    /// <summary>wp:M3-79 — set the completion register to <c>undefined</c>. Emitted
    /// at the entry of constructs whose own completion overwrites the running value
    /// (if / with / switch / loops / try) so e.g. <c>1; if (false) {}</c> → undefined
    /// and a zero-iteration loop yields undefined. No-op when not tracking.</summary>
    private void EmitCompletionReset()
    {
        if (_completionSlot is not int slot)
        {
            return;
        }

        _b.Emit(Opcode.LoadUndefined);
        _b.EmitSlot(Opcode.StoreLocal, slot);
    }

    /// <summary>wp:M3-79 — store the value currently on top of the stack into the
    /// completion register (consuming it). Used for an ExpressionStatement's value.
    /// No-op (and leaves the value where it is) when not tracking.</summary>
    private void EmitCompletionStore()
    {
        if (_completionSlot is not int slot)
        {
            return;
        }

        _b.EmitSlot(Opcode.StoreLocal, slot);
    }

    /// <summary>Materialize a function as either a plain template
    /// reference (no upvalues — emits <see cref="Opcode.LoadFunction"/>)
    /// or a closure (<see cref="Opcode.MakeClosure"/>, which reads the
    /// template's captured cells from the creating frame). Leaves the
    /// resulting function value on the top of the stack.</summary>
    private void EmitFunctionConstructor(
        string name, FunctionCode body, int arity, UpvalueRef[] upvalues,
        Runtime.JsFunctionKind kind, ReadOnlyMemory<char> sourceText, bool isMethod)
    {
        var fn = new Runtime.JsFunction(name, body, arity, Array.Empty<JsValue>())
        {
            Kind = kind,
            Source = sourceText,
            IsMethodDefinition = isMethod,
            Captures = upvalues,
        };
        var fnIdx = _b.AddConstant(fn);
        _b.EmitU16(upvalues.Length == 0 ? Opcode.LoadFunction : Opcode.MakeClosure, fnIdx);
    }

    private static int CountSimpleParams(IReadOnlyList<Expression> ps)
    {
        var n = 0;
        foreach (var p in NodeLists.Each(ps))
        {
            if (p is SpreadElement)
            {
                break;
            }

            if (p is AssignmentExpression or AssignmentPattern)
            {
                break;
            }

            n++;
        }
        return n;
    }

    /// <summary>§named-evaluation (8.4.5 NamedEvaluation, 13.15.5.3 etc.) — an
    /// anonymous function definition (an unnamed function/generator/async
    /// expression, an arrow, or an unnamed class expression) used directly as
    /// the RHS of a binding/assignment initializer adopts the binding's name as
    /// its <c>name</c> own property. Returns true when <paramref name="rhs"/> is
    /// such an anonymous function definition.</summary>
    private static bool IsAnonymousFunctionDefinition(Expression rhs) => rhs switch
    {
        FunctionExpression fe => fe.Name is null,
        ArrowFunctionExpression => true,
        ClassExpression ce => ce.Name is null,
        _ => false,
    };

    /// <summary>§named-evaluation — emit <paramref name="rhs"/> and, if it is an
    /// anonymous function definition, stamp <paramref name="name"/> onto the
    /// resulting function/class. The leaves the value on the stack either way.
    /// A null <paramref name="name"/> emits <paramref name="rhs"/> unnamed: a
    /// parenthesized assignment target such as <c>(f) = function(){}</c> is not
    /// an IdentifierRef, so §13.15.2 does not name the function.</summary>
    private void EmitNamedEvaluation(Expression rhs, string? name)
    {
        if (name is null)
        {
            EmitExpression(rhs);
            return;
        }

        if (rhs is ClassExpression { Name: null } anonClass)
        {
            EmitClassValue(null, anonClass.BaseClass, anonClass.Body, anonClass.Decorators, nameKeySlot: -1, inferredName: name);
            return;
        }

        EmitExpression(rhs);
        if (IsAnonymousFunctionDefinition(rhs))
        {
            _b.EmitU16(Opcode.SetFunctionName, _b.AddConstant(name));
        }
    }

    /// <summary>§named-evaluation with a computed property key on top of the
    /// stack: emits <paramref name="rhs"/> above the key. An anonymous class is
    /// named from the key while it is built, so its decorators and static
    /// elements see the name; the caller still stamps other functions.</summary>
    private void EmitNamedEvaluationByKey(Expression rhs)
    {
        if (rhs is ClassExpression { Name: null } anonClass)
        {
            _b.Emit(Opcode.Dup);
            var keySlot = _b.ReserveLocal();
            EmitStoreLocalSlot(keySlot);
            EmitClassValue(null, anonClass.BaseClass, anonClass.Body, anonClass.Decorators, nameKeySlot: keySlot);
            return;
        }

        EmitExpression(rhs);
    }

    /// <summary>Compile a function body. Parameters get the first N local
    /// slots; the body's own var declarations follow.</summary>
    private void EmitFunctionBody(FunctionDeclaration fd)
    {
        var body = StatementsOf(fd.Body);
        // Reserve a local slot per simple-identifier parameter so the
        // callee sees args in slots 0..N-1.
        // wp:M3-81 — a function declaration is never an arrow, so its parameter
        // default region is an initializer context for the eval ContainsArguments rule.
        BindFunctionParameters(fd.Params, markInitializer: true, selfName: null, derivedConstructor: false);
        SeparateBodyVarsFromParameters(fd.Params, body);
        // Captured `var` bindings must exist as locals before we compile any
        // nested function body that might resolve them as upvalues. Pre-allocate
        // slots for every captured var in this function's body, and emit
        // InitCellLocal so the slot already holds a Cell when an inner closure is
        // constructed.
        PreallocateCapturedVarBindings(body);
        HoistVarDeclarations(body);
        // Temporal Dead Zone — instantiate top-level let/const before we decide
        // whether to synthesize `arguments`, so a real lexical binding named
        // `arguments` wins over the implicit object.
        HoistLexicalDeclarations(body);
        // Function declarations inside a function body are hoisted to the top
        // of the function per §13.2.1 and §14.1.18. Register lexical names first
        // so hoisted function bodies capture same-scope class/let/const names.
        HoistFunctionDeclarations(body);
        // Annex B §B.3.3.1 — sloppy bodies var-hoist block-level function names.
        HoistAnnexBBlockFunctions(body, fd.Params, hasArgumentsObject: true);
        // wp:M3-20 — synthesize the `arguments` object if the body reads it.
        MaybeBindArguments(fd.Params, body);
        // §10.2.1.1 — box `this` if a nested arrow reads it.
        MaybeBindLexicalThis();
        // §10.2.1.3 — for generator/async/async-generator bodies the parameter-
        // binding prologue above must run synchronously at call time; mark the
        // boundary so the runtime can hand off here before the body runs lazily.
        EmitPrologueEndIfSuspendable(fd.Async, fd.Generator);
        _currentIsAsyncGenerator = fd.Async && fd.Generator;
        _tailCallsAllowed = !fd.Async && !fd.Generator;
        foreach (var inner in NodeLists.Each(body))
        {
            EmitStatement(inner);
        }
        // Implicit `return undefined` if the body didn't return.
        _b.Emit(Opcode.ReturnUndefined);
    }

    /// <summary>§10.2.1.3 / §15.5.2 / §27 — emit a <see cref="Opcode.PrologueEnd"/>
    /// marker for generator / async / async-generator bodies. The runtime runs
    /// everything before this marker (parameter destructuring + defaults +
    /// RequireObjectCoercible + iterator protocol + <c>arguments</c> + var/lexical
    /// hoisting) synchronously when the function is called, so a throw surfaces
    /// to the caller before the generator object / promise is produced. Ordinary
    /// functions get no marker (their bodies already run synchronously).</summary>
    private void EmitPrologueEndIfSuspendable(bool isAsync, bool isGenerator)
    {
        if (isAsync || isGenerator)
        {
            _b.Emit(Opcode.PrologueEnd);
        }
    }

    /// <summary>Walk this function's body and pre-allocate local slots for
    /// every <c>var</c>, <c>let</c>, and <c>const</c> binding whose name is
    /// captured by a nested function. Captured slots are also initialized to a
    /// Cell immediately, so a nested closure built during hoisting can capture
    /// the cell.
    /// </summary>
    /// <remarks>
    /// Non-captured locals stay unallocated here — they're declared at
    /// their textual site by <see cref="DeclarePatternBindings"/>, which
    /// keeps the fast path unchanged for the overwhelming majority of
    /// bindings.
    /// </remarks>
    private void PreallocateCapturedVarBindings(IReadOnlyList<Statement> body)
    {
        foreach (var s in NodeLists.Each(body))
        {
            PreallocateCapturedInStatement(s);
        }
    }

    private void HoistVarDeclarations(IReadOnlyList<Statement> body)
    {
        foreach (var s in NodeLists.Each(body))
        {
            HoistVarDeclarationsInStatement(s);
        }
    }

    private void HoistVarDeclarationsInStatement(Statement? s)
    {
        Parse.NestingGuard.Ensure(s);
        if (s is null)
        {
            return;
        }

        switch (s)
        {
            case VariableDeclaration vd:
                if (vd.Kind == "var")
                {
                    foreach (var d in NodeLists.Each(vd.Declarations))
                    {
                        HoistVarPattern(d.Id);
                    }
                }

                return;
            case BlockStatement b:
                foreach (var inner in NodeLists.Each(b.Body))
                {
                    HoistVarDeclarationsInStatement(inner);
                }

                return;
            case IfStatement i:
                HoistVarDeclarationsInStatement(i.Consequent);
                HoistVarDeclarationsInStatement(i.Alternate);
                return;
            case WhileStatement w: HoistVarDeclarationsInStatement(w.Body); return;
            case DoWhileStatement dw: HoistVarDeclarationsInStatement(dw.Body); return;
            case ForStatement f:
                if (f.Init is VariableDeclaration fvd && fvd.Kind == "var")
                {
                    foreach (var d in NodeLists.Each(fvd.Declarations))
                    {
                        HoistVarPattern(d.Id);
                    }
                }

                HoistVarDeclarationsInStatement(f.Body);
                return;
            case ForInStatement fi:
                if (fi.Left is VariableDeclaration fivd && fivd.Kind == "var")
                {
                    foreach (var d in NodeLists.Each(fivd.Declarations))
                    {
                        HoistVarPattern(d.Id);
                    }
                }

                HoistVarDeclarationsInStatement(fi.Body);
                return;
            case ForOfStatement fo:
                if (fo.Left is VariableDeclaration fovd && fovd.Kind == "var")
                {
                    foreach (var d in NodeLists.Each(fovd.Declarations))
                    {
                        HoistVarPattern(d.Id);
                    }
                }

                HoistVarDeclarationsInStatement(fo.Body);
                return;
            case SwitchStatement sw:
                foreach (var c in NodeLists.Each(sw.Cases))
                {
                    foreach (var inner in NodeLists.Each(c.Consequent))
                    {
                        HoistVarDeclarationsInStatement(inner);
                    }
                }

                return;
            case TryStatement tr:
                HoistVarDeclarationsInStatement(tr.Block);
                if (tr.Handler is not null)
                {
                    foreach (var inner in NodeLists.Each(tr.Handler.Body.Body))
                    {
                        HoistVarDeclarationsInStatement(inner);
                    }
                }

                if (tr.Finalizer is not null)
                {
                    HoistVarDeclarationsInStatement(tr.Finalizer);
                }

                return;
            case LabeledStatement ls: HoistVarDeclarationsInStatement(ls.Body); return;
            case WithStatement ws: HoistVarDeclarationsInStatement(ws.Body); return;
            case FunctionDeclaration:
            case ClassDeclaration:
                return;
        }
    }

    private void HoistVarPattern(Expression? pattern)
    {
        Parse.NestingGuard.Ensure(pattern);
        if (pattern is null)
        {
            return;
        }

        switch (pattern)
        {
            case Identifier id:
                if (_scopes[0].ContainsKey(id.Name))
                {
                    return;
                }

                var slot = _b.ReserveLocal();
                _scopes[0][id.Name] = slot;
                if (IsNameCaptured(id.Name))
                {
                    _b.MarkCaptured(slot);
                    _b.EmitSlot(Opcode.InitCellLocal, slot);
                }
                else
                {
                    _b.EmitSlot(Opcode.DeclareLocal, slot);
                }
                return;
            case AssignmentExpression { Op: JsTokenKind.Eq } a: HoistVarPattern(a.Target); return;
            case AssignmentPattern a: HoistVarPattern(a.Target); return;
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement binding: HoistVarPattern(binding.Target); break;
                        case ArrayPatternRestElement rest: HoistVarPattern(rest.Target); break;
                    }
                }
                return;
            case ObjectPattern obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    HoistVarPattern(prop.Target);
                }

                if (obj.Rest is not null)
                {
                    HoistVarPattern(obj.Rest.Argument);
                }

                return;
            case ArrayExpression arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    if (el is null)
                    {
                        continue;
                    }

                    HoistVarPattern(el is SpreadElement sp ? sp.Argument : el);
                }
                return;
            case ObjectExpression obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    if (prop.Value is SpreadElement sp)
                    {
                        HoistVarPattern(sp.Argument);
                    }
                    else
                    {
                        HoistVarPattern(prop.Value);
                    }
                }
                return;
            case SpreadElement spread: HoistVarPattern(spread.Argument); return;
            case RestElement rest: HoistVarPattern(rest.Argument); return;
        }
    }

    private void PreallocateCapturedInStatement(Statement? s, bool inBlock = false)
    {
        Parse.NestingGuard.Ensure(s);
        if (s is null)
        {
            return;
        }

        switch (s)
        {
            case VariableDeclaration vd:
                {
                    // TDZ — a captured let/const reserves its function-lifetime cell
                    // in the uninitialized (sentinel) state so a read before the
                    // declaration's initializer throws ReferenceError even through a
                    // closure. `var` keeps the undefined-seeded cell.
                    var lexical = vd.Kind is "let" or "const";
                    // A captured let/const INSIDE a nested block is reserved at block
                    // entry instead (HoistLexicalName), in the block's own frame, so
                    // it gets its OWN cell rather than sharing — and clobbering — a
                    // same-named function-scoped binding's cell (function decl / var)
                    // hoisted into this function frame. `var` stays function-scoped
                    // and must still be preallocated here even inside a block.
                    if (lexical && inBlock)
                    {
                        return;
                    }

                    foreach (var d in NodeLists.Each(vd.Declarations))
                    {
                        PreallocateCapturedInPattern(d.Id, lexical);
                    }

                    return;
                }
            // ClassDeclaration: block-scoped class TDZ is deferred; the class
            // name still binds on the global object (EmitClassDeclaration), so
            // it is not preallocated as a captured lexical cell here.
            case BlockStatement b: foreach (var x in b.Body) { PreallocateCapturedInStatement(x, inBlock: true); } return;
            case IfStatement i:
                PreallocateCapturedInStatement(i.Consequent);
                PreallocateCapturedInStatement(i.Alternate);
                return;
            case WhileStatement w: PreallocateCapturedInStatement(w.Body); return;
            case DoWhileStatement dw: PreallocateCapturedInStatement(dw.Body); return;
            // Loop heads: only `var` bindings are function-scoped and need a
            // function-frame cell here. A captured loop-head let/const gets its
            // per-iteration cell from the loop's own scope at emit time
            // (ReserveForOfLetSlots / the for-init declare path); preallocating
            // it into the function frame would plant a phantom TDZ-sentinel
            // binding that shadows any same-named outer variable for every
            // closure compiled later in the function — the sentinel is never
            // initialized, so those closures throw ReferenceError on a name
            // that should have resolved outward.
            case ForStatement f:
                if (f.Init is VariableDeclaration { Kind: "var" } fvd)
                {
                    foreach (var d in NodeLists.Each(fvd.Declarations))
                    {
                        PreallocateCapturedInPattern(d.Id, lexical: false);
                    }
                }

                PreallocateCapturedInStatement(f.Body);
                return;
            case ForInStatement fi:
                if (fi.Left is VariableDeclaration { Kind: "var" } vdi)
                {
                    foreach (var d in NodeLists.Each(vdi.Declarations))
                    {
                        PreallocateCapturedInPattern(d.Id, lexical: false);
                    }
                }

                PreallocateCapturedInStatement(fi.Body);
                return;
            case ForOfStatement fo:
                if (fo.Left is VariableDeclaration { Kind: "var" } vdo)
                {
                    foreach (var d in NodeLists.Each(vdo.Declarations))
                    {
                        PreallocateCapturedInPattern(d.Id, lexical: false);
                    }
                }

                PreallocateCapturedInStatement(fo.Body);
                return;
            case SwitchStatement sw:
                foreach (var c in NodeLists.Each(sw.Cases))
                {
                    // A case block and a catch block are lexical scopes, like a
                    // BlockStatement: their let/const get a cell at scope entry.
                    foreach (var s2 in NodeLists.Each(c.Consequent))
                    {
                        PreallocateCapturedInStatement(s2, inBlock: true);
                    }
                }

                return;
            case TryStatement tr:
                PreallocateCapturedInStatement(tr.Block);
                if (tr.Handler is not null)
                {
                    foreach (var s2 in NodeLists.Each(tr.Handler.Body.Body))
                    {
                        PreallocateCapturedInStatement(s2, inBlock: true);
                    }
                }

                if (tr.Finalizer is not null)
                {
                    PreallocateCapturedInStatement(tr.Finalizer);
                }

                return;
            case LabeledStatement ls: PreallocateCapturedInStatement(ls.Body); return;
            case WithStatement ws: PreallocateCapturedInStatement(ws.Body); return;
        }
    }

    private void PreallocateCapturedInPattern(Expression? pattern, bool lexical = false)
    {
        Parse.NestingGuard.Ensure(pattern);
        if (pattern is null)
        {
            return;
        }

        switch (pattern)
        {
            case Identifier id:
                // An injected eval var lives in the caller's var store, which
                // closures created here reach by name; a cell would hide it.
                if (!lexical && _evalInjectVars && _scopes.Count == 1)
                {
                    return;
                }

                if (IsNameCaptured(id.Name) && !_scopes[^1].ContainsKey(id.Name))
                {
                    var slot = _b.ReserveLocal();
                    _scopes[^1][id.Name] = slot;
                    _b.MarkCaptured(slot);
                    if (lexical)
                    {
                        MarkLexical(id.Name);
                        _b.EmitSlot(Opcode.InitCellLocalTdz, slot);
                    }
                    else
                    {
                        _b.EmitSlot(Opcode.InitCellLocal, slot);
                    }
                }
                return;
            case AssignmentExpression a when a.Op == JsTokenKind.Eq: PreallocateCapturedInPattern(a.Target, lexical); return;
            case AssignmentPattern a: PreallocateCapturedInPattern(a.Target, lexical); return;
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement binding: PreallocateCapturedInPattern(binding.Target, lexical); break;
                        case ArrayPatternRestElement rest: PreallocateCapturedInPattern(rest.Target, lexical); break;
                    }
                }
                return;
            case ObjectPattern obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    PreallocateCapturedInPattern(prop.Target, lexical);
                }

                if (obj.Rest is not null)
                {
                    PreallocateCapturedInPattern(obj.Rest.Argument, lexical);
                }

                return;
            case ArrayExpression arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    if (el is null)
                    {
                        continue;
                    }

                    PreallocateCapturedInPattern(el is SpreadElement sp ? sp.Argument : el, lexical);
                }
                return;
            case ObjectExpression obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    if (prop.Value is SpreadElement sp)
                    {
                        PreallocateCapturedInPattern(sp.Argument, lexical);
                    }
                    else
                    {
                        PreallocateCapturedInPattern(prop.Value, lexical);
                    }
                }
                return;
            case SpreadElement spread: PreallocateCapturedInPattern(spread.Argument, lexical); return;
            case RestElement rest: PreallocateCapturedInPattern(rest.Argument, lexical); return;
        }
    }

    /// <summary>TDZ — §14.2.3 BlockDeclarationInstantiation. At entry to a
    /// block (or function body / switch case-block), every <c>let</c>,
    /// <c>const</c>, and <c>class</c> declared at the IMMEDIATE level of that
    /// scope is instantiated in the uninitialized ("TDZ") state BEFORE any
    /// statement runs, so a read or write that textually precedes the
    /// declaration throws ReferenceError. This does NOT descend into nested
    /// blocks, loop bodies, or function bodies (those open their own scopes),
    /// and ignores <c>var</c>/function declarations (which hoist initialized).
    /// Captured lexical bindings are already instantiated to a TDZ cell at
    /// function entry by <see cref="PreallocateCapturedVarBindings"/>, so they
    /// are skipped here (their slot lives in the function scope, reachable via
    /// the normal innermost-out resolution).</summary>
    private void HoistLexicalDeclarations(IReadOnlyList<Statement> body)
    {
        foreach (var s in NodeLists.Each(body))
        {
            switch (s)
            {
                case VariableDeclaration vd when vd.Kind is "let" or "const":
                    foreach (var d in NodeLists.Each(vd.Declarations))
                    {
                        HoistLexicalPattern(d.Id);
                    }

                    break;
                case ClassDeclaration cd when !IsGlobalLexicalScope:
                    HoistLexicalName(cd.Name.Name);
                    break;
                    // Script-top ClassDeclaration still uses the existing global
                    // binding path in EmitClassDeclaration.
                    //
                    // A labeled declaration is only ever a (var-hoisted) function
                    // declaration per Annex B; lexical declarations cannot be
                    // labeled, so labels need no lexical hoisting.
            }
        }
    }

    /// <summary>§13.15.2 — walk a <c>const</c> declarator's binding pattern and
    /// <see cref="MarkConst"/> every bound name in the innermost scope frame, so
    /// later writes throw TypeError. Mirrors <see cref="HoistLexicalPattern"/>'s
    /// pattern traversal (identifier / array / object / rest / default).</summary>
    private void MarkConstNames(Expression pattern)
    {
        Parse.NestingGuard.Ensure(pattern);
        switch (pattern)
        {
            case Identifier id: MarkConst(id.Name); return;
            case AssignmentExpression { Op: JsTokenKind.Eq } a: MarkConstNames(a.Target); return;
            case AssignmentPattern a: MarkConstNames(a.Target); return;
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement b: MarkConstNames(b.Target); break;
                        case ArrayPatternRestElement r: MarkConstNames(r.Target); break;
                    }
                }
                return;
            case ObjectPattern obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    MarkConstNames(prop.Target);
                }

                if (obj.Rest is not null)
                {
                    MarkConstNames(obj.Rest.Argument);
                }

                return;
            case ArrayExpression arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    if (el is null)
                    {
                        continue;
                    }

                    MarkConstNames(el is SpreadElement sp ? sp.Argument : el);
                }
                return;
            case ObjectExpression obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    MarkConstNames(prop.Value is SpreadElement sp ? sp.Argument : prop.Value);
                }

                return;
            case SpreadElement spread: MarkConstNames(spread.Argument); return;
            case RestElement rest: MarkConstNames(rest.Argument); return;
        }
    }

    private void HoistLexicalPattern(Expression pattern)
    {
        Parse.NestingGuard.Ensure(pattern);
        switch (pattern)
        {
            case Identifier id: HoistLexicalName(id.Name); return;
            case AssignmentExpression { Op: JsTokenKind.Eq } a: HoistLexicalPattern(a.Target); return;
            case AssignmentPattern a: HoistLexicalPattern(a.Target); return;
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement b: HoistLexicalPattern(b.Target); break;
                        case ArrayPatternRestElement r: HoistLexicalPattern(r.Target); break;
                    }
                }
                return;
            case ObjectPattern obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    HoistLexicalPattern(prop.Target);
                }

                if (obj.Rest is not null)
                {
                    HoistLexicalPattern(obj.Rest.Argument);
                }

                return;
            case ArrayExpression arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    if (el is null)
                    {
                        continue;
                    }

                    HoistLexicalPattern(el is SpreadElement sp ? sp.Argument : el);
                }
                return;
            case ObjectExpression obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    HoistLexicalPattern(prop.Value is SpreadElement sp ? sp.Argument : prop.Value);
                }

                return;
            case SpreadElement spread: HoistLexicalPattern(spread.Argument); return;
            case RestElement rest: HoistLexicalPattern(rest.Argument); return;
        }
    }

    /// <summary>TDZ — instantiate one lexical binding name in the innermost
    /// scope in the uninitialized state. Captured names are already handled at
    /// function entry; non-captured names get a fresh block-local slot seeded
    /// with the TDZ sentinel via <see cref="Opcode.DeclareLocalTdz"/>.</summary>
    private void HoistLexicalName(string name)
    {
        // A top-level script let/const binds in the realm's global lexical
        // record (GlobalDeclInstantiation declares it in TDZ), so don't
        // reserve a local slot for it here.
        if (IsGlobalLexicalScope)
        {
            return;
        }
        // Already instantiated in THIS frame: either a function top-level captured
        // lexical the pre-pass placed here (reuse its cell), or a redeclaration the
        // parser let through — keep the first slot.
        if (_scopes[^1].ContainsKey(name))
        {
            return;
        }
        // A captured lexical not yet in this frame is a BLOCK-scoped binding (the
        // pre-pass defers block lexicals and only seeds the function's top-level
        // ones). Reserve its OWN captured cell in this block's frame so it does
        // not share — and clobber — a same-named function-scoped binding's cell
        // (function declaration / var) resolved from an enclosing frame. This was
        // the github high-contrast-cookie "not a function: [object Object]" bug.
        if (IsNameCaptured(name))
        {
            var cellSlot = _b.ReserveLocal();
            _scopes[^1][name] = cellSlot;
            _b.MarkCaptured(cellSlot);
            MarkLexical(name);
            _b.EmitSlot(Opcode.InitCellLocalTdz, cellSlot);
            return;
        }
        var slot = _b.ReserveLocal();
        _scopes[^1][name] = slot;
        MarkLexical(name);
        _b.EmitSlot(Opcode.DeclareLocalTdz, slot);
    }

    // -----------------------------------------------------------------------
    // Statements
    // -----------------------------------------------------------------------

    private void EmitStatement(Statement s)
    {
        Parse.NestingGuard.Ensure(s);
        _b.SourcePosition = s.Start;
        switch (s)
        {
            // EmptyStatement (`;`) has an EMPTY completion (§14.4): leave the
            // completion register untouched (UpdateEmpty keeps the prior value).
            case EmptyStatement: return;
            case ExpressionStatement es:
                // wp:M3-79 — an ExpressionStatement's completion is its expression
                // value (§14.5). When tracking completion, store it into the
                // register (consuming it) rather than discarding it.
                if (TrackCompletion)
                {
                    EmitExpression(es.Expression);
                    EmitCompletionStore();
                }
                else
                {
                    EmitDiscardedExpression(es.Expression);
                }

                return;
            case BlockStatement bs:
                if (bs.Body.Count == 0)
                {
                    return;
                }

                PushScope();
                HoistLexicalDeclarations(bs.Body);
                // §14.2.13 BlockDeclarationInstantiation — a FunctionDeclaration
                // inside a Block creates a block-scoped binding initialized to
                // the function value when the block is entered. Hoist before
                // walking the body so the textual position emits nothing and
                // same-block references resolve through the block scope.
                HoistFunctionDeclarations(bs.Body);
                foreach (var inner in NodeLists.Each(bs.Body))
                {
                    EmitStatement(inner);
                }

                PopScope();
                return;
            case VariableDeclaration vd:
                EmitVarDecl(vd);
                return;
            case IfStatement i:
                // wp:M3-79 — §14.6: an IfStatement's completion is its taken
                // branch's value, or undefined when no branch is taken / the
                // branch is empty (both spec rules end in
                // "Return NormalCompletion(undefined)"). Reset the register to
                // undefined up front so `1; if (false) {}` → undefined; the taken
                // branch's ExpressionStatements then overwrite it.
                EmitCompletionReset();
                EmitExpression(i.Test);
                var jz = _b.EmitJump(Opcode.JumpIfFalse);
                EmitStatement(i.Consequent);
                if (i.Alternate is not null)
                {
                    var jend = _b.EmitJump(Opcode.Jump);
                    _b.PatchJump(jz);
                    EmitStatement(i.Alternate);
                    _b.PatchJump(jend);
                }
                else
                {
                    _b.PatchJump(jz);
                }
                return;
            case WhileStatement w:
                EmitWhile(w);
                return;
            case DoWhileStatement dw:
                EmitDoWhile(dw);
                return;
            case ForStatement f:
                EmitFor(f);
                return;
            case ForOfStatement fo:
                EmitForOf(fo);
                return;
            case ForInStatement fi:
                EmitForIn(fi);
                return;
            case BreakStatement bs:
                EmitBreakOrContinue(bs.Start, isBreak: true, label: bs.Label);
                return;
            case ContinueStatement cs:
                EmitBreakOrContinue(cs.Start, isBreak: false, label: cs.Label);
                return;
            case ReturnStatement r:
                if (r.Argument is null)
                {
                    _b.Emit(Opcode.ReturnUndefined);
                }
                else
                {
                    if (_tailCallsAllowed && _b.IsStrict)
                    {
                        MarkTailCalls(r.Argument);
                    }

                    EmitExpression(r.Argument);
                    // §14.10.1 ReturnStatement evaluation — an async generator
                    // awaits the operand of `return expr` (not a bare `return`).
                    if (_currentIsAsyncGenerator)
                    {
                        _b.Emit(Opcode.Suspend);
                        _b.EmitU8Raw(1); // kind = 1 (await)
                    }

                    _b.Emit(Opcode.Return);
                }
                return;
            case ThrowStatement t:
                EmitExpression(t.Argument);
                RecordPos(t);
                _b.Emit(Opcode.Throw);
                return;
            case DebuggerStatement:
                _b.Emit(Opcode.Nop); // M3-05+ may emit a real debugger trap
                return;
            case FunctionDeclaration fd:
                // Hoisted at scope entry by HoistFunctionDeclarations; the
                // textual position only performs the Annex B var copy.
                EmitAnnexBFunctionCopy(fd);
                return;
            case ClassDeclaration cd:
                EmitClassDeclaration(cd);
                return;
            case TryStatement ts:
                EmitTry(ts);
                return;
            case SwitchStatement sw:
                EmitSwitch(sw, outerLabel: null);
                return;
            case LabeledStatement ls:
                EmitLabeledStatement(ls);
                return;
            case WithStatement ws:
                EmitWith(ws);
                return;
        }
        throw new NotSupportedException(
            $"compiler: statement kind '{s.GetType().Name}' not yet supported (see wp:M3-03 notes).");
    }

    /// <summary>
    /// §14.15 — emit <c>try</c>/<c>catch</c>/<c>finally</c>. Lowering relies on a per-VM
    /// try-frame stack: <see cref="Opcode.EnterTry"/> records both branch targets and
    /// the eval-stack height, the dispatch loop's outer C# <c>catch (JsThrow)</c>
    /// routes thrown values to the active frame's catch (or finally, if no handler),
    /// and <see cref="Opcode.LeaveTry"/> / <see cref="Opcode.EndFinally"/> drive the
    /// normal-completion / pending-completion flow.
    /// </summary>
    private void EmitTry(TryStatement ts)
    {
        var hasHandler = ts.Handler is not null;
        var hasFinalizer = ts.Finalizer is not null;
        // wp:M3-79 — §14.15: a try statement's completion is the (try-block, or
        // catch-block) value with §13.2.13 UpdateEmpty; a normally-completing
        // finally block's value is DISCARDED (`6; try { 7; } finally { 8; }` → 7).
        // Reset before the block so the try's own value overwrites the prior
        // statement's; the finally body's effect on the register is saved/restored
        // around it (see below). A try made by the `using` desugar stands for
        // the original statement list, which keeps the running value.
        if (!ts.IsUsingScope)
        {
            EmitCompletionReset();
        }

        if (!hasHandler && !hasFinalizer)
        {
            EmitStatement(ts.Block);
            return;
        }

        _b.Emit(Opcode.EnterTry);
        var catchOperandPos = _b.Position;
        _b.EmitI32Raw(-1);
        var finallyOperandPos = _b.Position;
        _b.EmitI32Raw(-1);

        _tryDepth++;
        try
        {
            EmitTryBody(ts, catchOperandPos, finallyOperandPos);
        }
        finally
        {
            _tryDepth--;
        }
    }

    private void EmitTryBody(TryStatement ts, int catchOperandPos, int finallyOperandPos)
    {
        var hasHandler = ts.Handler is not null;
        var hasFinalizer = ts.Finalizer is not null;
        EmitTryBlock(ts);
        _b.Emit(Opcode.LeaveTry);
        int jumpPastHandler = -1;
        if (hasHandler && !hasFinalizer)
        {
            jumpPastHandler = _b.EmitJump(Opcode.Jump);
        }

        if (hasHandler)
        {
            // Base is the byte after BOTH i32 operands (catch+finally = 8 bytes),
            // matching the VM, which reads both before computing ip + catchOff.
            var catchTargetDelta = _b.Position - (catchOperandPos + 8);
            _b.PatchI32(catchOperandPos, catchTargetDelta);

            PushScope();
            var handler = ts.Handler!;
            if (handler.Param is Identifier idParam)
            {
                var slot = _b.ReserveLocal();
                _scopes[^1][idParam.Name] = slot;
                _catchParamSlots.Add(slot);
                // Catch bindings can be captured too.
                if (IsNameCaptured(idParam.Name))
                {
                    _b.MarkCaptured(slot);
                    _b.EmitSlot(Opcode.InitCellLocal, slot);
                    _b.EmitSlot(Opcode.StoreCellLocal, slot);
                }
                else
                {
                    _b.EmitSlot(Opcode.DeclareLocal, slot);
                    _b.EmitSlot(Opcode.StoreLocal, slot);
                }
            }
            else if (handler.Param is null)
            {
                _b.Emit(Opcode.Pop);
            }
            else
            {
                var srcSlot = _b.ReserveLocal();
                _b.EmitSlot(Opcode.StoreLocal, srcSlot);
                // Catch bindings are catch-scoped, never script/eval vars —
                // without the force, a destructured catch parameter at eval
                // top level would leak into the caller's var environment.
                DeclarePatternBindings(handler.Param, forceBlockLocal: true);
                foreach (var slot in _scopes[^1].Values)
                {
                    _catchParamSlots.Add(slot);
                }

                EmitPatternFromLocal(handler.Param, srcSlot, isDeclaration: true);
            }
            // The catch block is its own lexical scope: TDZ-hoist its top-level
            // let/const into the scope opened above (the same pass the
            // BlockStatement case runs) before emitting the body, so a
            // `const`/`let` at the top of the catch resolves to a slot instead
            // of throwing "missing declared lexical".
            HoistLexicalDeclarations(handler.Body.Body);
            // §14.15.3: the catch block's completion replaces the try block's.
            EmitCompletionReset();
            foreach (var inner in NodeLists.Each(handler.Body.Body))
            {
                EmitStatement(inner);
            }

            PopScope();
            _b.Emit(Opcode.LeaveTry);
        }

        if (hasFinalizer)
        {
            var finallyTargetDelta = _b.Position - (finallyOperandPos + 4);
            _b.PatchI32(finallyOperandPos, finallyTargetDelta);

            // wp:M3-79 — a normally-completing finally block does NOT contribute
            // its value to the try statement's completion (§14.15.3 step 9 keeps
            // the saved (try/catch) result). When tracking completion, snapshot
            // the register before the finalizer body and restore it after, so the
            // finalizer's own ExpressionStatements don't clobber the try value. An
            // ABRUPT finalizer (e.g. `finally { break; }`) jumps out before the
            // restore, so the register holds the finalizer's own value, or
            // undefined from the reset (§14.15.3 UpdateEmpty(F, undefined)).
            if (_completionSlot is int cvSlot)
            {
                var saved = _b.ReserveLocal();
                _b.EmitSlot(Opcode.LoadLocal, cvSlot);
                _b.EmitSlot(Opcode.StoreLocal, saved);
                EmitCompletionReset();
                EmitStatement(ts.Finalizer!);
                _b.EmitSlot(Opcode.LoadLocal, saved);
                _b.EmitSlot(Opcode.StoreLocal, cvSlot);
            }
            else
            {
                EmitStatement(ts.Finalizer!);
            }
            _b.Emit(Opcode.EndFinally);
        }

        if (jumpPastHandler >= 0)
        {
            _b.PatchJump(jumpPastHandler);
        }
    }

    /// <summary>§14.11 — lower a <c>with</c> statement. Evaluate the object,
    /// install an object Environment Record (<see cref="Opcode.PushWith"/>),
    /// then run the body with the with-aware identifier path active. The body
    /// is wrapped in an implicit <c>finally { PopWith }</c> so the environment
    /// record is removed on every completion (normal, throw, break, continue,
    /// return) — reusing the existing try-frame finalizer machinery.</summary>
    private void EmitWith(WithStatement ws)
    {
        // §14.11.2 step 1–4: evaluate the head OUTSIDE the protected region so a
        // throw during evaluation / ToObject doesn't run the PopWith finalizer
        // (nothing has been pushed yet).
        // wp:M3-79 — §14.11.2: a with statement's completion is
        // UpdateEmpty(body, undefined), so its own value overwrites the prior
        // statement's (`1; with ({}) {}` → undefined). Reset before the body; the
        // body's ExpressionStatements then overwrite it. The synthetic
        // finally below only runs PopWith and never touches the register.
        EmitCompletionReset();
        EmitExpression(ws.Object);
        _b.Emit(Opcode.PushWith);

        // Synthetic try { body } finally { PopWith }.
        _b.Emit(Opcode.EnterTry);
        var catchOperandPos = _b.Position;
        _b.EmitI32Raw(-1);                  // no catch handler
        var finallyOperandPos = _b.Position;
        _b.EmitI32Raw(-1);

        _tryDepth++;
        _withDepth++;
        var prevWithScopeCount = _withScopeCount;
        _withScopeCount = _scopes.Count;
        try
        {
            EmitStatement(ws.Body);
        }
        finally
        {
            _withScopeCount = prevWithScopeCount;
            _withDepth--;
            _tryDepth--;
        }
        _b.Emit(Opcode.LeaveTry);

        var finallyTargetDelta = _b.Position - (finallyOperandPos + 4);
        _b.PatchI32(finallyOperandPos, finallyTargetDelta);

        _b.Emit(Opcode.PopWith);
        _b.Emit(Opcode.EndFinally);
    }

    /// <summary>Outer labels of a label chain that ends in a loop, mapped to
    /// the chain's innermost label.</summary>
    private readonly Dictionary<string, string> _labelAliases = new(StringComparer.Ordinal);

    private static LabeledStatement InnermostLabeled(LabeledStatement ls)
    {
        while (ls.Body is LabeledStatement inner)
        {
            ls = inner;
        }

        return ls;
    }

    /// <summary>wp:M3-03e — emit a labeled statement. Strips the label and
    /// passes it to the inner statement so that a labeled switch or loop can
    /// register the label on its <see cref="LoopFrame"/>. After the inner
    /// statement finishes, any break patches targeting this label (if the inner
    /// statement was NOT a loop/switch that already consumed the label) are
    /// patched to the current PC.</summary>
    private void EmitLabeledStatement(LabeledStatement ls)
    {
        // If the inner statement is a loop or switch, let that emitter register
        // the label on the frame it pushes, so `break label` / `continue label`
        // can find it. Otherwise (e.g. `label: { block }`) we create a
        // synthetic switch-like break-only frame.
        switch (ls.Body)
        {
            // §14.13.4 — every label of `a: b: loop` names the loop. The loop
            // frame holds the innermost label; an outer one resolves to it.
            case LabeledStatement inner when InnermostLabeled(inner).Body is WhileStatement or DoWhileStatement
                or ForStatement or ForOfStatement or ForInStatement:
                _labelAliases[ls.Label] = InnermostLabeled(inner).Label;
                try
                {
                    EmitLabeledStatement(inner);
                }
                finally
                {
                    _labelAliases.Remove(ls.Label);
                }

                return;
            case WhileStatement w:
                EmitWhile(w, ls.Label);
                return;
            case DoWhileStatement dw:
                EmitDoWhile(dw, ls.Label);
                return;
            case ForStatement f:
                EmitFor(f, ls.Label);
                return;
            case ForOfStatement fo:
                EmitForOf(fo, ls.Label);
                return;
            case ForInStatement fi:
                EmitForIn(fi, ls.Label);
                return;
            case SwitchStatement sw:
                EmitSwitch(sw, ls.Label);
                return;
            default:
                // Generic labeled block: push a break-only frame so that
                // `break label` inside the body can exit to past this statement.
                var frame = new LoopFrame { TryDepthAtEntry = _tryDepth, ContinueTryDepth = _tryDepth, IsSwitch = true, Label = ls.Label };
                _loops.Push(frame);
                EmitStatement(ls.Body);
                foreach (var p in NodeLists.Each(frame.BreakPatches))
                {
                    _b.PatchJump(p);
                }

                _loops.Pop();
                return;
        }
    }

    /// <summary>wp:M3-03e — §14.12 SwitchStatement lowering.
    ///
    /// <para>Algorithm (correct per spec):</para>
    /// <list type="number">
    ///   <item>Evaluate the discriminant once into a temp local slot.</item>
    ///   <item>For each clause (in source order) that has a Test expression,
    ///     load the temp, evaluate the test, emit <see cref="Opcode.StrictEq"/>,
    ///     and jump-if-true to that clause's body label.</item>
    ///   <item>After all tests: jump to the default clause's body if one exists,
    ///     otherwise jump straight to the switch end.</item>
    ///   <item>Emit all clause bodies in source order (contiguous — fall-through
    ///     is free). Each body label is patched here. No implicit jump is emitted
    ///     between bodies; <c>break</c> inside a body was already converted to a
    ///     forward jump whose patch position is recorded on the <see cref="LoopFrame"/>.</item>
    ///   <item>Patch all break-jumps to the switch end.</item>
    /// </list>
    ///
    /// <para>One shared lexical scope is pushed for the whole switch body per
    /// §14.12.2 CaseBlock — <c>let</c>/<c>const</c> in any clause are scoped
    /// to the entire switch body.</para>
    /// </summary>
    private void EmitSwitch(SwitchStatement sw, string? outerLabel)
    {
        // §14.12.3 step 1: evaluate the discriminant once.
        EmitExpression(sw.Discriminant);
        var discSlot = _b.ReserveLocal();
        _b.EmitSlot(Opcode.StoreLocal, discSlot);

        // Open a single shared lexical scope for the entire switch body
        // (§14.12.2 CaseBlock — one LexicalEnvironment for all clauses).
        PushScope();

        // Push the loop frame (IsSwitch=true so that bare `continue` skips it).
        var frame = new LoopFrame { TryDepthAtEntry = _tryDepth, ContinueTryDepth = _tryDepth, IsSwitch = true, Label = outerLabel };
        _loops.Push(frame);

        // wp:M3-79 — §14.12.4 CaseBlockEvaluation "Let V = undefined" once; the
        // matched clause (and any fall-through clauses') ExpressionStatements
        // update it via UpdateEmpty, a no-match / empty-body switch yields
        // undefined. Reset before the comparison chain (which doesn't touch V).
        EmitCompletionReset();

        var allConsequent = sw.Cases.SelectMany(c => c.Consequent).ToList();
        // TDZ — §14.12.2: let/const declared in ANY clause are instantiated in
        // the uninitialized state across the whole switch's shared lexical
        // scope, so a read in an earlier clause (before the textual declaration
        // in a later clause) throws ReferenceError.
        HoistLexicalDeclarations(allConsequent);
        // Hoist any function declarations visible at the top of the switch body.
        HoistFunctionDeclarations(allConsequent);

        // Locate the default clause index (if any).
        int defaultIdx = -1;
        for (var i = 0; i < sw.Cases.Count; i++)
        {
            if (sw.Cases[i].Test is null) { defaultIdx = i; break; }
        }

        // -----------------------------------------------------------------------
        // Pass 1: emit the comparison chain.
        // For each non-default clause, load discriminant, evaluate Test,
        // strict-equal, jump-if-true to a placeholder; record the patch.
        // -----------------------------------------------------------------------
        var bodyPatchPositions = new int[sw.Cases.Count]; // patch-or-no-op
        for (var i = 0; i < sw.Cases.Count; i++)
        {
            var c = sw.Cases[i];
            if (c.Test is null) { bodyPatchPositions[i] = -1; continue; } // default — patched later

            // Load discriminant from temp slot, push test value, strict-equal.
            _b.EmitSlot(Opcode.LoadLocal, discSlot);
            EmitExpression(c.Test);
            _b.Emit(Opcode.StrictEq);
            bodyPatchPositions[i] = _b.EmitJump(Opcode.JumpIfTrue);
        }

        // After all tests failed: jump to default body (or switch end).
        int jDefault;
        if (defaultIdx >= 0)
        {
            jDefault = _b.EmitJump(Opcode.Jump); // will be patched to default body start
        }
        else
        {
            jDefault = _b.EmitJump(Opcode.Jump); // will be patched to switch end
        }

        // -----------------------------------------------------------------------
        // Pass 2: emit clause bodies in source order.
        // -----------------------------------------------------------------------
        for (var i = 0; i < sw.Cases.Count; i++)
        {
            var bodyStart = _b.Position;

            // Patch the comparison jump for this clause (if it has a Test).
            if (bodyPatchPositions[i] >= 0)
            {
                _b.PatchJump(bodyPatchPositions[i]);
            }

            // Patch the default-jump when we reach the default clause.
            if (i == defaultIdx)
            {
                _b.PatchJump(jDefault);
            }

            foreach (var stmt in NodeLists.Each(sw.Cases[i].Consequent))
            {
                EmitStatement(stmt);
            }

            _ = bodyStart; // suppress unused-variable warning
        }

        // If jDefault was never patched as a body-start (no cases follow it,
        // or there is no default), it must point past all bodies — which is
        // exactly where we are now. But if defaultIdx >= 0, jDefault was already
        // patched above in the loop. If defaultIdx < 0, we need to patch it now.
        if (defaultIdx < 0)
        {
            _b.PatchJump(jDefault);
        }

        // Patch all break jumps to the current position (switch end).
        foreach (var p in NodeLists.Each(frame.BreakPatches))
        {
            _b.PatchJump(p);
        }

        _loops.Pop();
        PopScope();
    }

    private void EmitVarDecl(VariableDeclaration vd)
    {
        // `var` is function-scoped (§14.3.2): its bindings live in the
        // function-variable scope, not the enclosing block, so a `var` declared
        // inside a block (and captured by a closure) shares the one binding.
        var functionScoped = vd.Kind == "var";
        // TDZ — `let`/`const` bindings (outside script top, which still routes
        // through the global object) were instantiated in the uninitialized
        // state at scope entry (HoistLexicalDeclarations / preallocate). Here
        // the declaration's initializer transitions the binding out of the TDZ,
        // so its store must be UNCHECKED (the slot legitimately still holds the
        // sentinel at this point). A bare `let x;` initializes to undefined.
        var lexical = (vd.Kind is "let" or "const") && !IsGlobalLexicalScope;
        // §13.15.2 — record const bindings so a post-initialization write (plain
        // `c = x` or compound `c op= x`) throws TypeError. The declarator's own
        // initializer below routes through EmitStoreLocalSlot / StoreBindingIdentifier
        // (with _inLexicalDeclInit), which never consult IsConstLocal, so this
        // marking does not block the one legal write.
        if (vd.Kind == "const" && lexical)
        {
            foreach (var d in NodeLists.Each(vd.Declarations))
            {
                MarkConstNames(d.Id);
            }
        }

        // §16.1.7 — a script-top let/const binds in the realm's global lexical
        // record: GlobalDeclInstantiation created it in TDZ, the declarator's
        // initializer transitions it out via InitGlobalLex.
        var globalLexical = (vd.Kind is "let" or "const") && IsGlobalLexicalScope;

        foreach (var d in NodeLists.Each(vd.Declarations))
        {
            if (globalLexical)
            {
                EmitGlobalLexicalDeclarator(d);
                continue;
            }
            if (lexical)
            {
                EmitLexicalDeclarator(d);
                continue;
            }
            // ECMA-262 §14.3.3 BindingPattern: declarations reserve all
            // binding names first, then initialize by walking the pattern.
            DeclarePatternBindings(d.Id, functionScoped);
            if (d.Init is not null)
            {
                if (d.Id is Identifier id)
                {
                    // §14.11 — `var x = e` inside a `with` evaluates the
                    // initializer assignment in the running context, so the write
                    // consults the object Environment Record first (it may have an
                    // own `x` property), falling back to the hoisted var binding.
                    // A var hoisted to THIS function's scope is only shadowable by
                    // a `with` pushed in this function (ShouldRouteWith handles
                    // the captured-vs-local distinction). §14.3.2.1 — the
                    // Reference resolves before the initializer runs.
                    var withBaseSlot = -1;
                    if (ShouldRouteWith(id.Name))
                    {
                        withBaseSlot = _b.ReserveLocal();
                        _b.EmitU16(Opcode.WithResolve, _b.AddConstant(id.Name));
                        _b.EmitU16Raw(withBaseSlot);
                    }

                    EmitNamedEvaluation(d.Init, id.Name);
                    if (withBaseSlot >= 0)
                    {
                        _b.EmitU16(Opcode.WithCompoundStore, _b.AddConstant(id.Name));
                        _b.EmitU16Raw(withBaseSlot);
                        var storeMissPos = _b.Position;
                        _b.EmitI32Raw(0);
                        // wp:M3-73 — inject a top-level `var` initializer into
                        // the caller's var-environment (let/const keep their
                        // own script-top/global lexical binding).
                        if (_evalInjectVars && functionScoped)
                        {
                            EmitEvalInjectedStore(id.Name);
                        }
                        else if (IsScriptTop && !_directEvalLocalVars)
                        {
                            _b.EmitU16(Opcode.StoreGlobal, _b.AddConstant(id.Name));
                        }
                        else if (TryResolveLocal(id.Name, out var s))
                        {
                            EmitStoreLocalSlot(s);
                        }
                        else
                        {
                            _b.EmitU16(Opcode.StoreGlobal, _b.AddConstant(id.Name));
                        }

                        _b.PatchI32(storeMissPos, _b.Position - (storeMissPos + 4));
                    }
                    // wp:M3-73 — a non-strict direct eval whose caller is a
                    // function injects its top-level `var` initializer into the
                    // caller's var-environment (an existing caller binding's live
                    // storage, else the eval-introduced var store). let/const fall
                    // through to the global script-top lexical binding below.
                    else if (_evalInjectVars && functionScoped)
                    {
                        EmitEvalInjectedStore(id.Name);
                    }
                    // gap:script-top-var-not-global — at script top, the
                    // binding is a global property (not a local slot), so
                    // the initializer write routes through StoreGlobal. §B.3.4 —
                    // inside `catch (x)`, `var x = e` writes the catch parameter,
                    // the only block-local binding a var name can resolve to.
                    // Script-scope slots (such as cells a global direct eval
                    // preallocates) stay behind the global property.
                    else if (IsScriptTop && !_directEvalLocalVars)
                    {
                        if (TryResolveBlockLocal(id.Name, out var catchSlot))
                        {
                            EmitStoreLocalSlot(catchSlot);
                        }
                        else
                        {
                            _b.EmitU16(Opcode.StoreGlobal, _b.AddConstant(id.Name));
                        }
                    }
                    else if (functionScoped && _moduleBindingUpvalues is not null
                        && _moduleBindingUpvalues.ContainsKey(id.Name))
                    {
                        StoreModuleBinding(id.Name);
                    }
                    else
                    {
                        if (!TryResolveLocal(id.Name, out var slot))
                        {
                            throw new InvalidOperationException($"missing declared local '{id.Name}'");
                        }

                        EmitStoreLocalSlot(slot);
                    }
                }
                else
                {
                    var srcSlot = _b.ReserveLocal();
                    EmitExpression(d.Init);
                    _b.EmitSlot(Opcode.StoreLocal, srcSlot);
                    EmitPatternFromLocal(d.Id, srcSlot, isDeclaration: true);
                }
            }
        }
    }

    /// <summary>TDZ — emit the initializer for one <c>let</c>/<c>const</c>
    /// declarator whose binding(s) were already instantiated (in the TDZ) at
    /// scope entry. The store is unchecked because this IS the initialization;
    /// a bare <c>let x;</c> stores <c>undefined</c>. For a binding pattern, the
    /// per-leaf stores route through <see cref="StoreBindingIdentifier"/>,
    /// which emits the unchecked store for an in-scope lexical binding when
    /// invoked during a declaration (<see cref="_inLexicalDeclInit"/>).</summary>
    /// <summary>§16.1.7 — one script-top <c>let</c>/<c>const</c> declarator.
    /// The binding already exists (TDZ) in the realm's global lexical record;
    /// evaluate the initializer and initialize it via
    /// <see cref="Opcode.InitGlobalLex"/>. A bare <c>let x;</c> initializes to
    /// undefined.</summary>
    private void EmitGlobalLexicalDeclarator(VariableDeclarator d)
    {
        if (d.Id is Identifier id)
        {
            if (d.Init is not null)
            {
                EmitNamedEvaluation(d.Init, id.Name);
            }
            else
            {
                _b.Emit(Opcode.LoadUndefined);
            }

            _b.EmitU16(Opcode.InitGlobalLex, _b.AddConstant(id.Name));
            return;
        }
        // Destructuring: evaluate the init into a temp, then bind each leaf.
        // StoreBindingIdentifier routes the leaf stores for these names through
        // InitGlobalLex while _inLexicalDeclInit is set (a StoreGlobal would
        // hit the leaf binding's own TDZ).
        var srcSlot = _b.ReserveLocal();
        if (d.Init is not null)
        {
            EmitExpression(d.Init);
        }
        else
        {
            _b.Emit(Opcode.LoadUndefined);
        }

        _b.EmitSlot(Opcode.StoreLocal, srcSlot);
        var prev = _inLexicalDeclInit;
        _inLexicalDeclInit = true;
        EmitPatternFromLocal(d.Id, srcSlot, isDeclaration: true);
        _inLexicalDeclInit = prev;
    }

    private void EmitLexicalDeclarator(VariableDeclarator d)
    {
        if (d.Id is Identifier id)
        {
            if (d.Init is not null)
            {
                EmitNamedEvaluation(d.Init, id.Name);
            }
            else
            {
                _b.Emit(Opcode.LoadUndefined);
            }

            if (!TryResolveLocal(id.Name, out var slot))
            {
                throw new InvalidOperationException($"missing declared lexical '{id.Name}'");
            }

            EmitStoreLocalSlot(slot); // unchecked — this is the initializer
            return;
        }
        // Destructuring let/const: evaluate the init into a temp, then bind
        // each leaf. Leaf stores happen inside a declaration initializer, so
        // they must be unchecked even though the leaf names are lexical.
        var srcSlot = _b.ReserveLocal();
        if (d.Init is not null)
        {
            EmitExpression(d.Init);
        }
        else
        {
            _b.Emit(Opcode.LoadUndefined);
        }

        _b.EmitSlot(Opcode.StoreLocal, srcSlot);
        var prev = _inLexicalDeclInit;
        _inLexicalDeclInit = true;
        EmitPatternFromLocal(d.Id, srcSlot, isDeclaration: true);
        _inLexicalDeclInit = prev;
    }

    /// <summary>§14.7.3 WhileStatement — emits a label-top / test / body /
    /// jump-back pattern, routing <c>break</c> and <c>continue</c> through
    /// the loop frame so nested jumps land at the right targets.</summary>
    private void EmitWhile(WhileStatement w, string? label = null)
    {
        // wp:M3-79 — §14.7.3: "Let V = undefined" once before the loop. Each
        // iteration's body value updates V (via the body's ExpressionStatements);
        // a zero-iteration loop yields undefined (`1; while (false) {}`), and on a
        // break/continue the running V is preserved (UpdateEmpty with the empty
        // break/continue value). Reset once here, before the loop entry.
        EmitCompletionReset();
        var loop = new LoopFrame { TryDepthAtEntry = _tryDepth, Label = label };
        _loops.Push(loop);
        var loopStart = _b.Position;
        EmitExpression(w.Test);
        var jzWhile = _b.EmitJump(Opcode.JumpIfFalse);
        EmitStatement(w.Body);
        // continue → loopStart.
        foreach (var p in NodeLists.Each(loop.ContinuePatches))
        {
            PatchBackwardJump(p, loopStart);
        }

        var jBack = _b.EmitJump(Opcode.Jump);
        PatchBackwardJump(jBack, loopStart);
        _b.PatchJump(jzWhile);
        // break-target lands here.
        foreach (var p in NodeLists.Each(loop.BreakPatches))
        {
            _b.PatchJump(p);
        }

        _loops.Pop();
    }

    /// <summary>§14.7.2 DoWhileStatement — body runs once before the test.
    /// <c>continue</c> jumps to the test; <c>break</c> jumps past the loop.</summary>
    private void EmitDoWhile(DoWhileStatement dw, string? label = null)
    {
        // wp:M3-79 — §14.7.2: "Let V = undefined" once before the loop (see
        // EmitWhile). `1; do {} while (false)` → undefined; `2; do { 3; } …` → 3.
        EmitCompletionReset();
        var loop = new LoopFrame { TryDepthAtEntry = _tryDepth, Label = label };
        _loops.Push(loop);
        var loopStart = _b.Position;
        EmitStatement(dw.Body);
        // continue → test.
        var testPos = _b.Position;
        foreach (var p in NodeLists.Each(loop.ContinuePatches))
        {
            PatchBackwardJump(p, testPos);
        }

        EmitExpression(dw.Test);
        var jBack = _b.EmitJump(Opcode.JumpIfTrue);
        PatchBackwardJump(jBack, loopStart);
        // break-target.
        foreach (var p in NodeLists.Each(loop.BreakPatches))
        {
            _b.PatchJump(p);
        }

        _loops.Pop();
    }

    /// <summary>§14.7.4 ForStatement — C-style <c>for (init; test; update) body</c>.
    /// <c>continue</c> jumps to the update; <c>break</c> jumps past the loop.
    /// Init may be a VariableDeclaration (var/let/const), an Expression
    /// (evaluated for side effects), or null. Test and update are both
    /// optional; an absent test is treated as truthy.</summary>
    /// <remarks>
    /// Per §14.7.4.4 ForBodyEvaluation, <c>for (let|const i = ...; ...; ...)</c>
    /// creates a fresh binding per iteration (CreatePerIterationEnvironment).
    /// When a closure may capture a binding, the compiler allocates a
    /// Cell-backed local slot for each let/const binding declared in the init,
    /// emits the init normally, and then emits
    /// <see cref="Opcode.RefreshLetBinding"/> at the top of every iteration
    /// (after init, before test) so closures formed inside the iteration body
    /// capture the iteration's own cell. Otherwise each binding is one plain
    /// lexical slot. <c>for (var i = ...)</c> is unchanged: a single binding
    /// for the whole loop.
    /// </remarks>
    private void EmitFor(ForStatement f, string? label = null)
    {
        PushScope();

        // Per-iteration let/const bindings: route the init through a
        // Cell-backed local slot, then emit RefreshLetBinding at loopStart.
        // Only a closure, possibly one a direct eval creates, can observe the
        // per-iteration copies; without one, a plain slot behaves the same.
        List<int>? perIterSlots = null;
        if (f.Init is VariableDeclaration vdLet && (vdLet.Kind == "let" || vdLet.Kind == "const"))
        {
            var perIterationCells = ForLetBindingsMayBeCaptured(f, vdLet);
            var slots = EmitForLetInit(vdLet, perIterationCells);
            if (perIterationCells)
            {
                perIterSlots = slots;
            }
        }
        else
        {
            switch (f.Init)
            {
                case null: break;
                case VariableDeclaration vd: EmitVarDecl(vd); break;
                case ExpressionStatement es:
                    EmitDiscardedExpression(es.Expression);
                    break;
                case Expression ie:
                    EmitDiscardedExpression(ie);
                    break;
                default:
                    throw new NotSupportedException(
                        $"for-loop init '{f.Init.GetType().Name}' not supported");
            }
        }

        // §14.7.4.4 step 2 — refresh once after init, before the first test.
        // The init's value is copied into a fresh cell so closures formed
        // in iteration 1's body see an iteration-local binding.
        if (perIterSlots is not null)
        {
            foreach (var slot in NodeLists.Each(perIterSlots))
            {
                _b.EmitSlot(Opcode.RefreshLetBinding, slot);
            }
        }

        // wp:M3-79 — §14.7.4.4 ForBodyEvaluation step 1 "Let V = undefined" — after
        // init / the first per-iteration refresh, before the first test. A
        // zero-iteration for yields undefined; otherwise the last non-empty body
        // value (`for (var i=0;i<3;i++) i` → 2).
        EmitCompletionReset();

        var loop = new LoopFrame { TryDepthAtEntry = _tryDepth, Label = label };
        _loops.Push(loop);

        var loopStart = _b.Position;
        int jExit = -1;
        if (f.Test is not null)
        {
            EmitExpression(f.Test);
            jExit = _b.EmitJump(Opcode.JumpIfFalse);
        }
        EmitStatement(f.Body);
        // continue → update site (which also re-refreshes the bindings, so a
        // `continue` from inside the body still gets per-iteration semantics
        // for the next round).
        var updatePos = _b.Position;
        foreach (var p in NodeLists.Each(loop.ContinuePatches))
        {
            PatchBackwardJump(p, updatePos);
        }
        // §14.7.4.4 step 3c — refresh after body, before update. The current
        // iteration's mutations land in this iteration's cell (captured by
        // any closures formed in the body); a fresh cell is allocated for
        // the next iteration with the post-body value, and the update
        // operates on that fresh cell.
        if (perIterSlots is not null)
        {
            foreach (var slot in NodeLists.Each(perIterSlots))
            {
                _b.EmitSlot(Opcode.RefreshLetBinding, slot);
            }
        }
        if (f.Update is not null)
        {
            EmitDiscardedExpression(f.Update);
        }
        var jBack = _b.EmitJump(Opcode.Jump);
        PatchBackwardJump(jBack, loopStart);
        if (jExit >= 0)
        {
            _b.PatchJump(jExit);
        }
        // break-target.
        foreach (var p in NodeLists.Each(loop.BreakPatches))
        {
            _b.PatchJump(p);
        }

        _loops.Pop();
        PopScope();
    }

    /// <summary>Allocate local slots for each identifier declared in a
    /// <c>for (let|const ... ; ... ; ...)</c> init, emit the init
    /// expressions, and return the slot list so the caller can emit
    /// <see cref="Opcode.RefreshLetBinding"/> at the top of each iteration.
    /// Unlike <see cref="EmitVarDecl"/>, this path bypasses the
    /// script-top-as-global routing: spec requires <c>let</c> in a for-loop
    /// init to be lexically scoped to the loop, never a global. With
    /// <paramref name="perIterationCells"/> every slot, destructured names
    /// included, is cell-backed so the refresh opcode can swap it per
    /// iteration without checking.</summary>
    private List<int> EmitForLetInit(VariableDeclaration vd, bool perIterationCells)
    {
        // §14.7.4.2 step 1-3 — every bound name of the declaration exists, in
        // TDZ, before any initializer runs, so `for (let b = b;;)` throws.
        var slots = ReserveForOfLetSlots(vd, perIterationCells);
        var prev = _inLexicalDeclInit;
        _inLexicalDeclInit = true;
        foreach (var d in NodeLists.Each(vd.Declarations))
        {
            if (d.Init is null)
            {
                if (d.Id is Identifier id)
                {
                    _b.Emit(Opcode.LoadUndefined);
                    StoreBindingIdentifierStatic(id.Name);
                }

                continue;
            }

            _inLexicalDeclInit = prev;
            EmitExpression(d.Init);
            _inLexicalDeclInit = true;
            EmitPatternFromStack(d.Id, isDeclaration: true);
        }

        _inLexicalDeclInit = prev;
        return slots;
    }

    /// <summary>Whether a closure may capture a binding of a <c>for</c> or
    /// <c>for-of</c> <c>let</c>/<c>const</c> head: a nested function names it,
    /// or the loop or a nested function names <c>eval</c>, whose code can
    /// create such a closure.</summary>
    private bool ForLetBindingsMayBeCaptured(Statement f, VariableDeclaration vd)
    {
        if (_capturedNames.Contains("eval")
            || CaptureAnalysis.ReferencesFreeName("eval", Array.Empty<Expression>(), [f]))
        {
            return true;
        }

        var names = new List<string>();
        foreach (var d in NodeLists.Each(vd.Declarations))
        {
            CollectBoundNames(d.Id, names);
        }

        foreach (var name in NodeLists.Each(names))
        {
            if (IsNameCaptured(name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Per-iteration let/const binding for a loop head: allocate a
    /// lexical slot for each bound name, including destructured names, declare
    /// it in the loop's scope and return the slot list. With
    /// <paramref name="perIterationCells"/> each slot holds a Cell that
    /// RefreshLetBinding replaces per iteration. The bindings start
    /// uninitialized (TDZ) until the head initializes them.</summary>
    private List<int> ReserveForOfLetSlots(VariableDeclaration vd, bool perIterationCells)
    {
        var slots = new List<int>(vd.Declarations.Count);
        var names = new List<string>();
        foreach (var d in NodeLists.Each(vd.Declarations))
        {
            CollectBoundNames(d.Id, names);
        }

        foreach (var name in NodeLists.Each(names))
        {
            // Always a loop-local slot, even at script top: the binding must
            // not reach the global object (§14.7.4.2, §14.7.5.5).
            var slot = _b.ReserveLocal();
            _scopes[^1][name] = slot;
            MarkLexical(name);
            if (vd.Kind == "const")
            {
                MarkConst(name);
            }

            if (perIterationCells)
            {
                _b.MarkCaptured(slot);
                _b.EmitSlot(Opcode.InitCellLocalTdz, slot);
            }
            else
            {
                _b.EmitSlot(Opcode.DeclareLocalTdz, slot);
            }

            slots.Add(slot);
        }
        return slots;
    }

    /// <summary>
    /// §14.7.5 ForIn/OfBodyEvaluation — desugared to the spec iterator loop:
    /// <code>
    ///   handle = GetIterator(rhs)
    ///   loop:
    ///     step = IteratorStep(handle)   // pushed: iterator-result or undefined
    ///     if step === undefined goto done
    ///     value = step.value
    ///     &lt;bind value to LHS pattern/identifier&gt;
    ///     &lt;body&gt;
    ///     goto loop
    ///   done:
    ///     pop handle
    ///     IteratorClose(handle)         // no-op when record.Done is true
    /// </code>
    /// <c>break</c> jumps to the cleanup path so <c>IteratorClose</c> still
    /// fires (invoking the iterator's <c>return()</c> if defined, per
    /// §7.4.10). <c>continue</c> jumps to the next IteratorStep.
    /// </summary>
    private void EmitForOf(ForOfStatement fo, string? label = null)
    {
        // Open a fresh scope so loop-var bindings don't leak.
        PushScope();

        // Step 1: evaluate the iterable + materialise an iterator-record handle.
        // wp:M3-04g — `for await` resolves an async iterator; the per-iteration
        // result objects are obtained by awaiting iterator.next().
        // §14.7.5.5 ForIn/OfHeadEvaluation — a lexical ForDeclaration's bound
        // names are visible (in TDZ) while the head expression evaluates, so
        // `for (const x of [x])` throws a ReferenceError. The TDZ mini-scope
        // exists only for the head; the real per-iteration bindings follow.
        if (fo.Left is VariableDeclaration { Kind: "let" or "const" } tdzOf)
        {
            PushScope();
            foreach (var d in NodeLists.Each(tdzOf.Declarations))
            {
                HoistLexicalPattern(d.Id);
            }

            EmitExpression(fo.Right);
            PopScope();
        }
        else
        {
            EmitExpression(fo.Right);
        }

        _b.Emit(fo.Await ? Opcode.GetAsyncIterator : Opcode.GetIterator);
        var handleSlot = _b.ReserveLocal();
        _b.EmitSlot(Opcode.StoreLocal, handleSlot);

        // Pre-declare any identifiers introduced by the LHS so the body sees
        // them as locals. For VariableDeclaration we declare each binding;
        // for a bare AssignmentTarget we leave the resolver to fall through
        // to the parent scope. Per §14.7.4.4, let/const bindings get per-
        // iteration semantics: allocate Cell-backed slots and refresh each
        // iteration so closures in the body capture an iteration-local cell.
        // Only a closure, possibly one a direct eval creates, can tell a fresh
        // per-iteration binding from one reused slot, so the bindings live in
        // cells only then.
        ForOfHeadBindings? head = null;
        if (fo.Left is VariableDeclaration { Kind: "let" or "const" } vd0)
        {
            var cells = ForLetBindingsMayBeCaptured(fo, vd0);
            head = new ForOfHeadBindings(ReserveForOfLetSlots(vd0, cells), cells,
                vd0.Declarations is [{ Id: not Identifier }]);
        }
        // `var` loop-head bindings are function-scoped and were already
        // hoisted. Declaring them again in this synthetic loop scope would
        // shadow the hoisted binding, so assignment from the pattern must
        // resolve through StoreBindingIdentifier.

        if (fo.Await)
        {
            EmitForOfAwait(fo, handleSlot, head, label);
            PopScope();
            return;
        }

        // §14.7.5.6 ForIn/OfBodyEvaluation — the loop runs inside one synthetic
        //   try { loop: <step>; <bind value>; <body>; goto loop } finally { IteratorClose-if-abrupt }
        // so that EVERY abrupt completion out of the body — break (to this loop
        // or an outer one), `continue label` to an outer loop, `return`,
        // `throw`, or an error thrown while binding the LHS — runs the
        // iterator's `return()` exactly once before control leaves. A plain
        // `continue` to THIS loop stays inside the region and re-steps. The
        // finalizer skips the close on a Normal pending completion (the loop
        // ran out) and on a record that is already Done: a throw from next()
        // or from reading `done`/`value` marks the record Done (§7.4.8
        // IteratorStepValue), and such a throw must not close the iterator.
        // break/continue/return/throw crossing the finally are handled by the
        // existing BranchThroughFinally / DivertReturnThroughFinally machinery.
        //
        // The loop frame's break uses the OUTER try-depth (so a break crosses
        // the synthetic finally → closes); continue uses the INNER depth (so a
        // continue stays inside the protected region and only re-steps).
        var loop = new LoopFrame
        {
            TryDepthAtEntry = _tryDepth,
            ContinueTryDepth = _tryDepth + 1,
            Label = label,
        };
        _loops.Push(loop);

        // wp:M3-79 — §14.7.5.6 ForIn/OfBodyEvaluation step 2 "Let V = undefined"
        // once before iterating; each iteration's body value updates it, a
        // zero-iteration loop yields undefined.
        EmitCompletionReset();

        _b.Emit(Opcode.EnterTry);
        _b.EmitI32Raw(-1);                  // no catch handler
        var finallyOperandPos = _b.Position;
        _b.EmitI32Raw(-1);
        _tryDepth++;
        int jExit;
        var loopStart = _b.Position;
        try
        {
            // value = IteratorStepValue(handle); if done goto jExit.
            _b.EmitSlot(Opcode.ForOfStep, handleSlot);
            jExit = _b.Position;
            _b.EmitI32Raw(0);

            EmitForOfIterationBindings(head);
            // Bind the stepped value to LHS. A throw here (LHS reference /
            // destructuring / PutValue error) propagates to the finally, which
            // closes the iterator (§14.7.5.6 step 5.i / body-put / body-dstr).
            EmitForOfBinding(fo.Left);
            EmitStatement(fo.Body);
        }
        finally
        {
            _tryDepth--;
        }

        foreach (var p in NodeLists.Each(loop.ContinuePatches))
        {
            PatchBackwardJump(p, loopStart);
        }

        var jBack = _b.EmitJump(Opcode.Jump);
        PatchBackwardJump(jBack, loopStart);

        // done: normal exhaustion leaves the region with a Normal completion,
        // so the finalizer does not close the iterator.
        _b.PatchJump(jExit);
        _b.Emit(Opcode.LeaveTry);

        var finallyTargetDelta = _b.Position - (finallyOperandPos + 4);
        _b.PatchI32(finallyOperandPos, finallyTargetDelta);
        _b.EmitSlot(Opcode.LoadLocal, handleSlot);
        _b.Emit(Opcode.IteratorCloseFinally);
        _b.Emit(Opcode.EndFinally);

        // break-target: a break to THIS loop crosses the synthetic finally
        // (BranchThroughFinally), runs the close, then lands here.
        foreach (var p in NodeLists.Each(loop.BreakPatches))
        {
            _b.PatchJump(p);
        }

        _loops.Pop();
        PopScope();
    }

    /// <summary>wp:M3-04g — the <c>for await … of</c> form. Kept on the
    /// pre-existing IteratorStep/await structure (the synchronous synthetic
    /// try/finally would tangle with Suspend/await); abrupt-completion
    /// IteratorClose for the async loop is the prior behavior.</summary>
    private void EmitForOfAwait(ForOfStatement fo, int handleSlot, ForOfHeadBindings? head, string? label)
    {
        var loop = new LoopFrame { TryDepthAtEntry = _tryDepth, Label = label };
        _loops.Push(loop);

        // wp:M3-79 — §14.7.5.6 "Let V = undefined" once before iterating.
        EmitCompletionReset();

        var loopStart = _b.Position;
        // step = await iterator.next(); if step.done goto done.
        _b.EmitSlot(Opcode.LoadLocal, handleSlot);
        _b.Emit(Opcode.AsyncIteratorNext);   // push the next()-promise
        _b.Emit(Opcode.Suspend);
        _b.EmitU8Raw(1);                     // await → result object on top
        _b.Emit(Opcode.Dup);
        _b.EmitProperty(Opcode.LoadProperty, _b.AddConstant("done"));
        var jExit = _b.EmitJump(Opcode.JumpIfTrue);

        EmitForOfIterationBindings(head);

        _b.EmitProperty(Opcode.LoadProperty, _b.AddConstant("value"));
        EmitForOfBinding(fo.Left);
        EmitStatement(fo.Body);
        foreach (var p in NodeLists.Each(loop.ContinuePatches))
        {
            PatchBackwardJump(p, loopStart);
        }

        var jBack = _b.EmitJump(Opcode.Jump);
        PatchBackwardJump(jBack, loopStart);

        foreach (var p in NodeLists.Each(loop.BreakPatches))
        {
            _b.PatchJump(p);
        }

        EmitForOfClose(handleSlot, isAwait: true);
        var jPastNormal = _b.EmitJump(Opcode.Jump);

        _b.PatchJump(jExit);
        _b.Emit(Opcode.Pop);

        _b.PatchJump(jPastNormal);
        _loops.Pop();
    }

    /// <summary>The slots of a for-of <c>let</c>/<c>const</c> head. With
    /// <see cref="Cells"/> each slot holds a Cell. <see cref="IsPattern"/>
    /// marks a destructuring head, whose defaults can read a binding before
    /// the pattern initializes it.</summary>
    private sealed record ForOfHeadBindings(List<int> Slots, bool Cells, bool IsPattern);

    /// <summary>§14.7.5.7 ForIn/OfBodyEvaluation step 6.g — each iteration
    /// gets new, uninitialized bindings. A captured binding gets a fresh TDZ
    /// cell so closures of earlier iterations keep theirs. A plain slot needs
    /// a reset only when a pattern default could read it before the pattern
    /// initializes it; a single identifier is initialized before any code
    /// runs.</summary>
    private void EmitForOfIterationBindings(ForOfHeadBindings? head)
    {
        if (head is null || (!head.Cells && !head.IsPattern))
        {
            return;
        }

        foreach (var slot in NodeLists.Each(head.Slots))
        {
            _b.EmitSlot(head.Cells ? Opcode.InitCellLocalTdz : Opcode.DeclareLocalTdz, slot);
        }
    }

    /// <summary>wp:M3-04g — emit the IteratorClose for a for-of cleanup path.
    /// Async loops await the close (AsyncIteratorClose, §7.4.11) and discard
    /// the awaited result.</summary>
    private void EmitForOfClose(int handleSlot, bool isAwait)
    {
        if (isAwait)
        {
            _b.EmitSlot(Opcode.LoadLocal, handleSlot);
            _b.Emit(Opcode.AsyncIteratorClose); // push return()-result (or undefined)
            _b.Emit(Opcode.Suspend);
            _b.EmitU8Raw(1);                    // await the close
            _b.Emit(Opcode.Pop);                // discard the awaited result
        }
        else
        {
            _b.EmitSlot(Opcode.LoadLocal, handleSlot);
            _b.Emit(Opcode.IteratorClose);
        }
    }

    /// <summary>§14.7.5 ForIn — iterate enumerable string keys of the
    /// right-hand side (own + inherited, dedup'd). The key set is snapshotted
    /// at loop entry per spec, so mutations during iteration don't appear.</summary>
    private void EmitForIn(ForInStatement fi, string? label = null)
    {
        PushScope();

        // Materialize the key snapshot. EnumerateKeys handles null/undefined
        // by yielding an empty array (spec: silently skip the loop body).
        // Keep the (coerced) source object too: §14.7.5.9 requires a key that
        // has been DELETED before it is reached to be skipped, so each step
        // re-checks that the property still exists.
        // §14.7.5.5 — lexical ForDeclaration names are in TDZ while the head
        // expression evaluates (see EmitForOf).
        if (fi.Left is VariableDeclaration { Kind: "let" or "const" } tdzIn)
        {
            PushScope();
            foreach (var d in NodeLists.Each(tdzIn.Declarations))
            {
                HoistLexicalPattern(d.Id);
            }

            EmitExpression(fi.Right);
            PopScope();
        }
        else
        {
            // §B.3.5 — `for (var x = e in o)` runs the initializer before o.
            if (fi.Left is VariableDeclaration { Kind: "var" } initVar && initVar.Declarations[0].Init is not null)
            {
                EmitVarDecl(initVar);
            }

            EmitExpression(fi.Right);
        }

        _b.Emit(Opcode.EnumerateKeys);      // [ToObject(src), keys]
        var keysSlot = _b.ReserveLocal();
        _b.EmitSlot(Opcode.StoreLocal, keysSlot);
        // The object each key was found on is still on the stack; stash it
        // for the per-key check (ForInKeyExists).
        var srcSlot = _b.ReserveLocal();
        _b.EmitSlot(Opcode.StoreLocal, srcSlot);

        // Iteration counter.
        var iSlot = _b.ReserveLocal();
        _b.Emit(Opcode.LoadZero);
        _b.EmitSlot(Opcode.StoreLocal, iSlot);

        // Pre-declare LHS bindings. Per §14.7.4.4 CreatePerIterationEnvironment,
        // let/const bindings get a fresh slot per iteration.
        List<int>? perIterSlots = null;
        if (fi.Left is VariableDeclaration vd0)
        {
            if (vd0.Kind == "let" || vd0.Kind == "const")
            {
                perIterSlots = ReserveForOfLetSlots(vd0, perIterationCells: true);
            }
            else
            {
                // `var` loop-head bindings are function-scoped and were
                // already hoisted. Do not shadow them in the synthetic loop
                // scope used by for-in lowering.
            }
        }

        var loop = new LoopFrame { TryDepthAtEntry = _tryDepth, Label = label };
        _loops.Push(loop);

        // wp:M3-79 — §14.7.5.6 "Let V = undefined" once before iterating; each
        // visited iteration's body value updates it, a zero-iteration (or
        // all-skipped) loop yields undefined.
        EmitCompletionReset();

        var loopStart = _b.Position;
        // if (i >= keys.length) break.
        _b.EmitSlot(Opcode.LoadLocal, iSlot);
        _b.EmitSlot(Opcode.LoadLocal, keysSlot);
        _b.EmitProperty(Opcode.LoadProperty, _b.AddConstant("length"));
        _b.Emit(Opcode.GtEq);
        var jExit = _b.EmitJump(Opcode.JumpIfTrue);

        // §14.7.5.9 — skip a key that has been deleted (or otherwise no longer
        // exists) since the snapshot was taken. The snapshot's keys are
        // strings (own + inherited enumerable), so the lookup along the
        // prototype chain skips deleted own keys while still visiting
        // inherited ones.
        _b.EmitSlot(Opcode.LoadLocal, keysSlot);
        _b.EmitSlot(Opcode.LoadLocal, iSlot);
        _b.Emit(Opcode.LoadComputed);       // [key]
        _b.EmitSlot(Opcode.LoadLocal, srcSlot); // [key, src]
        _b.Emit(Opcode.ForInKeyExists);     // [bool]
        var jVisit = _b.EmitJump(Opcode.JumpIfTrue);
        // deleted → skip to the increment.
        var jSkip = _b.EmitJump(Opcode.Jump);
        _b.PatchJump(jVisit);

        // CreatePerIterationEnvironment — refresh let/const bindings before
        // the iteration's key is stored into them.
        if (perIterSlots is not null)
        {
            foreach (var slot in NodeLists.Each(perIterSlots))
            {
                _b.EmitSlot(Opcode.RefreshLetBinding, slot);
            }
        }

        // key = keys[i].
        _b.EmitSlot(Opcode.LoadLocal, keysSlot);
        _b.EmitSlot(Opcode.LoadLocal, iSlot);
        _b.Emit(Opcode.LoadComputed);
        // Bind to LHS.
        EmitForOfBinding(fi.Left);
        // Body.
        EmitStatement(fi.Body);
        // continue → increment.
        var incPos = _b.Position;
        _b.PatchJump(jSkip);
        foreach (var p in NodeLists.Each(loop.ContinuePatches))
        {
            PatchBackwardJump(p, incPos);
        }
        // i++ (use load/add/store; the Inc-update path is not exposed here).
        _b.EmitSlot(Opcode.LoadLocal, iSlot);
        _b.EmitU16(Opcode.LoadConst, _b.AddConstant((double)1));
        _b.Emit(Opcode.Add);
        _b.EmitSlot(Opcode.StoreLocal, iSlot);
        var jBack = _b.EmitJump(Opcode.Jump);
        PatchBackwardJump(jBack, loopStart);

        _b.PatchJump(jExit);
        foreach (var p in NodeLists.Each(loop.BreakPatches))
        {
            _b.PatchJump(p);
        }

        _loops.Pop();
        PopScope();
    }

    /// <summary>B7-followup-b / wp:M3-03e — emit a forward <see cref="Opcode.Jump"/> for
    /// <c>break</c> or <c>continue</c> and record the patch position on the
    /// appropriate open loop frame.
    ///
    /// <para>Rules:</para>
    /// <list type="bullet">
    ///   <item>Bare <c>break</c> — targets the innermost frame (loop or switch).</item>
    ///   <item>Bare <c>continue</c> — skips switch frames; targets the innermost
    ///     iteration (non-switch) frame. Mirrors spec §14.9.3 where <c>continue</c>
    ///     is only valid inside an IterationStatement, not inside a SwitchStatement.</item>
    ///   <item>Labeled <c>break label</c> — targets any frame (loop or switch) whose
    ///     <see cref="LoopFrame.Label"/> matches.</item>
    ///   <item>Labeled <c>continue label</c> — targets any non-switch frame whose
    ///     label matches.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// wp:M3-15 — the cross-finally case (a break/continue whose target loop
    /// sits outside one or more enclosing try/finally blocks) emits
    /// <see cref="Opcode.BranchThroughFinally"/> so the intervening finalizers
    /// run first (innermost out), mirroring the VM's
    /// DivertReturnThroughFinally path for <c>return</c>.
    /// </remarks>
    private void EmitBreakOrContinue(Starling.Js.Lex.JsPosition where, bool isBreak, string? label)
    {
        // §14.9 / §14.11 — an unmatched break/continue (no enclosing iteration
        // or switch, or an unresolved label) is an early SyntaxError, not a host
        // failure; surface it as a parse error.
        if (_loops.Count == 0)
        {
            throw new Parse.JsParseException(
                $"Illegal {(isBreak ? "break" : "continue")} statement (must be inside a loop or switch)", where);
        }

        LoopFrame? targetFrame = null;
        if (label is not null && _labelAliases.TryGetValue(label, out var innermost))
        {
            label = innermost;
        }

        if (label is not null)
        {
            // Labeled break/continue: walk the stack to find a frame whose
            // Label matches. For continue, the matching frame must not be a
            // switch (§14.9.3 ContinueStatement runtime semantics).
            foreach (var f in _loops)
            {
                if (f.Label != label)
                {
                    continue;
                }

                if (!isBreak && f.IsSwitch)
                {
                    throw new Parse.JsParseException(
                        $"Illegal 'continue {label}' — label '{label}' is a switch, not an iteration statement", where);
                }

                targetFrame = f;
                break;
            }
            if (targetFrame is null)
            {
                throw new Parse.JsParseException(
                    $"Label '{label}' not found for '{(isBreak ? "break" : "continue")}' statement", where);
            }
        }
        else if (!isBreak)
        {
            // Bare continue: skip switch frames, find the nearest iteration frame.
            foreach (var f in _loops)
            {
                if (!f.IsSwitch) { targetFrame = f; break; }
            }
            if (targetFrame is null)
            {
                throw new Parse.JsParseException(
                    "Illegal 'continue' — not inside an iteration statement", where);
            }
        }
        else
        {
            // Bare break: innermost frame (loop or switch).
            targetFrame = _loops.Peek();
        }

        // A `continue` to a for-of/for-in targets the iteration body's interior
        // (inside the synthetic IteratorClose finally), so it uses the frame's
        // ContinueTryDepth; a `break` (and every outward completion) uses the
        // outer TryDepthAtEntry so it crosses that finally and closes.
        var targetTryDepth = isBreak
            ? targetFrame.TryDepthAtEntry
            : (targetFrame.ContinueTryDepth ?? targetFrame.TryDepthAtEntry);
        var crossedTryFrames = _tryDepth - targetTryDepth;
        if (crossedTryFrames > 0)
        {
            // wp:M3-15 — the break/continue exits the loop/switch across one or
            // more enclosing try-frames. Per §14.15 every intervening finalizer
            // must run (innermost first) before control reaches the loop's
            // break/continue site. Emit BranchThroughFinally so the VM diverts
            // the abrupt completion through those finalizers, then jumps to the
            // (forward-patched) target. The i16 target slot is recorded on the
            // same break/continue patch list as a plain Jump, so the loop's
            // lowering pass patches it identically.
            if (crossedTryFrames > byte.MaxValue)
            {
                throw new NotSupportedException(
                    $"'{(isBreak ? "break" : "continue")}' crosses too many try/finally frames ({crossedTryFrames}) (compiler at {where.Line}:{where.Column}).");
            }

            _b.Emit(Opcode.BranchThroughFinally);
            _b.EmitU8Raw(crossedTryFrames);
            var finPatch = _b.Position;
            _b.EmitI32Raw(0); // i32 target placeholder, patched by the loop pass.
            (isBreak ? targetFrame.BreakPatches : targetFrame.ContinuePatches).Add(finPatch);
            return;
        }

        var patch = _b.EmitJump(Opcode.Jump);
        (isBreak ? targetFrame.BreakPatches : targetFrame.ContinuePatches).Add(patch);
    }

    private void EmitForOfBinding(AstNode left)
    {
        // Stack top: [value]. Consume it into LHS.
        switch (left)
        {
            case VariableDeclaration vd:
                if (vd.Declarations.Count != 1)
                {
                    throw new NotSupportedException("for…of binding requires exactly one declarator");
                }

                var d = vd.Declarations[0];
                // A let/const head binding is initialized here, not assigned.
                var prev = _inLexicalDeclInit;
                _inLexicalDeclInit = vd.Kind != "var";
                if (d.Id is Identifier id)
                {
                    StoreBindingIdentifier(id.Name);
                }
                else
                {
                    EmitPatternFromStack(d.Id, isDeclaration: true);
                }

                _inLexicalDeclInit = prev;
                return;
            case Identifier id2:
                StoreBindingIdentifier(id2.Name);
                return;
            case MemberExpression me:
                StoreMemberTarget(me);
                return;
            case CallExpression call when !_b.IsStrict && Parse.JsParser.IsCallTargetShape(call):
                _b.Emit(Opcode.Pop); // the iteration value
                TryEmitWebCompatCallTarget(call);
                _b.Emit(Opcode.Pop);
                return;
            case Expression pattern:
                EmitPatternFromStack(pattern, isDeclaration: false);
                return;
            default:
                throw new NotSupportedException($"for…of LHS '{left.GetType().Name}' not supported");
        }
    }

    private void PatchBackwardJump(int operandPos, int target)
    {
        // Offset measured from the byte after the i32 operand (matches the VM).
        var jumpFrom = operandPos + 4;
        var delta = target - jumpFrom;
        _b.PatchI32(operandPos, delta);
    }

    // -----------------------------------------------------------------------
    // Expressions
    // -----------------------------------------------------------------------

    /// <summary>Evaluate <paramref name="e"/> for its effects only, leaving
    /// nothing on the stack. Assignments and updates then skip the copy of
    /// their result that a following Pop would discard.</summary>
    private void EmitDiscardedExpression(Expression e)
    {
        switch (e)
        {
            case AssignmentExpression { Target: Identifier id } a when !IsLogicalAssignOp(a.Op):
                Parse.NestingGuard.Ensure(e);
                _b.SourcePosition = e.Start;
                EmitIdentifierAssignment(id, a, keepResult: false);
                return;
            case UpdateExpression up:
                Parse.NestingGuard.Ensure(e);
                _b.SourcePosition = e.Start;
                EmitUpdate(up, keepResult: false);
                return;
            case SequenceExpression { Expressions.Count: > 0 } seq:
                Parse.NestingGuard.Ensure(e);
                foreach (var item in NodeLists.Each(seq.Expressions))
                {
                    EmitDiscardedExpression(item);
                }

                return;
            default:
                EmitExpression(e);
                _b.Emit(Opcode.Pop);
                return;
        }
    }

    private void EmitExpression(Expression e)
    {
        // Only unparenthesized member/call links extend the active chain.
        if (_chainExitJumps is not null && (e.IsParenthesized || e is not MemberExpression and not CallExpression))
        {
            EmitNonChainSubexpression(e);
            return;
        }

        Parse.NestingGuard.Ensure(e);
        _b.SourcePosition = e.Start;
        switch (e)
        {
            case NumericLiteral n:
                if (n.Value == 0)
                {
                    _b.Emit(Opcode.LoadZero);
                }
                else
                {
                    _b.EmitLoadConst(n.Value);
                }
                return;
            case StringLiteral s:
                _b.EmitLoadConst(s.Value);
                return;
            case BooleanLiteral b:
                _b.Emit(b.Value ? Opcode.LoadTrue : Opcode.LoadFalse);
                return;
            case NullLiteral:
                _b.Emit(Opcode.LoadNull);
                return;
            case BigIntLiteral bi:
                _b.EmitLoadConst(new JsBigIntPlaceholder(bi.Value));
                return;
            case RegExpLiteral rx:
                // Source + flags live as string constants; the VM compiles
                // and wraps a fresh JsRegExp per execution so each evaluation
                // gets an independent `lastIndex` slot (§13.2.7.3).
                _b.EmitU16(Opcode.LoadRegExp, _b.AddConstant(rx.Source));
                _b.EmitU16Raw(_b.AddConstant(rx.Flags));
                _b.EmitU16Raw(_b.AllocateRegexCache());
                return;
            case Identifier id:
                EmitIdLoad(id);
                return;
            case ThisExpression:
                // §10.2.1.1 — inside an arrow, `this` is the enclosing ordinary
                // function's binding, captured as the synthetic <this> upvalue.
                // Checked: a derived constructor's cell is in TDZ until super().
                if (_b.IsArrow && TryResolveUpvalue(LexicalThisName, out var thisUp))
                {
                    _b.EmitUpvalue(Opcode.LoadUpvalueChecked, thisUp);
                    return;
                }
                _b.Emit(_classMethodDepth > 0 ? Opcode.LoadThisChecked : Opcode.LoadThis);
                return;
            case BinaryExpression bin:
                EmitExpression(bin.Left);
                EmitExpression(bin.Right);
                _b.Emit(BinaryOpToOpcode(bin.Op));
                return;
            case LogicalExpression log:
                EmitLogical(log);
                return;
            case UnaryExpression u:
                if (u.Op == JsTokenKind.Delete)
                {
                    EmitDelete(u);
                    return;
                }
                if (u.Op == JsTokenKind.Void)
                {
                    EmitExpression(u.Argument);
                    _b.Emit(Opcode.Pop);
                    _b.Emit(Opcode.LoadUndefined);
                    return;
                }
                // §13.5.3 — `typeof` on a bare identifier that resolves to no
                // binding yields "undefined" instead of throwing, so its read
                // uses the silent (unchecked) global load. Any other operand
                // shape evaluates normally and throws where the spec requires.
                if (u.Op == JsTokenKind.Typeof && u.Argument is Identifier typeofId)
                {
                    EmitIdLoad(typeofId, checkedGlobal: false);
                    _b.Emit(Opcode.TypeOf);
                    return;
                }
                EmitExpression(u.Argument);
                _b.Emit(UnaryOpToOpcode(u.Op));
                return;
            case UpdateExpression up:
                EmitUpdate(up, keepResult: true);
                return;
            case AssignmentExpression a:
                EmitAssignment(a);
                return;
            case ConditionalExpression c:
                EmitExpression(c.Test);
                var jzCond = _b.EmitJump(Opcode.JumpIfFalse);
                EmitExpression(c.Consequent);
                var jend = _b.EmitJump(Opcode.Jump);
                _b.PatchJump(jzCond);
                EmitExpression(c.Alternate);
                _b.PatchJump(jend);
                return;
            case MemberExpression m:
                EmitMemberLoad(m);
                return;
            case CallExpression call:
                EmitCall(call);
                return;
            case NewExpression ne:
                EmitNew(ne);
                return;
            case ObjectExpression oe:
                EmitObjectLiteral(oe);
                return;
            case ArrayExpression ae:
                EmitArrayLiteral(ae);
                return;
            case FunctionExpression fe:
                EmitFunctionExpression(fe);
                return;
            case SequenceExpression seq:
                for (var i = 0; i < seq.Expressions.Count - 1; i++)
                {
                    EmitDiscardedExpression(seq.Expressions[i]);
                }
                EmitExpression(seq.Expressions[^1]);
                return;
            case TemplateLiteral tpl:
                EmitTemplateLiteral(tpl);
                return;
            case TaggedTemplateExpression tte:
                EmitTaggedTemplate(tte);
                return;
            case ArrowFunctionExpression arrow:
                EmitArrowFunction(arrow);
                return;
            case PrivateInExpression pin:
                {
                    // §13.10 `#x in obj` — resolve the private name to its mangled
                    // slot key (validates it is declared in an enclosing class),
                    // evaluate the operand, then run the brand check.
                    var mangled = ResolvePrivateName(pin.Name, pin.Start);
                    EmitExpression(pin.Object);
                    _b.EmitU16(Opcode.PrivateIn, _b.AddConstant(mangled));
                    return;
                }
            case YieldExpression yld:
                EmitYield(yld);
                return;
            case AwaitExpression aw:
                EmitAwait(aw);
                return;
            case ClassExpression cls:
                EmitClassExpression(cls);
                return;
            case SuperPropertyExpression sp:
                EmitSuperProperty(sp);
                return;
            case SuperCallExpression sc:
                EmitSuperCall(sc);
                return;
            case ImportCallExpression ic:
                // `import(spec, options)` and `import.source/defer(...)`: push the
                // specifier, the options (or undefined) and the phase; the
                // runtime hands them to the loader.
                EmitExpression(ic.Specifier);
                if (ic.Options is not null)
                {
                    EmitExpression(ic.Options);
                }
                else
                {
                    _b.Emit(Opcode.LoadUndefined);
                }

                _b.EmitU16(Opcode.LoadConst, _b.AddConstant((double)ic.Phase));

                _b.Emit(Opcode.DynamicImport);
                return;
            case DisposeOperation dop:
                _b.Emit(Opcode.LoadDisposeOperation, (byte)dop.Op);
                return;
            case ImportMetaExpression:
                // wp:M3-03c — `import.meta`: push the running module's meta object.
                _b.Emit(Opcode.LoadImportMeta);
                return;
            case NewTargetExpression:
                // §13.3.12 — `new.target`: push the active frame's [[NewTarget]].
                _b.Emit(Opcode.LoadNewTarget);
                return;
            case PrivateNameExpression:
                throw new NotSupportedException(
                    "private-name reference used outside a member-expression context");
        }
        throw new NotSupportedException(
            $"compiler: expression kind '{e.GetType().Name}' not yet supported.");
    }

    /// <summary>
    /// Desugar template literal to left-fold string concat:
    /// `q0${e0}q1${e1}q2` → q0 + ToString(e0) + q1 + ToString(e1) + q2. Each
    /// substitution is converted with ToString before the concatenation.
    /// Empty quasi segments are skipped.
    /// </summary>
    private void EmitTemplateLiteral(TemplateLiteral tpl)
    {
        // Always start with the first quasi (which can be "") to anchor as a string —
        // ensures arithmetic '+' on subsequent operands becomes string concat.
        // Untagged templates never have a null cooked segment (the parser rejects
        // invalid escapes here); coalesce defensively to keep the type non-null.
        _b.EmitU16(Opcode.LoadConst, _b.AddConstant(tpl.Quasis[0] ?? ""));
        for (var i = 0; i < tpl.Expressions.Count; i++)
        {
            EmitExpression(tpl.Expressions[i]);
            // §13.2.8.6 — ToString(value), not the default-hint conversion
            // that `+` would apply to an object.
            _b.Emit(Opcode.ToStringValue);
            _b.Emit(Opcode.Add);
            if ((tpl.Quasis[i + 1] ?? "").Length > 0)
            {
                _b.EmitU16(Opcode.LoadConst, _b.AddConstant(tpl.Quasis[i + 1]!));
                _b.Emit(Opcode.Add);
            }
        }
    }

    /// <summary>
    /// §13.3.11 Tagged template — <c>tag`q0${e0}q1`</c> evaluates to
    /// <c>tag(strings, e0, …)</c> where <c>strings</c> is the frozen, call-site
    /// cached template object (cooked array + <c>.raw</c>). The tag's <c>this</c>
    /// binding follows ordinary call rules: a member-expression tag binds
    /// <c>this</c> to its base, anything else binds <c>this = undefined</c>.
    /// </summary>
    private void EmitTaggedTemplate(TaggedTemplateExpression tte)
    {
        var quasi = tte.Quasi;
        var argCount = 1 + quasi.Expressions.Count; // strings object + substitutions
        var argsAsArray = argCount > MaxDirectArguments;

        // Emit the tag callee, mirroring EmitCall's this-binding: obj.tag`…` and
        // obj[k]`…` leave [receiver, fn] for CallMethod; a bare tag leaves [fn]
        // for Call (this = undefined).
        var method = tte.Tag is MemberExpression;
        if (tte.Tag is MemberExpression me)
        {
            EmitExpression(me.Object);              // [obj]
            _b.Emit(Opcode.Dup);                    // [obj, obj]
            if (me.Computed)
            {
                EmitExpression(me.Property);        // [obj, obj, key]
                RecordPos(me);
                _b.Emit(Opcode.LoadComputed);       // [obj, fn]
            }
            else if (me.Property is PrivateNameExpression pne)
            {
                var mangled = ResolvePrivateName(pne.Name, pne.Start);
                RecordPos(me);
                _b.EmitU16(Opcode.PrivateGet, _b.AddConstant(mangled)); // [obj, fn]
            }
            else
            {
                var nameIdx = _b.AddConstant(((Identifier)me.Property).Name);
                RecordPos(me);
                _b.EmitProperty(Opcode.LoadProperty, nameIdx); // [obj, fn]
            }
        }
        else
        {
            EmitExpression(tte.Tag);                // [fn]
        }

        // arg 0 — the (cached, frozen) template strings object.
        var cooked = new string?[quasi.Quasis.Count];
        for (var i = 0; i < cooked.Length; i++)
        {
            cooked[i] = quasi.Quasis[i];
        }

        var raw = new string[quasi.RawQuasis.Count];
        for (var i = 0; i < raw.Length; i++)
        {
            raw[i] = quasi.RawQuasis[i];
        }

        if (argsAsArray)
        {
            _b.Emit(Opcode.NewArray);
        }

        _b.EmitU16(Opcode.TemplateObject, _b.AddConstant(new TemplateObjectTemplate(cooked, raw)));
        if (argsAsArray)
        {
            _b.Emit(Opcode.ArrayAppend);
        }

        // args 1.. — the substitution values, in source order.
        foreach (var sub in NodeLists.Each(quasi.Expressions))
        {
            EmitExpression(sub);
            if (argsAsArray)
            {
                _b.Emit(Opcode.ArrayAppend);
            }
        }

        RecordPos(tte);
        if (argsAsArray)
        {
            _b.Emit(ApplyOpcode(tte, method));
        }
        else
        {
            _b.Emit(CallOpcode(tte, method), (byte)argCount);
        }
    }

    /// <summary>
    /// Emit an arrow function body. Arrows compile as ordinary function chunks,
    /// then closure analysis captures lexical <c>this</c> and the compiler marks
    /// the chunk so the VM does not create its own <c>arguments</c> binding.
    /// </summary>
    private void EmitArrowFunction(ArrowFunctionExpression arrow)
    {
        FunctionBody body = arrow.Body switch
        {
            BlockStatement b => new ParsedFunctionBody(b),
            PreParsedFunctionBody preParsed => preParsed,
            Expression expr => new ParsedFunctionBody(new BlockStatement(
                [new ReturnStatement(expr, arrow.Start, arrow.End)],
                arrow.Start, arrow.End)),
            _ => throw new InvalidOperationException("arrow body must be block or expression"),
        };
        var fe = BuildFunctionExpressionShim(null, arrow.Params, body, arrow.Start, arrow.End,
            isAsync: arrow.Async, isGenerator: arrow.Generator, strict: arrow.Strict,
            sourceText: arrow.SourceText);
        EmitFunctionExpression(fe, isArrow: true);
    }

    private static FunctionExpression BuildFunctionExpressionShim(
        Identifier? name, IReadOnlyList<Expression> @params, FunctionBody body,
        Starling.Js.Lex.JsPosition start, Starling.Js.Lex.JsPosition end,
        bool isAsync = false, bool isGenerator = false, bool strict = false, ReadOnlyMemory<char> sourceText = default)
        => new(name, @params, body, Generator: isGenerator, start, end,
            Async: isAsync, Strict: strict, SourceText: sourceText);

    /// <summary>§14.11 — emit a with-aware opcode that on a runtime hit (an
    /// enclosing object Environment Record has the binding) jumps PAST the
    /// statically-compiled fallback that <paramref name="emitFallback"/> emits.
    /// On a miss the opcode falls through to that fallback. The opcode operand
    /// layout is <c>[u16 nameIdx][i16 missJump]</c>; we patch the jump to land
    /// after the fallback.</summary>
    private void EmitWithGuarded(Opcode op, string name, Action emitFallback)
    {
        _b.EmitU16(op, _b.AddConstant(name));
        var jumpPos = _b.Position;
        _b.EmitI32Raw(0); // i32 miss-jump placeholder
        emitFallback();
        var delta = _b.Position - (jumpPos + 4);
        _b.PatchI32(jumpPos, delta);
    }

    /// <summary>§13.15.2 — lower a compound assignment <c>name op= rhs</c> whose
    /// target routes through a <c>with</c>. The LHS Reference base is resolved
    /// ONCE (by <see cref="Opcode.WithCompoundLoad"/>) and reused for the write
    /// (by <see cref="Opcode.WithCompoundStore"/>) so a getter that deletes the
    /// binding mid-read does not redirect the store to the outer binding. The
    /// resolved base is parked in a reserved local for the duration of the op.
    /// On a with-miss both opcodes fall through to the ordinary static
    /// load/store fallback (so a name that does not live on any with-object
    /// behaves exactly as the non-with compound path).</summary>
    private void EmitWithCompoundAssignment(string name, AssignmentExpression a)
        => EmitWithReferenceUpdate(name, () =>
        {
            EmitExpression(a.Value);                      // [oldVal, rhs]
            _b.Emit(CompoundOpToBinaryOpcode(a.Op));      // [newVal]
            _b.Emit(Opcode.Dup);                          // [newVal, newVal] (result + store copy)
        });

    /// <summary>Read-modify-write of <paramref name="name"/> through a once-resolved
    /// <c>with</c> Reference (see <see cref="EmitWithCompoundAssignment"/>).
    /// <paramref name="emitUpdate"/> turns <c>[oldVal]</c> into
    /// <c>[result, newVal]</c>; the store consumes <c>newVal</c>. Without
    /// <paramref name="read"/> the Reference is only resolved, and
    /// <paramref name="emitUpdate"/> pushes <c>[result, newVal]</c> itself.</summary>
    private void EmitWithReferenceUpdate(string name, Action emitUpdate, bool read = true)
    {
        var nameIdx = _b.AddConstant(name);
        var baseSlot = _b.ReserveLocal();

        if (read)
        {
            // WithCompoundLoad: hit → [oldVal] (base parked in baseSlot), jump past
            // the static fallback load; miss → fall through to the static load.
            _b.EmitU16(Opcode.WithCompoundLoad, nameIdx);
            _b.EmitU16Raw(baseSlot);
            var loadMissPos = _b.Position;
            _b.EmitI32Raw(0);
            EmitIdLoadStatic(name);                   // static fallback load
            _b.PatchI32(loadMissPos, _b.Position - (loadMissPos + 4));
        }
        else
        {
            _b.EmitU16(Opcode.WithResolve, nameIdx);
            _b.EmitU16Raw(baseSlot);
        }

        emitUpdate();                                 // [result, newVal]

        // WithCompoundStore: hit → pop the top copy, Set on the parked base,
        // jump past the static fallback store (leaving the result copy); miss →
        // fall through to the static store, which consumes the top copy.
        _b.EmitU16(Opcode.WithCompoundStore, nameIdx);
        _b.EmitU16Raw(baseSlot);
        var storeMissPos = _b.Position;
        _b.EmitI32Raw(0);
        // A leading read already proved the binding exists (or fell back to a
        // static read), so only a plain store needs the TDZ check.
        EmitIdStoreStatic(name, needsTdzCheck: !read); // static fallback store
        _b.PatchI32(storeMissPos, _b.Position - (storeMissPos + 4));
    }

    private int ScratchEvalVarSlot()
    {
        if (_evalVarScratchSlot < 0)
        {
            _evalVarScratchSlot = _b.ReserveLocal();
        }

        return _evalVarScratchSlot;
    }

    /// <summary>Store in <paramref name="slot"/> the cell that <paramref name="name"/>
    /// resolves to now: a var that a direct eval added to the running
    /// function's variable environment, else the upvalue's cell.</summary>
    private int EmitResolveEvalVarOrUpvalue(string name, int upIdx, int slot)
    {
        _b.EmitU16(Opcode.ResolveEvalVarOrUpvalue, _b.AddConstant(name));
        _b.EmitU16Raw(upIdx);
        _b.EmitU16Raw(DeclaringFunctionDepth(name));
        _b.EmitU16Raw(slot);
        return slot;
    }

    /// <summary>The function depth of the enclosing function that declares the
    /// upvalue <paramref name="name"/>. A name that only the eval caller binds
    /// counts at the depth of the outermost compiler, which runs at the eval
    /// caller's depth.</summary>
    private int DeclaringFunctionDepth(string name) => _enclosure switch
    {
        LiveEnclosure live => live.Parent.DeclaringDepthFromHere(name),
        RecordedEnclosure recorded => _upvalueByName.TryGetValue(name, out var index)
            ? recorded.Scope.Captures[index].DeclaringDepth
            : recorded.Scope.RootFunctionDepth,
        _ => _b.FunctionDepth,
    };

    private void EmitEvalVarOrCellStore(int cellSlot, bool isChecked)
    {
        _b.EmitSlot(Opcode.StoreEvalVarOrCell, cellSlot);
        _b.EmitU16Raw(isChecked ? 1 : 0);
    }

    private void EmitEvalVarOrUpvalueAssignment(string name, int upIdx, AssignmentExpression a)
    {
        var cellSlot = EmitResolveEvalVarOrUpvalue(name, upIdx, _b.ReserveLocal());
        var lexical = IsLexicalUpvalue(upIdx);
        if (a.Op != JsTokenKind.Eq)
        {
            _b.EmitSlot(lexical ? Opcode.LoadCellLocalChecked : Opcode.LoadCellLocal, cellSlot);
            EmitExpression(a.Value);
            _b.Emit(CompoundOpToBinaryOpcode(a.Op));
        }
        else
        {
            EmitNamedEvaluation(a.Value, a.Target is Identifier { IsParenthesized: true } ? null : name);
        }

        _b.Emit(Opcode.Dup);
        EmitEvalVarOrCellStore(cellSlot, lexical && a.Op == JsTokenKind.Eq);
    }

    private void EmitIdLoad(Identifier id, bool checkedGlobal = true)
    {
        if (IdLoadMayThrow(id.Name, checkedGlobal))
        {
            RecordPos(id);
        }

        EmitIdLoad(id.Name, checkedGlobal);
    }

    private bool IdLoadMayThrow(string name, bool checkedGlobal)
    {
        if (ShouldRouteWith(name))
        {
            return true;
        }

        if (TryResolveLocal(name, out _))
        {
            return IsLexicalLocal(name);
        }

        if (TryResolveUpvalue(name, out var upIdx))
        {
            return IsLexicalUpvalue(upIdx);
        }

        if (_callerScopeNames is { } cs && cs.Contains(name))
        {
            return true;
        }

        return checkedGlobal;
    }

    private void EmitIdLoad(string name, bool checkedGlobal = true)
    {
        if (ShouldRouteWith(name))
        {
            EmitWithGuarded(Opcode.WithLoadOrMiss, name, () => EmitIdLoadStatic(name, checkedGlobal));
            return;
        }
        EmitIdLoadStatic(name, checkedGlobal);
    }

    /// <summary>Emit a store of the value on top of the stack into the binding
    /// <paramref name="name"/>. With-aware: inside a <c>with</c> body the store
    /// first attempts the object Environment Records, falling back to the static
    /// local/upvalue/global store. <paramref name="needsTdzCheck"/> selects the
    /// TDZ-checked store form for plain (non-compound) lexical writes.</summary>
    private void EmitIdStore(string name, bool needsTdzCheck)
    {
        if (ShouldRouteWith(name))
        {
            EmitWithGuarded(Opcode.WithStoreOrMiss, name,
                () => EmitIdStoreStatic(name, needsTdzCheck));
            return;
        }
        EmitIdStoreStatic(name, needsTdzCheck);
    }

    private void EmitIdStoreStatic(string name, bool needsTdzCheck)
    {
        // §15.2.5 — the function-expression self-name is an immutable
        // binding: strict writes throw TypeError, sloppy writes are silently
        // dropped (the store consumes its value without writing it). Checked
        // BEFORE branch selection so a nested closure's UPVALUE write to the
        // name gets the same treatment. §19.2.1.4 — once a sloppy direct eval
        // declares a var of that name, the write goes to that var, which
        // shares the self-name's storage.
        if (IsFnSelfName(name))
        {
            EmitSelfNameStore(name);
            return;
        }

        if (TryResolveLocal(name, out var slot))
        {
            // §13.15.2 — a write to a const local (other than its own
            // initializer, which never routes through here) is a runtime
            // TypeError.
            if (IsConstLocal(name) && !_inLexicalDeclInit)
            {
                _b.EmitU16(Opcode.ThrowConstAssignment, _b.AddConstant(name));
                return;
            }
            if (needsTdzCheck && IsLexicalLocal(name))
            {
                if (IsSlotCaptured(slot))
                {
                    _b.EmitSlot(Opcode.StoreCellLocalChecked, slot);
                }
                else
                {
                    EmitTdzLocalStore(name, slot);
                }
            }
            else
            {
                EmitStoreLocalSlot(slot);
            }
        }
        else if (TryResolveUpvalue(name, out var upIdx))
        {
            // §16.2.1.6.2 — assignment to an immutable binding (import / const)
            // throws, except the binding's own initializer (_inLexicalDeclInit).
            if (IsImmutableUpvalue(upIdx) && !_inLexicalDeclInit)
            {
                _b.EmitU16(Opcode.ThrowConstAssignment, _b.AddConstant(name));
                return;
            }
            if (_evalVarsMayShadow)
            {
                var cellSlot = EmitResolveEvalVarOrUpvalue(name, upIdx, ScratchEvalVarSlot());
                EmitEvalVarOrCellStore(cellSlot, needsTdzCheck && IsLexicalUpvalue(upIdx));
                return;
            }
            _b.EmitUpvalue(needsTdzCheck && IsLexicalUpvalue(upIdx)
                ? Opcode.StoreUpvalueChecked : Opcode.StoreUpvalue, upIdx);
        }
        else if (_callerScopeNames is { } cs && cs.Contains(name))
        {
            // wp:M3-72 — direct-eval write to a caller binding (live store).
            _b.EmitU16(Opcode.StoreEvalScope, _b.AddConstant(name));
        }
        else
        {
            _b.EmitU16(Opcode.StoreGlobal, _b.AddConstant(name));
        }
    }

    /// <summary>Push the cell of the function-expression self-name
    /// <paramref name="name"/> and return where it lives.</summary>
    private (bool IsLocal, int Index) EmitLoadSelfNameCell(string name)
    {
        if (TryResolveLocal(name, out var slot))
        {
            _b.EmitSlot(Opcode.LoadLocal, slot);
            return (true, slot);
        }

        if (!TryResolveUpvalue(name, out var upIdx))
        {
            throw new InvalidOperationException("The function-expression name '" + name + "' resolves to no binding.");
        }

        _b.EmitUpvalue(Opcode.LoadUpvalueCell, upIdx);
        return (false, upIdx);
    }

    /// <summary>Store the value on the stack to the function-expression
    /// self-name <paramref name="name"/>. §15.2.5 — the binding is immutable:
    /// a strict write throws TypeError and a sloppy write is dropped.
    /// §19.2.1.4 — once a sloppy direct eval declares a var of that name, the
    /// write goes to that var, which shares the self-name's cell.</summary>
    private void EmitSelfNameStore(string name)
    {
        var (isLocal, index) = EmitLoadSelfNameCell(name);
        _b.Emit(Opcode.HasVarOverSelfName);
        var toVar = _b.EmitJump(Opcode.JumpIfTrue);
        if (_b.IsStrict)
        {
            _b.EmitU16(Opcode.ThrowConstAssignment, _b.AddConstant(name));
        }
        else
        {
            _b.Emit(Opcode.Pop);
        }

        var done = _b.EmitJump(Opcode.Jump);
        _b.PatchJump(toVar);
        if (isLocal)
        {
            EmitStoreLocalSlot(index);
        }
        else
        {
            _b.EmitUpvalue(Opcode.StoreUpvalue, index);
        }

        _b.PatchJump(done);
    }

    private void EmitIdLoadStatic(string name, bool checkedGlobal = true)
    {
        if (TryResolveLocal(name, out var slot))
        {
            // TDZ — reads of a lexical binding (let/const/class) check the
            // sentinel; var/param/function reads use the plain fast path.
            if (IsLexicalLocal(name))
            {
                _b.EmitSlot(IsSlotCaptured(slot)
                    ? Opcode.LoadCellLocalChecked : Opcode.LoadLocalChecked, slot);
            }
            else
            {
                EmitLoadLocalSlot(slot);
            }
            return;
        }
        if (TryResolveUpvalue(name, out var upIdx))
        {
            if (_evalVarsMayShadow)
            {
                var cellSlot = EmitResolveEvalVarOrUpvalue(name, upIdx, ScratchEvalVarSlot());
                _b.EmitSlot(IsLexicalUpvalue(upIdx) ? Opcode.LoadCellLocalChecked : Opcode.LoadCellLocal, cellSlot);
                return;
            }

            // Every upvalue is a Cell, so
            // LoadUpvalue dereferences it transparently. TDZ — a captured
            // lexical binding from an enclosing scope checks the sentinel.
            _b.EmitUpvalue(IsLexicalUpvalue(upIdx)
                ? Opcode.LoadUpvalueChecked : Opcode.LoadUpvalue, upIdx);
            return;
        }
        if (_callerScopeNames is { } cs && cs.Contains(name))
        {
            // wp:M3-72 — direct-eval read of a caller binding (live read; throws
            // ReferenceError for a TDZ-uninitialized caller lexical). On a miss
            // (the caller binding was deleted, which cannot happen for true
            // locals) the opcode falls back to a checked global load.
            _b.EmitU16(Opcode.LoadEvalScope, _b.AddConstant(name));
            return;
        }
        // §6.2.5.5 GetValue — a free identifier that resolves to no binding
        // (neither local/upvalue nor an own/inherited global property) is an
        // unresolvable Reference whose GetValue throws a ReferenceError. The
        // checked opcode performs that throw; the silent LoadGlobal (yields
        // undefined) is used only where the spec tolerates a missing global —
        // the operand of `typeof` (§13.5.3).
        _b.EmitU16(checkedGlobal ? Opcode.LoadGlobalChecked : Opcode.LoadGlobal,
            _b.AddConstant(name));
    }

    /// <summary>Emit a computed property-key expression (class/object member
    /// <c>[expr]</c>). Per §6.2.5.5 GetValue, evaluating the key reference
    /// must throw a ReferenceError when it is unresolvable, so a key that is a
    /// bare free identifier resolving to a missing global uses the checked
    /// global-load opcode instead of the silent <see cref="Opcode.LoadGlobal"/>
    /// (which returns <c>undefined</c>). All other key shapes evaluate through
    /// the ordinary expression path — their own sub-reads already throw where
    /// the spec requires (e.g. <c>[a.b]</c> reading a missing <c>a</c>).</summary>
    private void EmitComputedKey(Expression key)
    {
        if (key is Identifier id
            && !TryResolveLocal(id.Name, out _)
            && !TryResolveUpvalue(id.Name, out _))
        {
            _b.EmitU16(Opcode.LoadGlobalChecked, _b.AddConstant(id.Name));
            return;
        }
        EmitExpression(key);
    }

    private bool TryResolveLocal(string name, out int slot)
    {
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].TryGetValue(name, out slot))
            {
                return true;
            }
        }

        slot = -1;
        return false;
    }

    /// <summary>Like <see cref="TryResolveLocal"/>, but skips the outermost
    /// scope, so only a binding of an enclosing block or catch clause matches.</summary>
    private bool TryResolveBlockLocal(string name, out int slot)
    {
        for (var i = _scopes.Count - 1; i > 0; i--)
        {
            if (_scopes[i].TryGetValue(name, out slot))
            {
                return true;
            }
        }

        slot = -1;
        return false;
    }

    /// <summary>
    /// Upvalue resolution per §10.2.1.2. A name already in this function's
    /// upvalue table keeps its index. Otherwise a live parent is asked: if it
    /// has <paramref name="name"/> as a local, record the capture as
    /// <c>IsLocalCapture=true</c> with the parent's slot index; if it has the
    /// name transitively (it also captured the name), record
    /// <c>IsLocalCapture=false</c> pointing at the parent's upvalue index.
    /// A function compiled from a record has its whole table from the start,
    /// so a name that is not in it is not an enclosing binding.
    /// </summary>
    private bool TryResolveUpvalue(string name, out int upIdx)
    {
        Parse.NestingGuard.Ensure();
        if (_upvalueByName.TryGetValue(name, out upIdx))
        {
            return true;
        }

        upIdx = -1;
        if (LiveParent is not { } parent)
        {
            return false;
        }

        if (parent.TryResolveLocal(name, out var parentSlot))
        {
            upIdx = AddUpvalue(name, new UpvalueRef(IsLocalCapture: true, Index: parentSlot));
            return true;
        }
        if (parent.TryResolveUpvalue(name, out var parentUp))
        {
            upIdx = AddUpvalue(name, new UpvalueRef(IsLocalCapture: false, Index: parentUp));
            return true;
        }
        return false;
    }

    private int AddUpvalue(string name, UpvalueRef u)
    {
        if (_upvalues.Count >= 65535)
        {
            throw _b.TooLarge("more than 65535 captured variables");
        }

        var idx = _upvalues.Count;
        _upvalues.Add(u);
        _upvalueByName[name] = idx;
        return idx;
    }

    private void EmitLogical(LogicalExpression log)
    {
        EmitExpression(log.Left);
        // Duplicate so the short-circuit value remains on the stack.
        _b.Emit(Opcode.Dup);
        Opcode jmp = log.Op switch
        {
            JsTokenKind.AmpAmp => Opcode.JumpIfFalse,
            JsTokenKind.PipePipe => Opcode.JumpIfTrue,
            JsTokenKind.QuestionQuestion => Opcode.JumpIfNotNullish,
            _ => throw new NotSupportedException(log.Op.ToString()),
        };
        var jumpAddr = _b.EmitJump(jmp);
        _b.Emit(Opcode.Pop); // discard the duplicated left-hand value
        EmitExpression(log.Right);
        _b.PatchJump(jumpAddr);
    }

    /// <summary>Emit <c>++</c>/<c>--</c>. With <paramref name="keepResult"/>
    /// false the expression leaves nothing on the stack.</summary>
    private void EmitUpdate(UpdateExpression up, bool keepResult)
    {
        if (up.Argument is Identifier id)
        {
            // §13.4.2.1–§13.4.5.1 — oldValue = ToNumeric(GetValue(lhs)); the
            // new value is Number::add / BigInt::add (Inc/Dec). Postfix yields
            // oldValue, prefix the new value. The emitted step turns [old] into
            // [result, newVal] so the store consumes newVal.
            void EmitStep()
            {
                if (up.Prefix)
                {
                    _b.Emit(up.Op == JsTokenKind.PlusPlus ? Opcode.Inc : Opcode.Dec);
                    _b.Emit(Opcode.Dup);
                }
                else
                {
                    _b.Emit(Opcode.ToNumeric);
                    _b.Emit(Opcode.Dup);
                    _b.Emit(up.Op == JsTokenKind.PlusPlus ? Opcode.Inc : Opcode.Dec);
                }
            }

            // §13.15.2 / §9.1.1.2.5 — inside a `with`, resolve the Reference
            // once so the write lands on the object the read used, even when a
            // getter deletes the binding.
            if (ShouldRouteWith(id.Name))
            {
                EmitWithReferenceUpdate(id.Name, EmitStep);
                EmitDiscardUnlessKept(keepResult);
                return;
            }
            // §13.4.1 — ++/-- on a const binding is a runtime TypeError
            // (after the old value is read and coerced, per evaluation order,
            // but compile-time emission of the throw matches the observable
            // behavior for a resolvable const local).
            if (IsConstLocal(id.Name) && !_inLexicalDeclInit)
            {
                // Evaluate the read (for its TDZ check), coerce, then throw.
                EmitIdLoad(id.Name);
                _b.Emit(Opcode.ToNumeric);
                _b.EmitU16(Opcode.ThrowConstAssignment, _b.AddConstant(id.Name));
                EmitDiscardUnlessKept(keepResult);
                return;
            }

            // The load checks TDZ (and throws ReferenceError for an
            // unresolvable name), so the store needs no TDZ check.
            EmitIdLoad(id);
            if (keepResult)
            {
                EmitStep();
            }
            else
            {
                // Inc/Dec run ToNumeric on the old value themselves.
                _b.Emit(up.Op == JsTokenKind.PlusPlus ? Opcode.Inc : Opcode.Dec);
            }

            EmitIdStore(id.Name, needsTdzCheck: false);
            return;
        }
        // Only a postfix form needs the old value, so a discarded postfix
        // update of a member or super target takes the prefix form.
        var prefix = up.Prefix || !keepResult;
        if (up.Argument is SuperPropertyExpression sup)
        {
            // §13.4 — update of a super property (wp:M3-15). The read resolves
            // through the home object's prototype (LoadSuperProperty /
            // LoadSuperComputed); the write targets the receiver `this`
            // (StoreSuper*), which re-pushes the stored value.
            var isInc = up.Op == JsTokenKind.PlusPlus;
            int? oldSlot;
            if (!sup.Computed)
            {
                var supNameIdx = _b.AddConstant(((Identifier)sup.Property).Name);
                _b.EmitU16(Opcode.LoadSuperProperty, supNameIdx);   // [oldVal]
                oldSlot = EmitUpdateStep(isInc, prefix);         // [newVal]
                _b.EmitU16(Opcode.StoreSuperProperty, supNameIdx);  // [newVal]
            }
            else
            {
                EmitSuperBaseAndKey(sup.Property);
                _b.Emit(Opcode.ToPropertyKey);
                _b.Emit(Opcode.Dup2);                               // [base, key, base, key]
                _b.Emit(Opcode.LoadSuperComputed);                  // [base, key, oldVal]
                oldSlot = EmitUpdateStep(isInc, prefix);         // [base, key, newVal]
                _b.Emit(Opcode.StoreSuperComputed);                 // [newVal]
            }

            EmitUpdateResult(oldSlot, keepResult);
            return;
        }
        if (up.Argument is MemberExpression me)
        {
            // §13.4 Update Expressions — member-expression target.
            //
            // The receiver (and computed key) must be evaluated EXACTLY ONCE.
            // StoreProperty / StoreComputed re-push the stored value (same
            // contract as compound assignment in EmitAssignment); a postfix
            // form swaps it for the old value kept by EmitUpdateStep.
            var isIncrement = up.Op == JsTokenKind.PlusPlus;

            // §13.4 — a private member target (obj.#x++ / ++obj.#x / …) reads and
            // writes through PrivateGet/PrivateSet on a dup'd receiver, mirroring
            // the guarded compound-assignment path in EmitAssignment. Without this
            // guard the non-computed arm below would cast the PrivateNameExpression
            // property to Identifier and throw.
            if (!me.Computed && me.Property is PrivateNameExpression pne)
            {
                // PrivateSet pops [obj, newVal] and RE-PUSHES newVal (same contract
                // as StoreProperty).
                var mangled = ResolvePrivateName(pne.Name, pne.Start);
                var pneIdx = _b.AddConstant(mangled);
                EmitExpression(me.Object);                              // [obj]
                _b.Emit(Opcode.Dup);                                    // [obj, obj]
                _b.EmitU16(Opcode.PrivateGet, pneIdx);                  // [obj, oldVal]
                var oldSlot = EmitUpdateStep(isIncrement, prefix);
                _b.EmitU16(Opcode.PrivateSet, pneIdx);                  // [newVal]
                EmitUpdateResult(oldSlot, keepResult);
                return;
            }

            if (!me.Computed)
            {
                // Non-computed: obj.name++ / obj.name-- / ++obj.name / --obj.name
                var nameIdx = _b.AddConstant(((Identifier)me.Property).Name);
                EmitExpression(me.Object);                              // [obj]
                _b.Emit(Opcode.Dup);                                    // [obj, obj]
                _b.EmitProperty(Opcode.LoadProperty, nameIdx);               // [obj, oldVal]
                var oldSlot = EmitUpdateStep(isIncrement, prefix);
                _b.EmitProperty(Opcode.StoreProperty, nameIdx);              // [newVal]
                EmitUpdateResult(oldSlot, keepResult);
                return;
            }
            else
            {
                // Computed: obj[key]++ / obj[key]-- / ++obj[key] / --obj[key]
                //
                // obj and key are evaluated once. §13.3.3 — the key is
                // coerced once (ResolveComputedKey), not again by the store.
                EmitExpression(me.Object);                              // [obj]
                EmitExpression(me.Property);                            // [obj, rawKey]
                _b.Emit(Opcode.ResolveComputedKey);                     // [obj, key]
                _b.Emit(Opcode.Dup2);                                   // [obj, key, obj, key]
                _b.Emit(Opcode.LoadComputed);                           // [obj, key, oldVal]
                var oldSlot = EmitUpdateStep(isIncrement, prefix);
                _b.Emit(Opcode.StoreComputed);                          // [newVal]
                EmitUpdateResult(oldSlot, keepResult);
                return;
            }
        }
        if (TryEmitWebCompatCallTarget(up.Argument))
        {
            EmitDiscardUnlessKept(keepResult);
            return;
        }

        // §13.4.1 — the operand of a prefix/postfix ++/-- must be a valid simple
        // assignment target (an Identifier or MemberExpression). Anything else
        // (a call, literal, ImportCall, etc.) is an early SyntaxError, not a
        // host failure.
        throw new Parse.JsParseException(
            "invalid increment/decrement operand: not a valid assignment target", up.Start);
    }

    /// <summary>§13.4.2.1–§13.4.5.1 — turn <c>[oldVal]</c> into <c>[newVal]</c>
    /// for a member/super target whose store re-pushes the stored value. A
    /// postfix form keeps ToNumeric(oldVal) in the returned temporary slot for
    /// <see cref="EmitUpdateResult"/>.</summary>
    private int? EmitUpdateStep(bool isIncrement, bool prefix)
    {
        int? oldSlot = null;
        if (!prefix)
        {
            oldSlot = _b.ReserveLocal();
            _b.Emit(Opcode.ToNumeric);
            _b.Emit(Opcode.Dup);
            _b.EmitSlot(Opcode.StoreLocal, oldSlot.Value);
        }

        _b.Emit(isIncrement ? Opcode.Inc : Opcode.Dec);
        return oldSlot;
    }

    /// <summary>After the store of a member/super update: replace the re-pushed
    /// new value with the postfix old value, or drop it when the result is
    /// not kept.</summary>
    private void EmitUpdateResult(int? oldSlot, bool keepResult)
    {
        if (!keepResult)
        {
            _b.Emit(Opcode.Pop);
            return;
        }

        if (oldSlot is int slot)
        {
            _b.Emit(Opcode.Pop);
            _b.EmitSlot(Opcode.LoadLocal, slot);
        }
    }

    /// <summary>Pop the value an expression left when its result is not kept.</summary>
    private void EmitDiscardUnlessKept(bool keepResult)
    {
        if (!keepResult)
        {
            _b.Emit(Opcode.Pop);
        }
    }

    /// <summary>gap:delete — lower <c>delete expr</c> per §13.5.1. For
    /// member targets, evaluate the receiver + key and emit
    /// <see cref="Opcode.DeleteProperty"/>. For non-Reference targets
    /// (plain identifiers, literals, parenthesized expressions), the spec
    /// says evaluate-for-side-effects then return <c>true</c> (sloppy mode);
    /// our engine does not enforce strict mode globally so unqualified
    /// <c>delete x</c> is a no-op that yields <c>true</c>.</summary>
    private void EmitDelete(UnaryExpression u)
    {
        if (u.Argument is SuperPropertyExpression sup)
        {
            // §13.5.1.2 step 5.a — evaluate the super reference (GetThisBinding,
            // then the key expression without ToPropertyKey), then throw.
            _b.Emit(Opcode.LoadSuperBase);
            _b.Emit(Opcode.Pop);
            if (sup.Computed)
            {
                EmitExpression(sup.Property);
                _b.Emit(Opcode.Pop);
            }

            _b.EmitU16(Opcode.ThrowReferenceError, _b.AddConstant("Unsupported reference to 'super'"));
            // The throw never falls through; keep the expression's stack shape.
            _b.Emit(Opcode.LoadTrue);
            return;
        }

        if (u.Argument is MemberExpression me)
        {
            // Private fields cannot be deleted (early error per §13.5.1).
            if (!me.Computed && me.Property is PrivateNameExpression)
            {
                throw new Parse.JsParseException("delete of a private field is a SyntaxError", u.Start);
            }

            // §13.5.1.2 with §13.3.9: `delete a?.b` is true when the chain
            // short-circuits, without deleting anything.
            var savedChain = _chainExitJumps;
            _chainExitJumps = HasOptionalLink(me) ? new List<int>() : null;
            EmitExpression(me.Object);
            if (me.Optional)
            {
                _b.Emit(Opcode.Dup);
                var notNullish = _b.EmitJump(Opcode.JumpIfNotNullish);
                RouteChainExitJump(_b.EmitJump(Opcode.Jump));
                _b.PatchJump(notNullish);
            }

            if (me.Computed)
            {
                EmitNonChainSubexpression(me.Property);
            }
            else
            {
                _b.EmitU16(Opcode.LoadConst, _b.AddConstant(((Identifier)me.Property).Name));
            }

            _b.Emit(Opcode.DeleteProperty);
            if (_chainExitJumps is { Count: > 0 } exits)
            {
                var done = _b.EmitJump(Opcode.Jump);
                foreach (var j in NodeLists.Each(exits))
                {
                    _b.PatchJump(j);
                }

                _b.Emit(Opcode.Pop);
                _b.Emit(Opcode.LoadTrue);
                _b.PatchJump(done);
            }

            _chainExitJumps = savedChain;
            return;
        }
        // Non-Reference: evaluate the operand for side effects, drop, push true.
        // (Identifier deletes are also routed here — they are reference-of-an-
        // environment-record per spec; sloppy mode returns true.)
        if (u.Argument is Identifier delId)
        {
            // §14.11 — inside a `with`, `delete name` deletes the property from
            // the enclosing object Environment Record when present; otherwise
            // it deletes the binding the name resolves to outside the with.
            if (ShouldRouteWith(delId.Name))
            {
                EmitWithGuarded(Opcode.WithDeleteOrMiss, delId.Name,
                    () => EmitIdDeleteStatic(delId.Name));
                return;
            }

            EmitIdDeleteStatic(delId.Name);
            return;
        }
        EmitExpression(u.Argument);
        _b.Emit(Opcode.Pop);
        _b.Emit(Opcode.LoadTrue);
    }

    private void EmitIdDeleteStatic(string name)
    {
        // §19.2.1.4 — a var that a sloppy direct eval declared over the
        // function-expression name is deletable; the self-name is not.
        if (IsFnSelfName(name))
        {
            EmitLoadSelfNameCell(name);
            _b.Emit(Opcode.DeleteVarOverSelfName);
            return;
        }

        // §19.2.1.4 — an eval var that shadows an upvalue is deletable.
        if (_evalVarsMayShadow && !TryResolveLocal(name, out _) && TryResolveUpvalue(name, out _))
        {
            _b.EmitU16(Opcode.DeleteEvalVarAbove, _b.AddConstant(name));
            _b.EmitU16Raw(DeclaringFunctionDepth(name));
            return;
        }

        // §9.1.1.1.7 — a function's parameters, vars and lexicals live in
        // declarative records whose bindings cannot be deleted.
        if (TryResolveLocal(name, out _) || TryResolveUpvalue(name, out _)
            || (_callerScopeNames is { } cs && cs.Contains(name)))
        {
            _b.Emit(Opcode.LoadFalse);
            return;
        }
        // §9.1.1.4.7 — a free identifier deletes through the global
        // Environment Record. In a non-strict direct eval inside a function,
        // DeleteGlobal first removes a var an eval put in the caller's
        // var-environment (wp:M3-73), which is configurable.
        _b.EmitU16(Opcode.DeleteGlobal, _b.AddConstant(name));
    }

    private void EmitAssignment(AssignmentExpression a)
    {
        if (IsPattern(a.Target))
        {
            // §13.15.1: a destructuring (array/object) assignment target only
            // pairs with the plain `=` operator — a compound operator such as
            // `[a] += x` is an early SyntaxError.
            if (a.Op != JsTokenKind.Eq)
            {
                throw new Parse.JsParseException("compound assignment with a destructuring target is a SyntaxError", a.Start);
            }
            // ECMA-262 §13.15 destructuring assignment evaluates the RHS once,
            // performs the pattern writes, and the whole expression returns the RHS.
            var rhsSlot = _b.ReserveLocal();
            EmitExpression(a.Value);
            _b.EmitSlot(Opcode.StoreLocal, rhsSlot);
            EmitPatternFromLocal(a.Target, rhsSlot, isDeclaration: false);
            _b.EmitSlot(Opcode.LoadLocal, rhsSlot);
            return;
        }
        // §13.15.2 — the three logical assignment operators short-circuit and
        // therefore have entirely different control flow from the arithmetic /
        // bitwise compound operators handled by the branches below. Intercept
        // them here, before the generic compound paths, for every target form.
        if (IsLogicalAssignOp(a.Op))
        {
            EmitLogicalAssignment(a);
            return;
        }
        if (a.Target is Identifier id)
        {
            EmitIdentifierAssignment(id, a, keepResult: true);
            return;
        }
        if (a.Target is SuperPropertyExpression sptarget)
        {
            // wp:M3-04h — super[expr] = v (and compound forms). Per spec
            // (§13.3.4 / PutValue on a super reference) the write targets the
            // receiver `this`, while the read for compound forms resolves
            // through the home object's prototype.
            if (!sptarget.Computed)
            {
                // super.name = v (and compound super.name op= v). Per spec the
                // write targets the receiver `this`; the compound read resolves
                // through the home object's prototype. LoadSuperProperty /
                // StoreSuperProperty carry the name as a constant operand.
                var name = ((Identifier)sptarget.Property).Name;
                if (a.Op != JsTokenKind.Eq)
                {
                    _b.EmitU16(Opcode.LoadSuperProperty, _b.AddConstant(name));  // [oldVal]
                    EmitExpression(a.Value);                                     // [oldVal, rhs]
                    _b.Emit(CompoundOpToBinaryOpcode(a.Op));                     // [newVal]
                    _b.EmitU16(Opcode.StoreSuperProperty, _b.AddConstant(name)); // [newVal]
                    return;
                }
                EmitExpression(a.Value);                                         // [value]
                _b.EmitU16(Opcode.StoreSuperProperty, _b.AddConstant(name));     // [value]
                return;
            }
            if (a.Op != JsTokenKind.Eq)
            {
                // Compound `super[k] op= v`: evaluate the key once, dup it for the
                // read, apply the op, then store back to `this`.
                EmitSuperBaseAndKey(sptarget.Property);
                _b.Emit(Opcode.ToPropertyKey);
                _b.Emit(Opcode.Dup2);                // [base, key, base, key]
                _b.Emit(Opcode.LoadSuperComputed);   // [base, key, oldVal]
                EmitExpression(a.Value);             // [base, key, oldVal, rhs]
                _b.Emit(CompoundOpToBinaryOpcode(a.Op)); // [base, key, newVal]
                _b.Emit(Opcode.StoreSuperComputed);  // [newVal]
                return;
            }
            EmitSuperBaseAndKey(sptarget.Property);
            EmitExpression(a.Value);                  // [base, key, value]
            _b.Emit(Opcode.StoreSuperComputed);       // [value]
            return;
        }
        if (a.Target is MemberExpression me)
        {
            // A MemberExpression whose object is a super property
            // (`super.a.b = v`) is an ordinary member store on the VALUE of
            // `super.a` — the arms below handle it (EmitExpression emits the
            // super read). Bare `super.x = v` is the SuperPropertyExpression
            // target handled above.
            // Private name assignment: this.#x = v (and compound this.#x op= v).
            if (!me.Computed && me.Property is PrivateNameExpression pne)
            {
                var mangled = ResolvePrivateName(pne.Name, pne.Start);
                var pneIdx = _b.AddConstant(mangled);
                if (a.Op != JsTokenKind.Eq)
                {
                    // §13.15.2 — evaluate the base ONCE: dup it for the read,
                    // PrivateGet the old value, apply the op, then PrivateSet
                    // through the same receiver (PrivateSet re-pushes the value).
                    EmitExpression(me.Object);                  // [obj]
                    _b.Emit(Opcode.Dup);                        // [obj, obj]
                    _b.EmitU16(Opcode.PrivateGet, pneIdx);      // [obj, oldVal]
                    EmitExpression(a.Value);                    // [obj, oldVal, rhs]
                    _b.Emit(CompoundOpToBinaryOpcode(a.Op));    // [obj, newVal]
                    _b.EmitU16(Opcode.PrivateSet, pneIdx);      // [newVal]
                    return;
                }
                EmitExpression(me.Object);
                EmitExpression(a.Value);
                _b.EmitU16(Opcode.PrivateSet, pneIdx);
                return;
            }
            // gap:compound-assign-property — for compound forms (`obj.x += v`,
            // `obj[k] *= v`, …) the spec (§13.15.2) evaluates the base
            // **once**, reads the property, applies the op, then writes
            // back to the same base/key. Previously we re-emitted the
            // member expression on the write side, which evaluated the
            // base (and any computed-key side effects) a second time and
            // could route the write to the wrong place when the base
            // expression was non-pure. Fix: dup the resolved base (+ key
            // for computed) before the read, then reuse those dup'd
            // values on the store side.
            if (a.Op != JsTokenKind.Eq)
            {
                EmitExpression(me.Object);
                if (me.Computed)
                {
                    EmitExpression(me.Property);          // base, rawKey
                    // §13.3.3 — resolve the key once (and reject a nullish base
                    // before ToPropertyKey runs), so a user toString/@@toPrimitive
                    // on the key fires exactly once across the read and the write.
                    _b.Emit(Opcode.ResolveComputedKey);   // base, key
                    _b.Emit(Opcode.Dup2);                 // base, key, base, key
                    _b.Emit(Opcode.LoadComputed);         // base, key, oldVal
                    EmitExpression(a.Value);              // base, key, oldVal, rhs
                    _b.Emit(CompoundOpToBinaryOpcode(a.Op)); // base, key, newVal
                    _b.Emit(Opcode.StoreComputed);        // newVal
                }
                else
                {
                    _b.Emit(Opcode.Dup);                  // base, base
                    var nameIdx = _b.AddConstant(((Identifier)me.Property).Name);
                    _b.EmitProperty(Opcode.LoadProperty, nameIdx); // base, oldVal
                    EmitExpression(a.Value);              // base, oldVal, rhs
                    _b.Emit(CompoundOpToBinaryOpcode(a.Op)); // base, newVal
                    _b.EmitProperty(Opcode.StoreProperty, nameIdx); // newVal
                }
                return;
            }
            // Plain `obj.x = v` / `obj[k] = v`.
            // StoreProperty / StoreComputed already re-push the assigned
            // value, so the expression's net result is one value on the
            // stack — no extra Dup needed (it would leak a value).
            EmitExpression(me.Object);
            if (me.Computed)
            {
                EmitExpression(me.Property);
            }

            EmitExpression(a.Value);
            if (me.Computed)
            {
                _b.Emit(Opcode.StoreComputed);
            }
            else
            {
                _b.EmitProperty(Opcode.StoreProperty, _b.AddConstant(((Identifier)me.Property).Name));
            }

            return;
        }
        // Array/object destructuring assignment targets are handled by the
        // IsPattern branch above; member and identifier targets by the branches
        // in between. Anything reaching here (e.g. `f() = x`, `1 = x`) is an
        // invalid assignment target — §13.15.1 makes these early SyntaxErrors.
        if (!IsLogicalAssignOp(a.Op) && TryEmitWebCompatCallTarget(a.Target))
        {
            return;
        }

        throw new Parse.JsParseException($"invalid assignment target '{a.Target.GetType().Name}'", a.Start);
    }

    /// <summary>Emit an arithmetic, bitwise or plain assignment to an
    /// identifier. With <paramref name="keepResult"/> false the expression
    /// leaves nothing on the stack.</summary>
    private void EmitIdentifierAssignment(Identifier id, AssignmentExpression a, bool keepResult)
    {
        // §13.15.2 — a compound assignment whose target routes through a
        // `with` must resolve the LHS Reference's base EXACTLY ONCE and
        // reuse it for both the read and the write. A self-deleting getter
        // can remove the binding from the with-object during the read; the
        // store must still land on that SAME object (PutValue(lref, v) uses
        // the initially-created Reference). The plain WithLoad/WithStore
        // pair re-resolves the name on the store side, which would miss the
        // (now-deleted) binding and write the outer binding instead. The
        // WithCompoundLoad/WithCompoundStore pair captures the base once.
        if (a.Op != JsTokenKind.Eq && ShouldRouteWith(id.Name))
        {
            EmitWithCompoundAssignment(id.Name, a);
            EmitDiscardUnlessKept(keepResult);
            return;
        }
        // §13.15.2 step 1.a — a plain `=` also resolves its Reference before
        // the RHS runs, so an RHS that adds or deletes the with binding does
        // not move the write.
        if (ShouldRouteWith(id.Name))
        {
            EmitWithReferenceUpdate(id.Name, () =>
            {
                EmitNamedEvaluation(a.Value, id.IsParenthesized ? null : id.Name);
                _b.Emit(Opcode.Dup);
            }, read: false);
            EmitDiscardUnlessKept(keepResult);
            return;
        }
        // §13.15.2 step 1.a — the Reference resolves before the RHS runs,
        // so an eval var the RHS adds does not move the write.
        if (_evalVarsMayShadow && !IsFnSelfName(id.Name) && !TryResolveLocal(id.Name, out _)
            && TryResolveUpvalue(id.Name, out var refUpIdx) && !IsImmutableUpvalue(refUpIdx))
        {
            EmitEvalVarOrUpvalueAssignment(id.Name, refUpIdx, a);
            EmitDiscardUnlessKept(keepResult);
            return;
        }
        // §13.15.2 step 1.a / §6.2.5.6 PutValue — a strict write to a global
        // name resolves its Reference before the right side runs. It throws
        // if that Reference was unresolvable, and writes the Environment
        // Record found then, even if the right side created a nearer binding.
        // Sloppy code does the same where an eval var may own the name, so a
        // right side that deletes that var recreates it in the same record.
        if (a.Op == JsTokenKind.Eq && (_b.IsStrict || _evalVarsMayShadow) && !IsFnSelfName(id.Name)
            && !TryResolveLocal(id.Name, out _) && !TryResolveUpvalue(id.Name, out _)
            && _callerScopeNames?.Contains(id.Name) != true)
        {
            var nameIdx = _b.AddConstant(id.Name);
            _b.EmitU16(Opcode.ResolveGlobalReference, nameIdx);
            EmitNamedEvaluation(a.Value, id.IsParenthesized ? null : id.Name);
            _b.EmitU16(Opcode.StoreGlobalReference, nameIdx);
            EmitDiscardUnlessKept(keepResult);
            return;
        }
        if (a.Op != JsTokenKind.Eq)
        {
            // Compound: load + apply binary + store.
            EmitIdLoad(id.Name);
            EmitExpression(a.Value);
            _b.Emit(CompoundOpToBinaryOpcode(a.Op));
        }
        else
        {
            // §named-evaluation — `x = function(){}` names the function "x".
            EmitNamedEvaluation(a.Value, id.IsParenthesized ? null : id.Name);
        }
        // The store consumes one copy; a kept result needs a second.
        if (keepResult)
        {
            _b.Emit(Opcode.Dup);
        }

        // Assigning to a captured upvalue must
        // route through the shared cell; assignment to a captured local
        // routes through StoreCellLocal.
        // TDZ — a write to a lexical binding before initialization throws.
        // For a compound assignment the preceding EmitIdLoad already checked
        // the sentinel, so only the plain `=` form needs the checked store.
        var needsTdzCheck = a.Op == JsTokenKind.Eq;
        EmitIdStore(id.Name, needsTdzCheck);
    }

    /// <summary>§B.3.6 — sloppy code evaluates a call used as an assignment
    /// target, then throws a ReferenceError before reading or writing anything.
    /// Returns false when <paramref name="target"/> is not such a call.</summary>
    private bool TryEmitWebCompatCallTarget(Expression target)
    {
        if (_b.IsStrict || !Parse.JsParser.IsCallTargetShape(target))
        {
            return false;
        }

        EmitExpression(target);
        _b.Emit(Opcode.Pop);
        _b.EmitU16(Opcode.ThrowReferenceError, _b.AddConstant("Invalid left-hand side in assignment"));
        // Keep the stack shape of an expression for the code after the throw.
        _b.Emit(Opcode.LoadUndefined);
        return true;
    }

    /// <summary>
    /// Lower one of the three ES2021 logical assignment operators
    /// (<c>||=</c>, <c>&amp;&amp;=</c>, <c>??=</c>) per ECMA-262 §13.15.2.
    /// These are NOT <c>a = a op b</c>: they short-circuit. The shape for
    /// every target form is the same:
    /// <list type="number">
    ///   <item>Evaluate the target reference (object/key) EXACTLY ONCE.</item>
    ///   <item>Read the current value; Dup it and run the short-circuit jump.
    ///         If the jump is taken, no read of the RHS and no store happens,
    ///         and the current value is the result.</item>
    ///   <item>Otherwise Pop the current value, evaluate the RHS, and store
    ///         through the same reference, leaving the stored value as the
    ///         result (the whole expression yields the final target value).</item>
    /// </list>
    /// At the merge point the stack holds exactly one value (current value on
    /// the short-circuit path, stored value on the assign path).
    /// </summary>
    private void EmitLogicalAssignment(AssignmentExpression a)
    {
        var jmp = LogicalAssignShortCircuitJump(a.Op);

        if (a.Target is Identifier id)
        {
            // §15.2.5 — the function-expression name keeps its immutable-binding
            // rule on the assign path.
            if (IsFnSelfName(id.Name))
            {
                EmitIdLoad(id.Name);                // [cur]
                _b.Emit(Opcode.Dup);
                var js = _b.EmitJump(jmp);
                _b.Emit(Opcode.Pop);
                EmitNamedEvaluation(a.Value, id.IsParenthesized ? null : id.Name);
                _b.Emit(Opcode.Dup);
                EmitSelfNameStore(id.Name);         // [rhs]
                _b.PatchJump(js);
                return;
            }

            // §13.15.2 — the Reference resolves before the right-hand side
            // runs, so an eval var it adds does not move the write.
            if (_evalVarsMayShadow && !TryResolveLocal(id.Name, out _)
                && TryResolveUpvalue(id.Name, out var refUpIdx) && !IsImmutableUpvalue(refUpIdx))
            {
                var cellSlot = EmitResolveEvalVarOrUpvalue(id.Name, refUpIdx, _b.ReserveLocal());
                var lexical = IsLexicalUpvalue(refUpIdx);
                _b.EmitSlot(lexical ? Opcode.LoadCellLocalChecked : Opcode.LoadCellLocal, cellSlot); // [cur]
                _b.Emit(Opcode.Dup);
                var je = _b.EmitJump(jmp);
                _b.Emit(Opcode.Pop);
                EmitNamedEvaluation(a.Value, id.IsParenthesized ? null : id.Name);
                _b.Emit(Opcode.Dup);
                EmitEvalVarOrCellStore(cellSlot, isChecked: false);  // [rhs]
                _b.PatchJump(je);
                return;
            }

            // Resolve the binding once; the same kind (local / upvalue /
            // global) is used for both the read and the write so the
            // closure write-back path matches the plain `=` case.
            if (TryResolveLocal(id.Name, out var slot))
            {
                // TDZ — the initial read checks the sentinel; the store can stay
                // unchecked since a successful read proves initialization.
                if (IsLexicalLocal(id.Name))
                {
                    _b.EmitSlot(IsSlotCaptured(slot)
                    ? Opcode.LoadCellLocalChecked : Opcode.LoadLocalChecked, slot);
                }
                else
                {
                    EmitLoadLocalSlot(slot);       // [cur]
                }

                _b.Emit(Opcode.Dup);                // [cur, cur]
                var j = _b.EmitJump(jmp);           // pops one cur; [cur] if short-circuit
                _b.Emit(Opcode.Pop);                // assign path: drop cur → []
                EmitNamedEvaluation(a.Value, id.IsParenthesized ? null : id.Name); // [rhs]
                _b.Emit(Opcode.Dup);                // [rhs, rhs] — keep result after store
                EmitStoreLocalSlot(slot);           // [rhs]
                _b.PatchJump(j);                    // merge: [cur] or [rhs]
                return;
            }
            if (TryResolveUpvalue(id.Name, out var upIdx))
            {
                _b.EmitUpvalue(IsLexicalUpvalue(upIdx)
                    ? Opcode.LoadUpvalueChecked : Opcode.LoadUpvalue, upIdx); // [cur]
                _b.Emit(Opcode.Dup);
                var j = _b.EmitJump(jmp);
                _b.Emit(Opcode.Pop);
                EmitNamedEvaluation(a.Value, id.IsParenthesized ? null : id.Name);
                _b.Emit(Opcode.Dup);
                // §16.2.1.6.2 — `import ||= …` etc. writes to an immutable binding
                // (only on the assign path; the short-circuit path skips it).
                if (IsImmutableUpvalue(upIdx))
                {
                    _b.EmitU16(Opcode.ThrowConstAssignment, _b.AddConstant(id.Name));
                }
                else
                {
                    _b.EmitUpvalue(Opcode.StoreUpvalue, upIdx); // [rhs]
                }

                _b.PatchJump(j);
                return;
            }
            // Global / script-top var target.
            var nameIdx = _b.AddConstant(id.Name);
            // §13.15.2 — the leading read is GetValue, so an unresolvable free
            // identifier throws a ReferenceError (checked global load).
            _b.EmitU16(Opcode.LoadGlobalChecked, nameIdx);   // [cur]
            _b.Emit(Opcode.Dup);
            var jg = _b.EmitJump(jmp);
            _b.Emit(Opcode.Pop);
            EmitNamedEvaluation(a.Value, id.IsParenthesized ? null : id.Name);
            _b.Emit(Opcode.Dup);
            _b.EmitU16(Opcode.StoreGlobal, nameIdx);  // [rhs]
            _b.PatchJump(jg);
            return;
        }

        if (a.Target is SuperPropertyExpression slog)
        {
            // super.x &&= / ||= / ??= v (wp:M3-15) — read through the super
            // base, then a conditional StoreSuper* (which re-pushes the stored
            // value), mirroring the member arms below.
            if (!slog.Computed)
            {
                var supName = ((Identifier)slog.Property).Name;
                var supIdx = _b.AddConstant(supName);
                _b.EmitU16(Opcode.LoadSuperProperty, supIdx);   // [cur]
                _b.Emit(Opcode.Dup);                            // [cur, cur]
                var js = _b.EmitJump(jmp);                      // pops one cur
                _b.Emit(Opcode.Pop);                            // []
                EmitNamedEvaluation(a.Value, supName);          // [rhs]
                _b.EmitU16(Opcode.StoreSuperProperty, supIdx);  // [rhs]
                _b.PatchJump(js);                               // merge: [rhs] or [cur]
                return;
            }

            // Computed: evaluate the key exactly once, keep it for the store.
            EmitSuperBaseAndKey(slog.Property);
            _b.Emit(Opcode.ToPropertyKey);
            _b.Emit(Opcode.Dup2);                // [base, key, base, key]
            _b.Emit(Opcode.LoadSuperComputed);   // [base, key, cur]
            _b.Emit(Opcode.Dup);                 // [base, key, cur, cur]
            var jsc = _b.EmitJump(jmp);          // pops one cur
            _b.Emit(Opcode.Pop);                 // [base, key]
            EmitExpression(a.Value);             // [base, key, rhs]
            _b.Emit(Opcode.StoreSuperComputed);  // [rhs]
            var jscEnd = _b.EmitJump(Opcode.Jump);
            // Short-circuit path: [base, key, cur] — drop the dup'd base and
            // key from underneath cur via a temp local.
            _b.PatchJump(jsc);
            var stmp = _b.ReserveLocal();
            EmitStoreLocalSlot(stmp);            // [base, key]
            _b.Emit(Opcode.Pop);                 // [base]
            _b.Emit(Opcode.Pop);                 // []
            EmitLoadLocalSlot(stmp);             // [cur]
            _b.PatchJump(jscEnd);                // merge: [rhs] or [cur]
            return;
        }

        if (a.Target is MemberExpression me)
        {
            // Private-name logical assignment (this.#x &&= / ||= / ??= …).
            // Same shape as the plain non-computed member path below, but the
            // read/write route through PrivateGet/PrivateSet on a dup'd receiver.
            if (!me.Computed && me.Property is PrivateNameExpression ppne)
            {
                var pmangled = ResolvePrivateName(ppne.Name, ppne.Start);
                var pmIdx = _b.AddConstant(pmangled);
                EmitExpression(me.Object);          // [obj]
                _b.Emit(Opcode.Dup);                // [obj, obj]
                _b.EmitU16(Opcode.PrivateGet, pmIdx); // [obj, cur]
                _b.Emit(Opcode.Dup);                // [obj, cur, cur]
                var jp = _b.EmitJump(jmp);          // pops one cur
                // Assign path: [obj, cur]. Drop cur, eval RHS, PrivateSet
                // (PrivateSet pops obj,rhs and RE-PUSHES rhs).
                _b.Emit(Opcode.Pop);                // [obj]
                EmitNamedEvaluation(a.Value, "#" + ppne.Name); // [obj, rhs]
                _b.EmitU16(Opcode.PrivateSet, pmIdx); // [rhs]
                var jpEnd = _b.EmitJump(Opcode.Jump);
                // Short-circuit path: [obj, cur]; drop the dup'd base from
                // underneath, leaving cur. Reorder via a temp local.
                _b.PatchJump(jp);                   // [obj, cur]
                var ptmp = _b.ReserveLocal();
                EmitStoreLocalSlot(ptmp);           // [obj]
                _b.Emit(Opcode.Pop);                // []
                EmitLoadLocalSlot(ptmp);            // [cur]
                _b.PatchJump(jpEnd);                // merge: [rhs] or [cur]
                return;
            }

            if (me.Computed)
            {
                // Evaluate base AND key exactly once, then keep both for a
                // possible store via Dup2 (same once-eval pattern as the
                // computed member-update lowering in EmitUpdate).
                EmitExpression(me.Object);          // [obj]
                EmitExpression(me.Property);        // [obj, key]
                _b.Emit(Opcode.ResolveComputedKey); // [obj, key]
                _b.Emit(Opcode.Dup2);               // [obj, key, obj, key]
                _b.Emit(Opcode.LoadComputed);       // [obj, key, cur]
                _b.Emit(Opcode.Dup);                // [obj, key, cur, cur]
                var j = _b.EmitJump(jmp);           // pops one cur
                // Assign path: [obj, key, cur]. Drop cur, eval RHS, store
                // (StoreComputed pops obj,key,rhs and RE-PUSHES rhs).
                _b.Emit(Opcode.Pop);                // [obj, key]
                EmitExpression(a.Value);            // [obj, key, rhs]
                if (IsAnonymousFunctionDefinition(a.Value))
                {
                    _b.Emit(Opcode.SetFunctionNameComputed); // [obj, key, rhs]
                }

                _b.Emit(Opcode.StoreComputed);      // [rhs]
                var jEnd = _b.EmitJump(Opcode.Jump);
                // Short-circuit path: stack is [obj, key, cur]; discard the
                // dup'd base + key, leaving cur as the result.
                _b.PatchJump(j);                    // [obj, key, cur]
                // Remove obj and key from underneath cur. We have no swap-N
                // opcode, so reorder via a temp local.
                var tmp = _b.ReserveLocal();
                EmitStoreLocalSlot(tmp);            // [obj, key]
                _b.Emit(Opcode.Pop);                // [obj]
                _b.Emit(Opcode.Pop);                // []
                EmitLoadLocalSlot(tmp);             // [cur]
                _b.PatchJump(jEnd);                 // merge: [rhs] or [cur]
                return;
            }
            else
            {
                var propName = ((Identifier)me.Property).Name;
                var nameIdx = _b.AddConstant(propName);
                EmitExpression(me.Object);          // [obj]
                _b.Emit(Opcode.Dup);                // [obj, obj]
                _b.EmitProperty(Opcode.LoadProperty, nameIdx); // [obj, cur]
                _b.Emit(Opcode.Dup);                // [obj, cur, cur]
                var j = _b.EmitJump(jmp);           // pops one cur
                // Assign path: [obj, cur]. Drop cur, eval RHS, store
                // (StoreProperty pops obj,rhs and RE-PUSHES rhs).
                _b.Emit(Opcode.Pop);                // [obj]
                EmitNamedEvaluation(a.Value, propName); // [obj, rhs]
                _b.EmitProperty(Opcode.StoreProperty, nameIdx); // [rhs]
                var jEnd = _b.EmitJump(Opcode.Jump);
                // Short-circuit path: stack is [obj, cur]; drop the dup'd base
                // from underneath, leaving cur. Use a temp to reorder.
                _b.PatchJump(j);                    // [obj, cur]
                var tmp = _b.ReserveLocal();
                EmitStoreLocalSlot(tmp);            // [obj]
                _b.Emit(Opcode.Pop);                // []
                EmitLoadLocalSlot(tmp);             // [cur]
                _b.PatchJump(jEnd);                 // merge: [rhs] or [cur]
                return;
            }
        }

        throw new Parse.JsParseException($"invalid logical-assignment target '{a.Target.GetType().Name}'", a.Start);
    }

    /// <summary>wp:M3-23 — record the AST node's source position against the
    /// NEXT opcode the builder will emit, so runtime throws from that opcode
    /// can report <c>(at line:col)</c>. Cheap: only called at the small set of
    /// throw-prone emit sites (calls / new / member loads).</summary>
    private void RecordPos(AstNode node)
        => _b.RecordPosition(node.Start.Line, node.Start.Column);

    // §13.3 OptionalChain — jump patches collected by every optional link of
    // the chain currently being compiled. The chain ROOT (the outermost
    // member/call node) creates the list and patches every jump to the
    // instruction right after the whole chain, so `a?.b.c` yields undefined
    // without reading `.c` when `a` is nullish. Null when no chain is active;
    // independent sub-chains (computed keys, call arguments) suspend it via
    // EmitNonChainSubexpression so they root themselves.
    private List<int>? _chainExitJumps;

    /// <summary>Does this member/call chain contain an optional (<c>?.</c>)
    /// link? Walks down member objects / call callees. A parenthesized
    /// sub-expression terminates the chain per §13.3 — but only when it is a
    /// LINK; parentheses around the whole chain don't change its root.</summary>
    private static bool HasOptionalLink(Expression e)
    {
        var first = true;
        while (true)
        {
            if (!first && e.IsParenthesized)
            {
                return false;
            }

            first = false;
            switch (e)
            {
                case MemberExpression me:
                    if (me.Optional)
                    {
                        return true;
                    }

                    e = me.Object;
                    break;
                case CallExpression ce:
                    if (ce.Optional)
                    {
                        return true;
                    }

                    e = ce.Callee;
                    break;
                default:
                    return false;
            }
        }
    }

    /// <summary>Emit an expression that is NOT a link of the active optional
    /// chain (a computed key or a call argument): the chain context is
    /// suspended so an optional chain inside it short-circuits to its own
    /// boundary, not the enclosing chain's exit.</summary>
    private void EmitNonChainSubexpression(Expression e)
    {
        var saved = _chainExitJumps;
        _chainExitJumps = null;
        try { EmitExpression(e); }
        finally { _chainExitJumps = saved; }
    }

    /// <summary>Route one optional link's "yield undefined" jump: into the
    /// active chain context (the root patches it past the whole chain), or
    /// patched locally when no chain is active (defensive fallback).</summary>
    private void RouteChainExitJump(int jump)
    {
        if (_chainExitJumps is not null)
        {
            _chainExitJumps.Add(jump);
        }
        else
        {
            _b.PatchJump(jump);
        }
    }

    private void EmitMemberLoad(MemberExpression m)
    {
        var rootsChain = _chainExitJumps is null && HasOptionalLink(m);
        if (rootsChain)
        {
            _chainExitJumps = new List<int>();
        }

        try
        {
            EmitMemberLoadCore(m);
        }
        finally
        {
            if (rootsChain)
            {
                foreach (var j in NodeLists.Each(_chainExitJumps!))
                {
                    _b.PatchJump(j);
                }

                _chainExitJumps = null;
            }
        }
    }

    private void EmitMemberLoadCore(MemberExpression m)
    {
        if (m is { Computed: false, Optional: false, Object: Identifier { Name: "arguments" }, Property: Identifier { Name: "length" } }
            && _withDepth == 0 && TryResolveLocal("arguments", out var slot) && _b.TryEmitArgumentsLength(slot))
        {
            return;
        }

        // Private name: obj.#name (and the optional form obj?.#name).
        if (!m.Computed && m.Property is PrivateNameExpression pne)
        {
            var mangled = ResolvePrivateName(pne.Name, pne.Start);
            EmitExpression(m.Object);                 // [obj]
            if (m.Optional)
            {
                // §13.3 OptionalChain — a nullish base short-circuits the chain
                // to `undefined` without performing the private brand check.
                _b.Emit(Opcode.Dup);                  // [obj, obj]
                var notNullish = _b.EmitJump(Opcode.JumpIfNotNullish); // pops one
                // base is nullish: drop it and yield undefined.
                _b.Emit(Opcode.Pop);                  // []
                _b.Emit(Opcode.LoadUndefined);        // [undefined]
                RouteChainExitJump(_b.EmitJump(Opcode.Jump));
                _b.PatchJump(notNullish);             // [obj]
                RecordPos(m);
                _b.EmitU16(Opcode.PrivateGet, _b.AddConstant(mangled)); // [value]
                return;
            }
            RecordPos(m);
            _b.EmitU16(Opcode.PrivateGet, _b.AddConstant(mangled));
            return;
        }
        EmitExpression(m.Object);
        if (m.Optional)
        {
            _b.Emit(Opcode.Dup);                  // [obj, obj]
            var notNullish = _b.EmitJump(Opcode.JumpIfNotNullish); // pops one
            _b.Emit(Opcode.Pop);                  // []
            _b.Emit(Opcode.LoadUndefined);        // [undefined]
            RouteChainExitJump(_b.EmitJump(Opcode.Jump));
            _b.PatchJump(notNullish);             // [obj]
            if (m.Computed)
            {
                EmitNonChainSubexpression(m.Property);
                RecordPos(m);
                _b.Emit(Opcode.LoadComputed);
            }
            else
            {
                var optionalName = ((Identifier)m.Property).Name;
                RecordPos(m);
                _b.EmitProperty(Opcode.LoadProperty, _b.AddConstant(optionalName));
            }
            return;
        }
        if (m.Computed)
        {
            EmitNonChainSubexpression(m.Property);
            RecordPos(m);
            _b.Emit(Opcode.LoadComputed);
        }
        else
        {
            var name = ((Identifier)m.Property).Name;
            RecordPos(m);
            _b.EmitProperty(Opcode.LoadProperty, _b.AddConstant(name));
        }
    }

    private void EmitCall(CallExpression call)
    {
        var rootsChain = _chainExitJumps is null && HasOptionalLink(call);
        if (rootsChain)
        {
            _chainExitJumps = new List<int>();
        }

        try
        {
            EmitCallCore(call);
        }
        finally
        {
            if (rootsChain)
            {
                foreach (var j in NodeLists.Each(_chainExitJumps!))
                {
                    _b.PatchJump(j);
                }

                _chainExitJumps = null;
            }
        }
    }

    /// <summary>Most arguments that <see cref="Opcode.Call"/>,
    /// <see cref="Opcode.CallMethod"/> and <see cref="Opcode.New"/> take from
    /// the stack: their count operand is one byte.</summary>
    private const int MaxDirectArguments = 255;

    private void EmitCallCore(CallExpression call)
    {
        var hasSpread = false;
        foreach (var arg in NodeLists.Each(call.Arguments))
        {
            if (arg is SpreadElement) { hasSpread = true; break; }
        }

        // A call opcode holds its argument count in one byte. A call with more
        // arguments passes them as an array, as a call with a spread does.
        var argsAsArray = hasSpread || call.Arguments.Count > MaxDirectArguments;

        // super.method(args) — must bind this=current this.
        if (call.Callee is SuperPropertyExpression sp)
        {
            // Push this for receiver, then the resolved super method. Inside
            // an arrow, `this` is the enclosing function's lexical binding.
            EmitExpression(new ThisExpression(sp.Start, sp.End));                    // [this]
            if (sp.Computed)
            {
                // wp:M3-04h — super[expr](args): evaluate the key and resolve via
                // LoadSuperComputed, leaving [this, fn] for the method dispatch.
                EmitSuperBaseAndKey(sp.Property);
                _b.Emit(Opcode.LoadSuperComputed);                                      // [this, fn]
            }
            else
            {
                var name = ((Identifier)sp.Property).Name;
                _b.EmitU16(Opcode.LoadSuperProperty, _b.AddConstant(name));             // [this, fn]
            }
            if (argsAsArray)
            {
                EmitArgsAsArray(call.Arguments);
                RecordPos(call);
                _b.Emit(ApplyOpcode(call, method: true));
                return;
            }
            foreach (var arg in NodeLists.Each(call.Arguments))
            {
                EmitExpression(arg);
            }

            RecordPos(call);
            _b.Emit(CallOpcode(call, method: true), (byte)call.Arguments.Count);
            return;
        }

        // Method call form: obj.method() or obj[key]() must bind
        // this=obj inside the callee. Emit obj once, Dup it, load the
        // property, then args, then CallMethod which consumes
        // [receiver, callee, args...]. For plain calls, emit the callee
        // alone and route through Call (this=Undefined).
        if (call.Callee is MemberExpression me)
        {
            // Parentheses end the callee's chain before argument evaluation,
            // but preserve the method receiver when the chain does not exit.
            var savedChain = _chainExitJumps;
            var rootsCalleeChain = me.IsParenthesized && HasOptionalLink(me);
            if (rootsCalleeChain)
            {
                _chainExitJumps = new List<int>();
            }

            EmitExpression(me.Object);          // [obj]

            // §13.3 OptionalChain — `base?.method(args)`. A nullish base
            // short-circuits the WHOLE call to undefined: the property is not
            // loaded and the arguments are not evaluated. Without this the
            // method-call fast-path loaded `.method` off the nullish base
            // (undefined) and then issued CallMethod, throwing "not a function"
            // — e.g. Angular's `e.features?.forEach(...)`.
            if (me.Optional)
            {
                _b.Emit(Opcode.Dup);                                   // [obj, obj]
                var notNullish = _b.EmitJump(Opcode.JumpIfNotNullish); // pops one → [obj]
                _b.Emit(Opcode.Pop);                                   // [] (nullish base)
                _b.Emit(Opcode.LoadUndefined);                         // [undefined]
                RouteChainExitJump(_b.EmitJump(Opcode.Jump));          // skip the chain
                _b.PatchJump(notNullish);                              // [obj] (proceed)
            }

            _b.Emit(Opcode.Dup);                // [obj, obj]
            if (me.Computed)
            {
                EmitNonChainSubexpression(me.Property); // [obj, obj, key]
                RecordPos(me);
                _b.Emit(Opcode.LoadComputed);   // [obj, fn]
            }
            else if (me.Property is PrivateNameExpression pne)
            {
                var mangled = ResolvePrivateName(pne.Name, pne.Start);
                RecordPos(me);
                _b.EmitU16(Opcode.PrivateGet, _b.AddConstant(mangled));  // [obj, fn]
            }
            else
            {
                var nameIdx = _b.AddConstant(((Identifier)me.Property).Name);
                RecordPos(me);
                _b.EmitProperty(Opcode.LoadProperty, nameIdx);  // [obj, fn]
            }

            if (rootsCalleeChain)
            {
                var done = _b.EmitJump(Opcode.Jump);
                foreach (var jump in NodeLists.Each(_chainExitJumps!))
                {
                    _b.PatchJump(jump);
                }

                // A chain exit left one undefined; calls need receiver + callee.
                _b.Emit(Opcode.LoadUndefined);
                _b.PatchJump(done);
                _chainExitJumps = savedChain;
            }

            // §13.3 OptionalChain — `obj.method?.(args)`. The CALL is optional: a
            // nullish *method* short-circuits the whole call to undefined. `this`
            // still binds to obj when the method IS present (the method-call form
            // is preserved). This is distinct from me.Optional above, where a
            // nullish *base* short-circuits before the property is even loaded.
            if (call.Optional)
            {
                _b.Emit(Opcode.Dup);                                     // [obj, fn, fn]
                var fnNotNullish = _b.EmitJump(Opcode.JumpIfNotNullish); // pops one → [obj, fn]
                _b.Emit(Opcode.Pop);                                     // [obj]
                _b.Emit(Opcode.Pop);                                     // []
                _b.Emit(Opcode.LoadUndefined);                           // [undefined]
                RouteChainExitJump(_b.EmitJump(Opcode.Jump));            // skip the chain
                _b.PatchJump(fnNotNullish);                              // [obj, fn] (proceed)
            }

            if (argsAsArray)
            {
                // Build args array first, then apply.
                EmitArgsAsArray(call.Arguments);
                RecordPos(call);
                _b.Emit(ApplyOpcode(call, method: true));
                return;
            }
            foreach (var arg in NodeLists.Each(call.Arguments))
            {
                EmitNonChainSubexpression(arg);
            }

            RecordPos(call);
            _b.Emit(CallOpcode(call, method: true), (byte)call.Arguments.Count);
            return;
        }

        // §14.11 / §9.1.1.2 — a bare-identifier call inside a `with` may resolve
        // through an object Environment Record. When it does, the call's `this`
        // binding is that binding object (WithBaseObject), not undefined. Emit a
        // method-style receiver: WithLoadMethodOrMiss pushes [withObj, fn] on a
        // hit (and jumps past the fallback); on a miss the fallback pushes
        // [undefined, fn], so CallMethod with an undefined receiver behaves like
        // a plain Call.
        if (!call.Optional && call.Callee is Identifier calleeId && ShouldRouteWith(calleeId.Name)
            && !IsDirectEvalCallee(call.Callee, out _))
        {
            EmitWithGuarded(Opcode.WithLoadMethodOrMiss, calleeId.Name, () =>
            {
                _b.Emit(Opcode.LoadUndefined);   // [undefined]
                EmitIdLoadStatic(calleeId.Name); // [undefined, fn]
            });
            if (argsAsArray)
            {
                EmitArgsAsArray(call.Arguments);
                RecordPos(call);
                _b.Emit(ApplyOpcode(call, method: true));
                return;
            }
            foreach (var arg in NodeLists.Each(call.Arguments))
            {
                EmitNonChainSubexpression(arg);
            }

            RecordPos(call);
            _b.Emit(CallOpcode(call, method: true), (byte)call.Arguments.Count);
            return;
        }

        // §13.3.6.1 — the call is a direct eval candidate however `eval`
        // resolves; the VM checks that the value is the intrinsic.
        if (!call.Optional && IsDirectEvalCallee(call.Callee, out var directEvalId))
        {
            // wp:M3-72 — snapshot the calling function's variable environment so
            // the VM can build the caller scope the eval'd code reads/writes and
            // run the §19.2.1.3 EvalDeclarationInstantiation early-error checks.
            CaptureEnclosingBindingsForEval();
            var descIdx = _b.AddConstant(BuildEvalScopeDescriptor());
            // wp:M3-73 — this chunk lexically contains a direct eval, so a
            // non-strict frame built from it eagerly allocates a var store at
            // entry: var/function bindings the eval injects into this function's
            // variable environment are then visible to the rest of the frame AND
            // to closures it creates (which snapshot the store at creation).
            _b.HasDirectEval = true;
            var tail = _tailCalls is not null && _tailCalls.Contains(call);
            // §9.1.1.2 WithBaseObject — the receiver of a fallback call.
            if (ShouldRouteWith(directEvalId))
            {
                EmitWithGuarded(Opcode.WithLoadMethodOrMiss, directEvalId, () =>
                {
                    _b.Emit(Opcode.LoadUndefined);
                    EmitIdLoadStatic(directEvalId);
                });                                       // [receiver, callee]
            }
            else
            {
                _b.Emit(Opcode.LoadUndefined);
                EmitExpression(call.Callee);              // [receiver, callee]
            }
            if (argsAsArray)
            {
                EmitArgsAsArray(call.Arguments);          // [callee, args]
                RecordPos(call);
                _b.EmitU16(tail ? Opcode.TailDirectEvalApply : Opcode.DirectEvalApply, descIdx);
                return;
            }

            foreach (var arg in NodeLists.Each(call.Arguments))
            {
                EmitNonChainSubexpression(arg);
            }

            RecordPos(call);
            _b.EmitU16(tail ? Opcode.TailDirectEval : Opcode.DirectEval, descIdx);
            _b.EmitU8Raw(call.Arguments.Count);
            return;
        }

        EmitExpression(call.Callee);

        // §13.3 OptionalChain — `callee?.(args)`. A nullish callee short-circuits
        // to undefined without evaluating the arguments. (A non-nullish callee
        // that isn't callable still throws "not a function", per spec.)
        if (call.Optional)
        {
            _b.Emit(Opcode.Dup);                                   // [callee, callee]
            var notNullish = _b.EmitJump(Opcode.JumpIfNotNullish); // pops one → [callee]
            _b.Emit(Opcode.Pop);                                   // [] (nullish callee)
            _b.Emit(Opcode.LoadUndefined);                         // [undefined]
            RouteChainExitJump(_b.EmitJump(Opcode.Jump));          // skip the chain
            _b.PatchJump(notNullish);                              // [callee] (proceed)
        }

        if (argsAsArray)
        {
            EmitArgsAsArray(call.Arguments);
            RecordPos(call);
            _b.Emit(ApplyOpcode(call, method: false));
            return;
        }
        foreach (var arg in NodeLists.Each(call.Arguments))
        {
            EmitNonChainSubexpression(arg);
        }

        RecordPos(call);
        _b.Emit(CallOpcode(call, method: false), (byte)call.Arguments.Count);
    }

    /// <summary>wp:M3-71 — is <paramref name="callee"/> a bare <c>eval</c>
    /// IdentifierReference (the only syntactic shape that can be a direct
    /// eval)? The binding it resolves to does not matter; the VM checks the
    /// value.</summary>
    private static bool IsDirectEvalCallee(Expression callee, out string name)
    {
        if (callee is Identifier { Name: "eval" } id)
        {
            name = id.Name;
            return true;
        }
        name = string.Empty;
        return false;
    }

    /// <summary>§19.2.1.1 — a direct eval sees every binding of the enclosing
    /// functions, not only the ones this function already captured. Capture
    /// each visible enclosing binding as an upvalue, innermost first, so
    /// <see cref="BuildEvalScopeDescriptor"/> lists it. A binding that is not
    /// in a cell cannot be shared; <see cref="_nestedEvalSeesAll"/> makes the
    /// enclosing functions box them.</summary>
    private void CaptureEnclosingBindingsForEval()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var c = LiveParent; c is not null; c = c.LiveParent)
        {
            for (var i = c._scopes.Count - 1; i >= 0; i--)
            {
                foreach (var (name, slot) in c._scopes[i])
                {
                    if (seen.Add(name) && c._b.IsCaptured(slot) && !TryResolveLocal(name, out _))
                    {
                        TryResolveUpvalue(name, out _);
                    }
                }
            }

            foreach (var name in NodeLists.Each(c._upvalueByName.Keys.ToArray()))
            {
                if (seen.Add(name) && !TryResolveLocal(name, out _))
                {
                    TryResolveUpvalue(name, out _);
                }
            }
        }
    }

    /// <summary>wp:M3-72 — snapshot the calling function's currently-visible
    /// bindings (this function's open lexical scopes' locals, plus any names it
    /// has captured as upvalues from enclosing functions) into an
    /// <see cref="EvalScopeDescriptor"/>. The VM pairs each binding with the live
    /// frame storage at run time to build the EvalScope a direct eval reads.
    /// Innermost scope first so name shadowing resolves correctly.</summary>
    private EvalScopeDescriptor BuildEvalScopeDescriptor()
    {
        var bindings = new List<EvalScopeDescriptor.Binding>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Annex B §B.3.2.3 checks every environment between the eval and the
        // variable environment, so an exempt inner binding (a catch parameter)
        // does not hide a blocking outer one of the same name.
        var blocking = new HashSet<string>(StringComparer.Ordinal);
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            foreach (var kv in _scopes[i])
            {
                var blocks = i > 0
                    ? !_catchParamSlots.Contains(kv.Value)
                    : _lexicalScopes[0].Contains(kv.Key) && !_parameterNames.Contains(kv.Key)
                        && !_fnSelfNames.Contains(kv.Key);
                if (blocks)
                {
                    blocking.Add(kv.Key);
                }
            }
        }

        // This function's own locals, innermost scope outward.
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            foreach (var kv in _scopes[i])
            {
                if (!seen.Add(kv.Key))
                {
                    continue;
                }

                var slot = kv.Value;
                var captured = _b.IsCaptured(slot);
                var lexical = _lexicalScopes[i].Contains(kv.Key);
                bindings.Add(new EvalScopeDescriptor.Binding(
                    kv.Key,
                    captured ? EvalScopeDescriptor.Kind.LocalCell : EvalScopeDescriptor.Kind.LocalSlot,
                    slot, lexical, IsConstLocal(kv.Key))
                {
                    IsFnSelfName = i == 0 && _fnSelfNames.Contains(kv.Key),
                    FunctionDepth = _b.FunctionDepth,
                    InCallerBlockScope = blocking.Contains(kv.Key),
                    IsCatchParameter = i > 0 && _catchParamSlots.Contains(slot) && !_scopes[0].ContainsKey(kv.Key),
                });
            }
        }
        // Names already captured from enclosing scopes (upvalues) — these live as
        // Cells in this frame's upvalue table.
        foreach (var kv in _upvalueByName)
        {
            if (!seen.Add(kv.Key))
            {
                continue;
            }

            bindings.Add(new EvalScopeDescriptor.Binding(
                kv.Key, EvalScopeDescriptor.Kind.Upvalue, kv.Value,
                IsLexicalUpvalue(kv.Value), IsImmutableUpvalue(kv.Value))
            {
                IsFnSelfName = EnclosingBindsFnSelfName(kv.Key),
                FunctionDepth = DeclaringFunctionDepth(kv.Key),
                InCallerBlockScope = false,
            });
        }
        // A root compiler is script or module code, unless it compiles direct
        // eval code, which runs in its caller's context.
        return new EvalScopeDescriptor(bindings)
        {
            InFunctionCode = IsInFunctionCode(),
            IsEvalCode = _enclosure is null && _callerScopeNames is not null,
            PrivateNameScope = FlattenPrivateScopes(),
        };
    }

    /// <summary>Materialise a possibly-spread argument list as a dense
    /// JsArray on the stack. Used by the CallApply / NewApply opcodes when
    /// at least one argument is a spread.</summary>
    private void EmitArgsAsArray(IReadOnlyList<Expression> args)
    {
        // Arguments are independent expressions, never links of an enclosing
        // optional chain — suspend any active chain context for the duration.
        var savedChain = _chainExitJumps;
        _chainExitJumps = null;
        try { EmitArgsAsArrayCore(args); }
        finally { _chainExitJumps = savedChain; }
    }

    private void EmitArgsAsArrayCore(IReadOnlyList<Expression> args)
    {
        if (args is [SpreadElement only])
        {
            EmitExpression(only.Argument);
            _b.Emit(Opcode.PrepareSpreadArgs);
            return;
        }

        // §13.3.8.1 ArgumentListEvaluation builds a List, so each argument is
        // created in the array, never assigned to it.
        _b.Emit(Opcode.NewArray);
        foreach (var arg in NodeLists.Each(args))
        {
            if (arg is SpreadElement sp)
            {
                EmitExpression(sp.Argument);    // [arr, iterable]
                _b.Emit(Opcode.SpreadIterable); // [arr]
            }
            else
            {
                EmitExpression(arg);            // [arr, value]
                _b.Emit(Opcode.ArrayAppend);    // [arr]
            }
        }
    }

    private void EmitFunctionExpression(FunctionExpression fe, bool isArrow = false)
    {
        var scope = DescribeScopeFor(fe.Params, fe.Body, isArrow);
        var code = CodeFor(new DeferredExpression(scope, fe, isArrow), fe, fe.Params, fe.Body);
        // Per ES2024 §15.2 NamedEvaluation, anonymous FunctionExpression
        // produces `name === ""` (not "<anonymous>"); B2-2's Function intrinsic
        // surfaces this through the new-instance `name` slot.
        EmitFunctionConstructor(fe.Name?.Name ?? "", code, CountSimpleParams(fe.Params), SourcesOf(scope),
            ResolveFunctionKind(fe.Async, fe.Generator), fe.SourceText, isMethod: fe.IsMethod || isArrow);
    }

    /// <summary>Emit the parameters and body of a function expression or arrow
    /// into this compiler, which compiles nothing else. The caller has set
    /// strictness, <see cref="ChunkBuilder.IsArrow"/> and the enclosing
    /// <c>with</c> depth.</summary>
    private void EmitFunctionExpressionBody(FunctionExpression fe, bool isArrow)
    {
        var body = StatementsOf(fe.Body);
        RunCaptureAnalysisForFunction(fe.Params, body);
        // §15.2.5 — only a named function *expression* has a self-name binding;
        // a method definition (§15.4.4 DefineMethod) and an arrow have none.
        var selfName = !isArrow && !fe.IsMethod ? fe.Name?.Name : null;
        // wp:M3-81 — only a NON-arrow function's parameter default region is an
        // initializer context for the eval ContainsArguments rule; an arrow's own
        // parameter list is not (arrows have no own `arguments` binding).
        BindFunctionParameters(fe.Params, markInitializer: !isArrow,
            selfName: selfName is not null && !IsSelfNameRedeclared(selfName, fe.Params, body)
                ? selfName : null, derivedConstructor: false);
        SeparateBodyVarsFromParameters(fe.Params, body);
        // Pre-allocate captured vars as cell slots
        // BEFORE hoisting, so a hoisted inner function that writes an outer var
        // resolves it to the parent's cell slot rather than LoadGlobal/Store-
        // Global. Mirrors EmitProgram and the class-method body paths.
        PreallocateCapturedVarBindings(body);
        HoistVarDeclarations(body);
        // TDZ — instantiate top-level let/const of the body before compiling
        // hoisted function bodies, so those bodies capture same-scope class and
        // let/const names instead of resolving outer/global bindings.
        HoistLexicalDeclarations(body);
        // Function declarations nested in a function *expression* / arrow body
        // are function-scoped and hoisted to the top of the body (§14.1.18),
        // exactly as in EmitFunctionBody for function declarations. Without this
        // an inner `function f(){…}` inside an IIFE/expression is never bound, so
        // references to it compile to (undefined) globals — breaking all
        // IIFE/webpack/bundler code.
        HoistFunctionDeclarations(body);
        // Annex B §B.3.3.1 — sloppy bodies var-hoist block-level function names.
        HoistAnnexBBlockFunctions(body, fe.Params, hasArgumentsObject: !isArrow);
        // wp:M3-20 — arrows have no own `arguments` (they inherit lexically),
        // so only ordinary function expressions synthesize one.
        if (!isArrow)
        {
            MaybeBindArguments(fe.Params, body);
        }
        // wp:M3-21 — §15.2.5. A NON-arrow named function *expression* binds its
        // own name inside the body to the function instance (for recursion /
        // self-reference). When no param, var, function or lexical declaration
        // of the body reuses the name, BindFunctionParameters already bound it,
        // before any default or hoisted function body was compiled. Otherwise
        // run AFTER params + var/function bindings, so the body's binding
        // shadows it (§10.2.11) and this call does nothing.
        if (selfName is not null)
        {
            MaybeBindSelfName(selfName);
        }
        // §10.2.1.1 — arrows have no own `this` binding; only an ordinary
        // function expression boxes `this` for a nested arrow that reads it.
        if (!isArrow)
        {
            MaybeBindLexicalThis();
        }
        // §10.2.1.3 — synchronous parameter-binding prologue boundary for
        // generator / async (incl. async-arrow) bodies; see EmitFunctionBody.
        EmitPrologueEndIfSuspendable(fe.Async, fe.Generator);
        _currentIsAsyncGenerator = fe.Async && fe.Generator;
        _tailCallsAllowed = !fe.Async && !fe.Generator;
        foreach (var s in NodeLists.Each(body))
        {
            EmitStatement(s);
        }

        _b.Emit(Opcode.ReturnUndefined);
    }

    /// <summary>§15.10.2 HasCallInTailPosition — record the calls whose value
    /// <paramref name="e"/>, a strict <c>return</c> operand, returns
    /// unchanged.</summary>
    private void MarkTailCalls(Expression e)
    {
        switch (e)
        {
            case CallExpression or TaggedTemplateExpression:
                (_tailCalls ??= new HashSet<Expression>(ReferenceEqualityComparer.Instance)).Add(e);
                return;
            case ConditionalExpression c:
                MarkTailCalls(c.Consequent);
                MarkTailCalls(c.Alternate);
                return;
            case LogicalExpression l:
                MarkTailCalls(l.Right);
                return;
            case SequenceExpression { Expressions.Count: > 0 } seq:
                MarkTailCalls(seq.Expressions[^1]);
                return;
        }
    }

    private Opcode CallOpcode(Expression call, bool method)
        => _tailCalls is not null && _tailCalls.Contains(call)
            ? method ? Opcode.TailCallMethod : Opcode.TailCall
            : method ? Opcode.CallMethod : Opcode.Call;

    private Opcode ApplyOpcode(Expression call, bool method)
        => _tailCalls is not null && _tailCalls.Contains(call)
            ? method ? Opcode.TailCallApplyMethod : Opcode.TailCallApply
            : method ? Opcode.CallApplyMethod : Opcode.CallApply;

    /// <summary>B1b-2c — emit <c>yield expr</c> / <c>yield</c> / <c>yield* iter</c>.
    /// Pushes the value to yield, then emits a Suspend opcode (kind=0).
    /// On resume, the value passed to <c>.next(v)</c> is pushed back.</summary>
    private void EmitYield(YieldExpression yld)
    {
        if (yld.Delegate)
        {
            // yield* iter — push the iterable and hand off to the VM-level
            // YieldDelegate opcode, which implements §27.5.3.2 in full:
            // it forwards the outer generator's next/return/throw into the
            // inner iterator's matching method, exits when the inner says
            // done, and pushes the inner's value as the result of the
            // yield* expression.
            EmitExpression(yld.Argument!);
            _b.Emit(Opcode.YieldDelegate);
            // operand: 1 = async generator (use async iteration protocol,
            // §27.6.3.7), 0 = sync generator (§27.5.3.2).
            _b.EmitU8Raw((byte)(_currentIsAsyncGenerator ? 1 : 0));
            return;
        }

        // Simple yield: push the value to yield (or undefined), then Suspend.
        if (yld.Argument is not null)
        {
            EmitExpression(yld.Argument);
        }
        else
        {
            _b.Emit(Opcode.LoadUndefined);
        }

        _b.Emit(Opcode.Suspend);
        _b.EmitU8Raw(0); // kind = 0 (yield)
        // After resume, stack-top holds the value passed to .next(v); that
        // becomes the result of the yield expression.
    }

    /// <summary>B1b-2c — emit <c>await expr</c>. Pushes the awaited value,
    /// then Suspend with kind=1. On resume, the resolved value is on top
    /// (or a JsThrow propagates if the promise rejected).</summary>
    private void EmitAwait(AwaitExpression aw)
    {
        EmitExpression(aw.Argument);
        _b.Emit(Opcode.Suspend);
        _b.EmitU8Raw(1); // kind = 1 (await)
    }

    /// <summary>B1b-2c — map AST async/generator flags to runtime kind.</summary>
    private static Runtime.JsFunctionKind ResolveFunctionKind(bool isAsync, bool isGenerator)
    {
        if (isAsync && isGenerator)
        {
            return Runtime.JsFunctionKind.AsyncGenerator;
        }

        if (isAsync)
        {
            return Runtime.JsFunctionKind.Async;
        }

        if (isGenerator)
        {
            return Runtime.JsFunctionKind.Generator;
        }

        return Runtime.JsFunctionKind.Normal;
    }

    private void EmitObjectLiteral(ObjectExpression oe)
    {
        _b.Emit(Opcode.NewObject); // [obj]
        foreach (var prop in NodeLists.Each(oe.Properties))
        {
            // Spread: copy enumerable own properties from the source onto obj.
            // The parser tags spreads with a SpreadElement value and an empty
            // sentinel identifier key.
            if (prop.Value is SpreadElement spread)
            {
                _b.Emit(Opcode.Dup);               // [obj, obj]
                EmitExpression(spread.Argument);   // [obj, obj, src]
                _b.Emit(Opcode.SpreadInto);        // [obj]
                continue;
            }
            // wp:M3-26 — accessor (getter/setter) shorthand. The value is the
            // accessor function; emit it then a Define{Getter,Setter} opcode
            // that installs an enumerable accessor descriptor (merging a paired
            // get/set on the same key). Reuses the runtime accessor machinery
            // the class compiler uses via InstallMethodOrAccessor.
            if (prop.Kind is MethodKind.Get or MethodKind.Set)
            {
                // The Define{Getter,Setter}* opcodes pop their inputs ABOVE the
                // object and push the object back, so the stack stays [obj] for
                // the next property — no Dup/Pop bracketing needed here.
                if (prop.Computed)
                {
                    EmitComputedKey(prop.Key);  // [obj, key]
                    _b.Emit(Opcode.ToPropertyKey); // [obj, key]
                    EmitExpression(prop.Value); // [obj, key, fn]
                    // wp:M3-64 — §13.2.5 MakeMethod: object-literal accessors get
                    // a [[HomeObject]] = the object so `super.x` resolves.
                    _b.Emit(Opcode.SetHomeObjectComputed); // [obj, key, fn]
                    _b.Emit(prop.Kind == MethodKind.Get
                        ? Opcode.DefineGetterComputed : Opcode.DefineSetterComputed); // [obj]
                }
                else
                {
                    var accIdx = prop.Key switch
                    {
                        Identifier id => _b.AddConstant(id.Name),
                        StringLiteral sl => _b.AddConstant(sl.Value),
                        NumericLiteral nl =>
                            _b.AddConstant(JsValue.ToStringValue(JsValue.Number(nl.Value))),
                        _ => throw new NotSupportedException(
                            $"accessor key kind '{prop.Key.GetType().Name}'"),
                    };
                    EmitExpression(prop.Value); // [obj, fn]
                    // wp:M3-64 — stamp [[HomeObject]] for the accessor.
                    _b.Emit(Opcode.SetHomeObject); // [obj, fn]
                    _b.EmitU16(prop.Kind == MethodKind.Get
                        ? Opcode.DefineGetter : Opcode.DefineSetter, accIdx); // [obj]
                }
                continue;
            }
            // wp:M3-26 — data property via CreateDataPropertyOrThrow (§13.2.5.5):
            // the DefineData* opcodes consume [obj, (key,) value] and push obj
            // back, defining a fresh own data property that OVERRIDES any prior
            // accessor on the key (so `{ get x(){…}, x: v }` ends as data `v`).
            if (prop.Computed)
            {
                EmitComputedKey(prop.Key);           // [obj, key]
                _b.Emit(Opcode.ToPropertyKey);       // [obj, key]
                EmitNamedEvaluationByKey(prop.Value); // [obj, key, value]
                if (IsAnonymousFunctionDefinition(prop.Value))
                {
                    _b.Emit(Opcode.SetFunctionNameComputed); // [obj, key, value]
                }
                // wp:M3-64 — §13.2.5 MakeMethod: a concise method (`{ [k]() {} }`)
                // gets a [[HomeObject]] = the object so `super.x` resolves; a plain
                // data property (`{ [k]: fn }`) does NOT.
                if (prop.IsMethod)
                {
                    _b.Emit(Opcode.SetHomeObjectComputed); // [obj, key, value]
                }

                _b.Emit(Opcode.DefineDataComputed);  // [obj]
            }
            else
            {
                var propName = prop.Key switch
                {
                    Identifier id => id.Name,
                    StringLiteral sl => sl.Value,
                    NumericLiteral nl => JsValue.ToStringValue(JsValue.Number(nl.Value)),
                    _ => throw new NotSupportedException(
                        $"object key kind '{prop.Key.GetType().Name}'"),
                };
                if (IsObjectLiteralProtoSetter(prop, propName))
                {
                    EmitExpression(prop.Value);          // [obj, value]
                    _b.Emit(Opcode.SetObjectPrototype);  // [obj]
                    continue;
                }
                var nameIdx = _b.AddConstant(propName);
                // §named-evaluation — `{ x: function(){} }` names the function "x".
                EmitNamedEvaluation(prop.Value, propName);       // [obj, value]
                // wp:M3-64 — stamp [[HomeObject]] only for concise methods
                // (`{ foo() {} }`), not data properties (`{ foo: fn }`).
                if (prop.IsMethod)
                {
                    _b.Emit(Opcode.SetHomeObject); // [obj, value]
                }

                _b.EmitProperty(Opcode.DefineDataProperty, nameIdx);  // [obj]
            }
        }
    }

    private static bool IsObjectLiteralProtoSetter(ObjectProperty prop, string propName)
        => propName == "__proto__"
            && !prop.Computed
            && !prop.Shorthand
            && !prop.IsMethod
            && prop.Kind == MethodKind.Method;

    private enum RestExclusionKind { Constant, Local }
    private readonly record struct RestExclusion(RestExclusionKind Kind, string? Name, int Slot);

    private static bool IsPattern(Expression e) => e switch
    {
        ArrayExpression => true,
        ObjectExpression => true,
        BindingPattern => true,
        AssignmentExpression { Op: JsTokenKind.Eq } a => IsPattern(a.Target),
        AssignmentPattern a => IsPattern(a.Target),
        _ => false,
    };

    /// <summary>wp:M3-20 — §10.4.4. If a non-arrow function body references the
    /// identifier <c>arguments</c> without binding it (no param/var named
    /// <c>arguments</c>), reserve a local for it and emit
    /// <see cref="Opcode.MakeArguments"/> so the VM materializes the arguments
    /// object at entry. Must run AFTER <see cref="BindFunctionParameters"/> and
    /// the captured-var pre-allocation so any explicit <c>arguments</c> binding
    /// already occupies the scope (in which case we do nothing — the user's
    /// binding wins, §10.2.11). When a nested arrow captures <c>arguments</c>,
    /// the slot is boxed into a Cell first so the closure shares the object.</summary>
    private void MaybeBindArguments(IReadOnlyList<Expression> parameters, IReadOnlyList<Statement> body)
    {
        // §10.2.11 steps 15-18 — a parameter, function or lexical declaration
        // named `arguments` replaces the object; a `var arguments` does not, and
        // the object becomes that var's initial value.
        if (_argumentsObjectBound || ParamsBindArguments(parameters) || IsLexicalLocal("arguments")
            || body.Any(st => st is FunctionDeclaration { Name.Name: "arguments" }))
        {
            return;
        }

        // §10.2.11 steps 15-18 — the binding exists whenever the code may name
        // it: directly, or through a direct eval.
        if (!CaptureAnalysis.ReferencesFreeName("arguments", parameters, body)
            && !CaptureAnalysis.ReferencesFreeName("eval", parameters, body))
        {
            return;
        }

        if (TryResolveLocal("arguments", out var varSlot))
        {
            EmitArgumentsObject(parameters, varSlot);
            return;
        }

        var slot = _b.ReserveLocal();
        _scopes[^1]["arguments"] = slot;
        if (IsNameCaptured("arguments"))
        {
            // A nested arrow reads `arguments` — back it with a Cell so the
            // closure and this frame observe one shared object.
            _b.MarkCaptured(slot);
            _b.EmitSlot(Opcode.InitCellLocal, slot);
        }

        EmitArgumentsObject(parameters, slot);
    }

    private void EmitArgumentsObject(IReadOnlyList<Expression> parameters, int slot)
    {
        _argumentsObjectBound = true;
        if (_annexBArgumentsPending)
        {
            (_annexBFnVarSlots ??= new Dictionary<string, int>(StringComparer.Ordinal))["arguments"] = slot;
        }

        // wp:M3-80 — §10.4.4.6 CreateMappedArgumentsObject. A non-strict function
        // with a simple parameter list (every formal a plain identifier) gets the
        // MAPPED arguments object: each index is live-linked to its parameter's
        // local slot. Strict mode or any non-simple formal keeps the unmapped form.
        if (!_b.IsStrict && _paramsAreSimple && _paramSlots is { } paramSlots)
        {
            // Last-wins per spec: when a name repeats (allowed in non-strict
            // simple lists), only the final index for that name is mapped.
            var lastIndexOfName = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < parameters.Count; i++)
            {
                lastIndexOfName[((Identifier)parameters[i]).Name] = i;
            }

            _b.EmitU16(Opcode.MakeMappedArguments, slot);
            _b.EmitU16Raw(parameters.Count);
            for (var i = 0; i < parameters.Count; i++)
            {
                var name = ((Identifier)parameters[i]).Name;
                // 0xFFFF marks an unmapped index (shadowed earlier duplicate).
                _b.EmitU16Raw(lastIndexOfName[name] == i ? paramSlots[i] : 0xFFFF);
            }
            return;
        }

        _b.EmitUnmappedArguments(slot, _paramsAreSimple);
    }

    /// <summary>§10.2.1.1 — when a nested arrow reads <c>this</c>, materialize
    /// this (non-arrow) function's <c>this</c> into a captured Cell under the
    /// synthetic <see cref="LexicalThisName"/> binding so the arrow closure
    /// resolves it as an upvalue. Run in the prologue once <c>LoadThis</c> is
    /// valid: before parameter defaults when an arrow in them reads <c>this</c>,
    /// otherwise after parameter binding. For a base/ordinary function the
    /// frame's <c>this</c> is already bound here; a derived constructor binds
    /// <c>this</c> only at <c>super()</c>, so its store is (re)emitted after
    /// <see cref="Opcode.BindThis"/> via <see cref="StoreLexicalThisCell"/>.</summary>
    private void MaybeBindLexicalThis()
    {
        if (!IsNameCaptured(LexicalThisName) || _scopes[^1].ContainsKey(LexicalThisName))
        {
            return;
        }

        var slot = _b.ReserveLocal();
        _scopes[^1][LexicalThisName] = slot;
        _b.MarkCaptured(slot);
        _b.EmitSlot(Opcode.InitCellLocal, slot);
        // Seed the cell with the current `this` (a no-op store of the TDZ-bound
        // value for a derived ctor, which re-stores after super()).
        _b.Emit(Opcode.LoadThis);
        _b.EmitSlot(Opcode.StoreCellLocal, slot);
    }

    /// <summary>Re-store the (now bound) <c>this</c> into the lexical-<c>this</c>
    /// Cell after a derived constructor's <c>super()</c> binds it. No-op when no
    /// nested arrow captured <c>this</c>.</summary>
    private void StoreLexicalThisCell()
    {
        if (!_scopes[^1].TryGetValue(LexicalThisName, out var slot))
        {
            return;
        }

        _b.Emit(Opcode.LoadThis);
        _b.EmitSlot(Opcode.StoreCellLocal, slot);
    }

    /// <summary>wp:M3-21 — §15.2.5 InstantiateOrdinaryFunctionExpression. Bind a
    /// named function <em>expression</em>'s own name inside its body to the
    /// executing function instance, so the body can refer to itself for
    /// recursion / self-reference (e.g. <c>var f = function g(){ return g; }</c>).
    /// Does nothing when the scope already binds the name: a param or body
    /// <c>var</c>/function of the same name shadows the self-name (§10.2.11).
    /// When a nested closure (incl. arrow) captures the name, the slot is boxed
    /// into a Cell first so the closure shares the binding. The VM's
    /// <see cref="Opcode.BindCallee"/> writes <c>currentFunction</c> into the
    /// slot at body entry.</summary>
    private void MaybeBindSelfName(string name)
    {
        // A param / var / function declaration of the same name shadows the
        // self-name — the scope already owns it, so don't synthesize.
        if (_scopes.Any(s => s.ContainsKey(name)))
        {
            return;
        }

        var slot = _b.ReserveLocal();
        _scopes[^1][name] = slot;
        _fnSelfNames.Add(name);
        // Always a Cell: nested closures share it, and an eval var declared
        // over the name is recorded against this cell (§19.2.1.4).
        _b.MarkCaptured(slot);
        _b.EmitSlot(Opcode.InitCellLocal, slot);
        _b.EmitSlot(Opcode.BindCallee, slot);
    }

    /// <summary>Does the function body bind <paramref name="name"/> itself, so
    /// that its binding shadows the function-expression self-name? Over-
    /// approximates: Annex B block functions count even when strict code or a
    /// lexical declaration stops their promotion.</summary>
    private static bool IsSelfNameRedeclared(string name, IReadOnlyList<Expression> parameters,
        IReadOnlyList<Statement> body)
    {
        if (name == "arguments" || CaptureAnalysis.CollectFunctionScopeNames(parameters, body).Contains(name))
        {
            return true;
        }

        var blockFns = new List<string>();
        var lexPath = new List<HashSet<string>>();
        var blocked = new HashSet<FunctionDeclaration>();
        foreach (var s in NodeLists.Each(body))
        {
            CollectAnnexBFnNames(s, blockFns, topLevel: true, lexPath, blocked);
        }

        return blockFns.Contains(name);
    }

    private void BindFunctionParameters(IReadOnlyList<Expression> parameters, bool markInitializer,
        string? selfName, bool derivedConstructor)
    {
        // wp:M3-81 — §sec-performeval-rules-in-initializer: a direct eval inside a
        // (non-arrow) function's parameter default initializer is subject to the
        // ContainsArguments early error. Bracket the parameter-binding prologue so
        // the VM's DirectEval applies the check while a default is being evaluated.
        // Arrows pass markInitializer=false because they have no own `arguments`
        // binding — UNLESS the arrow's own parameter list explicitly binds the name
        // `arguments` (an `arguments` formal parameter), in which case the rule
        // applies just as for an ordinary function with its own arguments binding.
        // Only emit the markers when a default actually exists, to keep the common
        // (no-default) parameter prologue byte-for-byte unchanged.
        var bracket = (markInitializer || ParamsBindArguments(parameters))
            && parameters.Any(HasParamDefault);
        if (bracket)
        {
            _b.Emit(Opcode.EnterInitializer);
        }

        var argSlots = new int[parameters.Count];
        Array.Fill(argSlots, -1);

        // wp:M3-80 — record the per-index parameter slots and whether the list is
        // simple (every formal a plain identifier) so MaybeBindArguments can build
        // the mapped arguments object's parameter map.
        _paramSlots = argSlots;
        _paramsAreSimple = parameters.All(p => p is Identifier);
        var parameterNames = new List<string>();
        foreach (var param in NodeLists.Each(parameters))
        {
            CollectBoundNames(param is SpreadElement spread ? spread.Argument : param, parameterNames);
        }

        _parameterNames.UnionWith(parameterNames);

        // VM argument copying fills local slots 0..argc-1, so reserve every
        // positional parameter slot before declaring destructured binding locals.
        for (var i = 0; i < parameters.Count; i++)
        {
            if (parameters[i] is SpreadElement)
            {
                break;
            }

            argSlots[i] = _b.ReserveLocal();
        }

        // §10.2.11 — when the formals themselves reference `arguments` (a
        // default like `x = arguments[0]`), the arguments object binding is
        // created BEFORE IteratorBindingInitialization runs the defaults, so
        // bind it here — after the positional slots (the VM copies args into
        // slots 0..argc-1, so the arguments slot must not displace them) and
        // before any default evaluates. Skipped for arrows (markInitializer is
        // false — no own binding) and when a formal explicitly binds the name.
        // The later MaybeBindArguments call sees the scope entry and no-ops.
        if (markInitializer && !ParamsBindArguments(parameters)
            && CaptureAnalysis.ReferencesFreeName("arguments", parameters, Array.Empty<Statement>()))
        {
            MaybeBindArguments(parameters, Array.Empty<Statement>());
        }

        // §15.2.5 — the self-name of a named function expression lives in an
        // environment around the parameters, so closures in parameter defaults
        // and hoisted nested functions see it. Bind it after the positional
        // slots and before any default runs.
        if (selfName is not null)
        {
            MaybeBindSelfName(selfName);
        }

        // §10.2.11 — `this` is bound before the formals are evaluated, so an
        // arrow in a parameter default reads this function's `this`. Bind the
        // lexical-this cell here for the same slot-order reason as `arguments`;
        // the later bind call sees the scope entry and no-ops.
        if (markInitializer && CaptureAnalysis.ReferencesThisInNestedArrow(parameters, Array.Empty<Statement>()))
        {
            if (derivedConstructor)
            {
                BindDerivedLexicalThis();
            }
            else
            {
                MaybeBindLexicalThis();
            }
        }

        // §10.2.11 parameter TDZ — when any default exists, every
        // default/pattern parameter's bindings are declared UP FRONT in the
        // uninitialized state, so a default that references itself or a later
        // parameter (`(x = x)`, `(a = b, b)`) reads the sentinel and throws
        // ReferenceError. The binding stores below run in declaration-init
        // mode (like a let initializer) so they perform the one legal write.
        // Plain identifier parameters bind straight to their (already
        // initialized) argument slots and are unaffected.
        var paramTdz = parameters.Any(HasParamDefault);
        if (paramTdz)
        {
            foreach (var param in NodeLists.Each(parameters))
            {
                var target = param is SpreadElement sp ? sp.Argument : param;
                if (target is Identifier)
                {
                    continue;
                }

                DeclarePatternBindings(target, forceBlockLocal: true);
                var names = new List<string>();
                CollectBoundNames(target, names);
                foreach (var n in NodeLists.Each(names))
                {
                    MarkLexical(n);
                    if (_scopes[^1].TryGetValue(n, out var declared))
                    {
                        _b.EmitSlot(IsSlotCaptured(declared)
                            ? Opcode.InitCellLocalTdz : Opcode.DeclareLocalTdz, declared);
                    }
                }
            }
        }

        for (var i = 0; i < parameters.Count; i++)
        {
            var param = parameters[i];
            if (param is SpreadElement spread)
            {
                // §10.2.11 — the rest parameter binds an Array of every argument
                // from this positional index onward. Declare its binding(s),
                // gather args[i..argc) via RestParam, then bind the array to the
                // target (a plain identifier or a destructuring pattern). Rest
                // is always the last parameter, so `i` is the gather start.
                if (!paramTdz || spread.Argument is Identifier)
                {
                    DeclarePatternBindings(spread.Argument);
                }

                _b.EmitU16(Opcode.RestParam, i);
                var prevRest = _inLexicalDeclInit;
                _inLexicalDeclInit = paramTdz || prevRest;
                EmitPatternFromStack(spread.Argument, isDeclaration: true);
                _inLexicalDeclInit = prevRest;
                continue;
            }

            if (param is Identifier id)
            {
                _scopes[^1][id.Name] = argSlots[i];
                // If the parameter is captured by a
                // nested function, promote its argument value into a Cell so
                // writes from the nested function propagate back.
                if (IsNameCaptured(id.Name))
                {
                    _b.MarkCaptured(argSlots[i]);
                    _b.EmitSlot(Opcode.PromoteParamCell, argSlots[i]);
                }
                continue;
            }

            if (!paramTdz)
            {
                DeclarePatternBindings(param);
            }

            var prev = _inLexicalDeclInit;
            _inLexicalDeclInit = paramTdz || prev;
            EmitPatternFromLocal(param, argSlots[i], isDeclaration: true);
            _inLexicalDeclInit = prev;
        }

        if (bracket)
        {
            _b.Emit(Opcode.ExitInitializer);
        }
    }

    /// <summary>§10.2.11 step 28 — a function whose parameter list is not
    /// simple keeps its body vars in their own environment. A body var that
    /// repeats a parameter name, or <c>arguments</c>, gets its own slot that
    /// starts with the parameter's value, so closures in parameter defaults
    /// keep seeing the parameter binding. Run right after
    /// <see cref="BindFunctionParameters"/>, before var hoisting reuses slots.</summary>
    private void SeparateBodyVarsFromParameters(IReadOnlyList<Expression> parameters, IReadOnlyList<Statement> body)
    {
        if (_paramsAreSimple)
        {
            return;
        }

        var paramNames = new List<string>();
        foreach (var p in NodeLists.Each(parameters))
        {
            CollectBoundNames(p is SpreadElement sp ? sp.Argument : p, paramNames);
        }

        if (_argumentsObjectBound)
        {
            paramNames.Add("arguments");
        }

        var bodyNames = CaptureAnalysis.CollectFunctionScopeNames(Array.Empty<Expression>(), body);
        foreach (var name in NodeLists.Each(paramNames))
        {
            if (!bodyNames.Contains(name) || !_scopes[^1].TryGetValue(name, out var paramSlot))
            {
                continue;
            }

            var slot = _b.ReserveLocal();
            if (IsNameCaptured(name))
            {
                _b.MarkCaptured(slot);
                _b.EmitSlot(Opcode.InitCellLocal, slot);
            }

            EmitLoadLocalSlot(paramSlot);
            EmitStoreLocalSlot(slot);
            _scopes[^1][name] = slot;
        }
    }

    /// <summary>wp:M3-81 — does any parameter in <paramref name="parameters"/>
    /// bind an identifier whose name is <c>arguments</c>? Lets an arrow function
    /// whose own parameter list explicitly introduces an <c>arguments</c> binding
    /// (e.g. <c>(p = …, arguments) => {}</c>) still trigger the
    /// eval-inside-initializer ContainsArguments early error — the arrow now HAS
    /// an own <c>arguments</c> binding (in its parameter scope) that a direct eval
    /// declaring <c>arguments</c> in a sibling default would collide with.</summary>
    private static bool ParamsBindArguments(IReadOnlyList<Expression> parameters)
    {
        foreach (var p in NodeLists.Each(parameters))
        {
            if (ParamBindsArguments(p))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ParamBindsArguments(Expression? p)
    {
        Parse.NestingGuard.Ensure(p);
        switch (p)
        {
            case null: return false;
            case Identifier id: return id.Name == "arguments";
            case AssignmentExpression { Op: JsTokenKind.Eq } a: return ParamBindsArguments(a.Target);
            case AssignmentPattern a: return ParamBindsArguments(a.Target);
            case SpreadElement sp: return ParamBindsArguments(sp.Argument);
            case RestElement re: return ParamBindsArguments(re.Argument);
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement b:
                            if (ParamBindsArguments(b.Target))
                            {
                                return true;
                            }

                            break;
                        case ArrayPatternRestElement r:
                            if (ParamBindsArguments(r.Target))
                            {
                                return true;
                            }

                            break;
                    }
                }
                return false;
            case ObjectPattern obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    if (ParamBindsArguments(prop.Target))
                    {
                        return true;
                    }
                }

                return obj.Rest is not null && ParamBindsArguments(obj.Rest.Argument);
            default:
                return false;
        }
    }

    /// <summary>wp:M3-81 — does this formal parameter carry a default initializer,
    /// either directly (<c>x = …</c>) or nested inside a destructuring pattern
    /// (<c>[x = …]</c> / <c>{ x = … }</c> / <c>...[x = …]</c>)? Drives whether the
    /// parameter-binding prologue needs the EnterInitializer/ExitInitializer
    /// markers for the eval-inside-initializer ContainsArguments rule.</summary>
    private static bool HasParamDefault(Expression? p)
    {
        Parse.NestingGuard.Ensure(p);
        switch (p)
        {
            case null:
            case Identifier:
                return false;
            case AssignmentExpression { Op: JsTokenKind.Eq }:
            case AssignmentPattern:
                return true;
            case SpreadElement sp: return HasParamDefault(sp.Argument);
            case RestElement re: return HasParamDefault(re.Argument);
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement b:
                            if (b.Default is not null || HasParamDefault(b.Target))
                            {
                                return true;
                            }

                            break;
                        case ArrayPatternRestElement r:
                            if (HasParamDefault(r.Target))
                            {
                                return true;
                            }

                            break;
                    }
                }
                return false;
            case ObjectPattern obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    if (prop.Default is not null || HasParamDefault(prop.Target))
                    {
                        return true;
                    }
                }

                return obj.Rest is not null && HasParamDefault(obj.Rest.Argument);
            case ArrayExpression aex:
                foreach (var el in NodeLists.Each(aex.Elements))
                {
                    if (HasParamDefault(el))
                    {
                        return true;
                    }
                }

                return false;
            case ObjectExpression oex:
                foreach (var prop in NodeLists.Each(oex.Properties))
                {
                    if (HasParamDefault(prop.Value))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    /// <summary>Reserve local slots / register scope bindings for every name in
    /// a binding pattern (declaration side), before the initializer is walked.</summary>
    /// <param name="pattern">The binding pattern (identifier, array/object
    /// pattern, or the cover-grammar expression forms reinterpreted as targets).</param>
    /// <param name="functionScoped">True for <c>var</c> bindings (§14.3.2):
    /// the name binds in the function-variable scope (<c>_scopes[0]</c>), not a
    /// block-local slot. A block-local slot would shadow the function-top cell
    /// that <see cref="PreallocateCapturedVarBindings"/> reserves for a captured
    /// <c>var</c>, stranding the closure's binding — the initializer would write
    /// the block-local slot while the closure reads the (never-initialized)
    /// cell, yielding <c>undefined</c>/<c>NaN</c>. <c>let</c>/<c>const</c> and
    /// catch/parameter bindings stay block-scoped (false).</param>
    /// <param name="forceBlockLocal">Catch parameters bind in the catch scope
    /// even at script/eval top level — never as global or eval-injected vars.</param>
    private void DeclarePatternBindings(Expression pattern, bool functionScoped = false, bool forceBlockLocal = false)
    {
        Parse.NestingGuard.Ensure(pattern);
        switch (pattern)
        {
            case Identifier id:
                // gap:script-top-var-not-global — at script top, a `var`
                // binding becomes an own data property on the global object
                // (§16.1.7 ScriptEvaluation → CreateGlobalVarBinding). Emit
                // the idempotent declare opcode so a redeclaration without
                // an initializer doesn't reset an existing value, and a
                // hoisted function-decl that already installed the name
                // keeps its function value.
                if (IsScriptTop && !_directEvalLocalVars && !forceBlockLocal)
                {
                    // wp:M3-73 — a non-strict direct eval whose caller is a
                    // function injects its top-level vars into the caller's
                    // var-environment, not the global object. The binding was
                    // already pre-declared into the caller's eval-introduced var
                    // store (EmitProgram), or already exists as a caller binding;
                    // either way nothing to declare here.
                    if (_evalInjectVars)
                    {
                        return;
                    }

                    _b.EmitU16(Opcode.DeclareGlobalVar, _b.AddConstant(id.Name));
                    return;
                }
                // A module-level `var` already has a module cell.
                if (functionScoped && _moduleBindingUpvalues is not null
                    && _moduleBindingUpvalues.ContainsKey(id.Name))
                {
                    return;
                }

                // `var` is function-scoped: bind in _scopes[0]. If it's already
                // there (e.g. preallocated as a captured-var cell, or a prior
                // var/param of the same name), reuse it — no shadowing block slot.
                var scope = functionScoped ? _scopes[0] : _scopes[^1];
                if (!scope.ContainsKey(id.Name))
                {
                    var slot = _b.ReserveLocal();
                    scope[id.Name] = slot;
                    // Captured bindings use a Cell.
                    if (IsNameCaptured(id.Name))
                    {
                        _b.MarkCaptured(slot);
                        _b.EmitSlot(Opcode.InitCellLocal, slot);
                    }
                    else
                    {
                        _b.EmitSlot(Opcode.DeclareLocal, slot);
                    }
                }
                return;
            case AssignmentExpression { Op: JsTokenKind.Eq } a:
                DeclarePatternBindings(a.Target, functionScoped, forceBlockLocal);
                return;
            case AssignmentPattern a:
                DeclarePatternBindings(a.Target, functionScoped, forceBlockLocal);
                return;
            case ArrayPattern arr:
                foreach (var element in NodeLists.Each(arr.Elements))
                {
                    switch (element)
                    {
                        case ArrayPatternBindingElement binding:
                            DeclarePatternBindings(binding.Target, functionScoped, forceBlockLocal);
                            break;
                        case ArrayPatternRestElement rest:
                            DeclarePatternBindings(rest.Target, functionScoped, forceBlockLocal);
                            break;
                    }
                }
                return;
            case ObjectPattern obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    DeclarePatternBindings(prop.Target, functionScoped, forceBlockLocal);
                }

                if (obj.Rest is not null)
                {
                    DeclarePatternBindings(obj.Rest.Argument, functionScoped, forceBlockLocal);
                }

                return;
            case ArrayExpression arr:
                foreach (var element in NodeLists.Each(arr.Elements))
                {
                    if (element is null)
                    {
                        continue;
                    }

                    DeclarePatternBindings(element is SpreadElement spread ? spread.Argument : element, functionScoped, forceBlockLocal);
                }
                return;
            case ObjectExpression obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    if (prop.Value is SpreadElement spread)
                    {
                        DeclarePatternBindings(spread.Argument, functionScoped, forceBlockLocal);
                    }
                    else
                    {
                        DeclarePatternBindings(prop.Value, functionScoped, forceBlockLocal);
                    }
                }
                return;
            case SpreadElement spread:
                DeclarePatternBindings(spread.Argument, functionScoped, forceBlockLocal);
                return;
        }
    }

    private void EmitPatternFromLocal(Expression pattern, int sourceSlot, bool isDeclaration)
    {
        Parse.NestingGuard.Ensure(pattern);
        _b.EmitSlot(Opcode.LoadLocal, sourceSlot);
        EmitPatternFromStack(pattern, isDeclaration);
    }

    /// <summary>
    /// Lower a destructuring binding pattern whose source value is already on the
    /// stack, identical to <see cref="EmitPatternFromStack"/> but used by the
    /// module compiler. The module path reserves every bound name as an upvalue
    /// cell (see <c>JsCompiler.Modules.cs</c>), so the leaf-identifier store in
    /// <see cref="StoreBindingIdentifier"/> resolves through <c>StoreUpvalue</c>
    /// automatically — no shadowing local is declared (no
    /// <c>DeclarePatternBindings</c> call), which keeps module live bindings
    /// intact. This is just a named seam so the module compiler does not depend
    /// on the private leaf helper directly.
    /// </summary>
    internal void EmitDestructuringFromStack(Expression pattern) =>
        EmitPatternFromStack(pattern, isDeclaration: true);

    private void EmitPatternFromStack(Expression pattern, bool isDeclaration)
    {
        Parse.NestingGuard.Ensure(pattern);
        switch (pattern)
        {
            case Identifier id when _withResolvedLeaves.Remove(id, out var baseSlot):
                {
                    // Store through the with object resolved before the read;
                    // on a miss, fall through to the static store.
                    _b.EmitU16(Opcode.WithCompoundStore, _b.AddConstant(id.Name));
                    _b.EmitU16Raw(baseSlot);
                    var missPos = _b.Position;
                    _b.EmitI32Raw(0);
                    StoreBindingIdentifierStatic(id.Name);
                    _b.PatchI32(missPos, _b.Position - (missPos + 4));
                    return;
                }
            case Identifier id:
                StoreBindingIdentifier(id.Name);
                return;
            case MemberExpression me:
                StoreMemberTarget(me);
                return;
            case SuperPropertyExpression sp:
                EmitStoreToMemberReference(EmitMemberReference(sp), null);
                return;
            case AssignmentExpression { Op: JsTokenKind.Eq } a:
                EmitDefaultedPattern(a.Target, a.Value, isDeclaration);
                return;
            case AssignmentPattern a:
                EmitDefaultedPattern(a.Target, a.Default, isDeclaration);
                return;
            case ArrayPattern arr:
                EmitArrayPattern(arr, isDeclaration);
                return;
            case ObjectPattern obj:
                EmitObjectPattern(obj, isDeclaration);
                return;
            case ArrayExpression arr:
                EmitArrayPattern(arr, isDeclaration);
                return;
            case ObjectExpression obj:
                EmitObjectPattern(obj, isDeclaration);
                return;
            case SpreadElement spread:
                EmitPatternFromStack(spread.Argument, isDeclaration);
                return;
            case RestElement rest:
                EmitPatternFromStack(rest.Argument, isDeclaration);
                return;
            default:
                throw new Parse.JsParseException($"invalid destructuring target '{pattern.GetType().Name}'", pattern.Start);
        }
    }

    private void EmitDefaultedPattern(Expression target, Expression fallback, bool isDeclaration)
    {
        var valueSlot = _b.ReserveLocal();
        _b.EmitSlot(Opcode.StoreLocal, valueSlot);
        _b.EmitSlot(Opcode.LoadLocal, valueSlot);
        _b.Emit(Opcode.LoadUndefined);
        _b.Emit(Opcode.StrictEq);
        var skipDefault = _b.EmitJump(Opcode.JumpIfFalse);
        // §named-evaluation — `[x = function(){}]` / `{ x = () => {} }` /
        // `({ x = class {} } = obj)`: when the default applies to a simple
        // identifier target and is an anonymous function definition, the
        // function adopts the binding's name.
        // The default is ordinary code: an assignment in it to a const or a
        // binding in its TDZ is not the declaration's own initialization.
        var prevInit = _inLexicalDeclInit;
        _inLexicalDeclInit = false;
        if (target is Identifier tid)
        {
            EmitNamedEvaluation(fallback, tid.Name);
        }
        else
        {
            EmitExpression(fallback);
        }

        _inLexicalDeclInit = prevInit;
        _b.EmitSlot(Opcode.StoreLocal, valueSlot);
        _b.PatchJump(skipDefault);
        EmitPatternFromLocal(target, valueSlot, isDeclaration);
    }

    /// <summary>Identifier leaves of object patterns whose with-scope Reference
    /// was resolved before the property read, mapped to the local holding the
    /// resolved with object (see <see cref="ResolveWithLeafBeforeGet"/>).</summary>
    private readonly Dictionary<Identifier, int> _withResolvedLeaves = new(ReferenceEqualityComparer.Instance);

    /// <summary>§8.6.3 KeyedBindingInitialization / §13.15.5.3 — an identifier
    /// target's Reference resolves before GetV and the initializer. Inside a
    /// <c>with</c>, record the with object now; the leaf store in
    /// <see cref="EmitPatternFromStack"/> writes through it.</summary>
    private void ResolveWithLeafBeforeGet(Expression target)
    {
        var leaf = target switch
        {
            Identifier id => id,
            AssignmentExpression { Op: JsTokenKind.Eq, Target: Identifier id } => id,
            AssignmentPattern { Target: Identifier id } => id,
            _ => null,
        };
        if (leaf is null || _inLexicalDeclInit || !ShouldRouteWith(leaf.Name))
        {
            return;
        }

        var baseSlot = _b.ReserveLocal();
        _b.EmitU16(Opcode.WithResolve, _b.AddConstant(leaf.Name));
        _b.EmitU16Raw(baseSlot);
        _withResolvedLeaves[leaf] = baseSlot;
    }

    private void StoreBindingIdentifier(string name)
    {
        // §9.1.1.2.5 — a var or assignment pattern leaf inside a `with` writes
        // the with object when it has the binding, as `x = v` does.
        if (!_inLexicalDeclInit && ShouldRouteWith(name))
        {
            EmitWithGuarded(Opcode.WithStoreOrMiss, name, () => StoreBindingIdentifierStatic(name));
            return;
        }

        StoreBindingIdentifierStatic(name);
    }

    private void StoreBindingIdentifierStatic(string name)
    {
        if (IsFnSelfName(name))
        {
            EmitSelfNameStore(name);
            return;
        }

        // Captured-local writes route through the cell.
        if (TryResolveLocal(name, out var slot))
        {
            // §13.15.2 — a write to a const local outside its own initializer is
            // a runtime TypeError (e.g. a destructuring-assignment leaf or a
            // for-of/in re-bind onto a const name from an outer scope).
            if (IsConstLocal(name) && !_inLexicalDeclInit)
            {
                _b.EmitU16(Opcode.ThrowConstAssignment, _b.AddConstant(name));
                return;
            }
            // TDZ — a write to a lexical binding before initialization throws,
            // UNLESS this store is the declaration's own initializer (which is
            // what transitions the binding out of the TDZ).
            if (IsLexicalLocal(name) && !_inLexicalDeclInit)
            {
                if (IsSlotCaptured(slot))
                {
                    _b.EmitSlot(Opcode.StoreCellLocalChecked, slot);
                }
                else
                {
                    EmitTdzLocalStore(name, slot);
                }
            }
            else
            {
                EmitStoreLocalSlot(slot);
            }
        }
        else if (TryResolveUpvalue(name, out var upIdx))
        {
            // §16.2.1.6.2 — an assignment to an immutable binding (an import, or a
            // module `const`) is a runtime TypeError. The binding's own
            // initializer is exempt (a `const`/destructuring init runs with
            // _inLexicalDeclInit set); any other store is a user assignment.
            if (IsImmutableUpvalue(upIdx) && !_inLexicalDeclInit)
            {
                _b.EmitU16(Opcode.ThrowConstAssignment, _b.AddConstant(name));
                return;
            }
            if (_evalVarsMayShadow)
            {
                var cellSlot = EmitResolveEvalVarOrUpvalue(name, upIdx, ScratchEvalVarSlot());
                EmitEvalVarOrCellStore(cellSlot, IsLexicalUpvalue(upIdx) && !_inLexicalDeclInit);
                return;
            }
            _b.EmitUpvalue(
                IsLexicalUpvalue(upIdx) && !_inLexicalDeclInit
                    ? Opcode.StoreUpvalueChecked : Opcode.StoreUpvalue, upIdx);
        }
        else
        {
            // §16.1.7 — a declaration initializer's pattern-leaf store to a
            // script-top lexical name initializes the global lexical binding
            // (StoreGlobal would hit its own TDZ). Outside a declaration
            // initializer, StoreGlobal's lexical-first path enforces
            // TDZ/const semantics at runtime.
            if (_inLexicalDeclInit && _globalLexicalNames is { } gl && gl.Contains(name))
            {
                _b.EmitU16(Opcode.InitGlobalLex, _b.AddConstant(name));
                return;
            }

            // A direct-eval pattern leaf or for-head var that names a caller
            // binding writes that binding, as an assignment does.
            if (_callerScopeNames is { } cs && cs.Contains(name))
            {
                _b.EmitU16(Opcode.StoreEvalScope, _b.AddConstant(name));
                return;
            }

            _b.EmitU16(Opcode.StoreGlobal, _b.AddConstant(name));
        }
    }

    /// <summary>TDZ — emit a checked store to a NON-captured lexical local. A
    /// non-captured lexical lives in a plain slot (not a Cell), but the
    /// checked-store opcodes only operate on cells, so a write-before-init
    /// check for a plain-slot lexical would need a slot-read first. Such a
    /// write is exceedingly rare (it requires assigning to a block-local
    /// let/const before its declaration in straight-line code, which the
    /// parser usually rejects or which is a genuine TDZ violation). We model it
    /// by reading the slot through the checked load (which throws on the
    /// sentinel) for its side effect, discarding the loaded value, then storing
    /// — preserving evaluation order (value already on the stack below).</summary>
    private void EmitTdzLocalStore(string name, int slot)
    {
        _ = name;
        // Stack on entry: [value]. Verify the binding is initialized: a checked
        // load throws ReferenceError if the slot still holds the sentinel.
        _b.EmitSlot(Opcode.LoadLocalChecked, slot); // [value, current] (throws if TDZ)
        _b.Emit(Opcode.Pop);                        // [value]
        _b.EmitSlot(Opcode.StoreLocal, slot);       // []
    }

    private void StoreMemberTarget(MemberExpression me)
    {
        var valueSlot = _b.ReserveLocal();
        _b.EmitSlot(Opcode.StoreLocal, valueSlot);
        EmitExpression(me.Object);
        // §13.15.5.5 / §13.3.7 — a private member destructuring target stores
        // through PrivateSet (brand-checked), which pops [obj, value] and
        // re-pushes value; discard the re-pushed value to balance the stack.
        if (!me.Computed && me.Property is PrivateNameExpression pne)
        {
            var mangled = ResolvePrivateName(pne.Name, pne.Start);
            _b.EmitSlot(Opcode.LoadLocal, valueSlot);
            _b.EmitU16(Opcode.PrivateSet, _b.AddConstant(mangled));
            _b.Emit(Opcode.Pop);
            return;
        }
        if (me.Computed)
        {
            EmitExpression(me.Property);
        }

        _b.EmitSlot(Opcode.LoadLocal, valueSlot);
        if (me.Computed)
        {
            _b.Emit(Opcode.StoreComputed);
        }
        else
        {
            _b.EmitProperty(Opcode.StoreProperty, _b.AddConstant(((Identifier)me.Property).Name));
        }

        _b.Emit(Opcode.Pop);
    }

    /// <summary>One normalized array-pattern element: a hole (elision), a
    /// binding/assignment element (with optional default), or a rest element.</summary>
    private enum ArrayElemKind { Hole, Element, Rest }
    private readonly record struct ArrayElem(ArrayElemKind Kind, Expression? Target, Expression? Default);

    private void EmitArrayPattern(ArrayExpression arr, bool isDeclaration)
    {
        var elems = new List<ArrayElem>(arr.Elements.Count);
        foreach (var element in NodeLists.Each(arr.Elements))
        {
            switch (element)
            {
                case null:
                    elems.Add(new ArrayElem(ArrayElemKind.Hole, null, null));
                    break;
                case SpreadElement spread:
                    elems.Add(new ArrayElem(ArrayElemKind.Rest, spread.Argument, null));
                    break;
                case AssignmentExpression { Op: JsTokenKind.Eq } a:
                    elems.Add(new ArrayElem(ArrayElemKind.Element, a.Target, a.Value));
                    break;
                case AssignmentPattern ap:
                    elems.Add(new ArrayElem(ArrayElemKind.Element, ap.Target, ap.Default));
                    break;
                default:
                    elems.Add(new ArrayElem(ArrayElemKind.Element, element, null));
                    break;
            }
        }
        EmitArrayPatternIter(elems, isDeclaration);
    }

    private void EmitArrayPattern(ArrayPattern arr, bool isDeclaration)
    {
        var elems = new List<ArrayElem>(arr.Elements.Count);
        foreach (var element in NodeLists.Each(arr.Elements))
        {
            switch (element)
            {
                case ArrayPatternHole:
                    elems.Add(new ArrayElem(ArrayElemKind.Hole, null, null));
                    break;
                case ArrayPatternRestElement rest:
                    elems.Add(new ArrayElem(ArrayElemKind.Rest, rest.Target, null));
                    break;
                case ArrayPatternBindingElement binding:
                    elems.Add(new ArrayElem(ArrayElemKind.Element, binding.Target, binding.Default));
                    break;
            }
        }
        EmitArrayPatternIter(elems, isDeclaration);
    }

    /// <summary>§8.6.3 IteratorBindingInitialization / §13.15.5.5
    /// IteratorDestructuringAssignmentEvaluation — lower an array pattern to the
    /// iterator protocol: <c>GetIterator</c> (TypeError on a non-iterable RHS),
    /// step per element, then <c>IteratorClose</c> when the record is not Done.
    /// The element work runs in a try region with a finalizer, so every abrupt
    /// completion closes the iterator too: a throw (return()-errors are
    /// swallowed so the throw wins) and a generator <c>return()</c> delivered at
    /// a <c>yield</c> inside the pattern (return()-errors and non-object results
    /// replace the completion, §7.4.11 IteratorClose). When the iterator is
    /// exhausted exactly (or a rest element drains it) the record is already
    /// Done, so the close is a no-op.</summary>
    private void EmitArrayPatternIter(List<ArrayElem> elems, bool isDeclaration)
    {
        // The RHS value is on the stack. GetIterator → handle in a local.
        _b.Emit(Opcode.GetIterator);
        var handleSlot = _b.ReserveLocal();
        _b.EmitSlot(Opcode.StoreLocal, handleSlot);

        // When every element stores to a local slot without a default, only
        // the iterator can complete abruptly, and a throw from next() or from
        // reading done or value marks the record Done (§7.4.8), so the
        // finalizer would never close it.
        var protect = false;
        foreach (var elem in NodeLists.Each(elems))
        {
            protect |= elem.Kind != ArrayElemKind.Hole
                && (elem.Default is not null || elem.Target is not Identifier id || !StoresToLocalSlot(id));
        }

        if (!protect)
        {
            foreach (var elem in NodeLists.Each(elems))
            {
                _b.EmitSlot(Opcode.LoadLocal, handleSlot);
                if (elem.Kind == ArrayElemKind.Rest)
                {
                    _b.Emit(Opcode.IteratorRest);
                    EmitPatternFromStack(elem.Target!, isDeclaration);
                }
                else
                {
                    _b.Emit(Opcode.IteratorBindNext);
                    if (elem.Kind == ArrayElemKind.Hole)
                    {
                        _b.Emit(Opcode.Pop);
                    }
                    else
                    {
                        EmitPatternFromStack(elem.Target!, isDeclaration);
                    }
                }
            }

            _b.EmitSlot(Opcode.LoadLocal, handleSlot);
            _b.Emit(Opcode.IteratorClose);
            return;
        }

        _b.Emit(Opcode.EnterTry);
        _b.EmitI32Raw(-1);              // no catch handler
        var finallyOperandPos = _b.Position;
        _b.EmitI32Raw(-1);              // finally offset (patched below)

        _tryDepth++;
        try
        {
            foreach (var elem in NodeLists.Each(elems))
            {
                switch (elem.Kind)
                {
                    case ArrayElemKind.Hole:
                        // Elision still advances the iterator.
                        _b.EmitSlot(Opcode.LoadLocal, handleSlot);
                        _b.Emit(Opcode.IteratorBindNext);
                        _b.Emit(Opcode.Pop);
                        break;
                    case ArrayElemKind.Rest:
                        // §13.15.5.5 AssignmentRestElement — a member target's
                        // reference is evaluated before the iterator is drained.
                        if (!isDeclaration && elem.Target is MemberExpression or SuperPropertyExpression)
                        {
                            var restRef = EmitMemberReference(elem.Target!);
                            _b.EmitSlot(Opcode.LoadLocal, handleSlot);
                            _b.Emit(Opcode.IteratorRest);
                            EmitStoreToMemberReference(restRef, null);
                        }
                        else
                        {
                            _b.EmitSlot(Opcode.LoadLocal, handleSlot);
                            _b.Emit(Opcode.IteratorRest);
                            EmitPatternFromStack(elem.Target!, isDeclaration);
                        }
                        break;
                    case ArrayElemKind.Element:
                        // §13.15.5.5 AssignmentElement — for an assignment
                        // pattern (not a declaration) whose target is a member
                        // reference, the reference (`obj` and a computed key)
                        // must be evaluated BEFORE the iterator is stepped, so a
                        // throwing reference does not call next().
                        if (!isDeclaration && elem.Target is MemberExpression or SuperPropertyExpression)
                        {
                            var elemRef = EmitMemberReference(elem.Target!);
                            _b.EmitSlot(Opcode.LoadLocal, handleSlot);
                            _b.Emit(Opcode.IteratorBindNext);   // [value]
                            EmitStoreToMemberReference(elemRef, elem.Default);
                        }
                        else
                        {
                            _b.EmitSlot(Opcode.LoadLocal, handleSlot);
                            _b.Emit(Opcode.IteratorBindNext);   // [value]
                            if (elem.Default is null)
                            {
                                EmitPatternFromStack(elem.Target!, isDeclaration);
                            }
                            else
                            {
                                EmitDefaultedPattern(elem.Target!, elem.Default, isDeclaration);
                            }
                        }
                        break;
                }
            }
        }
        finally
        {
            _tryDepth--;
        }

        _b.Emit(Opcode.LeaveTry);

        // Finalizer: close only for an abrupt pending completion (a Normal
        // completion falls through EndFinally to the close below).
        _b.PatchI32(finallyOperandPos, _b.Position - (finallyOperandPos + 4));
        _b.EmitSlot(Opcode.LoadLocal, handleSlot);
        _b.Emit(Opcode.IteratorCloseFinally);
        _b.Emit(Opcode.EndFinally);

        // Normal completion: close the iterator if it is not already Done
        // (i.e. the pattern consumed fewer elements than the iterator yields).
        _b.EmitSlot(Opcode.LoadLocal, handleSlot);
        _b.Emit(Opcode.IteratorClose);
    }

    /// <summary>Whether storing a pattern leaf to <paramref name="id"/> is a
    /// plain local or cell store, which cannot throw: not a <c>with</c> or
    /// self-name store, and not a const or TDZ-checked lexical assignment.
    /// Mirrors <see cref="StoreBindingIdentifier"/>.</summary>
    private bool StoresToLocalSlot(Identifier id)
    {
        var name = id.Name;
        return !_withResolvedLeaves.ContainsKey(id)
            && (_inLexicalDeclInit || !ShouldRouteWith(name))
            && !IsFnSelfName(name)
            && TryResolveLocal(name, out _)
            && (_inLexicalDeclInit || (!IsConstLocal(name) && !IsLexicalLocal(name)));
    }

    /// <summary>A destructuring member target whose reference was evaluated
    /// ahead of the value it receives: the base object and, for a computed
    /// member, the raw key expression value (ToPropertyKey runs at the store,
    /// §13.15.5.6).</summary>
    private readonly record struct MemberReference(Expression Member, int ObjSlot, int KeySlot);

    /// <summary>§13.15.5.5 / §13.15.5.6 — evaluate a member destructuring
    /// target's reference (object, and the computed key) before the value it
    /// receives is read, so a throwing reference aborts first.</summary>
    private MemberReference EmitMemberReference(Expression target)
    {
        var objSlot = _b.ReserveLocal();
        if (target is SuperPropertyExpression sp)
        {
            // §13.3.7.3 MakeSuperPropertyReference — the key is evaluated, then
            // the base is the home object's prototype; `this` is checked first.
            var superKeySlot = _b.ReserveLocal();
            _b.Emit(Opcode.LoadSuperBase);
            _b.Emit(Opcode.Pop);
            if (sp.Computed)
            {
                EmitExpression(sp.Property);
            }
            else
            {
                _b.EmitU16(Opcode.LoadConst, _b.AddConstant(((Identifier)sp.Property).Name));
            }

            _b.EmitSlot(Opcode.StoreLocal, superKeySlot);
            _b.Emit(Opcode.LoadSuperBase);
            _b.EmitSlot(Opcode.StoreLocal, objSlot);
            return new MemberReference(sp, objSlot, superKeySlot);
        }

        var me = (MemberExpression)target;
        EmitExpression(me.Object);
        _b.EmitSlot(Opcode.StoreLocal, objSlot);
        var keySlot = -1;
        if (me.Computed)
        {
            keySlot = _b.ReserveLocal();
            EmitExpression(me.Property);
            _b.EmitSlot(Opcode.StoreLocal, keySlot);
        }

        return new MemberReference(me, objSlot, keySlot);
    }

    /// <summary>Store the value on the stack into a reference from
    /// <see cref="EmitMemberReference"/>, applying <paramref name="fallback"/>
    /// when the value is undefined. Consumes the value.</summary>
    private void EmitStoreToMemberReference(MemberReference r, Expression? fallback)
    {
        var valueSlot = _b.ReserveLocal();
        _b.EmitSlot(Opcode.StoreLocal, valueSlot);

        // Apply default when the value is undefined.
        if (fallback is not null)
        {
            _b.EmitSlot(Opcode.LoadLocal, valueSlot);
            _b.Emit(Opcode.LoadUndefined);
            _b.Emit(Opcode.StrictEq);
            var skip = _b.EmitJump(Opcode.JumpIfFalse);
            EmitExpression(fallback);   // member targets get no name inference
            _b.EmitSlot(Opcode.StoreLocal, valueSlot);
            _b.PatchJump(skip);
        }

        // Store value into the pre-evaluated reference.
        _b.EmitSlot(Opcode.LoadLocal, r.ObjSlot);
        if (r.Member is SuperPropertyExpression)
        {
            _b.EmitSlot(Opcode.LoadLocal, r.KeySlot);
            _b.EmitSlot(Opcode.LoadLocal, valueSlot);
            _b.Emit(Opcode.StoreSuperComputed);
            _b.Emit(Opcode.Pop);
            return;
        }

        var me = (MemberExpression)r.Member;
        if (me.Computed)
        {
            _b.EmitSlot(Opcode.LoadLocal, r.KeySlot);
        }

        _b.EmitSlot(Opcode.LoadLocal, valueSlot);
        // §13.3.7 — a private member target stores through PrivateSet (brand-
        // checked); it pops [obj, value] and re-pushes value, which we discard.
        if (!me.Computed && me.Property is PrivateNameExpression pne)
        {
            var mangled = ResolvePrivateName(pne.Name, pne.Start);
            _b.EmitU16(Opcode.PrivateSet, _b.AddConstant(mangled));
        }
        else if (me.Computed)
        {
            _b.Emit(Opcode.StoreComputed);
        }
        else
        {
            _b.EmitProperty(Opcode.StoreProperty, _b.AddConstant(((Identifier)me.Property).Name));
        }

        _b.Emit(Opcode.Pop);
    }

    private void EmitObjectPattern(ObjectExpression obj, bool isDeclaration)
    {
        // §13.15.5.2 / §8.5.2 step 1 — RequireObjectCoercible(value): object
        // destructuring of null/undefined is a TypeError.
        _b.Emit(Opcode.RequireObjectCoercible);
        var srcSlot = _b.ReserveLocal();
        _b.EmitSlot(Opcode.StoreLocal, srcSlot);
        var exclusions = new List<RestExclusion>();
        foreach (var prop in NodeLists.Each(obj.Properties))
        {
            if (prop.Value is SpreadElement spread)
            {
                EmitObjectRest(srcSlot, exclusions, spread.Argument, isDeclaration);
                continue;
            }

            var (target, fallback) = prop.Value switch
            {
                AssignmentExpression { Op: JsTokenKind.Eq } a => (a.Target, a.Value),
                AssignmentPattern ap => (ap.Target, ap.Default),
                _ => (prop.Value, (Expression?)null),
            };
            EmitObjectPatternProperty(srcSlot, prop.Key, prop.Computed, target, fallback, exclusions, isDeclaration);
        }
    }

    private void EmitObjectPattern(ObjectPattern obj, bool isDeclaration)
    {
        // §8.5.2 step 1 — RequireObjectCoercible(value).
        _b.Emit(Opcode.RequireObjectCoercible);
        var srcSlot = _b.ReserveLocal();
        _b.EmitSlot(Opcode.StoreLocal, srcSlot);
        var exclusions = new List<RestExclusion>();
        foreach (var prop in NodeLists.Each(obj.Properties))
        {
            EmitObjectPatternProperty(srcSlot, prop.Key, prop.Computed, prop.Target, prop.Default, exclusions, isDeclaration);
        }
        if (obj.Rest is not null)
        {
            EmitObjectRest(srcSlot, exclusions, obj.Rest.Argument, isDeclaration);
        }
    }

    /// <summary>§13.15.5.6 KeyedDestructuringAssignmentEvaluation / §8.6.2
    /// KeyedBindingInitialization — one property of an object pattern. Order:
    /// the property name (a computed key runs ToPropertyKey here), then a
    /// member target's reference, then the source Get, then any default, then
    /// the store.</summary>
    private void EmitObjectPatternProperty(
        int srcSlot, Expression key, bool computed, Expression target, Expression? fallback,
        List<RestExclusion> exclusions, bool isDeclaration)
    {
        var keySlot = -1;
        string? name = null;
        if (computed)
        {
            keySlot = _b.ReserveLocal();
            // A computed key is ordinary code, like a default initializer.
            var prevInit = _inLexicalDeclInit;
            _inLexicalDeclInit = false;
            EmitExpression(key);
            _inLexicalDeclInit = prevInit;
            _b.Emit(Opcode.ToPropertyKey);
            _b.EmitSlot(Opcode.StoreLocal, keySlot);
            exclusions.Add(new RestExclusion(RestExclusionKind.Local, null, keySlot));
        }
        else
        {
            name = PropertyName(key);
            exclusions.Add(new RestExclusion(RestExclusionKind.Constant, name, -1));
        }

        // §9.1.1.2 — an identifier target inside a `with` resolves its
        // Reference here too, before the source Get.
        ResolveWithLeafBeforeGet(target);
        MemberReference? targetRef = !isDeclaration && target is MemberExpression or SuperPropertyExpression
            ? EmitMemberReference(target)
            : null;

        _b.EmitSlot(Opcode.LoadLocal, srcSlot);
        if (computed)
        {
            _b.EmitSlot(Opcode.LoadLocal, keySlot);
            _b.Emit(Opcode.LoadComputed);
        }
        else
        {
            _b.EmitProperty(Opcode.LoadProperty, _b.AddConstant(name!));
        }

        if (targetRef is { } r)
        {
            EmitStoreToMemberReference(r, fallback);
        }
        else if (fallback is null)
        {
            EmitPatternFromStack(target, isDeclaration);
        }
        else
        {
            EmitDefaultedPattern(target, fallback, isDeclaration);
        }
    }

    private void EmitObjectRest(int srcSlot, List<RestExclusion> exclusions, Expression target, bool isDeclaration)
    {
        // §13.15.5.4 RestDestructuringAssignmentEvaluation — a member target's
        // reference is evaluated before the properties are copied.
        MemberReference? targetRef = !isDeclaration && target is MemberExpression or SuperPropertyExpression
            ? EmitMemberReference(target)
            : null;
        _b.EmitSlot(Opcode.LoadLocal, srcSlot);
        foreach (var ex in NodeLists.Each(exclusions))
        {
            if (ex.Kind == RestExclusionKind.Constant)
            {
                _b.EmitU16(Opcode.LoadConst, _b.AddConstant(ex.Name!));
            }
            else
            {
                _b.EmitSlot(Opcode.LoadLocal, ex.Slot);
            }
        }
        _b.EmitU16(Opcode.RestObject, exclusions.Count);
        if (targetRef is { } r)
        {
            EmitStoreToMemberReference(r, null);
        }
        else
        {
            EmitPatternFromStack(target, isDeclaration);
        }
    }

    private void EmitArrayLiteral(ArrayExpression ae)
    {
        // §13.2.4.1 ArrayAccumulation. Every element lands at the array's
        // current length, so no element needs its index: a plain element is
        // created there (CreateDataProperty, so an inherited setter or a
        // non-writable prototype index cannot interfere), an elision leaves
        // the index empty, and a spread appends what its iterator yields.
        _b.Emit(Opcode.NewArray);
        foreach (var element in NodeLists.Each(ae.Elements))
        {
            switch (element)
            {
                case null:
                    _b.Emit(Opcode.ArrayAppendHole);  // [arr]
                    break;
                case SpreadElement spread:
                    EmitExpression(spread.Argument);  // [arr, iterable]
                    _b.Emit(Opcode.SpreadIterable);   // [arr]
                    break;
                default:
                    EmitExpression(element);          // [arr, value]
                    _b.Emit(Opcode.ArrayAppend);      // [arr]
                    break;
            }
        }
    }

    private static string PropertyName(Expression key) => key switch
    {
        Identifier id => id.Name,
        StringLiteral s => s.Value,
        NumericLiteral n => JsValue.ToStringValue(JsValue.Number(n.Value)),
        _ => throw new NotSupportedException($"object pattern key kind '{key.GetType().Name}'"),
    };

    private void EmitNew(NewExpression ne)
    {
        EmitExpression(ne.Callee);
        var hasSpread = false;
        foreach (var arg in NodeLists.Each(ne.Arguments))
        {
            if (arg is SpreadElement) { hasSpread = true; break; }
        }

        if (hasSpread || ne.Arguments.Count > MaxDirectArguments)
        {
            EmitArgsAsArray(ne.Arguments);
            RecordPos(ne);
            _b.Emit(Opcode.NewApply);
            return;
        }
        foreach (var arg in NodeLists.Each(ne.Arguments))
        {
            EmitExpression(arg);
        }

        RecordPos(ne);
        _b.Emit(Opcode.New, (byte)ne.Arguments.Count);
    }

    private static Opcode BinaryOpToOpcode(JsTokenKind op) => op switch
    {
        JsTokenKind.Plus => Opcode.Add,
        JsTokenKind.Minus => Opcode.Sub,
        JsTokenKind.Star => Opcode.Mul,
        JsTokenKind.Slash => Opcode.Div,
        JsTokenKind.Percent => Opcode.Mod,
        JsTokenKind.StarStar => Opcode.Pow,
        JsTokenKind.Pipe => Opcode.BitOr,
        JsTokenKind.Amp => Opcode.BitAnd,
        JsTokenKind.Caret => Opcode.BitXor,
        JsTokenKind.LtLt => Opcode.Shl,
        JsTokenKind.GtGt => Opcode.Shr,
        JsTokenKind.GtGtGt => Opcode.Ushr,
        JsTokenKind.EqEq => Opcode.Eq,
        JsTokenKind.BangEq => Opcode.NEq,
        JsTokenKind.EqEqEq => Opcode.StrictEq,
        JsTokenKind.BangEqEq => Opcode.StrictNEq,
        JsTokenKind.Lt => Opcode.Lt,
        JsTokenKind.LtEq => Opcode.LtEq,
        JsTokenKind.Gt => Opcode.Gt,
        JsTokenKind.GtEq => Opcode.GtEq,
        JsTokenKind.Instanceof => Opcode.Instanceof,
        JsTokenKind.In => Opcode.In,
        _ => throw new NotSupportedException($"binary op '{op}'"),
    };

    private static Opcode UnaryOpToOpcode(JsTokenKind op) => op switch
    {
        JsTokenKind.Minus => Opcode.Neg,
        JsTokenKind.Plus => Opcode.UnaryPlus,
        JsTokenKind.Bang => Opcode.Not,
        JsTokenKind.Tilde => Opcode.BitNot,
        JsTokenKind.Typeof => Opcode.TypeOf,
        _ => throw new NotSupportedException($"unary op '{op}'"),
    };

    private static Opcode CompoundOpToBinaryOpcode(JsTokenKind op) => op switch
    {
        JsTokenKind.PlusEq => Opcode.Add,
        JsTokenKind.MinusEq => Opcode.Sub,
        JsTokenKind.StarEq => Opcode.Mul,
        JsTokenKind.SlashEq => Opcode.Div,
        JsTokenKind.PercentEq => Opcode.Mod,
        JsTokenKind.StarStarEq => Opcode.Pow,
        JsTokenKind.PipeEq => Opcode.BitOr,
        JsTokenKind.AmpEq => Opcode.BitAnd,
        JsTokenKind.CaretEq => Opcode.BitXor,
        JsTokenKind.LtLtEq => Opcode.Shl,
        JsTokenKind.GtGtEq => Opcode.Shr,
        JsTokenKind.GtGtGtEq => Opcode.Ushr,
        _ => throw new NotSupportedException($"compound op '{op}'"),
    };

    /// <summary>The three ES2021 logical assignment operators (§13.15.2).
    /// Unlike the arithmetic/bitwise compound ops these short-circuit, so
    /// they need a dedicated conditional-jump lowering in
    /// <see cref="EmitLogicalAssignment"/> rather than the binary-op path.</summary>
    private static bool IsLogicalAssignOp(JsTokenKind op) => op is JsTokenKind.PipePipeEq or JsTokenKind.AmpAmpEq or JsTokenKind.QuestionQuestionEq;

    /// <summary>Map a logical assignment operator to the conditional jump that
    /// detects its short-circuit case (when no assignment occurs and the
    /// current value is the result):
    /// <list type="bullet">
    ///   <item><c>||=</c> short-circuits when the current value is truthy →
    ///         <see cref="Opcode.JumpIfTrue"/>.</item>
    ///   <item><c>&amp;&amp;=</c> short-circuits when falsy →
    ///         <see cref="Opcode.JumpIfFalse"/>.</item>
    ///   <item><c>??=</c> short-circuits when non-nullish →
    ///         <see cref="Opcode.JumpIfNotNullish"/>.</item>
    /// </list>
    /// Each of these jumps POPS the test operand, so the lowering Dups the
    /// current value first (mirroring <see cref="EmitLogical"/>).</summary>
    private static Opcode LogicalAssignShortCircuitJump(JsTokenKind op) => op switch
    {
        JsTokenKind.PipePipeEq => Opcode.JumpIfTrue,
        JsTokenKind.AmpAmpEq => Opcode.JumpIfFalse,
        JsTokenKind.QuestionQuestionEq => Opcode.JumpIfNotNullish,
        _ => throw new NotSupportedException($"logical assign op '{op}'"),
    };
}
