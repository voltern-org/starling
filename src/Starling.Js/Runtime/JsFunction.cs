using Starling.Js.Bytecode;

namespace Starling.Js.Runtime;

/// <summary>
/// User-defined JS function. Wraps a compiled <see cref="Chunk"/> plus the
/// declared parameter count. Called from the VM via the regular
/// <see cref="Opcode.Call"/> opcode — the dispatcher inspects the callee
/// object and pushes a new frame for <see cref="JsFunction"/>, vs. invoking
/// the native body for <see cref="JsNativeFunction"/>.
/// </summary>
/// <remarks>
/// <para>
/// Closures use <em>live binding</em> semantics. At
/// <see cref="Opcode.MakeClosure"/> time, the VM reads the template's
/// <see cref="Captures"/> from the creating frame: the shared
/// <see cref="Cell"/> objects that hold each captured binding's value. It
/// constructs a fresh <see cref="JsFunction"/> whose
/// <see cref="Upvalues"/> array stores those cell references, wrapped as
/// <c>JsValue.Object(cell)</c>. Reads and writes from both the outer and inner
/// function go through the same cell.
/// </para>
/// <para>
/// A "template" JsFunction is what the compiler stuffs into the
/// constant pool — its <see cref="Upvalues"/> is empty and it is never
/// directly callable when the function has free captures. The runtime
/// instance with bound upvalues is built by <see cref="Opcode.MakeClosure"/>.
/// </para>
/// </remarks>
public sealed class JsFunction : JsObject
{
    public string Name { get; }

    private Chunk? _body;

    internal Chunk? CompiledBody => _body;

    /// <summary>The compiled body. The first read of a function that has not
    /// run compiles it; <see cref="IsStrict"/>, <see cref="IsArrow"/> and
    /// <see cref="CapturesWith"/> do not. Throws <see cref="JsThrow"/> when
    /// the body cannot compile now.</summary>
    public Chunk Body => _body ??= CompileBody();

    private Chunk CompileBody()
    {
        try
        {
            return Code.Chunk;
        }
        catch (Parse.JsParseException ex)
        {
            // The enclosing code compiled, so the source is not too deep in
            // itself: this call came with too little native stack left.
            var message = ex.IsNestingLimit ? "Maximum call stack size exceeded" : ex.Message;
            if (Realm is not { } realm)
            {
                throw new JsThrow(JsValue.String(message));
            }

            throw new JsThrow(ex.IsNestingLimit ? realm.NewRangeError(message) : realm.NewSyntaxError(message));
        }
    }

    public FunctionCode Code { get; }

    /// <summary>See <see cref="Chunk.IsStrict"/>.</summary>
    public bool IsStrict => Code.IsStrict;

    /// <summary>See <see cref="Chunk.IsArrow"/>.</summary>
    public bool IsArrow => Code.IsArrow;

    /// <summary>See <see cref="Chunk.CapturesWith"/>.</summary>
    public bool CapturesWith => Code.CapturesWith;

    public int ArityDeclared { get; }

    /// <summary>wp:M3-83 — §9.3.1 [[Realm]]: the realm in which this function was
    /// created (the realm whose <c>Function.prototype</c> it inherits and against
    /// whose global environment its body must resolve free identifiers, allocate
    /// intrinsics, and throw errors). Set by <see cref="CreateInstance"/>. The VM
    /// reads it on call/construct so a function created in a <em>foreign</em>
    /// realm (e.g. via a second realm's global eval from $262.createRealm) runs
    /// with that realm as the running execution context even when invoked from
    /// the host realm's VM — so cross-realm class brand checks, error identity,
    /// and per-realm intrinsics are correct. Null only for template instances in
    /// the constant pool, which are never directly callable.</summary>
    public JsRealm? Realm { get; set; }

    /// <summary>Captured-binding cells, in the order assigned by the
    /// compiler. Each entry is a <c>JsValue.Object(cell)</c> where the
    /// <see cref="Cell"/> aliases the same storage the owning scope reads
    /// and writes. Empty for plain (non-capturing) functions.</summary>
    public IReadOnlyList<JsValue> Upvalues { get; }

    /// <summary>On a template: where the creating frame holds each cell that
    /// becomes <see cref="Upvalues"/>, in upvalue order. Empty on instances
    /// and on templates that capture nothing.</summary>
    internal UpvalueRef[] Captures { get; set; } = [];

