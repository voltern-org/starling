using Starling.Js.Runtime;

namespace Starling.Js.Bytecode;

/// <summary>
/// B1b-2a — compile-time description of a class. Stored as a constant-pool
/// entry and consumed at runtime by <see cref="Opcode.BuildClass"/>, which
/// allocates the constructor, installs methods/fields, and wires the
/// <c>[[Prototype]]</c> chain.
/// </summary>
/// <remarks>
/// <para>
/// Method bodies, field initializers, and static blocks are all compiled as
/// <see cref="JsFunction"/> templates. At <c>BuildClass</c> time the VM
/// wraps each into a runtime instance with the constructor's
/// <see cref="JsFunction.HomeObject"/> slot pointing at the appropriate
/// owner (prototype for instance members, constructor for static members).
/// </para>
/// <para>
/// Private slot lookups use a class-unique mangled name produced by
/// <see cref="MangledPrivateName"/> — instances store their private slots
/// as string-keyed own properties under that mangled key, so the existing
/// <see cref="JsObject"/> property machinery is reused with no extra
/// allocations.
/// </para>
/// </remarks>
public sealed class ClassTemplate
{
    /// <summary>Source-level name (or "" for anonymous class expressions).</summary>
    public string Name { get; }

    /// <summary>Constructor function template — already stamped with the
    /// appropriate <see cref="ClassConstructorKind"/>. May be a synthesized
    /// default for classes that omit the <c>constructor</c> member.</summary>
    public JsFunction ConstructorTemplate { get; }

    /// <summary>True if the class has an <c>extends</c> clause. The VM
    /// expects a base-class value on top of the stack before
    /// <see cref="Opcode.BuildClass"/>.</summary>
    public bool HasExtends { get; }

    public IReadOnlyList<MethodEntry> Methods { get; }
    public IReadOnlyList<FieldEntry> Fields { get; }
    public IReadOnlyList<StaticBlockEntry> StaticBlocks { get; }
    /// <summary>Number of upvalue snapshots the parent frame must push for
    /// the constructor itself (since the constructor is built first).</summary>
    public int ConstructorUpvalueCount { get; }

    /// <summary>Class-unique id stamped into private-name keys so two
    /// classes that declare <c>#x</c> can't collide.</summary>
    public int ClassId { get; }

    /// <summary>True for class <em>declarations</em>: the constructor is bound
    /// to its <see cref="Name"/> before static fields and blocks run, so static
    /// elements can reference the class by name (§15.7.14 ClassDefinition
    /// Evaluation binds the class name before static element evaluation). Named
    /// class <em>expressions</em> leave this false because their name stays
    /// scoped to the body.</summary>
    public bool BindNameToGlobal { get; }

    /// <summary>§15.7.14 — for a named class <em>expression</em>, the parent
    /// frame's captured local slot that backs the inner class-name binding (a
    /// <c>Cell</c>). <c>BuildClass</c> stores the freshly-built constructor into
    /// that cell <em>before</em> running static field initializers and static
    /// blocks, so <c>static x = new Inner()</c> sees the class by name. -1 when
    /// there is no inner-name binding (anonymous class, or a declaration whose
    /// name is bound to a global instead).</summary>
    public int SelfNameSlot { get; }

    /// <summary>True when an <see cref="Opcode.EnterClassPrivateEnvironment"/>
    /// before the computed keys already minted this evaluation's private
    /// brands; <c>BuildClass</c> then uses that environment.</summary>
    public required bool PreMintsPrivateNames { get; init; }

    /// <summary>For an anonymous class named by a computed property key, the
    /// local slot holding that key; -1 otherwise. <c>BuildClass</c> names the
    /// class from it before decorators and static elements run.</summary>
    public required int NameKeySlot { get; init; }

    /// <summary>The local slots holding evaluated decorator values, or null
    /// when neither the class nor any element is decorated.</summary>
    public required ClassDecorators? Decorators { get; init; }

