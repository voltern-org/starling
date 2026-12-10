using Starling.Js.Ast;
using Starling.Js.Lex;
using Starling.Js.Runtime;

namespace Starling.Js.Bytecode;

/// <summary>
/// B1b-2a — class declaration / expression / <c>super</c> / private
/// <c>#field</c> compilation. Lowers each class to a single
/// <see cref="Opcode.BuildClass"/> instruction whose
/// <see cref="ClassTemplate"/> describes the class shape; method bodies
/// run as ordinary JsFunctions with their
/// <see cref="JsFunction.HomeObject"/> stamped by the runtime helper.
/// </summary>
public sealed partial class JsCompiler
{
    /// <summary>True while emitting bytecode for a class method body — the
    /// compiler must then emit <see cref="Opcode.LoadThisChecked"/> for
    /// <c>this</c> references so derived-constructor uninitialized state
    /// surfaces as ReferenceError.</summary>
    private int _classMethodDepth;

    private void EmitClassDeclaration(ClassDeclaration cd)
    {
        if (!IsGlobalLexicalScope && TryResolveLocal(cd.Name.Name, out var localSlot))
        {
            // Function/block class declarations are lexical. Keep their binding
            // local so a nested IIFE class cannot resolve to a same-named outer
            // function declaration.
            EmitClassValue(cd.Name, cd.BaseClass, cd.Body, cd.Decorators, nameKeySlot: -1, bindNameToGlobal: false);
            _b.Emit(Opcode.Dup);
            EmitStoreLocalSlot(localSlot);
            _b.Emit(Opcode.Pop);
            return;
        }

        // §15.7 / §16.1.7 — a script-top ClassDeclaration is a global LEXICAL
        // binding (let-like) in the realm's declarative record, declared in TDZ
        // by GlobalDeclInstantiation. bindNameToGlobal: the VM initializes the
        // binding before static elements run so a `static { … C … }` block or
        // `static p = C.q` field sees the class; the InitGlobalLex below
        // re-initializes with the same value (idempotent).
        EmitClassValue(cd.Name, cd.BaseClass, cd.Body, cd.Decorators, nameKeySlot: -1, bindNameToGlobal: true);
        var classNameIdx = _b.AddConstant(cd.Name.Name);
        if (IsGlobalLexicalScope)
        {
            _b.EmitU16(Opcode.InitGlobalLex, classNameIdx); // pops the class value
            return;
        }

        // Fallback (non-global, unresolvable local — e.g. exotic nesting):
        // preserve the legacy global write path.
        _b.Emit(Opcode.Dup);
        _b.EmitU16(Opcode.DeclareGlobalVar, classNameIdx);
        _b.EmitU16(Opcode.StoreGlobal, classNameIdx);
        _b.Emit(Opcode.Pop);
    }

    /// <summary>§9.1.1.3 — a derived constructor's <c>this</c> binding starts
    /// uninitialized. A nested arrow sees it through a TDZ cell that
    /// <see cref="StoreLexicalThisCell"/> fills after <c>super()</c>.</summary>
    private void BindDerivedLexicalThis()
    {
        if (!IsNameCaptured(LexicalThisName) || _scopes[^1].ContainsKey(LexicalThisName))
        {
            return;
        }

        var slot = _b.ReserveLocal();
        _scopes[^1][LexicalThisName] = slot;
        _b.MarkCaptured(slot);
        _b.EmitSlot(Opcode.InitCellLocalTdz, slot);
        _b.DerivedThisSlot = slot;
    }

    private void EmitClassExpression(ClassExpression ce)
    {
        EmitClassValue(ce.Name, ce.BaseClass, ce.Body, ce.Decorators, nameKeySlot: -1);
    }

    /// <summary>§13.3.7.1 — the two halves of a <c>super[expr]</c> reference
    /// around its key: the this binding is read first (ReferenceError before
    /// super()), then the key expression runs, then MakeSuperPropertyReference
    /// reads GetSuperBase. Stack: [...] → [..., base, key].</summary>
    private void EmitSuperBaseAndKey(Expression key)
    {
        _b.Emit(Opcode.LoadSuperBase);   // this-binding check only
        _b.Emit(Opcode.Pop);
        EmitExpression(key);             // [key]
        _b.Emit(Opcode.LoadSuperBase);   // [key, base]
        _b.Emit(Opcode.Swap);            // [base, key]
    }