    /// <summary>Original source text for functions parsed from source. Used by
    /// Function.prototype.toString so feature probes that inspect function text
    /// can see the same markers that were present in the bundle. Null when the
    /// function has no source text. Each read builds a new string.</summary>
    public string? SourceText
    {
        get => Source.IsEmpty ? null : Source.ToString();
        set => Source = value.AsMemory();
    }

    /// <summary>The source text as a slice of the script, so a function does not copy it. Empty when there is none.</summary>
    internal ReadOnlyMemory<char> Source { get; set; }

    /// <summary>B1b-2a: the prototype object on which this function lives
    /// when it is a class method (or the constructor for static methods).
    /// <c>super.x</c> resolves to <c>HomeObject.[[Prototype]][x]</c>.
    /// Null for plain functions and template instances.</summary>
    public JsObject? HomeObject { get; set; }

    /// <summary>B1b-2a: <c>ClassConstructorKind</c>. <see cref="ClassConstructorKind.None"/>
    /// means a plain function. <see cref="ClassConstructorKind.Base"/> is a
    /// class constructor without <c>extends</c>; <see cref="ClassConstructorKind.Derived"/>
    /// requires <c>super(...)</c> before any <c>this</c> access.</summary>
    public ClassConstructorKind ConstructorKind { get; set; } = ClassConstructorKind.None;

    /// <summary>B1b-2a: instance-field initializer thunks. Each entry is a
    /// pre-instantiated zero-arg <see cref="JsFunction"/> invoked with
    /// <c>this</c> = the new instance after the (possibly synthesized)
    /// <c>super(...)</c> returns, in declaration order. The
    /// <see cref="InstanceFieldInit.FieldKey"/> selects static and private
    /// slots. Public computed keys use
    /// <see cref="InstanceFieldInit.ComputedKey"/>.</summary>
    public IReadOnlyList<InstanceFieldInit>? InstanceFieldInitializers { get; set; }

    /// <summary>Mangled private-name keys for this class's <em>instance</em>
    /// private methods/accessors. These live on the prototype object (shared),
    /// but each instance must still carry the brand for them in its own
    /// [[PrivateElements]] set so a wrong receiver throws a TypeError. The
    /// brands are installed onto the new instance when its field initializers
    /// run (post-<c>super()</c> for a derived class) — see
    /// <see cref="Bytecode.Opcode.RunFieldInits"/>.</summary>
    public IReadOnlyList<string>? InstancePrivateBrands { get; set; }

    /// <summary>Per-CLASS-EVALUATION private-name identity (§6.2.12): maps a
    /// compile-time mangled private name to the unique brand minted when the
    /// class definition EVALUATED. Two evaluations of the same class
    /// expression mint distinct brands, so cross-instance access throws.
    /// Inherited lexically through MakeClosure; null outside class code.</summary>
    public Dictionary<string, string>? PrivateNameMap { get; set; }

    /// <summary>§10.2.5 — true for MethodDefinition-shaped functions (object
    /// or class methods, accessors, arrows): no own <c>prototype</c> property
    /// and no [[Construct]].</summary>
    public bool IsMethodDefinition { get; set; }

    /// <summary>True for a plain sloppy function: the only kind that carries
    /// own legacy <c>caller</c>/<c>arguments</c> accessors and that a
    /// <c>caller</c> read can expose, as the legacy function reflection
    /// proposal specifies.</summary>
    internal bool HasLegacyReflection => !IsStrict && Kind == JsFunctionKind.Normal
        && ConstructorKind == ClassConstructorKind.None
        && !IsArrow && !IsMethodDefinition && HomeObject is null;

    /// <summary>B1b-2c — function kind. Normal functions run synchronously
    /// and return their body's value. Async functions return a Promise;
    /// generator functions return a Generator object; async generators
    /// return an Async-Iterator yielding Promises.</summary>
    public JsFunctionKind Kind { get; set; } = JsFunctionKind.Normal;

    /// <summary>§14.11 / §10.2.1 — snapshot of the object Environment Records
    /// (with-objects) active when this function instance was created. Non-null
    /// only when the function's body was compiled lexically inside one or more
    /// <c>with</c> statements (<see cref="Chunk.CapturesWith"/>). The VM seeds
    /// the callee frame's with-stack from this so free-identifier references in
    /// the body still consult the enclosing with-objects, per the closure's
    /// captured environment.</summary>
    public IReadOnlyList<JsObject>? CapturedWith { get; set; }