    public ClassTemplate(
        string name,
        JsFunction constructorTemplate,
        int constructorUpvalueCount,
        bool hasExtends,
        IReadOnlyList<MethodEntry> methods,
        IReadOnlyList<FieldEntry> fields,
        IReadOnlyList<StaticBlockEntry> staticBlocks,
        int classId,
        bool bindNameToGlobal = false,
        int selfNameSlot = -1)
    {
        ConstructorUpvalueCount = constructorUpvalueCount;
        Name = name ?? throw new ArgumentNullException(nameof(name));
        ConstructorTemplate = constructorTemplate ?? throw new ArgumentNullException(nameof(constructorTemplate));
        HasExtends = hasExtends;
        Methods = methods ?? throw new ArgumentNullException(nameof(methods));
        Fields = fields ?? throw new ArgumentNullException(nameof(fields));
        StaticBlocks = staticBlocks ?? throw new ArgumentNullException(nameof(staticBlocks));
        ClassId = classId;
        BindNameToGlobal = bindNameToGlobal;
        SelfNameSlot = selfNameSlot;
    }

    private static int s_nextClassId;
    public static int NextClassId() => System.Threading.Interlocked.Increment(ref s_nextClassId);

    /// <summary>Produce the mangled own-property key used to store a
    /// private slot. The "@@PC" prefix is reserved ("@" is not a valid
    /// JS IdentifierName start) so the name can never collide with a
    /// user-visible string key.</summary>
    public static string MangledPrivateName(int classId, string privateName)
        => "@@PC" + classId.ToString(System.Globalization.CultureInfo.InvariantCulture) + privateName;
}

/// <summary>One method definition compiled for a class. Computed-key
/// methods (wp:M3-04f) leave both <see cref="StaticKey"/> and
/// <see cref="MangledPrivateKey"/> null, set <see cref="IsComputed"/>, and
/// rely on the parent frame pushing the already-coerced property key onto
/// the stack (below this entry's upvalues) for <see cref="Opcode.BuildClass"/>
/// to consume.</summary>
public sealed record MethodEntry(
    string? StaticKey,
    string? MangledPrivateKey,
    ClassMethodKind Kind,
    bool IsStatic,
    JsFunction Template,
    int UpvalueCount,
    bool IsComputed = false);

public enum ClassMethodKind
{
    Method,
    Get,
    Set,
}

/// <summary>One field declaration compiled for a class. Field initializers
/// are wrapped in zero-arg <see cref="JsFunction"/> bodies so they execute
/// with <c>this</c> = instance (or constructor, for statics). When
/// <see cref="InitializerTakesKey"/> is set, the element name is known only at
/// run time: the parent frame pushes the coerced key below this entry's
/// upvalues and the initializer receives it as its first argument to name an
/// anonymous function.</summary>
public sealed record FieldEntry(
    string? StaticKey,           // null for private or computed
    string? MangledPrivateKey,   // non-null for private fields
    bool IsStatic,
    JsFunction? InitializerTemplate,  // null when the field has no initializer
    int UpvalueCount,
    bool InitializerTakesKey,
    // wp:M3-04f — computed-key field. The already-coerced property key is
    // pushed onto the stack (below this entry's upvalues) for BuildClass to
    // consume. For computed fields the InitializerTemplate, when present,
    // simply evaluates the initializer expression (with `this` bound) and
    // *returns* the value rather than self-storing under a baked key.
    bool IsComputed = false);

/// <summary>One <c>static { ... }</c> initialization block. Compiled as a
/// zero-arg <see cref="JsFunction"/> whose <c>this</c> is the constructor.
/// <see cref="PrecedingStaticFields"/> counts the static fields declared
/// before the block, so blocks and static fields run in source order.</summary>
public sealed record StaticBlockEntry(JsFunction Template, int UpvalueCount, int PrecedingStaticFields = 0);

/// <summary>Decorators proposal: the decorators of a class and of its
/// elements. Each list holds local slots in source order; the VM calls them
/// in reverse order. <see cref="Elements"/> is in source order.</summary>
public sealed record ClassDecorators(IReadOnlyList<DecoratorSlots> ClassSlots, IReadOnlyList<DecoratedElement> Elements);

/// <summary>The locals holding one evaluated decorator and the <c>this</c> it
/// is called with; <see cref="Receiver"/> is -1 for undefined.</summary>
public sealed record DecoratorSlots(int Function, int Receiver);

/// <summary>One decorated class element. <see cref="Index"/> is an index into
/// <see cref="ClassTemplate.Methods"/> for a method, getter, setter or
/// auto-accessor (its getter; the setter follows it), and into
/// <see cref="ClassTemplate.Fields"/> for a field.</summary>
public sealed record DecoratedElement(IReadOnlyList<DecoratorSlots> Slots, DecoratedElementKind Kind, int Index);

public enum DecoratedElementKind
{
    Unknown,
    Method,
    Getter,
    Setter,
    Field,
    Accessor,
}