    private void EmitClassValue(Identifier? name, Expression? baseExpr, ClassBody body,
        IReadOnlyList<Expression> decorators, int nameKeySlot, bool bindNameToGlobal = false, string? inferredName = null)
    {
        // Class decorators are evaluated before the class scope exists.
        var classDecoratorSlots = EmitDecoratorValues(decorators);
        var sloppy = !_b.IsStrict;
        if (sloppy)
        {
            _b.Emit(Opcode.EnterClassDefinition);
        }

        // §15.7.14 ClassDefinitionEvaluation steps 3-4 — a named class (declaration
        // or expression) gets its own immutable inner binding in a class scope.
        // It is uninitialized while the heritage is evaluated and is initialized
        // to the constructor once built (the VM also stores it before static
        // elements run). Methods and the constructor capture it as an upvalue.
        // A declaration's outer binding is a separate binding the caller writes.
        var selfNameSlot = -1;
        if (name is not null)
        {
            selfNameSlot = _b.ReserveLocal();
            _b.MarkCaptured(selfNameSlot);
            _b.EmitSlot(Opcode.InitCellLocalTdz, selfNameSlot);
            PushScope();
            _scopes[^1][name.Name] = selfNameSlot;
            MarkLexical(name.Name);
            MarkConst(name.Name);
        }

        // Evaluate the base class first (if any) so it's on the stack below
        // the computed keys.
        if (baseExpr is not null)
        {
            EmitExpression(baseExpr);
        }

        var classId = ClassTemplate.NextClassId();

        // Push a private-name scope so method bodies inside this class can
        // resolve `#x` to its mangled own-property name.
        var privScope = new Dictionary<string, string>(StringComparer.Ordinal);
        _privateScopes.Push(privScope);
        try
        {
            // Collect every declared private name first so forward references
            // inside earlier method bodies resolve.
            CollectPrivateNames(body, classId, privScope);
            var preMintsPrivateNames = privScope.Count > 0
                && (body.Methods.Any(m => m.Computed) || body.Fields.Any(f => f.Computed) || HasElementDecorators(body));
            if (preMintsPrivateNames)
            {
                _b.EmitU16(Opcode.EnterClassPrivateEnvironment,
                    _b.AddConstant(privScope.Values.Distinct(StringComparer.Ordinal).ToArray()));
            }

            // Compile the constructor template (synthesizing one if absent).
            var ctorTemplate = CompileConstructorTemplate(name, baseExpr is not null, body, classId);

            // Compile each method template.
            var methodEntries = new List<MethodEntry>();
            var sharedKeySlot = -1;
            var accessorKeySlots = new Dictionary<Expression, int>(ReferenceEqualityComparer.Instance);
            // With element decorators, decorators and computed keys are
            // evaluated together in source order, and the keys wait in locals.
            var decoratedElements = new List<DecoratedElement>();
            var evaluatedKeySlots = new Dictionary<Expression, int>(ReferenceEqualityComparer.Instance);
            if (HasElementDecorators(body))
            {
                EmitElementDecoratorsAndKeys(body, decoratedElements, evaluatedKeySlots);
            }

            for (var i = 0; i < body.Methods.Count; i++)
            {
                var md = body.Methods[i];
                var entry = CompileMethodTemplate(md, classId);
                methodEntries.Add(entry);
                if (md.Computed && evaluatedKeySlots.TryGetValue(md.Key, out var evaluatedKeySlot))
                {
                    _b.EmitSlot(Opcode.LoadLocal, evaluatedKeySlot);
                    accessorKeySlots[md.Key] = evaluatedKeySlot;
                    continue;
                }

                // wp:M3-04f — for a computed key, evaluate + ToPropertyKey the
                // key expression *now* (source order) and leave the coerced key
                // on the stack for BuildClass.
                if (md.Computed)
                {
                    // An auto-accessor's getter and setter share one key node;
                    // its expression runs once and the setter reuses the key.
                    var sharesKey = i + 1 < body.Methods.Count && ReferenceEquals(body.Methods[i + 1].Key, md.Key);
                    if (i > 0 && ReferenceEquals(body.Methods[i - 1].Key, md.Key))
                    {
                        _b.EmitSlot(Opcode.LoadLocal, sharedKeySlot);
                    }
                    else
                    {
                        EmitComputedKey(md.Key);
                        _b.Emit(Opcode.ToPropertyKey);
                        if (sharesKey)
                        {
                            sharedKeySlot = _b.ReserveLocal();
                            accessorKeySlots[md.Key] = sharedKeySlot;
                            _b.Emit(Opcode.Dup);
                            EmitStoreLocalSlot(sharedKeySlot);
                        }
                    }
                }
            }

            // Compile each field initializer (instance + static).
            var fieldEntries = new List<FieldEntry>();
            for (var i = 0; i < body.Fields.Count; i++)
            {
                var f = body.Fields[i];
                var entry = CompileFieldEntry(f, classId);
                fieldEntries.Add(entry);
                if (f.Computed && evaluatedKeySlots.TryGetValue(f.Key, out var evaluatedFieldKeySlot))
                {
                    _b.EmitSlot(Opcode.LoadLocal, evaluatedFieldKeySlot);
                }
                // wp:M3-04f — computed field key: evaluate + ToPropertyKey now
                // (source order), leaving the coerced key for BuildClass.
                else if (f.Computed)
                {
                    EmitComputedKey(f.Key);
                    _b.Emit(Opcode.ToPropertyKey);
                }
                else if (entry.InitializerTakesKey)
                {
                    // An accessor's storage field reuses the key its getter
                    // and setter evaluated.
                    _b.EmitSlot(Opcode.LoadLocal, accessorKeySlots[f.AccessorKey!]);
                }
            }

            // Compile each static block.
            var staticBlockEntries = new List<StaticBlockEntry>();
            for (var i = 0; i < body.StaticBlocks.Count; i++)
            {
                var block = body.StaticBlocks[i];
                var entry = CompileStaticBlockEntry(block);
                var preceding = body.Fields.Count(f => f.IsStatic && f.Start.Offset < block.Start.Offset);
                staticBlockEntries.Add(entry with { PrecedingStaticFields = preceding });
            }

            // §15.7.14 — an anonymous class from NamedEvaluation gets its
            // name before static elements run, so pass it to BuildClass.
            var template = new ClassTemplate(
                name?.Name ?? inferredName ?? "",
                ctorTemplate,
                hasExtends: baseExpr is not null,
                methodEntries,
                fieldEntries,
                staticBlockEntries,
                classId,
                bindNameToGlobal,
                selfNameSlot)
            {
                PreMintsPrivateNames = preMintsPrivateNames,
                NameKeySlot = nameKeySlot,
                Decorators = classDecoratorSlots.Length == 0 && decoratedElements.Count == 0
                    ? null
                    : new ClassDecorators(classDecoratorSlots, decoratedElements),
            };
            _b.EmitU16(Opcode.BuildClass, _b.AddConstant(template));
            if (sloppy)
            {
                _b.Emit(Opcode.ExitClassDefinition);
            }

            // Initialize the inner class-name binding to the freshly-built
            // class. BuildClass leaves the class on the stack (the expression's
            // value); Dup so the store consumes a copy and the value remains.
            if (selfNameSlot >= 0)
            {
                _b.Emit(Opcode.Dup);
                _b.EmitSlot(Opcode.StoreCellLocal, selfNameSlot);
            }
        }
        finally
        {
            _privateScopes.Pop();
            if (name is not null)
            {
                PopScope();
            }
        }
    }