    /// <summary>wp:M3-73 — the eval-introduced var store of the frame that created
    /// this function instance, when that frame is a non-strict function
    /// containing a direct eval (<see cref="Chunk.HasDirectEval"/>). Lets this
    /// closure resolve a free identifier through the var bindings a direct eval
    /// injected into the enclosing function's variable environment (spec scope
    /// chain) before falling back to the global object — e.g. a closure created
    /// in a parameter initializer that reads a name a sibling default's direct
    /// eval introduced. Null for the common case.</summary>
    internal EvalVarStore? CapturedEvalVarStore { get; set; }

    /// <summary>§19.2.1.1 — the caller scope of the direct eval whose code
    /// created this closure, so the closure reads and writes the eval caller's
    /// bindings. Null outside eval code.</summary>
    internal EvalScope? CapturedEvalScope { get; set; }

    /// <summary>The compiled entries of <see cref="Body"/>, set once this
    /// instance may run compiled code (see <c>JsVm.TryAdmitFunction</c>).
    /// Compiled call sites read it directly, so it is a field.</summary>
    internal Jit.JitFunctionEntry? JitEntry;

    /// <summary>wp:M3-81 — true when this is an arrow closure created (directly or
    /// transitively through enclosing arrows) inside an initializer context: a
    /// non-arrow function's parameter default region or a class field/static
    /// initializer thunk. Arrows inherit the §sec-performeval-rules-in-initializer
    /// "inside-initializer" status lexically (they have no own <c>arguments</c>),
    /// so a direct eval whose ScriptBody ContainsArguments running inside such an
    /// arrow — even when the arrow is invoked long after the initializer finished
    /// (e.g. <c>class C { x = () =&gt; eval("arguments") }; new C().x()</c>) — must
    /// still throw a SyntaxError. The VM stamps this at closure creation when the
    /// creating frame's initializer depth is non-zero. False otherwise.</summary>
    internal bool InInitializer { get; set; }

    /// <summary>§15.3.4 — an arrow's new.target, taken from the frame that
    /// created it. Arrows have no own new.target binding.</summary>
    internal JsObject? LexicalNewTarget { get; set; }

    /// <summary>§13.3.7.1 — for an arrow created (directly or through enclosing
    /// arrows) in a derived class constructor: that constructor's frame. A
    /// <c>super()</c> in the arrow constructs through it and binds its
    /// <c>this</c>.</summary>
    internal CallFrame? LexicalCtorFrame { get; set; }

    /// <summary>§10.2.1.1 — an arrow's <c>this</c>, taken from the frame that
    /// created it. <c>super</c> references in the arrow use it as the
    /// receiver. <see cref="LexicalCtorFrame"/> wins when set, because a
    /// derived constructor binds <c>this</c> later.</summary>
    internal JsValue LexicalThis { get; set; }

    public JsFunction(string name, Chunk body, int arityDeclared)
        : this(name, body, arityDeclared, Array.Empty<JsValue>())
    {
    }

    public JsFunction(string name, Chunk body, int arityDeclared, IReadOnlyList<JsValue> upvalues)
        : this(name, new FunctionCode(body), arityDeclared, upvalues)
    {
    }

    public JsFunction(string name, FunctionCode code, int arityDeclared, IReadOnlyList<JsValue> upvalues)
        : this(name, code, arityDeclared, upvalues, prototype: null)
    {
    }

