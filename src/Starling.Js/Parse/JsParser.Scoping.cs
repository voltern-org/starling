using System.Runtime.CompilerServices;
using Starling.Js.Ast;
using Starling.Js.Lex;

namespace Starling.Js.Parse;

/// <summary>
/// Lexical-scope early errors (ES2024 §14.2.1 Block, §14.12.1 CaseBlock,
/// §15.2.1 FunctionBody, §16.1.1 Script). After a statement-list scope is
/// parsed we verify its <c>LexicallyDeclaredNames</c> have no duplicates and
/// do not collide with that scope's <c>VarDeclaredNames</c>. These are the
/// classic <c>let x; let x;</c> / <c>let f; var f;</c> / two-function-decls
/// redeclaration <see cref="JsParseException"/>s.
/// </summary>
public ref partial struct JsParser
{
    /// <summary>Statement-list scope flavours. They differ only in whether a
    /// top-level FunctionDeclaration is lexically or var-scoped.</summary>
    private enum ScopeKind
    {
        /// <summary>Block / CaseBlock: top-level function declarations are
        /// lexically declared, so two with the same name (or one colliding with
        /// a let/const/class) is an early error.</summary>
        Block,
        /// <summary>FunctionBody / Script: top-level function declarations are
        /// var-scoped; duplicates among themselves are legal, but they collide
        /// with any top-level let/const/class of the same name.</summary>
        TopLevel,
    }

    /// <summary>Check the lexical/var early errors for a statement-list scope.</summary>
    private void CheckScopeEarlyErrors(IReadOnlyList<Statement> body, ScopeKind kind)
    {
        // The two collections are reused by every scope of the parse; no check
        // runs while another is in progress.
        var lexical = _scopeLexicalNames ??= new Dictionary<string, JsPosition>(StringComparer.Ordinal);
        var varNames = _scratchNames ??= new HashSet<string>(StringComparer.Ordinal);
        lexical.Clear();
        varNames.Clear();
        HashSet<string>? sloppyFunctionNames = null;
        var strict = _strict;

        foreach (var stmt in NodeLists.Each(body))
        {
            switch (stmt)
            {
                case VariableDeclaration vd when vd.Kind is "let" or "const":
                    VisitDeclarationNames(vd, new LexicalSink(lexical));
                    break;
                case ClassDeclaration cd:
                    AddLexical(lexical, cd.Name.Name, cd.Name.Start);
                    break;
                case FunctionDeclaration fd:
                    AddFunction(fd);
                    break;
                case LabeledStatement lab when Unlabel(lab) is FunctionDeclaration lfd:
                    // A labelled function declaration is sloppy-only and binds
                    // like a plain function.
                    AddFunction(lfd);
                    break;
            }
        }

        // Only a lexically-declared name can collide with a var name.
        if (lexical.Count == 0)
        {
            return;
        }

        // VarDeclaredNames across the whole scope (transitively, not crossing
        // function/class boundaries).
        foreach (var stmt in NodeLists.Each(body))
        {
            CollectVarNames(stmt, varNames);
        }

        // Early error: a lexically-declared name also appears as a var name.
        foreach (var kv in lexical)
        {
            if (varNames.Contains(kv.Key))
            {
                throw new JsParseException(
                    $"'{kv.Key}' is already declared as a var binding", kv.Value);
            }
        }

        void AddFunction(FunctionDeclaration fd)
        {
            var name = fd.Name.Name;
            if (kind == ScopeKind.TopLevel)
            {
                varNames.Add(name); // var-scoped at function/script top level
                return;
            }

            // §B.3.2.4 / §B.3.2.5 — in sloppy code, names bound only by plain
            // FunctionDeclarations may repeat in a Block or CaseBlock.
            if (!strict && !fd.Generator && !fd.Async)
            {
                sloppyFunctionNames ??= new HashSet<string>(StringComparer.Ordinal);
                if (sloppyFunctionNames.Contains(name))
                {
                    return;
                }

                if (!lexical.ContainsKey(name))
                {
                    sloppyFunctionNames.Add(name);
                }
            }

            AddLexical(lexical, name, fd.Name.Start);
        }
    }

    /// <summary>§14.3.1.1 — the BoundNames of a <c>let</c>/<c>const</c>
    /// declaration may not contain <c>let</c>. Recurses through destructuring
    /// patterns.</summary>
    private static void CheckLexicalBindingNotLet(Expression target)
    {
        NestingGuard.Ensure(target);
        switch (target)
        {
            case Identifier { Name: "let" } id:
                throw new JsParseException(
                    "'let' is not a valid lexical binding name", id.Start);
            case AssignmentPattern ap:
                CheckLexicalBindingNotLet(ap.Target);
                break;
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    if (el is ArrayPatternBindingElement be)
                    {
                        CheckLexicalBindingNotLet(be.Target);
                    }
                    else if (el is ArrayPatternRestElement re)
                    {
                        CheckLexicalBindingNotLet(re.Target);
                    }
                }
                break;
            case ObjectPattern obj:
                foreach (var p in NodeLists.Each(obj.Properties))
                {
                    CheckLexicalBindingNotLet(p.Target);
                }

                if (obj.Rest is not null)
                {
                    CheckLexicalBindingNotLet(obj.Rest.Argument);
                }

                break;
            case RestElement rest:
                CheckLexicalBindingNotLet(rest.Argument);
                break;
        }
    }

    internal static Statement Unlabel(Statement s)
    {
        while (s is LabeledStatement lab)
        {
            s = lab.Body;
        }

        return s;
    }

    /// <summary>§14.7.5.1 — a <c>for</c>-loop whose head is a lexical
    /// declaration (<c>for (let/const … in/of …)</c> or
    /// <c>for (let/const …; …; …)</c>) is a SyntaxError if any of its
    /// BoundNames also appears in the VarDeclaredNames of the loop body
    /// (<c>for (let x in y) { var x; }</c>).</summary>
    private void CheckForHeadLexicalVsBodyVar(AstNode? head, Statement body)
    {
        if (head is not VariableDeclaration vd || vd.Kind is not ("let" or "const"))
        {
            return;
        }

        var bodyVars = _scratchNames ??= new HashSet<string>(StringComparer.Ordinal);
        bodyVars.Clear();
        CollectVarNames(body, bodyVars);
        if (bodyVars.Count == 0)
        {
            return;
        }

        VisitDeclarationNames(vd, new AbsentSink(bodyVars, "is already declared as a var binding"));
    }

    /// <summary>§15.2.1 / §15.3.1 etc. — a FormalParameter BindingIdentifier may
    /// not also be a LexicallyDeclaredName of the FunctionBody
    /// (<c>function f(x){ let x; }</c> is a SyntaxError). Only meaningful when
    /// the parameter list is not redeclarable as var; we conservatively check
    /// against the body's top-level let/const/class names.</summary>
    private void CheckParamsVsLexicalBody(IReadOnlyList<Expression> @params, FunctionBody functionBody)
    {
        // A pre-parsed body met here is being skipped by a second parse; the
        // first parse checked it against these same parameters.
        if (functionBody is not ParsedFunctionBody { Block: var body })
        {
            return;
        }

        // Collect the body's top-level LexicallyDeclaredNames (let/const/class;
        // function declarations are var-scoped at the body top level and may
        // legally shadow a parameter, so they are excluded).
        var lexical = _scratchNames ??= new HashSet<string>(StringComparer.Ordinal);
        lexical.Clear();
        foreach (var stmt in NodeLists.Each(body.Body))
        {
            if (stmt is TryStatement { IsUsingScope: true } usingScope)
            {
                foreach (var inner in NodeLists.Each(usingScope.Block.Body))
                {
                    AddTopLevelLexicalName(inner, lexical);
                }
            }
            else
            {
                AddTopLevelLexicalName(stmt, lexical);
            }
        }

        if (lexical.Count == 0)
        {
            return;
        }

        foreach (var p in NodeLists.Each(@params))
        {
            VisitBoundNames(p, new AbsentSink(lexical, "is already declared as a parameter"));
        }

        static void AddTopLevelLexicalName(Statement stmt, HashSet<string> lexical)
        {
            switch (stmt)
            {
                case VariableDeclaration vd when vd.Kind is "let" or "const":
                    VisitDeclarationNames(vd, new SetSink(lexical));
                    break;
                case ClassDeclaration cd:
                    lexical.Add(cd.Name.Name);
                    break;
            }
        }
    }

    /// <summary>Parse a Statement in a position that forbids declarations — the
    /// body of <c>if</c>/<c>while</c>/<c>do</c>/<c>for</c>/<c>with</c> and a
    /// label. Per the grammar these positions take a <em>Statement</em>, not a
    /// <em>StatementListItem</em>, so a <c>let</c>/<c>const</c>/<c>class</c>
    /// declaration is an early SyntaxError. A FunctionDeclaration is an error in
    /// strict code; in sloppy code Annex B.3.4 (if-body) / B.3.2 (label-body)
    /// permits a plain (non-generator, non-async) function declaration, gated by
    /// <paramref name="allowSloppyFunction"/>.</summary>
    private Statement ParseSubStatement(bool allowSloppyFunction = false)
    {
        // A lexical declaration head is never a valid Statement here. In
        // sloppy code the grammar's lookahead exclusion for an
        // ExpressionStatement is ONLY `let [` — a bare `let` followed by an
        // identifier/`{` parses as the IDENTIFIER `let` (with ASI supplying
        // the statement break: `while (…) let\nx = 1`, and a same-line
        // continuation failing naturally: `do let x = 1; …` is a SyntaxError
        // at `x`). Strict mode keeps `let` fully reserved. The expression
        // parse must be FORCED — falling into ParseStatement would re-detect
        // the declaration head and accept it.
        if (_current.Kind is JsTokenKind.Const
            || (_current.Kind == JsTokenKind.Identifier && _current.TextEquals("let")
                && (_strict ? IsLetDeclarationStart() : _lex.Peek().Kind == JsTokenKind.LBracket)))
        {
            throw new JsParseException(
                "lexical declaration cannot appear in a single-statement context",
                _current.Start);
        }

        if (IsUsingDeclarationStart() || IsAwaitUsingDeclarationStart())
        {
            throw new JsParseException(
                "using declaration cannot appear in a single-statement context", _current.Start);
        }

        if (!_strict && _current.Kind == JsTokenKind.Identifier && _current.TextEquals("let")
            && IsLetDeclarationStart())
        {
            return ParseExpressionStatement();
        }

        if (_current.Kind is JsTokenKind.Class or JsTokenKind.At)
        {
            throw new JsParseException(
                "class declaration cannot appear in a single-statement context",
                _current.Start);
        }

        if (_current.Kind == JsTokenKind.Function)
        {
            if (_strict || !allowSloppyFunction)
            {
                throw new JsParseException(
                    "function declaration cannot appear in a single-statement context",
                    _current.Start);
            }
            // sloppy Annex B: a generator declaration is still forbidden here.
            if (_lex.Peek().Kind == JsTokenKind.Star)
            {
                throw new JsParseException(
                    "generator declaration cannot appear in a single-statement context",
                    _current.Start);
            }
        }
        // `async function …` declaration is never allowed as a sub-statement.
        if (_current.Kind == JsTokenKind.Identifier && _current.TextEquals("async")
            && _lex.Peek().Kind == JsTokenKind.Function && !_lex.Peek().PrecededByLineTerminator)
        {
            throw new JsParseException(
                "async function declaration cannot appear in a single-statement context",
                _current.Start);
        }
        // The iteration-body labelled-function ban (set by ParseIterationBody)
        // only applies to a label chain DIRECTLY in the body position. Once we
        // enter any non-label statement (a block, etc.) the Annex B extension
        // applies normally again, so clear the flag here.
        var isLabel = _current.Kind == JsTokenKind.Identifier
            && _lex.Peek().Kind == JsTokenKind.Colon;
        if (!isLabel)
        {
            _forbidLabelledFunction = false;
        }

        // Annex B.3.4 — a sloppy function declaration as an if-arm behaves
        // "as if the declaration appeared in a block": normalize to a
        // single-statement BlockStatement so hoisting, the B.3.3 candidate
        // walk, and the var write-through all see the standard block shape.
        if (_current.Kind == JsTokenKind.Function)
        {
            var fd = ParseStatement();
            return new BlockStatement(new List<Statement> { fd }, fd.Start, fd.End);
        }

        return ParseStatement();
    }

    /// <summary>Parse the body of an iteration statement
    /// (<c>for</c>/<c>for-in</c>/<c>for-of</c>/<c>while</c>/<c>do-while</c>) or of
    /// <c>with</c> (§14.11.1). Same
    /// as <see cref="ParseSubStatement"/> but additionally forbids a labelled
    /// FunctionDeclaration body (Annex B.3.2 does not extend to iteration
    /// bodies, so <c>for (;;) lbl: function f(){}</c> is always a SyntaxError).</summary>
    private Statement ParseIterationBody()
    {
        var saved = _forbidLabelledFunction;
        _forbidLabelledFunction = true;
        try { return ParseSubStatement(); }
        finally { _forbidLabelledFunction = saved; }
    }

    private static void AddLexical(Dictionary<string, JsPosition> lexical, string name, JsPosition pos)
    {
        if (!lexical.TryAdd(name, pos))
        {
            throw new JsParseException(
                $"'{name}' has already been declared", pos);
        }
    }

    /// <summary>VarDeclaredNames: walk into nested statements collecting `var`
    /// binding names. Stops at any new function/class boundary — those
    /// introduce their own scope.</summary>
    private static void CollectVarNames(Statement stmt, HashSet<string> into)
    {
        NestingGuard.Ensure(stmt);
        switch (stmt)
        {
            case VariableDeclaration vd when vd.Kind == "var":
                VisitDeclarationNames(vd, new SetSink(into));

                break;
            case BlockStatement block:
                foreach (var s in NodeLists.Each(block.Body))
                {
                    CollectVarNames(s, into);
                }

                break;
            case IfStatement ifs:
                CollectVarNames(ifs.Consequent, into);
                if (ifs.Alternate is not null)
                {
                    CollectVarNames(ifs.Alternate, into);
                }

                break;
            case WhileStatement w:
                CollectVarNames(w.Body, into);
                break;
            case DoWhileStatement dw:
                CollectVarNames(dw.Body, into);
                break;
            case ForStatement f:
                if (f.Init is VariableDeclaration fvd && fvd.Kind == "var")
                {
                    VisitDeclarationNames(fvd, new SetSink(into));
                }

                CollectVarNames(f.Body, into);
                break;
            case ForInStatement fin:
                if (fin.Left is VariableDeclaration finvd && finvd.Kind == "var")
                {
                    VisitDeclarationNames(finvd, new SetSink(into));
                }

                CollectVarNames(fin.Body, into);
                break;
            case ForOfStatement fof:
                if (fof.Left is VariableDeclaration fofvd && fofvd.Kind == "var")
                {
                    VisitDeclarationNames(fofvd, new SetSink(into));
                }

                CollectVarNames(fof.Body, into);
                break;
            case SwitchStatement sw:
                foreach (var c in NodeLists.Each(sw.Cases))
                {
                    foreach (var s in NodeLists.Each(c.Consequent))
                    {
                        CollectVarNames(s, into);
                    }
                }

                break;
            case TryStatement t:
                foreach (var s in NodeLists.Each(t.Block.Body))
                {
                    CollectVarNames(s, into);
                }

                if (t.Handler is not null)
                {
                    foreach (var s in NodeLists.Each(t.Handler.Body.Body))
                    {
                        CollectVarNames(s, into);
                    }
                }

                if (t.Finalizer is not null)
                {
                    foreach (var s in NodeLists.Each(t.Finalizer.Body))
                    {
                        CollectVarNames(s, into);
                    }
                }

                break;
            case LabeledStatement lab:
                CollectVarNames(lab.Body, into);
                break;
            case WithStatement ws:
                CollectVarNames(ws.Body, into);
                break;
                // FunctionDeclaration / ClassDeclaration: do NOT descend (own scope).
        }
    }

    /// <summary>wp:M3-72 — §19.2.1.3 EvalDeclarationInstantiation step 5/8: the
    /// VarDeclaredNames of an eval body — all <c>var</c> binding names plus all
    /// top-level (var-scoped) function-declaration names, gathered transitively
    /// without crossing nested function/class boundaries. A direct eval may not
    /// hoist any of these over a like-named lexical binding in the caller's
    /// environment chain.</summary>
    internal static IReadOnlyCollection<string> EvalVarDeclaredNames(Program program) =>
        s_evalVarDeclaredNames.GetValue(program, ComputeEvalVarDeclaredNames);

    // One eval compiles through several declaration-instantiation steps that
    // each read these names; a large body must not be walked once per step.
    private static readonly ConditionalWeakTable<Program, IReadOnlyCollection<string>> s_evalVarDeclaredNames = new();

    private static IReadOnlyCollection<string> ComputeEvalVarDeclaredNames(Program program)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stmt in NodeLists.Each(program.Body))
        {
            switch (stmt)
            {
                case FunctionDeclaration fd:
                    names.Add(fd.Name.Name);
                    break;
                case LabeledStatement lab when Unlabel(lab) is FunctionDeclaration lfd:
                    names.Add(lfd.Name.Name);
                    break;
            }
        }
        foreach (var stmt in NodeLists.Each(program.Body))
        {
            CollectVarNames(stmt, names);
        }

        return names;
    }

    /// <summary>wp:M3-72 — the top-level lexically-declared names of an eval body
    /// (<c>let</c>/<c>const</c>/<c>class</c>). Used by the
    /// EvalDeclarationInstantiation collision check (a caller var hoisting into
    /// the eval's own var-env is unaffected, but the eval's own lexical names are
    /// the new lexical environment its body sees).</summary>
    internal static IReadOnlyCollection<string> EvalLexicallyDeclaredNames(Program program)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stmt in NodeLists.Each(program.Body))
        {
            switch (stmt)
            {
                case VariableDeclaration vd when vd.Kind is "let" or "const":
                    foreach (var n in NodeLists.Each(BoundNamesOf(vd)))
                    {
                        names.Add(n.Name);
                    }

                    break;
                case ClassDeclaration cd:
                    names.Add(cd.Name.Name);
                    break;
            }
        }
        return names;
    }

    /// <summary>BoundNames of a VariableDeclaration — flattens destructuring
    /// patterns into their constituent identifier bindings.</summary>
    private static List<(string Name, JsPosition Pos)> BoundNamesOf(VariableDeclaration vd)
    {
        var result = new List<(string Name, JsPosition Pos)>();
        VisitDeclarationNames(vd, new ListSink(result));
        return result;
    }

    private static void CollectPatternNames(Expression target, List<(string Name, JsPosition Pos)> into)
        => VisitBoundNames(target, new ListSink(into));

    private static void VisitDeclarationNames<TSink>(VariableDeclaration vd, TSink sink)
        where TSink : struct, IBoundNameSink
    {
        foreach (var d in NodeLists.Each(vd.Declarations))
        {
            VisitBoundNames(d.Id, sink);
        }
    }

    /// <summary>Give <paramref name="sink"/> each identifier that
    /// <paramref name="target"/> binds, in source order.</summary>
    private static void VisitBoundNames<TSink>(Expression target, TSink sink)
        where TSink : struct, IBoundNameSink
    {
        NestingGuard.Ensure(target);
        switch (target)
        {
            case Identifier id:
                sink.Add(id);
                break;
            case ArrayPattern arr:
                foreach (var el in NodeLists.Each(arr.Elements))
                {
                    switch (el)
                    {
                        case ArrayPatternBindingElement be:
                            VisitBoundNames(be.Target, sink);
                            break;
                        case ArrayPatternRestElement re:
                            VisitBoundNames(re.Target, sink);
                            break;
                    }
                }
                break;
            case ObjectPattern obj:
                foreach (var p in NodeLists.Each(obj.Properties))
                {
                    VisitBoundNames(p.Target, sink);
                }

                if (obj.Rest is not null)
                {
                    VisitBoundNames(obj.Rest.Argument, sink);
                }

                break;
            case AssignmentPattern ap:
                VisitBoundNames(ap.Target, sink);
                break;
            case RestElement rest:
                VisitBoundNames(rest.Argument, sink);
                break;
        }
    }

    private interface IBoundNameSink
    {
        void Add(Identifier id);
    }

    private readonly struct ListSink(List<(string Name, JsPosition Pos)> list) : IBoundNameSink
    {
        public void Add(Identifier id) => list.Add((id.Name, id.Start));
    }

    private readonly struct SetSink(HashSet<string> set) : IBoundNameSink
    {
        public void Add(Identifier id) => set.Add(id.Name);
    }

    /// <summary>Adds each name to a scope's LexicallyDeclaredNames, which may not repeat.</summary>
    private readonly struct LexicalSink(Dictionary<string, JsPosition> lexical) : IBoundNameSink
    {
        public void Add(Identifier id) => AddLexical(lexical, id.Name, id.Start);
    }

    /// <summary>Rejects a name that <paramref name="names"/> holds.</summary>
    private readonly struct AbsentSink(HashSet<string> names, string message) : IBoundNameSink
    {
        public void Add(Identifier id)
        {
            if (names.Contains(id.Name))
            {
                throw new JsParseException($"'{id.Name}' {message}", id.Start);
            }
        }
    }

    /// <summary>Rejects a name already added; <paramref name="seen"/> collects them.</summary>
    private readonly struct UniqueSink(HashSet<string> seen) : IBoundNameSink
    {
        public void Add(Identifier id)
        {
            if (!seen.Add(id.Name))
            {
                throw new JsParseException($"'{id.Name}' has already been declared", id.Start);
            }
        }
    }
}