    /// <summary>Decorators proposal DecoratorListEvaluation: evaluates each
    /// decorator expression in source order into fresh local slots. A member
    /// reference also keeps its base object as the call's <c>this</c>.</summary>
    private DecoratorSlots[] EmitDecoratorValues(IReadOnlyList<Expression> decorators)
    {
        var slots = new DecoratorSlots[decorators.Count];
        // A decorator is not a link of an optional chain around the class.
        var outerChain = _chainExitJumps;
        _chainExitJumps = null;
        for (var i = 0; i < decorators.Count; i++)
        {
            var receiverSlot = -1;
            if (decorators[i] is SuperPropertyExpression superMember)
            {
                // As in a super.method() call, the receiver is the current this.
                EmitExpression(new ThisExpression(superMember.Start, superMember.End));
                receiverSlot = _b.ReserveLocal();
                EmitStoreLocalSlot(receiverSlot);
                EmitSuperProperty(superMember);
            }
            else if (decorators[i] is MemberExpression member)
            {
                // An optional chain roots here: a nullish link yields an
                // undefined decorator, which the call then rejects.
                receiverSlot = _b.ReserveLocal();
                _chainExitJumps = HasOptionalLink(member) ? new List<int>() : null;
                if (_chainExitJumps is not null)
                {
                    _b.Emit(Opcode.LoadUndefined);
                    EmitStoreLocalSlot(receiverSlot);
                }

                try
                {
                    // Only an unparenthesized member or call base continues the chain.
                    if (member.Object is MemberExpression or CallExpression && !member.Object.IsParenthesized)
                    {
                        EmitExpression(member.Object);
                    }
                    else
                    {
                        EmitNonChainSubexpression(member.Object);
                    }

                    if (member.Optional)
                    {
                        _b.Emit(Opcode.Dup);
                        var notNullish = _b.EmitJump(Opcode.JumpIfNotNullish);
                        _b.Emit(Opcode.Pop);
                        _b.Emit(Opcode.LoadUndefined);
                        RouteChainExitJump(_b.EmitJump(Opcode.Jump));
                        _b.PatchJump(notNullish);
                    }

                    _b.Emit(Opcode.Dup);
                    EmitStoreLocalSlot(receiverSlot);
                    if (!member.Computed && member.Property is PrivateNameExpression pne)
                    {
                        _b.EmitU16(Opcode.PrivateGet, _b.AddConstant(ResolvePrivateName(pne.Name, pne.Start)));
                    }
                    else if (member.Computed)
                    {
                        EmitNonChainSubexpression(member.Property);
                        _b.Emit(Opcode.LoadComputed);
                    }
                    else
                    {
                        _b.EmitProperty(Opcode.LoadProperty, _b.AddConstant(((Identifier)member.Property).Name));
                    }
                }
                finally
                {
                    if (_chainExitJumps is not null)
                    {
                        foreach (var jump in NodeLists.Each(_chainExitJumps))
                        {
                            _b.PatchJump(jump);
                        }
                    }

                    _chainExitJumps = null;
                }
            }
            else
            {
                EmitExpression(decorators[i]);
            }

            var functionSlot = _b.ReserveLocal();
            EmitStoreLocalSlot(functionSlot);
            slots[i] = new DecoratorSlots(functionSlot, receiverSlot);
        }

        _chainExitJumps = outerChain;
        return slots;
    }