    // Takes the [[Prototype]] at construction: a later SetPrototypeOf moves the
    // object to dictionary mode, where no inline cache can read `fn.call`.
    private JsFunction(string name, FunctionCode code, int arityDeclared, IReadOnlyList<JsValue> upvalues, JsObject? prototype)
        : base(prototype)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Code = code ?? throw new ArgumentNullException(nameof(code));
        ArityDeclared = arityDeclared;
        Upvalues = upvalues ?? throw new ArgumentNullException(nameof(upvalues));
    }

    /// <summary>B2-2: build a runtime-ready function instance from a compile-time
    /// template. Wires <c>[[Prototype]] = realm.FunctionPrototype</c> so the
    /// new function inherits <c>call</c>/<c>apply</c>/<c>bind</c>, then stamps
    /// the standard own properties:
    /// <list type="bullet">
    ///   <item><c>name</c> — declared name (or "" for anonymous).</item>
    ///   <item><c>length</c> — declared positional arity.</item>
    ///   <item><c>prototype</c> — fresh <c>{ constructor: thisFn }</c> object
    ///   inheriting from <see cref="JsRealm.ObjectPrototype"/>, used by
    ///   <c>new</c> as the new-target prototype per §10.2.4.</item>
    /// </list>
    /// The template object in the constant pool is never itself returned to
    /// JS — every <c>LoadFunction</c>/<c>MakeClosure</c> dispatch produces a
    /// fresh instance via this helper.</summary>
    public static JsFunction CreateInstance(
        JsRealm realm, JsFunction template, IReadOnlyList<JsValue> upvalues)
    {
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(template);
        // §27.5.1.1/§27.6.1.1/§27.7.1.1 — generator/async function objects
        // inherit from their kind's function prototype (which carries the
        // @@toStringTag consulted by Object.prototype.toString).
        var functionPrototype = template.Kind switch
        {
            JsFunctionKind.Generator => realm.GeneratorFunctionPrototype,
            JsFunctionKind.Async => realm.AsyncFunctionPrototype,
            JsFunctionKind.AsyncGenerator => realm.AsyncGeneratorFunctionPrototype,
            _ => realm.FunctionPrototype,
        };
        var fn = new JsFunction(template.Name, template.Code, template.ArityDeclared, upvalues, functionPrototype)
        {
            ConstructorKind = template.ConstructorKind,
            // HomeObject is copied through to the instance so per-call closures
            // still resolve super correctly. For class methods/ctors compiled
            // via DefineClass the template carries the slot.
            HomeObject = template.HomeObject,
            Kind = template.Kind,
            IsMethodDefinition = template.IsMethodDefinition,
            Source = template.Source,
            // wp:M3-83 — record the creating realm so the VM can run this
            // function's body with its own realm active (cross-realm execution).
            Realm = realm,
        };
        // Own-property creation order is observable (Object.getOwnPropertyNames
        // / Reflect.ownKeys) and the spec fixes it as length, then name, then
        // prototype: OrdinaryFunctionCreate (§10.2.3) sets "length" first, the
        // caller's SetFunctionName (§10.2.9) adds "name", and MakeConstructor
        // (§10.2.5) installs "prototype" last. Match that here so a class /
        // function reports ["length","name","prototype", ...].
        // `name` and `length` are non-enumerable, non-writable, configurable per §17.
        fn.DefineOwnProperty("length",
            PropertyDescriptor.Data(JsValue.Number(template.ArityDeclared), writable: false, enumerable: false, configurable: true));
        fn.DefineOwnProperty("name",
            PropertyDescriptor.Data(JsValue.String(template.Name), writable: false, enumerable: false, configurable: true));

        // Legacy `caller`/`arguments` (test262 features: [caller]): plain
        // sloppy functions carry own accessors that read the running
        // activation, as other engines do. ECMA-262 §17.1 forbids them on
        // strict functions, arrows, methods and class constructors, which keep
        // %Function.prototype%'s %ThrowTypeError% accessors.
        if (template.HasLegacyReflection)
        {
            fn.DefineOwnProperty("arguments",
                PropertyDescriptor.Accessor(realm.LegacyArgumentsGetter, null, enumerable: false, configurable: false));
            fn.DefineOwnProperty("caller",
                PropertyDescriptor.Accessor(realm.LegacyCallerGetter, null, enumerable: false, configurable: false));
        }

        // §10.2.5 MakeConstructor / §27.5.1.1 / §27.6.1.1 — the `prototype`
        // property depends on the function kind:
        //   normal      — fresh object (proto %Object.prototype%) with a
        //                 `constructor` back-link; `new f()` uses it.
        //   generator   — fresh object whose proto is %GeneratorPrototype%,
        //                 NO constructor back-link, and the descriptor is
        //                 writable/non-configurable; generators made by calling
        //                 the function inherit from it.
        //   async gen   — same shape over %AsyncGeneratorPrototype%.
        //   async       — NO prototype property at all.
        // Generator/async functions are never constructors (the VM's construct
        // path rejects them), so none of these get a constructor link.
        switch (template.Kind)
        {
            case JsFunctionKind.Generator:
                {
                    var genProto = new JsObject(realm.GeneratorPrototype);
                    fn.DefineOwnProperty("prototype",
                        PropertyDescriptor.Data(JsValue.Object(genProto), writable: true, enumerable: false, configurable: false));
                    break;
                }
            case JsFunctionKind.AsyncGenerator:
                {
                    var agenProto = new JsObject(realm.AsyncGeneratorPrototype);
                    fn.DefineOwnProperty("prototype",
                        PropertyDescriptor.Data(JsValue.Object(agenProto), writable: true, enumerable: false, configurable: false));
                    break;
                }
            case JsFunctionKind.Async:
                break; // no prototype property
            case JsFunctionKind.Normal when template.IsMethodDefinition:
                break; // methods/accessors/arrows have no prototype property
            case JsFunctionKind.Normal when template.ConstructorKind != ClassConstructorKind.None:
                // §15.7.14 ClassDefinitionEvaluation installs a class's own
                // non-writable prototype; BuildClass does that.
                break;
            default:
                {
                    var protoObj = new JsObject(realm.ObjectPrototype);
                    protoObj.DefineOwnProperty("constructor",
                        PropertyDescriptor.Data(JsValue.Object(fn), writable: true, enumerable: false, configurable: true));
                    fn.DefineOwnProperty("prototype",
                        PropertyDescriptor.Data(JsValue.Object(protoObj), writable: true, enumerable: false, configurable: false));
                    break;
                }
        }

        return fn;
    }

    public override string ToString()
        => SourceText ?? $"function {Name}({ArityDeclared}) {{ [bytecode] }}";
}

