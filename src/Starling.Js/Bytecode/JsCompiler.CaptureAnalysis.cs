using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Starling.Js.Ast;
using Starling.Js.Lex;

namespace Starling.Js.Bytecode;

/// <summary>
/// Static analysis that decides which of a function's own locals must use
/// shared <see cref="Starling.Js.Runtime.Cell"/> storage rather than plain slot
/// storage.
/// </summary>
/// <remarks>
/// <para>
/// A local is "captured" iff some nested function (or class method / field
/// initializer / arrow / static block) inside the same function body
/// references the name as a free variable — i.e. the name isn't shadowed
/// by an inner declaration.
/// </para>
/// <para>
/// The analysis runs once per <see cref="JsCompiler"/> instance, before
/// any bytecode is emitted. Captured locals are recorded by name; the
/// compiler then consults the set at declaration sites (params + var/let
/// decls + function-decl hoists) and either marks the slot as a cell or
/// leaves it as a plain slot. Non-captured locals stay fast — no boxing.
/// One instance serves every compiler that runs in one pass over a script,
/// a module or a function compiled at its first call, so the free names of
/// each nested function are computed once per pass.
/// </para>
/// </remarks>
internal sealed class CaptureAnalysis
{
    /// <summary>The free names of each nested function, keyed by the identity
    /// of its parameter list and body. A function's free names depend only on
    /// that source, so the compilers that share this instance walk each
    /// function body once instead of once per enclosing function.</summary>
    private readonly Dictionary<(object Params, object Body), FunctionFacts> _freeNames =
        new(FunctionKeyComparer.Instance);

    /// <summary>The facts every compile of one syntax tree has found, or null.
    /// A cached tree compiles once per load, and its nested functions' facts
    /// do not change between loads.</summary>
    private readonly ConcurrentDictionary<(object Params, object Body), FunctionFacts>? _treeFacts;

    internal CaptureAnalysis()
    {
    }

    /// <summary>An analysis that reads and adds to the facts of one tree.</summary>
    internal CaptureAnalysis(ConcurrentDictionary<(object Params, object Body), FunctionFacts> treeFacts)
    {
        _treeFacts = treeFacts;
    }

    /// <summary>A store for <see cref="CaptureAnalysis(ConcurrentDictionary{ValueTuple{object, object}, FunctionFacts})"/>.</summary>
    internal static ConcurrentDictionary<(object Params, object Body), FunctionFacts> NewTreeFacts() =>
        new(FunctionKeyComparer.Instance);

    private bool TryGetFacts((object Params, object Body) key, out FunctionFacts facts) =>
        _treeFacts is null ? _freeNames.TryGetValue(key, out facts) : _treeFacts.TryGetValue(key, out facts);

    /// <summary>What a nested function needs from the scopes around it.</summary>
    /// <param name="FreeNames">The names the function references that its own
    /// parameters and declarations do not bind, nested functions included.
    /// Callers must not change the set.</param>
    /// <param name="CallsEval">The function, or a function nested in it, has a
    /// call whose callee is the identifier <c>eval</c>. Such a call may be a
    /// direct eval, which can read any enclosing binding.</param>
    internal readonly record struct FunctionFacts(HashSet<string> FreeNames, bool CallsEval);

    /// <summary>Set while <see cref="FreeNames(IReadOnlyList{Expression}, IReadOnlyList{Statement})"/> walks a function that has a
    /// call to the identifier <c>eval</c>.</summary>
    private bool _sawEvalCall;

    internal FunctionFacts Describe(IReadOnlyList<Expression> parameters, FunctionBody body) => body switch
    {
        ParsedFunctionBody parsed => Describe(parameters, parsed.Block.Body),
        PreParsedFunctionBody preParsed => preParsed.Outcome.Facts,
        _ => throw new InvalidOperationException($"Unknown function body {body.GetType().Name}."),
    };

    /// <summary>What the code around an arrow reads from its block body; see
    /// <see cref="ArrowBodyFacts"/>.</summary>
    internal static ArrowBodyFacts DescribeArrowBody(IReadOnlyList<Statement> body) => new(
        ReadsThis: body.Any(ThisRefStmt),
        NamesArguments: RefAny("arguments", body),
        NamesEval: RefAny("eval", body),
        ContainsArguments: body.Any(EvalCAStmt));

    private static ArrowBodyFacts ArrowFacts(PreParsedFunctionBody body) =>
        body.Outcome.Arrow ?? throw new InvalidOperationException("A pre-parsed arrow body has no arrow facts.");

    private static bool ArrowNames(PreParsedFunctionBody body, string name) => name switch
    {
        "arguments" => ArrowFacts(body).NamesArguments,
        "eval" => ArrowFacts(body).NamesEval,
        _ => throw new InvalidOperationException($"A pre-parse does not record whether an arrow names '{name}'."),
    };

    private static InvalidOperationException UnknownArrowBody(ArrowFunctionExpression arrow) =>
        new($"Unknown arrow body {arrow.Body.GetType().Name}.");

    internal FunctionFacts Describe(IReadOnlyList<Expression> parameters, IReadOnlyList<Statement> body)
    {
        FreeNames(parameters, body);
        TryGetFacts((parameters, BodyKey(body)), out var facts);
        return facts;
    }

    // An expression-bodied arrow or a field initializer gets a new wrapper
    // statement on every walk, so key it by the wrapped expression.
    private static object BodyKey(IReadOnlyList<Statement> body) => body switch
    {
        [ReturnStatement { Argument: { } argument }] => argument,
        [ExpressionStatement { Expression: var expression }] => expression,
        _ => body,
    };

    /// <summary>Given the parameters and statements of one function body
    /// (or the top-level script), return the set of identifier names that
    /// are referenced from inside any nested function or class member —
    /// after accounting for inner declarations that shadow the name.</summary>
    /// <remarks>
    /// The returned set is intentionally over-approximate in one direction
    /// only: names that are NOT in the set are guaranteed safe to store as
    /// plain slot values. Names IN the set may end up referenced by code
    /// that the static walker conservatively conflated; the runtime cost
    /// is a single extra indirection per access, never a correctness bug.
    /// </remarks>
    public HashSet<string> Compute(
        IReadOnlyList<Expression> parameters,
        IReadOnlyList<Statement> body)
    {
        var captured = new HashSet<string>(StringComparer.Ordinal);
        // The current function's lexical scope owns its params + declared
        // names; we don't seed those into `captured` here — the caller
        // intersects with its actual declarations to find which slots to box.
        foreach (var s in NodeLists.Each(body))
        {
            WalkStatementInOuter(s, captured);
        }
        // Parameter destructuring defaults can themselves contain nested
        // functions whose free names should capture this function's other
        // parameters; walk those too.
        foreach (var p in NodeLists.Each(parameters))
        {
            WalkExpressionInOuter(p, captured);
        }

        return captured;
    }