    private static bool HasElementDecorators(ClassBody body)
        => body.Methods.Any(m => m.Decorators.Count > 0) || body.Fields.Any(f => f.Decorators.Count > 0);

    /// <summary>Decorators proposal ClassDefinitionEvaluation: walks the class
    /// elements in source order, evaluating each element's decorators and then
    /// its computed key into a local. An auto-accessor's decorators sit on its
    /// storage field and its getter and setter share one key.</summary>
    private void EmitElementDecoratorsAndKeys(ClassBody body, List<DecoratedElement> decorated,
        Dictionary<Expression, int> keySlots)
    {
        var accessorFields = new Dictionary<Expression, PropertyField>(ReferenceEqualityComparer.Instance);
        foreach (var f in NodeLists.Each(body.Fields))
        {
            if (f.AccessorKey is not null)
            {
                accessorFields[f.AccessorKey] = f;
            }
        }

        var elements = new List<(int Offset, Expression Key, bool Computed, IReadOnlyList<Expression> Decorators, DecoratedElementKind Kind, int Index)>();
        for (var i = 0; i < body.Methods.Count; i++)
        {
            var md = body.Methods[i];
            if (i > 0 && ReferenceEquals(body.Methods[i - 1].Key, md.Key))
            {
                continue; // the setter of an auto-accessor, handled with its getter
            }

            if (accessorFields.TryGetValue(md.Key, out var storage))
            {
                elements.Add((md.Start.Offset, md.Key, md.Computed, storage.Decorators, DecoratedElementKind.Accessor, i));
                continue;
            }

            var kind = md.Kind switch
            {
                MethodKind.Method => DecoratedElementKind.Method,
                MethodKind.Get => DecoratedElementKind.Getter,
                MethodKind.Set => DecoratedElementKind.Setter,
                _ => throw new System.Diagnostics.UnreachableException(),
            };
            elements.Add((md.Start.Offset, md.Key, md.Computed, md.Decorators, kind, i));
        }

        for (var i = 0; i < body.Fields.Count; i++)
        {
            var f = body.Fields[i];
            if (f.AccessorKey is null)
            {
                elements.Add((f.Start.Offset, f.Key, f.Computed, f.Decorators, DecoratedElementKind.Field, i));
            }
        }

        foreach (var e in elements.OrderBy(e => e.Offset))
        {
            if (e.Decorators.Count > 0)
            {
                decorated.Add(new DecoratedElement(EmitDecoratorValues(e.Decorators), e.Kind, e.Index));
            }

            if (e.Computed)
            {
                EmitComputedKey(e.Key);
                _b.Emit(Opcode.ToPropertyKey);
                var slot = _b.ReserveLocal();
                EmitStoreLocalSlot(slot);
                keySlots[e.Key] = slot;
            }
        }
    }

    private static void CollectPrivateNames(ClassBody body, int classId, Dictionary<string, string> scope)
    {
        if (body.Constructor is not null)
        {
            AddIfPrivate(body.Constructor.Key, classId, scope);
        }

        foreach (var m in NodeLists.Each(body.Methods))
        {
            AddIfPrivate(m.Key, classId, scope);
        }

        foreach (var f in NodeLists.Each(body.Fields))
        {
            AddIfPrivate(f.Key, classId, scope);
        }

        static void AddIfPrivate(Expression key, int classId, Dictionary<string, string> scope)
        {
            if (key is PrivateNameExpression pne)
            {
                scope[pne.Name] = ClassTemplate.MangledPrivateName(classId, pne.Name);
            }
        }
    }

    /// <summary>Whether §7.3.33 InitializeInstanceElements has work for this
    /// class: an instance field, or an instance private method or accessor.</summary>
    private static bool HasInstanceElements(ClassBody body)
    {
        foreach (var field in body.Fields)
        {
            if (!field.IsStatic)
            {
                return true;
            }
        }

        foreach (var method in body.Methods)
        {
            if (!method.IsStatic && !method.Computed && method.Key is PrivateNameExpression)
            {
                return true;
            }
        }

        return false;
    }