/// <summary>One instance-field initializer attached to a class constructor.
/// <see cref="FieldKey"/> is the property name to write; for a private
/// field it's the mangled name. <see cref="IsPrivate"/> selects between
/// <c>DefineOwnProperty</c> and the public <c>Set</c> path so private
/// slots become non-enumerable per spec.
/// <para>
/// wp:M3-04f — when <see cref="ComputedKey"/> is non-null the field had a
/// computed key (<c>[expr] = ...</c>) whose coerced key was resolved once at
/// class-definition time. The <see cref="Thunk"/> then merely evaluates the
/// initializer (with <c>this</c> bound to the instance) and returns the
/// value; the runtime defines the own property under
/// <see cref="ComputedKey"/>. <see cref="FieldKey"/> is unused in that case.
/// </para>
/// <para><see cref="ThunkArguments"/> are passed to <see cref="Thunk"/>: the
/// field's key when the initializer names an anonymous function from it.</para></summary>
public sealed record InstanceFieldInit(
    string FieldKey, bool IsPrivate, JsFunction Thunk, JsValue[] ThunkArguments, JsPropertyKey? ComputedKey = null);

/// <summary>
/// ES2024 §10.2.1 [[ConstructorKind]] internal slot. Distinguishes between
/// plain functions, base-class constructors, and derived-class constructors —
/// the last requires <c>super(...)</c> to bind <c>this</c> before any use.
/// </summary>
public enum ClassConstructorKind
{
    /// <summary>Plain function (non-class).</summary>
    None,
    /// <summary>Base-class constructor — pre-allocates <c>this</c> per the
    /// ordinary [[Construct]] semantics.</summary>
    Base,
    /// <summary>Derived-class constructor — <c>this</c> is uninitialized until
    /// <c>super(...)</c> completes.</summary>
    Derived,
}

/// <summary>B1b-2c — function kind, distinguishes how the body executes.
/// Set by the compiler from the AST flags and consulted by the VM when a
/// function is invoked.</summary>
public enum JsFunctionKind : byte
{
    /// <summary>Plain function — body runs synchronously.</summary>
    Normal = 0,
    /// <summary>Async function — invocation returns a Promise; the body
    /// suspends at <c>await</c> via the VM's
    /// <see cref="Starling.Js.Bytecode.Opcode.Suspend"/> opcode.</summary>
    Async = 1,
    /// <summary>Generator function — invocation returns a Generator
    /// (iterator) object; body suspends at each <c>yield</c>.</summary>
    Generator = 2,
    /// <summary>Async generator — invocation returns an Async-Iterator;
    /// body suspends at both <c>yield</c> and <c>await</c>.</summary>
    AsyncGenerator = 3,
}