    /// <summary>§10.2.11 — the names that the parameters, the <c>var</c>
    /// declarations and the top-level function, class, <c>let</c> and
    /// <c>const</c> declarations of one function bind in its own scope.</summary>
    public static HashSet<string> CollectFunctionScopeNames(
        IReadOnlyList<Expression> parameters,
        IReadOnlyList<Statement> body)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in NodeLists.Each(parameters))
        {
            AddBindingNames(p, new NameSet(names));
        }

        foreach (var s in NodeLists.Each(body))
        {
            CollectVarHoistedBindings(s, new NameSet(names));
            switch (s)
            {
                case FunctionDeclaration fd:
                    names.Add(fd.Name.Name);
                    break;
                case ClassDeclaration cd:
                    names.Add(cd.Name.Name);
                    break;
                case VariableDeclaration vd:
                    foreach (var d in NodeLists.Each(vd.Declarations))
                    {
                        AddBindingNames(d.Id, new NameSet(names));
                    }

                    break;
            }
        }

        return names;
    }

    /// <summary>Does this function body reference <paramref name="name"/> free
    /// in its own function scope? True when the name appears in the body or a
    /// parameter default, including inside nested <em>arrow</em> functions,
    /// which share the scope's <c>arguments</c> and variable environment
    /// lookups — but NOT inside nested ordinary functions or class members.
    /// For <c>arguments</c>, the compiler uses this to decide whether to
    /// materialize the arguments object (§10.4.4). For <c>eval</c>, a true
    /// result means the body may run a direct eval.</summary>
    public static bool ReferencesFreeName(
        string name,
        IReadOnlyList<Expression> parameters,
        IReadOnlyList<Statement> body)
    {
        foreach (var p in NodeLists.Each(parameters))
        {
            if (RefExpr(name, p))
            {
                return true;
            }
        }

        foreach (var s in NodeLists.Each(body))
        {
            if (RefStmt(name, s))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>§15.7.1 ContainsArguments — true when <paramref name="e"/>
    /// references the identifier <c>arguments</c> free in its own scope
    /// (recursing through arrow functions but not ordinary function / class
    /// boundaries). Used to enforce the class-field-initializer early error.</summary>
    public static bool ContainsArguments(Expression? e) => RefExpr("arguments", e);

    /// <summary>wp:M3-81 — §sec-performeval-rules-in-initializer: ContainsArguments
    /// of a StatementList (an eval ScriptBody). Returns true when the list contains
    /// ANY IdentifierReference OR BindingIdentifier whose StringValue is
    /// <c>arguments</c> — recursing through arrow functions (which inherit
    /// <c>arguments</c> lexically) but NOT through ordinary function / class-method
    /// boundaries (which establish their own <c>arguments</c>). Unlike
    /// <see cref="ReferencesFreeName"/>, this also matches DECLARATIONS that bind
    /// the name (e.g. <c>var arguments</c>, <c>let arguments</c>,
    /// <c>function arguments() {}</c>, <c>class arguments {}</c>, catch
    /// <c>arguments</c>, destructuring <c>{ arguments }</c>) per the spec
    /// ContainsArguments static-semantics — which is exactly what is needed for the
    /// eval-inside-initializer early error in PerformEval.</summary>
    public static bool ContainsArgumentsInEvalBody(IReadOnlyList<Statement> statements)
    {
        foreach (var s in NodeLists.Each(statements))
        {
            if (EvalCAStmt(s))
            {
                return true;
            }
        }

        return false;
    }

    private static bool EvalCAStmt(Statement? s)
    {
        Parse.NestingGuard.Ensure(s);
        if (s is null)
        {
            return false;
        }

        switch (s)
        {
            case BlockStatement b: return b.Body.Any(EvalCAStmt);
            case ExpressionStatement es: return EvalCAExpr(es.Expression);
            case ReturnStatement r: return EvalCAExpr(r.Argument);
            case ThrowStatement t: return EvalCAExpr(t.Argument);
            case IfStatement i:
                return EvalCAExpr(i.Test) || EvalCAStmt(i.Consequent) || EvalCAStmt(i.Alternate);
            case WhileStatement w: return EvalCAExpr(w.Test) || EvalCAStmt(w.Body);
            case DoWhileStatement dw: return EvalCAStmt(dw.Body) || EvalCAExpr(dw.Test);
            case ForStatement f:
                if (f.Init is Statement fis && EvalCAStmt(fis))
                {
                    return true;
                }

                if (f.Init is Expression fie && EvalCAExpr(fie))
                {
                    return true;
                }

                return EvalCAExpr(f.Test) || EvalCAExpr(f.Update) || EvalCAStmt(f.Body);
            case ForInStatement fi:
                if (fi.Left is Statement fil && EvalCAStmt(fil))
                {
                    return true;
                }

                if (fi.Left is Expression file && EvalCAExpr(file))
                {
                    return true;
                }

                return EvalCAExpr(fi.Right) || EvalCAStmt(fi.Body);
            case ForOfStatement fo:
                if (fo.Left is Statement fol && EvalCAStmt(fol))
                {
                    return true;
                }

                if (fo.Left is Expression foe && EvalCAExpr(foe))
                {
                    return true;
                }

                return EvalCAExpr(fo.Right) || EvalCAStmt(fo.Body);
            case SwitchStatement sw:
                if (EvalCAExpr(sw.Discriminant))
                {
                    return true;
                }

                foreach (var c in NodeLists.Each(sw.Cases))
                {
                    if (EvalCAExpr(c.Test))
                    {
                        return true;
                    }

                    if (c.Consequent.Any(EvalCAStmt))
                    {
                        return true;
                    }
                }
                return false;
            case TryStatement tr:
                if (EvalCAStmt(tr.Block))
                {
                    return true;
                }

                if (tr.Handler is not null)
                {
                    // Catch binding: the catch parameter is a BindingIdentifier (or
                    // pattern containing one) — `catch (arguments)` counts.
                    if (tr.Handler.Param is not null && EvalCABindingTarget(tr.Handler.Param))
                    {
                        return true;
                    }

                    if (tr.Handler.Body.Body.Any(EvalCAStmt))
                    {
                        return true;
                    }
                }
                return tr.Finalizer is not null && EvalCAStmt(tr.Finalizer);
            case LabeledStatement ls: return EvalCAStmt(ls.Body);
            case WithStatement ws: return EvalCAExpr(ws.Object) || EvalCAStmt(ws.Body);
            case VariableDeclaration vd:
                // BindingIdentifiers in the declaration list count.
                foreach (var d in NodeLists.Each(vd.Declarations))
                {
                    if (EvalCABindingTarget(d.Id))
                    {
                        return true;
                    }

                    if (EvalCAExpr(d.Init))
                    {
                        return true;
                    }
                }
                return false;
            // §15.7.1 — a nested ORDINARY function declaration establishes its own
            // `arguments`; do not descend into its parameters / body. The function
            // name BindingIdentifier itself, however, still counts.
            case FunctionDeclaration fd:
                return fd.Name.Name == "arguments";
            case ClassDeclaration cd:
                if (cd.Name.Name == "arguments")
                {
                    return true;
                }

                if (ClassOuterExpressions(cd.BaseClass, cd.Decorators, cd.Body).Any(EvalCAExpr))
                {
                    return true;
                }
                // Class body methods are non-arrow and have their own `arguments`,
                // so do NOT descend into method params/bodies. Class field
                // initializers run with no own `arguments` and arrow propagation,
                // but a class declaration sitting inside an eval body is itself a
                // BindingIdentifier site — recursing further is not required for
                // the early-error rule (and would be a spec edge case).
                return false;
            case EmptyStatement:
            case BreakStatement:
            case ContinueStatement:
            case DebuggerStatement:
                return false;
            default:
                return false;
        }
    }

    private static bool EvalCAExpr(Expression? e)
    {
        Parse.NestingGuard.Ensure(e);
        if (e is null)
        {
            return false;
        }

        switch (e)
        {
            // IdentifierReference at this position.
            case Identifier id: return id.Name == "arguments";
            case BinaryExpression bin: return EvalCAExpr(bin.Left) || EvalCAExpr(bin.Right);
            case LogicalExpression log: return EvalCAExpr(log.Left) || EvalCAExpr(log.Right);
            case UnaryExpression u: return EvalCAExpr(u.Argument);
            case UpdateExpression up: return EvalCAExpr(up.Argument);
            case AssignmentExpression a: return EvalCAExpr(a.Target) || EvalCAExpr(a.Value);
            case AssignmentPattern ap: return EvalCAExpr(ap.Target) || EvalCAExpr(ap.Default);
            case RestElement rest: return EvalCAExpr(rest.Argument);
            case ConditionalExpression c:
                return EvalCAExpr(c.Test) || EvalCAExpr(c.Consequent) || EvalCAExpr(c.Alternate);
            case MemberExpression m:
                // Non-computed property names are IdentifierName (not a reference),
                // so only the object (and computed property) participate.
                return EvalCAExpr(m.Object) || (m.Computed && EvalCAExpr(m.Property));
            case CallExpression call:
                return EvalCAExpr(call.Callee) || call.Arguments.Any(EvalCAExpr);
            case NewExpression ne:
                return EvalCAExpr(ne.Callee) || ne.Arguments.Any(EvalCAExpr);
            case ArrayExpression aex: return aex.Elements.Any(EvalCAExpr);
            case ObjectExpression oe:
                foreach (var prop in NodeLists.Each(oe.Properties))
                {
                    // Only a COMPUTED key is an expression that might reference
                    // `arguments`; a non-computed key is a PropertyName, not a
                    // reference, so do not descend.
                    if (prop.Computed && EvalCAExpr(prop.Key))
                    {
                        return true;
                    }

                    if (EvalCAExpr(prop.Value))
                    {
                        return true;
                    }
                }
                return false;
            case SequenceExpression seq: return seq.Expressions.Any(EvalCAExpr);
            case TemplateLiteral tpl: return tpl.Expressions.Any(EvalCAExpr);
            case TaggedTemplateExpression tte: return EvalCAExpr(tte.Tag) || EvalCAExpr(tte.Quasi);
            case SpreadElement sp: return EvalCAExpr(sp.Argument);
            // Arrows inherit `arguments` lexically — descend through them. Their
            // params can also introduce BindingIdentifiers named `arguments`.
            case ArrowFunctionExpression arrow:
                foreach (var p in NodeLists.Each(arrow.Params))
                {
                    if (EvalCABindingTarget(p) || EvalCAExpr(p))
                    {
                        return true;
                    }
                }

                return arrow.Body switch
                {
                    BlockStatement block => block.Body.Any(EvalCAStmt),
                    Expression expr => EvalCAExpr(expr),
                    PreParsedFunctionBody preParsed => ArrowFacts(preParsed).ContainsArguments,
                    _ => throw UnknownArrowBody(arrow),
                };
            // §15.7.1 — a nested ORDINARY function expression establishes its own
            // `arguments`; do not descend into its parameters / body. A NAMED
            // function expression's name binding (e.g. `function arguments() {}`
            // as an expression) is itself a BindingIdentifier site and counts.
            case FunctionExpression fe:
                return fe.Name is { Name: "arguments" };
            case ClassExpression cls:
                if (cls.Name is { Name: "arguments" })
                {
                    return true;
                }

                return ClassOuterExpressions(cls.BaseClass, cls.Decorators, cls.Body).Any(EvalCAExpr);
            // Binding patterns appearing in expression position (e.g. destructuring
            // assignment targets) — descend through both targets (which may be
            // BindingIdentifiers) and defaults.
            case ArrayPattern arrp:
                foreach (var el in NodeLists.Each(arrp.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement binding:
                            if (EvalCABindingTarget(binding.Target))
                            {
                                return true;
                            }

                            if (EvalCAExpr(binding.Target))
                            {
                                return true;
                            }

                            if (EvalCAExpr(binding.Default))
                            {
                                return true;
                            }

                            break;
                        case ArrayPatternRestElement r:
                            if (EvalCABindingTarget(r.Target))
                            {
                                return true;
                            }

                            if (EvalCAExpr(r.Target))
                            {
                                return true;
                            }

                            break;
                    }
                }
                return false;
            case ObjectPattern op:
                foreach (var prop in NodeLists.Each(op.Properties))
                {
                    if (prop.Computed && EvalCAExpr(prop.Key))
                    {
                        return true;
                    }

                    if (EvalCABindingTarget(prop.Target))
                    {
                        return true;
                    }

                    if (EvalCAExpr(prop.Target))
                    {
                        return true;
                    }

                    if (EvalCAExpr(prop.Default))
                    {
                        return true;
                    }
                }
                if (op.Rest is not null)
                {
                    if (EvalCABindingTarget(op.Rest.Argument))
                    {
                        return true;
                    }

                    if (EvalCAExpr(op.Rest.Argument))
                    {
                        return true;
                    }
                }
                return false;
            case SuperPropertyExpression sp2: return sp2.Computed && EvalCAExpr(sp2.Property);
            case SuperCallExpression scx: return scx.Arguments.Any(EvalCAExpr);
            default: return false;
        }
    }

    // True when a binding pattern (declaration target) introduces a
    // BindingIdentifier named "arguments" anywhere within it.
    private static bool EvalCABindingTarget(Expression? p)
    {
        Parse.NestingGuard.Ensure(p);
        if (p is null)
        {
            return false;
        }

        switch (p)
        {
            case Identifier id: return id.Name == "arguments";
            case AssignmentPattern ap: return EvalCABindingTarget(ap.Target);
            case AssignmentExpression { Op: JsTokenKind.Eq } a: return EvalCABindingTarget(a.Target);
            case RestElement re: return EvalCABindingTarget(re.Argument);
            case SpreadElement sp: return EvalCABindingTarget(sp.Argument);
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement b:
                            if (EvalCABindingTarget(b.Target))
                            {
                                return true;
                            }

                            break;
                        case ArrayPatternRestElement r:
                            if (EvalCABindingTarget(r.Target))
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
                    if (EvalCABindingTarget(prop.Target))
                    {
                        return true;
                    }
                }

                return obj.Rest is not null && EvalCABindingTarget(obj.Rest.Argument);
            default:
                return false;
        }
    }

    /// <summary>§10.2.1.1 / §13.2.5 — does any <em>nested arrow</em> in this
    /// (non-arrow) function's body reference <c>this</c>? Arrow functions have
    /// no own <c>this</c> binding; they resolve <c>this</c> lexically to the
    /// nearest enclosing ordinary function. When such a reference exists, the
    /// enclosing function must materialize its <c>this</c> into a captured Cell
    /// (under the synthetic name <c>&lt;this&gt;</c>) so the arrow closure can
    /// read it as an upvalue. Mirrors <see cref="ReferencesFreeName"/> but for
    /// the <c>this</c> binding. Implemented as: does the body contain any arrow
    /// whose body (descending through further arrows, not ordinary functions)
    /// references <c>this</c>? A bare <c>this</c> in the ordinary body does not
    /// count — it uses <see cref="Opcode.LoadThis"/> directly.</summary>
    public static bool ReferencesThisInNestedArrow(
        IReadOnlyList<Expression> parameters,
        IReadOnlyList<Statement> body)
    {
        foreach (var p in NodeLists.Each(parameters))
        {
            if (FindArrowThisExpr(p))
            {
                return true;
            }
        }

        foreach (var s in NodeLists.Each(body))
        {
            if (FindArrowThisStmt(s))
            {
                return true;
            }
        }

        return false;
    }

    // Phase 1: locate a nested arrow (without counting the ordinary body's own
    // `this`). Reuses RefExpr's traversal shape but the leaf trigger is an arrow
    // whose body references `this`. Ordinary function bodies establish their own
    // `this`, so we do NOT descend into them.
    private static bool FindArrowThisStmt(Statement? s)
    {
        Parse.NestingGuard.Ensure(s);
        if (s is null)
        {
            return false;
        }

        switch (s)
        {
            case BlockStatement b: return b.Body.Any(FindArrowThisStmt);
            case ExpressionStatement es: return FindArrowThisExpr(es.Expression);
            case ReturnStatement r: return FindArrowThisExpr(r.Argument);
            case ThrowStatement t: return FindArrowThisExpr(t.Argument);
            case IfStatement i:
                return FindArrowThisExpr(i.Test) || FindArrowThisStmt(i.Consequent) || FindArrowThisStmt(i.Alternate);
            case WhileStatement w: return FindArrowThisExpr(w.Test) || FindArrowThisStmt(w.Body);
            case DoWhileStatement dw: return FindArrowThisStmt(dw.Body) || FindArrowThisExpr(dw.Test);
            case ForStatement f:
                if (f.Init is Statement fis && FindArrowThisStmt(fis))
                {
                    return true;
                }

                if (f.Init is Expression fie && FindArrowThisExpr(fie))
                {
                    return true;
                }

                return FindArrowThisExpr(f.Test) || FindArrowThisExpr(f.Update) || FindArrowThisStmt(f.Body);
            case ForInStatement fi:
                if (fi.Left is Statement fil && FindArrowThisStmt(fil))
                {
                    return true;
                }

                if (fi.Left is Expression file && FindArrowThisExpr(file))
                {
                    return true;
                }

                return FindArrowThisExpr(fi.Right) || FindArrowThisStmt(fi.Body);
            case ForOfStatement fo:
                if (fo.Left is Statement fol && FindArrowThisStmt(fol))
                {
                    return true;
                }

                if (fo.Left is Expression foe && FindArrowThisExpr(foe))
                {
                    return true;
                }

                return FindArrowThisExpr(fo.Right) || FindArrowThisStmt(fo.Body);
            case SwitchStatement sw:
                if (FindArrowThisExpr(sw.Discriminant))
                {
                    return true;
                }

                foreach (var c in NodeLists.Each(sw.Cases))
                {
                    if (FindArrowThisExpr(c.Test))
                    {
                        return true;
                    }

                    if (c.Consequent.Any(FindArrowThisStmt))
                    {
                        return true;
                    }
                }
                return false;
            case TryStatement tr:
                if (FindArrowThisStmt(tr.Block))
                {
                    return true;
                }

                if (tr.Handler is not null && (FindArrowThisExpr(tr.Handler.Param) || tr.Handler.Body.Body.Any(FindArrowThisStmt)))
                {
                    return true;
                }

                return tr.Finalizer is not null && FindArrowThisStmt(tr.Finalizer);
            case LabeledStatement ls: return FindArrowThisStmt(ls.Body);
            case WithStatement ws: return FindArrowThisExpr(ws.Object) || FindArrowThisStmt(ws.Body);
            case VariableDeclaration vd:
                return vd.Declarations.Any(d => FindArrowThisExpr(d.Id) || FindArrowThisExpr(d.Init));
            // Ordinary nested function/class declarations have their own `this`.
            case FunctionDeclaration: return false;
            case ClassDeclaration cd: return ClassThisExpressions(cd.BaseClass, cd.Decorators, cd.Body).Any(FindArrowThisExpr);
            default: return false;
        }
    }

    private static bool FindArrowThisExpr(Expression? e)
    {
        Parse.NestingGuard.Ensure(e);
        if (e is null)
        {
            return false;
        }

        switch (e)
        {
            // Found an arrow: count if its body references `this` lexically.
            case ArrowFunctionExpression arrow:
                if (arrow.Params.Any(ThisRefExpr))
                {
                    return true;
                }

                return arrow.Body switch
                {
                    BlockStatement block => block.Body.Any(ThisRefStmt),
                    Expression expr => ThisRefExpr(expr),
                    PreParsedFunctionBody preParsed => ArrowFacts(preParsed).ReadsThis,
                    _ => throw UnknownArrowBody(arrow),
                };
            case BinaryExpression bin: return FindArrowThisExpr(bin.Left) || FindArrowThisExpr(bin.Right);
            case LogicalExpression log: return FindArrowThisExpr(log.Left) || FindArrowThisExpr(log.Right);
            case UnaryExpression u: return FindArrowThisExpr(u.Argument);
            case UpdateExpression up: return FindArrowThisExpr(up.Argument);
            case AssignmentExpression a: return FindArrowThisExpr(a.Target) || FindArrowThisExpr(a.Value);
            case AssignmentPattern ap: return FindArrowThisExpr(ap.Target) || FindArrowThisExpr(ap.Default);
            case RestElement rest: return FindArrowThisExpr(rest.Argument);
            case ConditionalExpression c:
                return FindArrowThisExpr(c.Test) || FindArrowThisExpr(c.Consequent) || FindArrowThisExpr(c.Alternate);
            case MemberExpression m:
                return FindArrowThisExpr(m.Object) || (m.Computed && FindArrowThisExpr(m.Property));
            case CallExpression call:
                return FindArrowThisExpr(call.Callee) || call.Arguments.Any(FindArrowThisExpr);
            case NewExpression ne:
                return FindArrowThisExpr(ne.Callee) || ne.Arguments.Any(FindArrowThisExpr);
            case ArrayExpression aex: return aex.Elements.Any(FindArrowThisExpr);
            case ObjectExpression oe:
                foreach (var prop in NodeLists.Each(oe.Properties))
                {
                    if (prop.Computed && FindArrowThisExpr(prop.Key))
                    {
                        return true;
                    }

                    if (FindArrowThisExpr(prop.Value))
                    {
                        return true;
                    }
                }
                return false;
            case SequenceExpression seq: return seq.Expressions.Any(FindArrowThisExpr);
            case TemplateLiteral tpl: return tpl.Expressions.Any(FindArrowThisExpr);
            case TaggedTemplateExpression tte: return FindArrowThisExpr(tte.Tag) || FindArrowThisExpr(tte.Quasi);
            case SpreadElement sp: return FindArrowThisExpr(sp.Argument);
            // Ordinary nested function expressions / classes have their own `this`.
            case FunctionExpression: return false;
            case ClassExpression cls: return ClassThisExpressions(cls.BaseClass, cls.Decorators, cls.Body).Any(FindArrowThisExpr);
            case SuperPropertyExpression sp2: return sp2.Computed && FindArrowThisExpr(sp2.Property);
            case SuperCallExpression scx: return scx.Arguments.Any(FindArrowThisExpr);
            case AwaitExpression aw: return FindArrowThisExpr(aw.Argument);
            case YieldExpression yld: return FindArrowThisExpr(yld.Argument);
            case PrivateInExpression pin: return FindArrowThisExpr(pin.Object);
            case ImportCallExpression imp: return FindArrowThisExpr(imp.Specifier) || FindArrowThisExpr(imp.Options);
            case ArrayPattern or ObjectPattern: return PatternExpressions(e).Any(FindArrowThisExpr);
            default: return false;
        }
    }

    // Phase 2: once inside an arrow, any `this` (descending through further
    // arrows, not ordinary functions) triggers. Reuses RefExpr's traversal but
    // with `this` (not the `arguments` identifier) as the leaf.
    private static bool ThisRefStmt(Statement? s)
    {
        Parse.NestingGuard.Ensure(s);
        if (s is null)
        {
            return false;
        }

        switch (s)
        {
            case BlockStatement b: return b.Body.Any(ThisRefStmt);
            case ExpressionStatement es: return ThisRefExpr(es.Expression);
            case ReturnStatement r: return ThisRefExpr(r.Argument);
            case ThrowStatement t: return ThisRefExpr(t.Argument);
            case IfStatement i:
                return ThisRefExpr(i.Test) || ThisRefStmt(i.Consequent) || ThisRefStmt(i.Alternate);
            case WhileStatement w: return ThisRefExpr(w.Test) || ThisRefStmt(w.Body);
            case DoWhileStatement dw: return ThisRefStmt(dw.Body) || ThisRefExpr(dw.Test);
            case ForStatement f:
                if (f.Init is Statement fis && ThisRefStmt(fis))
                {
                    return true;
                }

                if (f.Init is Expression fie && ThisRefExpr(fie))
                {
                    return true;
                }

                return ThisRefExpr(f.Test) || ThisRefExpr(f.Update) || ThisRefStmt(f.Body);
            case ForInStatement fi:
                if (fi.Left is Statement fil && ThisRefStmt(fil))
                {
                    return true;
                }

                if (fi.Left is Expression file && ThisRefExpr(file))
                {
                    return true;
                }

                return ThisRefExpr(fi.Right) || ThisRefStmt(fi.Body);
            case ForOfStatement fo:
                if (fo.Left is Statement fol && ThisRefStmt(fol))
                {
                    return true;
                }

                if (fo.Left is Expression foe && ThisRefExpr(foe))
                {
                    return true;
                }

                return ThisRefExpr(fo.Right) || ThisRefStmt(fo.Body);
            case SwitchStatement sw:
                if (ThisRefExpr(sw.Discriminant))
                {
                    return true;
                }

                foreach (var c in NodeLists.Each(sw.Cases))
                {
                    if (ThisRefExpr(c.Test))
                    {
                        return true;
                    }

                    if (c.Consequent.Any(ThisRefStmt))
                    {
                        return true;
                    }
                }
                return false;
            case TryStatement tr:
                if (ThisRefStmt(tr.Block))
                {
                    return true;
                }

                if (tr.Handler is not null && (ThisRefExpr(tr.Handler.Param) || tr.Handler.Body.Body.Any(ThisRefStmt)))
                {
                    return true;
                }

                return tr.Finalizer is not null && ThisRefStmt(tr.Finalizer);
            case LabeledStatement ls: return ThisRefStmt(ls.Body);
            case WithStatement ws: return ThisRefExpr(ws.Object) || ThisRefStmt(ws.Body);
            case VariableDeclaration vd:
                return vd.Declarations.Any(d => ThisRefExpr(d.Id) || ThisRefExpr(d.Init));
            // An ordinary nested function/class declaration has its own `this`.
            case FunctionDeclaration: return false;
            case ClassDeclaration cd: return ClassThisExpressions(cd.BaseClass, cd.Decorators, cd.Body).Any(ThisRefExpr);
            default: return false;
        }
    }

    private static bool ThisRefExpr(Expression? e)
    {
        Parse.NestingGuard.Ensure(e);
        if (e is null)
        {
            return false;
        }

        switch (e)
        {
            case ThisExpression: return true;
            case BinaryExpression bin: return ThisRefExpr(bin.Left) || ThisRefExpr(bin.Right);
            case LogicalExpression log: return ThisRefExpr(log.Left) || ThisRefExpr(log.Right);
            case UnaryExpression u: return ThisRefExpr(u.Argument);
            case UpdateExpression up: return ThisRefExpr(up.Argument);
            case AssignmentExpression a: return ThisRefExpr(a.Target) || ThisRefExpr(a.Value);
            case AssignmentPattern ap: return ThisRefExpr(ap.Target) || ThisRefExpr(ap.Default);
            case RestElement rest: return ThisRefExpr(rest.Argument);
            case ConditionalExpression c:
                return ThisRefExpr(c.Test) || ThisRefExpr(c.Consequent) || ThisRefExpr(c.Alternate);
            case MemberExpression m:
                return ThisRefExpr(m.Object) || (m.Computed && ThisRefExpr(m.Property));
            case CallExpression call:
                return ThisRefExpr(call.Callee) || call.Arguments.Any(ThisRefExpr);
            case NewExpression ne:
                return ThisRefExpr(ne.Callee) || ne.Arguments.Any(ThisRefExpr);
            case ArrayExpression aex: return aex.Elements.Any(ThisRefExpr);
            case ObjectExpression oe:
                foreach (var prop in NodeLists.Each(oe.Properties))
                {
                    if (prop.Computed && ThisRefExpr(prop.Key))
                    {
                        return true;
                    }

                    if (ThisRefExpr(prop.Value))
                    {
                        return true;
                    }
                }
                return false;
            case SequenceExpression seq: return seq.Expressions.Any(ThisRefExpr);
            case TemplateLiteral tpl: return tpl.Expressions.Any(ThisRefExpr);
            case TaggedTemplateExpression tte: return ThisRefExpr(tte.Tag) || ThisRefExpr(tte.Quasi);
            case SpreadElement sp: return ThisRefExpr(sp.Argument);
            // A nested arrow still inherits the same lexical `this`.
            case ArrowFunctionExpression arrow:
                if (arrow.Params.Any(ThisRefExpr))
                {
                    return true;
                }

                return arrow.Body switch
                {
                    BlockStatement block => block.Body.Any(ThisRefStmt),
                    Expression expr => ThisRefExpr(expr),
                    PreParsedFunctionBody preParsed => ArrowFacts(preParsed).ReadsThis,
                    _ => throw UnknownArrowBody(arrow),
                };
            // Ordinary nested function expressions / classes have their own `this`.
            case FunctionExpression: return false;
            case ClassExpression cls: return ClassThisExpressions(cls.BaseClass, cls.Decorators, cls.Body).Any(ThisRefExpr);
            // `super.x` / `super[k]` / `super(...)` implicitly read the lexical
            // `this`, so they also require the captured binding.
            case SuperPropertyExpression: return true;
            case SuperCallExpression: return true;
            case AwaitExpression aw: return ThisRefExpr(aw.Argument);
            case YieldExpression yld: return ThisRefExpr(yld.Argument);
            case PrivateInExpression pin: return ThisRefExpr(pin.Object);
            case ImportCallExpression imp: return ThisRefExpr(imp.Specifier) || ThisRefExpr(imp.Options);
            case ArrayPattern or ObjectPattern: return PatternExpressions(e).Any(ThisRefExpr);
            default: return false;
        }
    }

    private static bool RefStmt(string name, Statement? s)
    {
        Parse.NestingGuard.Ensure(s);
        if (s is null)
        {
            return false;
        }

        switch (s)
        {
            case BlockStatement b: return RefAny(name, b.Body);
            case ExpressionStatement es: return RefExpr(name, es.Expression);
            case ReturnStatement r: return RefExpr(name, r.Argument);
            case ThrowStatement t: return RefExpr(name, t.Argument);
            case IfStatement i:
                return RefExpr(name, i.Test) || RefStmt(name, i.Consequent) || RefStmt(name, i.Alternate);
            case WhileStatement w: return RefExpr(name, w.Test) || RefStmt(name, w.Body);
            case DoWhileStatement dw: return RefStmt(name, dw.Body) || RefExpr(name, dw.Test);
            case ForStatement f:
                if (f.Init is Statement fis && RefStmt(name, fis))
                {
                    return true;
                }

                if (f.Init is Expression fie && RefExpr(name, fie))
                {
                    return true;
                }

                return RefExpr(name, f.Test) || RefExpr(name, f.Update) || RefStmt(name, f.Body);
            case ForInStatement fi:
                if (fi.Left is Statement fil && RefStmt(name, fil))
                {
                    return true;
                }

                if (fi.Left is Expression file && RefExpr(name, file))
                {
                    return true;
                }

                return RefExpr(name, fi.Right) || RefStmt(name, fi.Body);
            case ForOfStatement fo:
                if (fo.Left is Statement fol && RefStmt(name, fol))
                {
                    return true;
                }

                if (fo.Left is Expression foe && RefExpr(name, foe))
                {
                    return true;
                }

                return RefExpr(name, fo.Right) || RefStmt(name, fo.Body);
            case SwitchStatement sw:
                if (RefExpr(name, sw.Discriminant))
                {
                    return true;
                }

                foreach (var c in NodeLists.Each(sw.Cases))
                {
                    if (RefExpr(name, c.Test))
                    {
                        return true;
                    }

                    if (RefAny(name, c.Consequent))
                    {
                        return true;
                    }
                }
                return false;
            case TryStatement tr:
                if (RefStmt(name, tr.Block))
                {
                    return true;
                }

                if (tr.Handler is not null && RefAny(name, tr.Handler.Body.Body))
                {
                    return true;
                }

                return tr.Finalizer is not null && RefStmt(name, tr.Finalizer);
            case LabeledStatement ls: return RefStmt(name, ls.Body);
            case WithStatement ws: return RefExpr(name, ws.Object) || RefStmt(name, ws.Body);
            case VariableDeclaration vd:
                foreach (var d in NodeLists.Each(vd.Declarations))
                {
                    if (RefExpr(name, d.Init))
                    {
                        return true;
                    }
                }

                return false;
            // A nested ordinary function / class declaration establishes its
            // own `arguments` — do not descend.
            case FunctionDeclaration: return false;
            case ClassDeclaration cd: return RefAnyClassOuter(name, cd.BaseClass, cd.Decorators, cd.Body);
            default: return false;
        }
    }

    private static bool RefExpr(string name, Expression? e)
    {
        Parse.NestingGuard.Ensure(e);
        if (e is null)
        {
            return false;
        }

        switch (e)
        {
            case Identifier id: return id.Name == name;
            case BinaryExpression bin: return RefExpr(name, bin.Left) || RefExpr(name, bin.Right);
            case LogicalExpression log: return RefExpr(name, log.Left) || RefExpr(name, log.Right);
            case UnaryExpression u: return RefExpr(name, u.Argument);
            case UpdateExpression up: return RefExpr(name, up.Argument);
            case AssignmentExpression a: return RefExpr(name, a.Target) || RefExpr(name, a.Value);
            case AssignmentPattern ap: return RefExpr(name, ap.Target) || RefExpr(name, ap.Default);
            case RestElement rest: return RefExpr(name, rest.Argument);
            case ConditionalExpression c:
                return RefExpr(name, c.Test) || RefExpr(name, c.Consequent) || RefExpr(name, c.Alternate);
            case MemberExpression m:
                return RefExpr(name, m.Object) || (m.Computed && RefExpr(name, m.Property));
            case CallExpression call:
                return RefExpr(name, call.Callee) || RefAny(name, call.Arguments);
            case NewExpression ne:
                return RefExpr(name, ne.Callee) || RefAny(name, ne.Arguments);
            case ArrayExpression aex: return RefAny(name, aex.Elements);
            case ObjectExpression oe:
                foreach (var prop in NodeLists.Each(oe.Properties))
                {
                    if (prop.Computed && RefExpr(name, prop.Key))
                    {
                        return true;
                    }

                    if (RefExpr(name, prop.Value))
                    {
                        return true;
                    }
                }
                return false;
            case SequenceExpression seq: return RefAny(name, seq.Expressions);
            case TemplateLiteral tpl: return RefAny(name, tpl.Expressions);
            case TaggedTemplateExpression tte: return RefExpr(name, tte.Tag) || RefExpr(name, tte.Quasi);
            case SpreadElement sp: return RefExpr(name, sp.Argument);
            // Arrows inherit the enclosing `arguments` — descend into them.
            case ArrowFunctionExpression arrow:
                if (RefAny(name, arrow.Params))
                {
                    return true;
                }

                return arrow.Body switch
                {
                    BlockStatement block => RefAny(name, block.Body),
                    Expression expr => RefExpr(name, expr),
                    PreParsedFunctionBody preParsed => ArrowNames(preParsed, name),
                    _ => throw UnknownArrowBody(arrow),
                };
            // Ordinary nested function expressions have their own `arguments`.
            case FunctionExpression: return false;
            case ClassExpression cls: return RefAnyClassOuter(name, cls.BaseClass, cls.Decorators, cls.Body);
            case ArrayPattern arrp:
                foreach (var el in NodeLists.Each(arrp.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement binding:
                            if (RefExpr(name, binding.Target) || RefExpr(name, binding.Default))
                            {
                                return true;
                            }

                            break;
                        case ArrayPatternRestElement r:
                            if (RefExpr(name, r.Target))
                            {
                                return true;
                            }

                            break;
                    }
                }
                return false;
            case ObjectPattern op:
                foreach (var prop in NodeLists.Each(op.Properties))
                {
                    if (prop.Computed && RefExpr(name, prop.Key))
                    {
                        return true;
                    }

                    if (RefExpr(name, prop.Target) || RefExpr(name, prop.Default))
                    {
                        return true;
                    }
                }
                return op.Rest is not null && RefExpr(name, op.Rest.Argument);
            case SuperPropertyExpression sp2: return sp2.Computed && RefExpr(name, sp2.Property);
            case SuperCallExpression scx: return RefAny(name, scx.Arguments);
            case YieldExpression yld: return RefExpr(name, yld.Argument);
            case AwaitExpression aw: return RefExpr(name, aw.Argument);
            default: return false;
        }
    }

    // RefStmt and RefExpr run once per AST node. Indexed loops here avoid the
    // closure over `name` and the boxed enumerator that LINQ Any allocates.
    private static bool RefAny(string name, IReadOnlyList<Statement> statements)
    {
        for (var i = 0; i < statements.Count; i++)
        {
            if (RefStmt(name, statements[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool RefAny(string name, IReadOnlyList<Expression?> expressions)
    {
        for (var i = 0; i < expressions.Count; i++)
        {
            if (RefExpr(name, expressions[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool RefAnyClassOuter(string name, Expression? baseClass, IReadOnlyList<Expression> decorators,
        ClassBody body)
    {
        foreach (var e in ClassOuterExpressions(baseClass, decorators, body))
        {
            if (RefExpr(name, e))
            {
                return true;
            }
        }

        return false;
    }

    // ----------------------------------------------------------------------
    // "Outer" walk: we are still in the function whose captures we're
    // computing. Whenever we hit a nested function/class member body, we
    // switch to InnerWalk, which tracks lexical scopes to subtract local
    // declarations from the free-name set.
    // ----------------------------------------------------------------------

    private void WalkStatementInOuter(Statement? s, HashSet<string> captured)
    {
        Parse.NestingGuard.Ensure(s);
        if (s is null)
        {
            return;
        }

        switch (s)
        {
            case BlockStatement b: foreach (var x in b.Body) { WalkStatementInOuter(x, captured); } return;
            case ExpressionStatement es: WalkExpressionInOuter(es.Expression, captured); return;
            case ReturnStatement r: if (r.Argument is not null) { WalkExpressionInOuter(r.Argument, captured); } return;
            case ThrowStatement t: WalkExpressionInOuter(t.Argument, captured); return;
            case IfStatement i:
                WalkExpressionInOuter(i.Test, captured);
                WalkStatementInOuter(i.Consequent, captured);
                WalkStatementInOuter(i.Alternate, captured);
                return;
            case WhileStatement w:
                WalkExpressionInOuter(w.Test, captured);
                WalkStatementInOuter(w.Body, captured);
                return;
            case DoWhileStatement dw:
                WalkStatementInOuter(dw.Body, captured);
                WalkExpressionInOuter(dw.Test, captured);
                return;
            case ForStatement f:
                if (f.Init is Statement initS)
                {
                    WalkStatementInOuter(initS, captured);
                }
                else if (f.Init is Expression initE)
                {
                    WalkExpressionInOuter(initE, captured);
                }

                if (f.Test is not null)
                {
                    WalkExpressionInOuter(f.Test, captured);
                }

                if (f.Update is not null)
                {
                    WalkExpressionInOuter(f.Update, captured);
                }

                WalkStatementInOuter(f.Body, captured);
                return;
            case ForInStatement fi:
                if (fi.Left is Statement leftS)
                {
                    WalkStatementInOuter(leftS, captured);
                }
                else if (fi.Left is Expression leftE)
                {
                    WalkExpressionInOuter(leftE, captured);
                }

                WalkExpressionInOuter(fi.Right, captured);
                WalkStatementInOuter(fi.Body, captured);
                return;
            case ForOfStatement fo:
                if (fo.Left is Statement leftS2)
                {
                    WalkStatementInOuter(leftS2, captured);
                }
                else if (fo.Left is Expression leftE2)
                {
                    WalkExpressionInOuter(leftE2, captured);
                }

                WalkExpressionInOuter(fo.Right, captured);
                WalkStatementInOuter(fo.Body, captured);
                return;
            case SwitchStatement sw:
                WalkExpressionInOuter(sw.Discriminant, captured);
                foreach (var c in NodeLists.Each(sw.Cases))
                {
                    if (c.Test is not null)
                    {
                        WalkExpressionInOuter(c.Test, captured);
                    }

                    foreach (var s2 in NodeLists.Each(c.Consequent))
                    {
                        WalkStatementInOuter(s2, captured);
                    }
                }
                return;
            case TryStatement tr:
                WalkStatementInOuter(tr.Block, captured);
                if (tr.Handler is not null)
                {
                    // The catch-binding shadows for the catch body — but we're
                    // not in a nested function, so we don't need to remove it
                    // from the outer's captured set. Just walk the body.
                    WalkExpressionInOuter(tr.Handler.Param, captured);
                    foreach (var s2 in NodeLists.Each(tr.Handler.Body.Body))
                    {
                        WalkStatementInOuter(s2, captured);
                    }
                }
                if (tr.Finalizer is not null)
                {
                    WalkStatementInOuter(tr.Finalizer, captured);
                }

                return;
            case LabeledStatement ls: WalkStatementInOuter(ls.Body, captured); return;
            case WithStatement ws:
                WalkExpressionInOuter(ws.Object, captured);
                WalkStatementInOuter(ws.Body, captured);
                return;
            case VariableDeclaration vd:
                foreach (var d in NodeLists.Each(vd.Declarations))
                {
                    // A pattern's defaults and computed keys are expressions.
                    WalkExpressionInOuter(d.Id, captured);
                    if (d.Init is not null)
                    {
                        WalkExpressionInOuter(d.Init, captured);
                    }
                }
                return;
            case FunctionDeclaration fd:
                // A nested function. Compute its free names (after subtracting
                // its own params + inner declarations) and union into captured.
                AddFreeNames(fd.Params, fd.Body, captured);
                return;
            case ClassDeclaration cd:
                foreach (var outer in ClassOuterExpressions(cd.BaseClass, cd.Decorators, cd.Body))
                {
                    WalkExpressionInOuter(outer, captured);
                }

                AddClassBodyFreeNames(cd.Body, captured);
                return;
            case EmptyStatement:
            case BreakStatement:
            case ContinueStatement:
            case DebuggerStatement:
                return;
        }
    }

    private void WalkExpressionInOuter(Expression? e, HashSet<string> captured)
    {
        Parse.NestingGuard.Ensure(e);
        if (e is null)
        {
            return;
        }

        switch (e)
        {
            case Identifier:
            case NumericLiteral:
            case StringLiteral:
            case BooleanLiteral:
            case NullLiteral:
            case BigIntLiteral:
            case RegExpLiteral:
            case ThisExpression:
            case PrivateNameExpression:
                return;
            case PrivateInExpression pin: WalkExpressionInOuter(pin.Object, captured); return;
            case BinaryExpression bin: WalkExpressionInOuter(bin.Left, captured); WalkExpressionInOuter(bin.Right, captured); return;
            case LogicalExpression log: WalkExpressionInOuter(log.Left, captured); WalkExpressionInOuter(log.Right, captured); return;
            case UnaryExpression u: WalkExpressionInOuter(u.Argument, captured); return;
            case UpdateExpression up: WalkExpressionInOuter(up.Argument, captured); return;
            case AwaitExpression aw: WalkExpressionInOuter(aw.Argument, captured); return;
            case YieldExpression yld: WalkExpressionInOuter(yld.Argument, captured); return;
            case AssignmentExpression a: WalkExpressionInOuter(a.Target, captured); WalkExpressionInOuter(a.Value, captured); return;
            case AssignmentPattern a: WalkExpressionInOuter(a.Target, captured); WalkExpressionInOuter(a.Default, captured); return;
            case RestElement rest: WalkExpressionInOuter(rest.Argument, captured); return;
            case ConditionalExpression c:
                WalkExpressionInOuter(c.Test, captured);
                WalkExpressionInOuter(c.Consequent, captured);
                WalkExpressionInOuter(c.Alternate, captured);
                return;
            case MemberExpression m: WalkExpressionInOuter(m.Object, captured); if (m.Computed) { WalkExpressionInOuter(m.Property, captured); } return;
            case CallExpression call:
                WalkExpressionInOuter(call.Callee, captured);
                foreach (var arg in NodeLists.Each(call.Arguments))
                {
                    WalkExpressionInOuter(arg, captured);
                }

                return;
            case NewExpression ne:
                WalkExpressionInOuter(ne.Callee, captured);
                foreach (var arg in NodeLists.Each(ne.Arguments))
                {
                    WalkExpressionInOuter(arg, captured);
                }

                return;
            case ArrayPattern ap:
                foreach (var el in NodeLists.Each(ap.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement binding:
                            WalkExpressionInOuter(binding.Target, captured);
                            WalkExpressionInOuter(binding.Default, captured);
                            break;
                        case ArrayPatternRestElement rest:
                            WalkExpressionInOuter(rest.Target, captured);
                            break;
                    }
                }
                return;
            case ObjectPattern op:
                foreach (var prop in NodeLists.Each(op.Properties))
                {
                    if (prop.Computed)
                    {
                        WalkExpressionInOuter(prop.Key, captured);
                    }

                    WalkExpressionInOuter(prop.Target, captured);
                    WalkExpressionInOuter(prop.Default, captured);
                }
                if (op.Rest is not null)
                {
                    WalkExpressionInOuter(op.Rest.Argument, captured);
                }

                return;
            case ArrayExpression ae:
                foreach (var el in NodeLists.Each(ae.Elements))
                {
                    WalkExpressionInOuter(el, captured);
                }

                return;
            case ObjectExpression oe:
                foreach (var prop in NodeLists.Each(oe.Properties))
                {
                    if (prop.Computed)
                    {
                        WalkExpressionInOuter(prop.Key, captured);
                    }

                    WalkExpressionInOuter(prop.Value, captured);
                }
                return;
            case SequenceExpression seq:
                foreach (var x in NodeLists.Each(seq.Expressions))
                {
                    WalkExpressionInOuter(x, captured);
                }

                return;
            case TemplateLiteral tpl:
                foreach (var x in NodeLists.Each(tpl.Expressions))
                {
                    WalkExpressionInOuter(x, captured);
                }

                return;
            case TaggedTemplateExpression tte:
                WalkExpressionInOuter(tte.Tag, captured);
                WalkExpressionInOuter(tte.Quasi, captured);
                return;
            case SpreadElement sp: WalkExpressionInOuter(sp.Argument, captured); return;
            case FunctionExpression fe:
                AddFreeNames(fe.Params, fe.Body, captured);
                return;
            case ArrowFunctionExpression arrow:
                {
                    // Arrow body is either an expression or a block.
                    if (arrow.Body is BlockStatement block)
                    {
                        AddFreeNames(arrow.Params, block.Body, captured);
                    }
                    else if (arrow.Body is PreParsedFunctionBody preParsed)
                    {
                        captured.UnionWith(PreParsedFreeNames(preParsed));
                    }
                    else if (arrow.Body is Expression expr)
                    {
                        // Treat expr-body arrow as a single-return body.
                        var fakeBody = new[] { (Statement)new ReturnStatement(expr, arrow.Start, arrow.End) };
                        AddFreeNames(arrow.Params, fakeBody, captured);
                    }
                }
                return;
            case ClassExpression cls:
                foreach (var outer in ClassOuterExpressions(cls.BaseClass, cls.Decorators, cls.Body))
                {
                    WalkExpressionInOuter(outer, captured);
                }

                AddClassBodyFreeNames(cls.Body, captured);
                return;
            case SuperPropertyExpression sp2:
                if (sp2.Computed)
                {
                    WalkExpressionInOuter(sp2.Property, captured);
                }

                return;
            case SuperCallExpression sc:
                foreach (var arg in NodeLists.Each(sc.Arguments))
                {
                    WalkExpressionInOuter(arg, captured);
                }

                return;
            case ImportCallExpression imp:
                WalkExpressionInOuter(imp.Specifier, captured);
                WalkExpressionInOuter(imp.Options, captured);
                return;
        }
    }

    // ----------------------------------------------------------------------
    // "Inner" walk: we're traversing a nested function's body. We push a
    // scope, register the function's own declared names, walk the body, and
    // every Identifier reference that isn't shadowed by a scope frame is a
    // candidate captured-name for the outer.
    // ----------------------------------------------------------------------

    private void AddFreeNames(
        IReadOnlyList<Expression> parameters,
        IReadOnlyList<Statement> body,
        HashSet<string> outerCaptured)
        => outerCaptured.UnionWith(FreeNames(parameters, body));

    private void AddFreeNames(
        IReadOnlyList<Expression> parameters,
        FunctionBody body,
        HashSet<string> outerCaptured)
        => outerCaptured.UnionWith(FreeNames(parameters, body));

    private HashSet<string> FreeNames(IReadOnlyList<Expression> parameters, FunctionBody body) => body switch
    {
        ParsedFunctionBody parsed => FreeNames(parameters, parsed.Block.Body),
        PreParsedFunctionBody preParsed => PreParsedFreeNames(preParsed),
        _ => throw new InvalidOperationException($"Unknown function body {body.GetType().Name}."),
    };

    /// <summary>The free names a pre-parse recorded, which it found with
    /// <see cref="FreeNames(IReadOnlyList{Expression}, IReadOnlyList{Statement})"/>.</summary>
    private HashSet<string> PreParsedFreeNames(PreParsedFunctionBody body)
    {
        _sawEvalCall |= body.Outcome.Facts.CallsEval;
        return body.Outcome.Facts.FreeNames;
    }

    /// <summary>The names a nested function references that its own
    /// parameters and declarations do not bind. Computed once per function and
    /// cached; callers must not change the returned set.</summary>
    private HashSet<string> FreeNames(IReadOnlyList<Expression> parameters, IReadOnlyList<Statement> body)
    {
        var bodyKey = BodyKey(body);
        if (TryGetFacts((parameters, bodyKey), out var cached))
        {
            _sawEvalCall |= cached.CallsEval;
            return cached.FreeNames;
        }

        var enclosingSawEvalCall = _sawEvalCall;
        _sawEvalCall = false;

        var free = new HashSet<string>(StringComparer.Ordinal);
        var scopes = RentChain();
        try
        {
            scopes.Push();
            // Declare parameter bindings + hoisted function decls + var decls at
            // function-top scope. let/const get added per-block.
            foreach (var p in NodeLists.Each(parameters))
            {
                AddBindingNames(p, scopes);
            }
            // Hoisted function declarations are bound at function-top scope per §14.1.18.
            foreach (var s in NodeLists.Each(body))
            {
                if (Parse.JsParser.Unlabel(s) is FunctionDeclaration fd)
                {
                    scopes.Add(fd.Name.Name);
                }
            }
            // var-hoisting: visit body and collect var names into function-top scope.
            foreach (var s in NodeLists.Each(body))
            {
                CollectVarHoistedBindings(s, scopes);
            }

            // Walk inner body: any free identifier whose name isn't covered by
            // any active scope frame is free in this function.
            foreach (var s in NodeLists.Each(body))
            {
                InnerStatement(s, scopes, free);
            }

            foreach (var p in NodeLists.Each(parameters))
            {
                // Walk default-value expressions for params (the param identifier
                // itself is bound; defaults can reference earlier params).
                InnerExpression(p, scopes, free);
            }
        }
        finally
        {
            ReturnChain(scopes);
        }

        var facts = new FunctionFacts(free, _sawEvalCall);
        if (_treeFacts is null)
        {
            _freeNames.Add((parameters, bodyKey), facts);
        }
        else
        {
            _treeFacts.TryAdd((parameters, bodyKey), facts);
        }
        _sawEvalCall |= enclosingSawEvalCall;
        return free;
    }

    /// <summary>The class expressions that read the surrounding <c>this</c>:
    /// <see cref="ClassOuterExpressions"/> plus every computed element key.</summary>
    private static IEnumerable<Expression> ClassThisExpressions(Expression? baseClass, IReadOnlyList<Expression> decorators,
        ClassBody body)
    {
        foreach (var e in ClassOuterExpressions(baseClass, decorators, body))
        {
            yield return e;
        }

        foreach (var m in NodeLists.Each(body.Methods))
        {
            if (m.Computed)
            {
                yield return m.Key;
            }
        }

        foreach (var f in NodeLists.Each(body.Fields))
        {
            if (f.Computed)
            {
                yield return f.Key;
            }
        }
    }

    /// <summary>The targets, defaults and computed keys of a destructuring
    /// pattern, each of which may read <c>this</c>.</summary>
    private static IEnumerable<Expression?> PatternExpressions(Expression pattern)
    {
        switch (pattern)
        {
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement binding:
                            yield return binding.Target;
                            yield return binding.Default;
                            break;
                        case ArrayPatternRestElement rest:
                            yield return rest.Target;
                            break;
                    }
                }

                break;
            case ObjectPattern obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    if (prop.Computed)
                    {
                        yield return prop.Key;
                    }

                    yield return prop.Target;
                    yield return prop.Default;
                }

                yield return obj.Rest?.Argument;
                break;
        }
    }

    /// <summary>The heritage and every decorator of a class: the expressions
    /// that read the scope around the class and share its <c>this</c> and
    /// <c>arguments</c>.</summary>
    internal static IEnumerable<Expression> ClassOuterExpressions(Expression? baseClass, IReadOnlyList<Expression> decorators,
        ClassBody body)
    {
        if (baseClass is not null)
        {
            yield return baseClass;
        }

        foreach (var d in NodeLists.Each(decorators))
        {
            yield return d;
        }

        foreach (var m in NodeLists.Each(body.Methods))
        {
            foreach (var d in NodeLists.Each(m.Decorators))
            {
                yield return d;
            }
        }

        foreach (var f in NodeLists.Each(body.Fields))
        {
            foreach (var d in NodeLists.Each(f.Decorators))
            {
                yield return d;
            }
        }
    }

    private void AddClassBodyFreeNames(ClassBody body, HashSet<string> outerCaptured)
    {
        if (body.Constructor is not null)
        {
            AddFreeNames(body.Constructor.Params, body.Constructor.Body, outerCaptured);
        }

        foreach (var m in NodeLists.Each(body.Methods))
        {
            if (m.Computed)
            {
                WalkExpressionInOuter(m.Key, outerCaptured);
            }

            AddFreeNames(m.Params, m.Body, outerCaptured);
        }

        foreach (var f in NodeLists.Each(body.Fields))
        {
            if (f.Computed)
            {
                WalkExpressionInOuter(f.Key, outerCaptured);
            }

            if (f.Initializer is not null)
            {
                // Field initializer runs as a one-arg closure (`this` is the
                // instance) — treat it as a nested function with no params.
                var fakeBody = new[] { (Statement)new ExpressionStatement(f.Initializer, f.Initializer.Start, f.Initializer.End) };
                AddFreeNames(Array.Empty<Expression>(), fakeBody, outerCaptured);
            }
        }
        foreach (var sb in NodeLists.Each(body.StaticBlocks))
        {
            AddFreeNames(Array.Empty<Expression>(), sb.Body, outerCaptured);
        }
    }

    private static void CollectVarHoistedBindings<TNames>(Statement? s, TNames scope)
        where TNames : IBindingNames
    {
        Parse.NestingGuard.Ensure(s);
        if (s is null)
        {
            return;
        }

        switch (s)
        {
            case VariableDeclaration vd:
                // Per §14.3.2, `var` is function-scoped; `let`/`const` are
                // block-scoped. For the conservative purposes of capture
                // analysis we treat all decls as function-scoped here — this
                // can only over-shadow (mark a name as NOT captured when it
                // actually is in a stricter sense), so we restrict to "var".
                if (vd.Kind == "var")
                {
                    foreach (var d in NodeLists.Each(vd.Declarations))
                    {
                        AddBindingNames(d.Id, scope);
                    }
                }

                return;
            case BlockStatement b: foreach (var x in b.Body) { CollectVarHoistedBindings(x, scope); } return;
            case IfStatement i:
                CollectVarHoistedBindings(i.Consequent, scope);
                CollectVarHoistedBindings(i.Alternate, scope);
                return;
            case WhileStatement w: CollectVarHoistedBindings(w.Body, scope); return;
            case DoWhileStatement dw: CollectVarHoistedBindings(dw.Body, scope); return;
            case ForStatement f:
                if (f.Init is VariableDeclaration fvd && fvd.Kind == "var")
                {
                    foreach (var d in NodeLists.Each(fvd.Declarations))
                    {
                        AddBindingNames(d.Id, scope);
                    }
                }

                CollectVarHoistedBindings(f.Body, scope);
                return;
            case ForInStatement fi:
                if (fi.Left is VariableDeclaration vdi && vdi.Kind == "var")
                {
                    foreach (var d in NodeLists.Each(vdi.Declarations))
                    {
                        AddBindingNames(d.Id, scope);
                    }
                }

                CollectVarHoistedBindings(fi.Body, scope);
                return;
            case ForOfStatement fo:
                if (fo.Left is VariableDeclaration vdo && vdo.Kind == "var")
                {
                    foreach (var d in NodeLists.Each(vdo.Declarations))
                    {
                        AddBindingNames(d.Id, scope);
                    }
                }

                CollectVarHoistedBindings(fo.Body, scope);
                return;
            case SwitchStatement sw:
                foreach (var c in NodeLists.Each(sw.Cases))
                {
                    foreach (var s2 in NodeLists.Each(c.Consequent))
                    {
                        CollectVarHoistedBindings(s2, scope);
                    }
                }

                return;
            case TryStatement tr:
                CollectVarHoistedBindings(tr.Block, scope);
                if (tr.Handler is not null)
                {
                    foreach (var s2 in NodeLists.Each(tr.Handler.Body.Body))
                    {
                        CollectVarHoistedBindings(s2, scope);
                    }
                }

                if (tr.Finalizer is not null)
                {
                    CollectVarHoistedBindings(tr.Finalizer, scope);
                }

                return;
            case LabeledStatement ls: CollectVarHoistedBindings(ls.Body, scope); return;
            // §14.11 — `var` declarations inside a `with` body still hoist to
            // the enclosing function/script variable scope.
            case WithStatement ws: CollectVarHoistedBindings(ws.Body, scope); return;
        }
    }

    private static void AddBindingNames<TNames>(Expression? pattern, TNames scope)
        where TNames : IBindingNames
    {
        Parse.NestingGuard.Ensure(pattern);
        if (pattern is null)
        {
            return;
        }

        switch (pattern)
        {
            case Identifier id: scope.Add(id.Name); return;
            case AssignmentExpression a when a.Op == JsTokenKind.Eq: AddBindingNames(a.Target, scope); return;
            case AssignmentPattern a: AddBindingNames(a.Target, scope); return;
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement binding: AddBindingNames(binding.Target, scope); break;
                        case ArrayPatternRestElement rest: AddBindingNames(rest.Target, scope); break;
                    }
                }
                return;
            case ObjectPattern obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    AddBindingNames(prop.Target, scope);
                }

                if (obj.Rest is not null)
                {
                    AddBindingNames(obj.Rest.Argument, scope);
                }

                return;
            case ArrayExpression arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    if (el is null)
                    {
                        continue;
                    }

                    AddBindingNames(el is SpreadElement sp ? sp.Argument : el, scope);
                }
                return;
            case ObjectExpression obj:
                foreach (var prop in NodeLists.Each(obj.Properties))
                {
                    if (prop.Value is SpreadElement sp)
                    {
                        AddBindingNames(sp.Argument, scope);
                    }
                    else
                    {
                        AddBindingNames(prop.Value, scope);
                    }
                }
                return;
            case SpreadElement spread: AddBindingNames(spread.Argument, scope); return;
        }
    }

    private void InnerStatement(Statement? s, ScopeChain scopes, HashSet<string> outerCaptured)
    {
        Parse.NestingGuard.Ensure(s);
        if (s is null)
        {
            return;
        }

        switch (s)
        {
            case BlockStatement b:
                scopes.Push();
                // Hoist let/const + function decls at this block scope.
                foreach (var s2 in NodeLists.Each(b.Body))
                {
                    if (s2 is VariableDeclaration vd && (vd.Kind == "let" || vd.Kind == "const"))
                    {
                        foreach (var d in NodeLists.Each(vd.Declarations))
                        {
                            AddBindingNames(d.Id, scopes);
                        }
                    }
                    else if (Parse.JsParser.Unlabel(s2) is FunctionDeclaration fd2)
                    {
                        scopes.Add(fd2.Name.Name);
                    }
                    else if (s2 is ClassDeclaration cd2)
                    {
                        scopes.Add(cd2.Name.Name);
                    }
                }
                foreach (var x in NodeLists.Each(b.Body))
                {
                    InnerStatement(x, scopes, outerCaptured);
                }

                scopes.Pop();
                return;
            case ExpressionStatement es: InnerExpression(es.Expression, scopes, outerCaptured); return;
            case ReturnStatement r: if (r.Argument is not null) { InnerExpression(r.Argument, scopes, outerCaptured); } return;
            case ThrowStatement t: InnerExpression(t.Argument, scopes, outerCaptured); return;
            case IfStatement i:
                InnerExpression(i.Test, scopes, outerCaptured);
                InnerStatement(i.Consequent, scopes, outerCaptured);
                InnerStatement(i.Alternate, scopes, outerCaptured);
                return;
            case WhileStatement w:
                InnerExpression(w.Test, scopes, outerCaptured);
                InnerStatement(w.Body, scopes, outerCaptured);
                return;
            case DoWhileStatement dw:
                InnerStatement(dw.Body, scopes, outerCaptured);
                InnerExpression(dw.Test, scopes, outerCaptured);
                return;
            case ForStatement f:
                scopes.Push();
                if (f.Init is VariableDeclaration fvd)
                {
                    foreach (var d in NodeLists.Each(fvd.Declarations))
                    {
                        AddBindingNames(d.Id, scopes);
                    }

                    foreach (var d in NodeLists.Each(fvd.Declarations))
                    {
                        InnerPatternExpressions(d.Id, scopes, outerCaptured);
                        if (d.Init is not null)
                        {
                            InnerExpression(d.Init, scopes, outerCaptured);
                        }
                    }
                }
                else if (f.Init is Statement initS)
                {
                    // The parser wraps an expression init in an ExpressionStatement.
                    InnerStatement(initS, scopes, outerCaptured);
                }
                else if (f.Init is Expression initE)
                {
                    InnerExpression(initE, scopes, outerCaptured);
                }

                if (f.Test is not null)
                {
                    InnerExpression(f.Test, scopes, outerCaptured);
                }

                if (f.Update is not null)
                {
                    InnerExpression(f.Update, scopes, outerCaptured);
                }

                InnerStatement(f.Body, scopes, outerCaptured);
                scopes.Pop();
                return;
            case ForInStatement fi:
                scopes.Push();
                if (fi.Left is VariableDeclaration vdfi)
                {
                    foreach (var d in NodeLists.Each(vdfi.Declarations))
                    {
                        AddBindingNames(d.Id, scopes);
                        InnerPatternExpressions(d.Id, scopes, outerCaptured);
                    }
                }
                else if (fi.Left is Expression leftE)
                {
                    InnerExpression(leftE, scopes, outerCaptured);
                }

                InnerExpression(fi.Right, scopes, outerCaptured);
                InnerStatement(fi.Body, scopes, outerCaptured);
                scopes.Pop();
                return;
            case ForOfStatement fo:
                scopes.Push();
                if (fo.Left is VariableDeclaration vdfo)
                {
                    foreach (var d in NodeLists.Each(vdfo.Declarations))
                    {
                        AddBindingNames(d.Id, scopes);
                        InnerPatternExpressions(d.Id, scopes, outerCaptured);
                    }
                }
                else if (fo.Left is Expression leftE2)
                {
                    InnerExpression(leftE2, scopes, outerCaptured);
                }

                InnerExpression(fo.Right, scopes, outerCaptured);
                InnerStatement(fo.Body, scopes, outerCaptured);
                scopes.Pop();
                return;
            case SwitchStatement sw:
                InnerExpression(sw.Discriminant, scopes, outerCaptured);
                // §14.12.4 — the case block is one scope. Without a frame, a
                // declaration in a case would stay bound after the switch.
                scopes.Push();
                foreach (var c in NodeLists.Each(sw.Cases))
                {
                    if (c.Test is not null)
                    {
                        InnerExpression(c.Test, scopes, outerCaptured);
                    }

                    foreach (var s2 in NodeLists.Each(c.Consequent))
                    {
                        InnerStatement(s2, scopes, outerCaptured);
                    }
                }

                scopes.Pop();
                return;
            case TryStatement tr:
                InnerStatement(tr.Block, scopes, outerCaptured);
                if (tr.Handler is not null)
                {
                    scopes.Push();
                    if (tr.Handler.Param is not null)
                    {
                        AddBindingNames(tr.Handler.Param, scopes);
                        InnerPatternExpressions(tr.Handler.Param, scopes, outerCaptured);
                    }

                    foreach (var s2 in NodeLists.Each(tr.Handler.Body.Body))
                    {
                        InnerStatement(s2, scopes, outerCaptured);
                    }

                    scopes.Pop();
                }
                if (tr.Finalizer is not null)
                {
                    InnerStatement(tr.Finalizer, scopes, outerCaptured);
                }

                return;
            case LabeledStatement ls: InnerStatement(ls.Body, scopes, outerCaptured); return;
            case WithStatement ws:
                InnerExpression(ws.Object, scopes, outerCaptured);
                InnerStatement(ws.Body, scopes, outerCaptured);
                return;
            case VariableDeclaration vd:
                // For let/const, declare into the topmost scope frame (block);
                // for var, into the function-top (already collected by
                // hoisting); either way the name is now in scope.
                foreach (var d in NodeLists.Each(vd.Declarations))
                {
                    AddBindingNames(d.Id, scopes);
                    InnerPatternExpressions(d.Id, scopes, outerCaptured);
                    if (d.Init is not null)
                    {
                        InnerExpression(d.Init, scopes, outerCaptured);
                    }
                }
                return;
            case FunctionDeclaration fd:
                scopes.Add(fd.Name.Name);
                // The nested-nested function is yet another walk; treat it
                // as a free-name source against the SAME outerCaptured (any
                // identifier it references that isn't shadowed in scopes
                // or in its own internals belongs to the outermost owner).
                InnerNestedFunctionFreeNames(fd.Params, fd.Body, scopes, outerCaptured);
                return;
            case ClassDeclaration cd:
                scopes.Add(cd.Name.Name);
                foreach (var outer in ClassOuterExpressions(cd.BaseClass, cd.Decorators, cd.Body))
                {
                    InnerExpression(outer, scopes, outerCaptured);
                }

                InnerClassBody(cd.Body, scopes, outerCaptured);
                return;
            case EmptyStatement:
            case BreakStatement:
            case ContinueStatement:
            case DebuggerStatement:
                return;
        }
    }

    private void InnerExpression(Expression? e, ScopeChain scopes, HashSet<string> outerCaptured)
    {
        Parse.NestingGuard.Ensure(e);
        if (e is null)
        {
            return;
        }

        switch (e)
        {
            case Identifier id:
                if (!scopes.Contains(id.Name))
                {
                    outerCaptured.Add(id.Name);
                }

                return;
            case NumericLiteral:
            case StringLiteral:
            case BooleanLiteral:
            case NullLiteral:
            case BigIntLiteral:
            case RegExpLiteral:
            case ThisExpression:
            case PrivateNameExpression:
                return;
            case PrivateInExpression pin: InnerExpression(pin.Object, scopes, outerCaptured); return;
            case BinaryExpression bin: InnerExpression(bin.Left, scopes, outerCaptured); InnerExpression(bin.Right, scopes, outerCaptured); return;
            case LogicalExpression log: InnerExpression(log.Left, scopes, outerCaptured); InnerExpression(log.Right, scopes, outerCaptured); return;
            case UnaryExpression u: InnerExpression(u.Argument, scopes, outerCaptured); return;
            case UpdateExpression up: InnerExpression(up.Argument, scopes, outerCaptured); return;
            case AwaitExpression aw: InnerExpression(aw.Argument, scopes, outerCaptured); return;
            case YieldExpression yld: InnerExpression(yld.Argument, scopes, outerCaptured); return;
            case AssignmentExpression a: InnerExpression(a.Target, scopes, outerCaptured); InnerExpression(a.Value, scopes, outerCaptured); return;
            case ConditionalExpression c:
                InnerExpression(c.Test, scopes, outerCaptured);
                InnerExpression(c.Consequent, scopes, outerCaptured);
                InnerExpression(c.Alternate, scopes, outerCaptured);
                return;
            case MemberExpression m: InnerExpression(m.Object, scopes, outerCaptured); if (m.Computed) { InnerExpression(m.Property, scopes, outerCaptured); } return;
            case CallExpression call:
                _sawEvalCall |= call.Callee is Identifier { Name: "eval" };
                InnerExpression(call.Callee, scopes, outerCaptured);
                foreach (var arg in NodeLists.Each(call.Arguments))
                {
                    InnerExpression(arg, scopes, outerCaptured);
                }

                return;
            case NewExpression ne:
                InnerExpression(ne.Callee, scopes, outerCaptured);
                foreach (var arg in NodeLists.Each(ne.Arguments))
                {
                    InnerExpression(arg, scopes, outerCaptured);
                }

                return;
            case ArrayPattern ap:
                foreach (var el in NodeLists.Each(ap.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement binding:
                            InnerExpression(binding.Target, scopes, outerCaptured);
                            InnerExpression(binding.Default, scopes, outerCaptured);
                            break;
                        case ArrayPatternRestElement rest:
                            InnerExpression(rest.Target, scopes, outerCaptured);
                            break;
                    }
                }
                return;
            case ObjectPattern op:
                foreach (var prop in NodeLists.Each(op.Properties))
                {
                    if (prop.Computed)
                    {
                        InnerExpression(prop.Key, scopes, outerCaptured);
                    }

                    InnerExpression(prop.Target, scopes, outerCaptured);
                    InnerExpression(prop.Default, scopes, outerCaptured);
                }
                if (op.Rest is not null)
                {
                    InnerExpression(op.Rest.Argument, scopes, outerCaptured);
                }

                return;
            case AssignmentPattern ap:
                InnerExpression(ap.Target, scopes, outerCaptured);
                InnerExpression(ap.Default, scopes, outerCaptured);
                return;
            case RestElement rest:
                InnerExpression(rest.Argument, scopes, outerCaptured);
                return;
            case ArrayExpression ae:
                foreach (var el in NodeLists.Each(ae.Elements))
                {
                    InnerExpression(el, scopes, outerCaptured);
                }

                return;
            case ObjectExpression oe:
                foreach (var prop in NodeLists.Each(oe.Properties))
                {
                    if (prop.Computed)
                    {
                        InnerExpression(prop.Key, scopes, outerCaptured);
                    }

                    InnerExpression(prop.Value, scopes, outerCaptured);
                }
                return;
            case SequenceExpression seq:
                foreach (var x in NodeLists.Each(seq.Expressions))
                {
                    InnerExpression(x, scopes, outerCaptured);
                }

                return;
            case TemplateLiteral tpl:
                foreach (var x in NodeLists.Each(tpl.Expressions))
                {
                    InnerExpression(x, scopes, outerCaptured);
                }

                return;
            case TaggedTemplateExpression tte:
                InnerExpression(tte.Tag, scopes, outerCaptured);
                InnerExpression(tte.Quasi, scopes, outerCaptured);
                return;
            case SpreadElement sp: InnerExpression(sp.Argument, scopes, outerCaptured); return;
            case FunctionExpression fe:
                InnerNestedFunctionFreeNames(fe.Params, fe.Body, scopes, outerCaptured);
                return;
            case ArrowFunctionExpression arrow:
                {
                    IReadOnlyList<Statement> body;
                    if (arrow.Body is BlockStatement block)
                    {
                        body = block.Body;
                    }
                    else if (arrow.Body is PreParsedFunctionBody preParsed)
                    {
                        InnerNestedFunctionFreeNames(arrow.Params, preParsed, scopes, outerCaptured);
                        return;
                    }
                    else if (arrow.Body is Expression expr)
                    {
                        body = new[] { (Statement)new ReturnStatement(expr, arrow.Start, arrow.End) };
                    }
                    else
                    {
                        throw UnknownArrowBody(arrow);
                    }

                    InnerNestedFunctionFreeNames(arrow.Params, body, scopes, outerCaptured);
                }
                return;
            case ClassExpression cls:
                foreach (var outer in ClassOuterExpressions(cls.BaseClass, cls.Decorators, cls.Body))
                {
                    InnerExpression(outer, scopes, outerCaptured);
                }

                InnerClassBody(cls.Body, scopes, outerCaptured);
                return;
            case SuperPropertyExpression sp2:
                if (sp2.Computed)
                {
                    InnerExpression(sp2.Property, scopes, outerCaptured);
                }

                return;
            case SuperCallExpression sc:
                foreach (var arg in NodeLists.Each(sc.Arguments))
                {
                    InnerExpression(arg, scopes, outerCaptured);
                }

                return;
            case ImportCallExpression imp:
                InnerExpression(imp.Specifier, scopes, outerCaptured);
                InnerExpression(imp.Options, scopes, outerCaptured);
                return;
        }
    }

    /// <summary>The defaults and computed keys of a declaration's binding
    /// pattern. The caller has bound the pattern's names, so the walk adds
    /// only what those expressions reference.</summary>
    private void InnerPatternExpressions(Expression pattern, ScopeChain scopes, HashSet<string> outerCaptured)
    {
        if (pattern is not Identifier)
        {
            InnerExpression(pattern, scopes, outerCaptured);
        }
    }

    /// <summary>A nested-nested function: its free names that no active scope
    /// frame binds escape all the way up to <paramref name="outerCaptured"/>,
    /// which is the set we'll intersect with the outermost function's
    /// declarations. The enclosing frames do not change while the nested
    /// function is walked, so filtering its cached free names by them gives the
    /// same result as walking it with those frames below its own.</summary>
    private void InnerNestedFunctionFreeNames(
        IReadOnlyList<Expression> parameters,
        IReadOnlyList<Statement> body,
        ScopeChain scopes,
        HashSet<string> outerCaptured)
    {
        foreach (var name in FreeNames(parameters, body))
        {
            if (!scopes.Contains(name))
            {
                outerCaptured.Add(name);
            }
        }
    }

    private void InnerNestedFunctionFreeNames(
        IReadOnlyList<Expression> parameters,
        FunctionBody body,
        ScopeChain scopes,
        HashSet<string> outerCaptured)
    {
        foreach (var name in FreeNames(parameters, body))
        {
            if (!scopes.Contains(name))
            {
                outerCaptured.Add(name);
            }
        }
    }

    private void InnerClassBody(ClassBody body, ScopeChain scopes, HashSet<string> outerCaptured)
    {
        if (body.Constructor is not null)
        {
            InnerNestedFunctionFreeNames(body.Constructor.Params, body.Constructor.Body, scopes, outerCaptured);
        }

        foreach (var m in NodeLists.Each(body.Methods))
        {
            if (m.Computed)
            {
                InnerExpression(m.Key, scopes, outerCaptured);
            }

            InnerNestedFunctionFreeNames(m.Params, m.Body, scopes, outerCaptured);
        }

        foreach (var f in NodeLists.Each(body.Fields))
        {
            if (f.Computed)
            {
                InnerExpression(f.Key, scopes, outerCaptured);
            }

            if (f.Initializer is not null)
            {
                var fakeBody = new[] { (Statement)new ExpressionStatement(f.Initializer, f.Initializer.Start, f.Initializer.End) };
                InnerNestedFunctionFreeNames(Array.Empty<Expression>(), fakeBody, scopes, outerCaptured);
            }
        }
        foreach (var sb in NodeLists.Each(body.StaticBlocks))
        {
            InnerNestedFunctionFreeNames(Array.Empty<Expression>(), sb.Body, scopes, outerCaptured);
        }
    }

    /// <summary>The names that the scope frames around a walk's current node
    /// bind. A name stays bound while any open frame binds it.</summary>
    private sealed class ScopeChain : IBindingNames
    {
        // Each name with the count of its bindings in open frames; each frame
        // starts at a mark in the list of names added.
        private readonly Dictionary<string, int> _bound = new(StringComparer.Ordinal);
        private readonly List<string> _added = [];
        private readonly List<int> _frames = [];

        public void Push() => _frames.Add(_added.Count);

        public void Pop()
        {
            var mark = _frames[^1];
            _frames.RemoveAt(_frames.Count - 1);
            for (var i = _added.Count - 1; i >= mark; i--)
            {
                ref var count = ref CollectionsMarshal.GetValueRefOrNullRef(_bound, _added[i]);
                if (--count == 0)
                {
                    _bound.Remove(_added[i]);
                }
            }

            _added.RemoveRange(mark, _added.Count - mark);
        }

        public void Add(string name)
        {
            CollectionsMarshal.GetValueRefOrAddDefault(_bound, name, out _)++;
            _added.Add(name);
        }

        public bool Contains(string name) => _bound.ContainsKey(name);

        public void Clear()
        {
            _bound.Clear();
            _added.Clear();
            _frames.Clear();
        }
    }

    // One chain per nesting level of FreeNames on this thread, reused by
    // later walks.
    [ThreadStatic]
    private static List<ScopeChain>? t_chains;

    [ThreadStatic]
    private static int t_chainDepth;

    private static ScopeChain RentChain()
    {
        var chains = t_chains ??= [];
        if (t_chainDepth == chains.Count)
        {
            chains.Add(new ScopeChain());
        }

        return chains[t_chainDepth++];
    }

    private static void ReturnChain(ScopeChain chain)
    {
        chain.Clear();
        t_chainDepth--;
    }

    /// <summary>A set of binding names that the walks add to.</summary>
    private interface IBindingNames
    {
        void Add(string name);
    }

    private readonly struct NameSet(HashSet<string> names) : IBindingNames
    {
        public void Add(string name) => names.Add(name);
    }

    private sealed class FunctionKeyComparer : IEqualityComparer<(object Params, object Body)>
    {
        public static readonly FunctionKeyComparer Instance = new();

        public bool Equals((object Params, object Body) x, (object Params, object Body) y)
            => ReferenceEquals(x.Params, y.Params) && ReferenceEquals(x.Body, y.Body);

        public int GetHashCode((object Params, object Body) key)
            => HashCode.Combine(RuntimeHelpers.GetHashCode(key.Params), RuntimeHelpers.GetHashCode(key.Body));
    }
}