    private JsFunction CompileConstructorTemplate(
        Identifier? className, bool hasExtends, ClassBody body, int classId)
    {
        var sub = new JsCompiler(parent: this);
        sub._b.IsStrict = true; // §15.7 — class constructor bodies are strict
        sub._privateScopes.Push(_privateScopes.Peek());
        sub._classMethodDepth = 1;
        MethodDefinition? userCtor = body.Constructor;
        IReadOnlyList<Expression> parameters;
        BlockStatement bodyBlock;
        var synthesizedDerived = false;
        if (userCtor is null)
        {
            // Synthesize a default constructor.
            if (hasExtends)
            {
                // Special-cased emission below — forwards all caller args via
                // Opcode.LoadCallerArgs to avoid needing rest-param support.
                synthesizedDerived = true;
                parameters = Array.Empty<Expression>();
                var pos = new JsPosition(0, 1, 1);
                bodyBlock = new BlockStatement(Array.Empty<Statement>(), pos, pos);
            }
            else
            {
                var pos = new JsPosition(0, 1, 1);
                parameters = Array.Empty<Expression>();
                bodyBlock = new BlockStatement(Array.Empty<Statement>(), pos, pos);
            }
        }
        else
        {
            parameters = userCtor.Params;
            bodyBlock = WithParsedBody(userCtor.Body).Block;
        }

        // wp:M3-04c2 — run the same mutated-capture → Cell promotion the plain
        // function-body pipeline runs (JsCompiler.EmitFunctionBody). Capture
        // analysis must precede BindFunctionParameters so a captured + mutated
        // constructor parameter is promoted to a Cell (PromoteParamCell).
        sub.RunCaptureAnalysisForFunction(parameters, bodyBlock.Body);
        // §10.2.2 [[Construct]] step 6 — a base constructor runs
        // InitializeInstanceElements before its parameter defaults. A derived
        // constructor runs them right after super(...). A class without
        // instance elements has nothing to initialize: BuildClass sets no
        // initializers or brands, and decorators cannot add any.
        var hasInstanceElements = HasInstanceElements(body);
        if (!hasExtends && hasInstanceElements)
        {
            sub._b.Emit(Opcode.RunFieldInits);
        }

        // wp:M3-81 — a class constructor is a non-arrow function; its parameter
        // default region is an initializer context for the eval ContainsArguments rule.
        sub.BindFunctionParameters(parameters, markInitializer: true, selfName: null, derivedConstructor: hasExtends);
        sub.SeparateBodyVarsFromParameters(parameters, bodyBlock.Body);

        if (synthesizedDerived)
        {
            // super(...arguments) — push args array, CallSuperCtor, BindThis,
            // RunFieldInits. Mirrors EmitSuperCall's emission sequence.
            sub._b.Emit(Opcode.LoadSuperConstructor);
            sub._b.Emit(Opcode.LoadCallerArgs);
            sub._b.Emit(Opcode.CallSuperCtor);
            sub._b.Emit(Opcode.Dup);
            sub._b.Emit(Opcode.BindThis);
            if (hasInstanceElements)
            {
                sub._b.Emit(Opcode.RunFieldInits);
            }

            sub._b.Emit(Opcode.Pop);
        }
        else
        {
            // wp:M3-04c2 — pre-allocate Cell slots for captured var/let/const
            // and hoist nested function declarations, exactly like
            // EmitFunctionBody, so closures formed in the constructor body
            // capture a shared cell instead of a raw value.
            sub.PreallocateCapturedVarBindings(bodyBlock.Body);
            sub.HoistVarDeclarations(bodyBlock.Body);
            sub.HoistLexicalDeclarations(bodyBlock.Body); // TDZ
            sub.HoistFunctionDeclarations(bodyBlock.Body);
            // wp:M3-20 — class constructors are non-arrow functions; give them
            // an `arguments` object when the body reads it.
            sub.MaybeBindArguments(parameters, bodyBlock.Body);
            // §10.2.1.1 — box `this` for a nested arrow. A derived ctor's cell
            // is in TDZ until super() binds `this` and EmitSuperCall stores it
            // (StoreLexicalThisCell), so an arrow reading `this` before that
            // throws ReferenceError.
            if (hasExtends)
            {
                sub.BindDerivedLexicalThis();
            }
            else
            {
                sub.MaybeBindLexicalThis();
            }
            foreach (var s in NodeLists.Each(bodyBlock.Body))
            {
                sub.EmitStatement(s);
            }
        }

        sub._b.Emit(Opcode.ReturnUndefined);
        // §16.1.7 — stamp the in-scope private names so a direct eval in the
        // constructor body can resolve them. Captured before popping the scope.
        sub._b.PrivateNameScope = sub.FlattenPrivateScopes();
        sub._privateScopes.Pop();

        var arity = CountSimpleParams(parameters);
        var ctorName = className?.Name ?? "";
        var chunk = sub._b.Build(ctorName);
        var template = new JsFunction(ctorName, chunk, arity)
        {
            ConstructorKind = hasExtends ? ClassConstructorKind.Derived : ClassConstructorKind.Base,
            Source = body.SourceText,
            Captures = [.. sub._upvalues],
        };
        return template;
    }

    /// <summary>Emit the parameters and body of a class method or accessor
    /// into this compiler, which compiles nothing else. §15.7 — the caller has
    /// marked the code strict.</summary>
    private void EmitMethodBody(MethodDefinition md)
    {
        var body = StatementsOf(md.Body);
        // wp:M3-04c2 — method/accessor bodies use the same mutated-capture →
        // Cell pipeline as plain functions (JsCompiler.EmitFunctionBody).
        // Capture analysis must precede BindFunctionParameters so a captured +
        // mutated method parameter is promoted to a Cell (PromoteParamCell).
        RunCaptureAnalysisForFunction(md.Params, body);
        // wp:M3-81 — a class method/accessor is a non-arrow function; its parameter
        // default region is an initializer context for the eval ContainsArguments rule.
        BindFunctionParameters(md.Params, markInitializer: true, selfName: null, derivedConstructor: false);
        SeparateBodyVarsFromParameters(md.Params, body);
        PreallocateCapturedVarBindings(body);
        HoistVarDeclarations(body);
        HoistLexicalDeclarations(body); // TDZ
        HoistFunctionDeclarations(body);
        // wp:M3-20 — methods/accessors are non-arrow functions; synthesize an
        // `arguments` object when the body reads it.
        MaybeBindArguments(md.Params, body);
        // §10.2.1.1 — box `this` for a nested arrow that reads it (the common
        // `method(){ ... () => this.#x ... }` private-access case).
        MaybeBindLexicalThis();
        // §10.2.1.3 — synchronous parameter-binding prologue boundary for
        // generator / async / async-generator methods; see EmitFunctionBody.
        EmitPrologueEndIfSuspendable(md.Async, md.Generator);
        _currentIsAsyncGenerator = md.Async && md.Generator;
        _tailCallsAllowed = !md.Async && !md.Generator;
        foreach (var s in NodeLists.Each(body))
        {
            EmitStatement(s);
        }

        _b.Emit(Opcode.ReturnUndefined);
        // §16.1.7 — stamp in-scope private names for a direct eval in the body.
        _b.PrivateNameScope = FlattenPrivateScopes();
    }

    private MethodEntry CompileMethodTemplate(
        MethodDefinition md, int classId)
    {
        // wp:M3-04f — computed keys have no statically-known name; the
        // coerced key is supplied at BuildClass time. Use "" as the function
        // name (the runtime stamps the real name when it knows the key).
        string keyName = md.Computed ? "" : md.Key switch
        {
            Identifier id => id.Name,
            StringLiteral sl => sl.Value,
            NumericLiteral nl => JsValue.ToStringValue(JsValue.Number(nl.Value)),
            PrivateNameExpression pne => pne.Name,
            _ => throw new NotSupportedException($"method key kind '{md.Key.GetType().Name}'"),
        };
        var arity = CountSimpleParams(md.Params);
        var scope = DescribeScopeFor(md.Params, md.Body, isArrow: false);
        var code = CodeFor(new DeferredMethod(scope, md, keyName), md, md.Params, md.Body);
        var template = new JsFunction(keyName, code, arity, Array.Empty<JsValue>())
        {
            // Generator / async / async-generator methods run through the same
            // Suspend-based machinery as standalone functions; the runtime
            // wrapper is selected by JsFunction.Kind (copied in CreateInstance).
            Kind = ResolveFunctionKind(md.Async, md.Generator),
            Source = md.SourceText,
            IsMethodDefinition = md.Kind is not MethodKind.Constructor,
            Captures = SourcesOf(scope),
        };
        var kind = md.Kind switch
        {
            MethodKind.Get => ClassMethodKind.Get,
            MethodKind.Set => ClassMethodKind.Set,
            _ => ClassMethodKind.Method,
        };
        string? staticKey = null;
        string? mangled = null;
        if (md.Computed)
        {
            // Both keys stay null; BuildClass reads the coerced key off the stack.
        }
        else if (md.Key is PrivateNameExpression pne2)
        {
            mangled = ClassTemplate.MangledPrivateName(classId, pne2.Name);
        }
        else
        {
            staticKey = keyName;
        }
        return new MethodEntry(staticKey, mangled, kind, md.IsStatic, template, md.Computed);
    }

    private FieldEntry CompileFieldEntry(
        PropertyField field, int classId)
    {
        string? staticKey = null;
        string? mangled = null;
        if (field.Computed)
        {
            // wp:M3-04f — computed key resolved at BuildClass time; both keys
            // stay null.
        }
        else if (field.Key is PrivateNameExpression pne)
        {
            mangled = ClassTemplate.MangledPrivateName(classId, pne.Name);
        }
        else
        {
            staticKey = field.Key switch
            {
                Identifier id => id.Name,
                StringLiteral sl => sl.Value,
                NumericLiteral nl => JsValue.ToStringValue(JsValue.Number(nl.Value)),
                _ => throw new NotSupportedException($"field key kind '{field.Key.GetType().Name}'"),
            };
        }

        if (field.Initializer is null)
        {
            return new FieldEntry(staticKey, mangled, field.IsStatic, null, InitializerTakesKey: false, field.Computed);
        }

        // §15.7.1 Static Semantics: Early Errors — "It is a Syntax Error if
        // ContainsArguments of Initializer is true." A class field initializer
        // may not reference `arguments` (the binding does not extend into a
        // field's initializer); ContainsArguments recurses through arrow
        // functions but stops at ordinary function boundaries — exactly what
        // ContainsArguments computes. (The PropertyName is excluded, so a computed key
        // referencing `arguments` is unaffected.)
        if (CaptureAnalysis.ContainsArguments(field.Initializer))
        {
            throw new Parse.JsParseException(
                "'arguments' is not allowed in a class field initializer", field.Initializer.Start);
        }

        // Compile the initializer thunk.
        //   Static / non-computed keys: `this.<key> = <init>` (or
        //   DefinePrivateField for private fields) — the key is baked in.
        //   Computed keys (wp:M3-04f): just `return <init>` — the runtime owns
        //   the (already-coerced) key and performs the define.
        var sub = new JsCompiler(parent: this);
        sub._b.IsStrict = true; // §15.7 — field initializers are strict
        // wp:M3-81 — §sec-performeval-rules-in-initializer: a direct eval inside a
        // class field initializer is subject to the ContainsArguments early error.
        // Mark the thunk so the VM seeds the initializer depth at frame entry.
        sub._b.IsInitializer = true;
        sub._privateScopes.Push(_privateScopes.Peek());
        sub._classMethodDepth = 1;
        // wp:M3-04c2 — the field-init thunk is a single expression, but run the
        // same capture analysis the function-body pipeline runs so any nested
        // closure inside the initializer that mutates a captured binding is
        // treated identically to plain functions. (The thunk has no params /
        // statement-level declarations, so no preallocate/hoist is required.)
        sub.RunCaptureAnalysisForFunction(
            Array.Empty<Expression>(),
            new[] { (Statement)new ExpressionStatement(field.Initializer, field.Initializer.Start, field.Initializer.End) });
        // §10.2.1.1 — box `this` (the instance / constructor) for a nested arrow
        // inside the initializer (e.g. `#f = () => this.#g`).
        sub.MaybeBindLexicalThis();
        // §15.7.10 step 3 — NamedEvaluation with the field's name. A computed
        // name arrives as the thunk's first argument.
        var takesKey = field.FunctionName is null && IsAnonymousFunctionDefinition(field.Initializer);
        if (field.Computed)
        {
            EmitInitializer();
            sub._b.Emit(Opcode.Return);
        }
        else
        {
            sub._b.Emit(Opcode.LoadThis);
            EmitInitializer();
            if (mangled is not null)
            {
                sub._b.EmitU16(Opcode.DefinePrivateField, sub._b.AddConstant(mangled));
            }
            else
            {
                // §7.3.6 CreateDataPropertyOrThrow, not [[Set]]: an inherited
                // setter must not run.
                sub._b.EmitProperty(Opcode.DefineDataProperty, sub._b.AddConstant(staticKey!));
                sub._b.Emit(Opcode.Pop);
            }
            sub._b.Emit(Opcode.ReturnUndefined);
        }
        // §16.1.7 — stamp in-scope private names for a direct eval in the init.
        sub._b.PrivateNameScope = sub.FlattenPrivateScopes();
        sub._privateScopes.Pop();

        void EmitInitializer()
        {
            if (!takesKey)
            {
                sub.EmitNamedEvaluation(field.Initializer, field.FunctionName ?? "");
                return;
            }

            sub._b.Emit(Opcode.LoadCallerArgs);
            sub.EmitExpression(new NumericLiteral(0, field.Start, field.Start));
            sub._b.Emit(Opcode.LoadComputed);       // [key]
            sub.EmitNamedEvaluationByKey(field.Initializer); // [key, fn]
            sub._b.Emit(Opcode.SetFunctionNameComputed);
            sub._b.Emit(Opcode.Swap);
            sub._b.Emit(Opcode.Pop);                // [fn]
        }

        var chunk = sub._b.Build($"#field-init:{(staticKey ?? mangled ?? "[computed]")}");
        var initTemplate = new JsFunction("", chunk, 0) { Captures = [.. sub._upvalues] };
        return new FieldEntry(staticKey, mangled, field.IsStatic, initTemplate, takesKey, field.Computed);
    }

    private StaticBlockEntry CompileStaticBlockEntry(BlockStatement block)
    {
        var sub = new JsCompiler(parent: this);
        sub._b.IsStrict = true; // §15.7 — static blocks are strict
        // wp:M3-81 — §sec-performeval-rules-in-initializer: a direct eval inside a
        // static initializer block is subject to the ContainsArguments early error.
        sub._b.IsInitializer = true;
        sub._privateScopes.Push(_privateScopes.Peek());
        sub._classMethodDepth = 1;
        // wp:M3-04c2 — static-block bodies run their own statement list and so
        // need the same mutated-capture → Cell promotion + function hoisting as
        // plain function bodies.
        sub.RunCaptureAnalysisForFunction(Array.Empty<Expression>(), block.Body);
        sub.PreallocateCapturedVarBindings(block.Body);
        sub.HoistVarDeclarations(block.Body);
        sub.HoistLexicalDeclarations(block.Body); // TDZ
        sub.HoistFunctionDeclarations(block.Body);
        // §10.2.1.1 — box `this` (the constructor) for a nested arrow.
        sub.MaybeBindLexicalThis();
        foreach (var s in NodeLists.Each(block.Body))
        {
            sub.EmitStatement(s);
        }

        sub._b.Emit(Opcode.ReturnUndefined);
        // §16.1.7 — stamp in-scope private names for a direct eval in the block.
        sub._b.PrivateNameScope = sub.FlattenPrivateScopes();
        sub._privateScopes.Pop();
        var chunk = sub._b.Build("#static-block");
        var tmpl = new JsFunction("", chunk, 0) { Captures = [.. sub._upvalues] };
        return new StaticBlockEntry(tmpl);
    }

    // -------------------------------------------------------------- super.x
    private void EmitSuperProperty(SuperPropertyExpression sp)
    {
        if (sp.Computed)
        {
            // wp:M3-04h — super[expr]: evaluate the key, then resolve through the
            // home object's prototype with `this` as the receiver at runtime.
            EmitSuperBaseAndKey(sp.Property);
            _b.Emit(Opcode.LoadSuperComputed);
            return;
        }
        var name = ((Identifier)sp.Property).Name;
        _b.EmitU16(Opcode.LoadSuperProperty, _b.AddConstant(name));
    }

    private void EmitSuperCall(SuperCallExpression sc)
    {
        // §13.3.7.1 — GetSuperConstructor runs before the arguments are
        // evaluated; the IsConstructor check runs after them, in CallSuperCtor.
        _b.Emit(Opcode.LoadSuperConstructor);
        EmitArgsAsArray(sc.Arguments);
        _b.Emit(Opcode.CallSuperCtor);
        // Stack: [constructed]. Bind as this.
        _b.Emit(Opcode.Dup);
        _b.Emit(Opcode.BindThis);
        // §10.2.1.1 — `this` is now bound; refresh the lexical-this Cell so any
        // arrow created after super() observes the constructed instance.
        StoreLexicalThisCell();
        // In an arrow, `this` reads go through the enclosing constructor's
        // lexical-this cell; refresh it with the bound value.
        if (_b.IsArrow && TryResolveUpvalue(LexicalThisName, out var thisUp))
        {
            _b.Emit(Opcode.LoadThis);
            _b.EmitUpvalue(Opcode.StoreUpvalue, thisUp);
        }
        // Run instance field initializers immediately after super() per spec.
        _b.Emit(Opcode.RunFieldInits);
        // The value of `super(...)` as an expression is the constructed
        // object — leave it on the stack so an enclosing ExpressionStatement
        // can pop it.
    }

    /// <summary>§16.1.7 — flatten every private-name scope visible at this point
    /// (this compiler's <c>_privateScopes</c> plus the enclosing-compiler chain)
    /// into a single name→mangled map. Stamped onto a method/ctor/field/static
    /// body's chunk so a direct <c>eval</c> in it can resolve the enclosing
    /// class's private names. Returns null when no private names are in scope.
    /// Inner scopes override outer ones (added first, then not overwritten).</summary>
    private Dictionary<string, string>? FlattenPrivateScopes()
    {
        Dictionary<string, string>? flat = null;
        void Merge(Dictionary<string, string> scope)
        {
            foreach (var kv in scope)
            {
                flat ??= new Dictionary<string, string>(StringComparer.Ordinal);
                flat.TryAdd(kv.Key, kv.Value); // inner (visited first) wins
            }
        }
        for (var c = this; c is not null; c = c.LiveParent)
        {
            foreach (var scope in c._privateScopes)
            {
                Merge(scope);
            }

            if (c._enclosure is RecordedEnclosure { Scope.PrivateNames: { } recorded })
            {
                foreach (var kv in recorded)
                {
                    flat ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    flat.TryAdd(kv.Key, kv.Value);
                }
            }
        }

        return flat;
    }

    /// <summary>Resolve a private name (<c>#name</c>) to its mangled own
    /// property key. A reference to a private name not declared in any
    /// enclosing class scope is an early SyntaxError (§15.7.1
    /// AllPrivateIdentifiersValid), so this throws <see cref="Parse.JsParseException"/>.</summary>
    internal string ResolvePrivateName(string privateName, JsPosition at)
    {
        for (var c = this; c is not null; c = c.LiveParent)
        {
            foreach (var scope in c._privateScopes)
            {
                if (scope.TryGetValue(privateName, out var mangled))
                {
                    return mangled;
                }
            }

            if (c._enclosure is RecordedEnclosure { Scope.PrivateNames: { } recorded }
                && recorded.TryGetValue(privateName, out var outer))
            {
                return outer;
            }
        }
        throw new Parse.JsParseException(
            $"private name '{privateName}' is not declared in any enclosing class scope", at);
    }
}
