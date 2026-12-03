// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Ast;
using Starling.Js.Intrinsics;
using Starling.Js.Lex;

namespace Starling.Js.Parse;

/// <summary>§14.3.1 UsingDeclaration and AwaitUsingDeclaration, lowered to
/// existing nodes. A statement list that holds a <c>using</c> declaration
/// becomes
/// <code>
/// const %scope = NewScope(); let %h = false, %v;
/// try { …list…, with each `using x = e` as `const x = e, %uN = Add(%scope, x, async)` }
/// catch (%e) { %h = true; %v = %e; }
/// finally { Dispose(%scope, %h, %v); }
/// </code>
/// where each operation is a <see cref="DisposeOperation"/> callee. An
/// <c>await using</c> scope awaits in its finally block once per Await of
/// DisposeResources. A <c>%</c> can not start an identifier in source text,
/// and every hidden binding is declared in the block that uses it, so it
/// resolves before any <c>with</c> object.</summary>
public ref partial struct JsParser
{
    private const string ScopeName = "%scope";

    /// <summary>§14.3.1 — <c>using [no LineTerminator here] BindingIdentifier</c>
    /// at the current token.</summary>
    private bool IsUsingDeclarationStart()
    {
        if (_current.Kind != JsTokenKind.Identifier || !_current.TextEquals("using") || _current.ContainsEscape)
        {
            return false;
        }

        ref readonly var next = ref _lex.Peek();
        if (next.PrecededByLineTerminator)
        {
            return false;
        }

        return next.Kind == JsTokenKind.Identifier
            || (next.Kind == JsTokenKind.Yield && !_strict && !_inGenerator);
    }

    /// <summary>§14.3.1 — <c>await [no LT] using [no LT] BindingIdentifier</c>
    /// in an await context. The binding is the third token, so it is found in
    /// the source text after the peeked <c>using</c>.</summary>
    private bool IsAwaitUsingDeclarationStart()
    {
        if (!AwaitIsKeyword || _current.Kind != JsTokenKind.Identifier
            || !_current.TextEquals("await") || _current.ContainsEscape)
        {
            return false;
        }

        ref readonly var next = ref _lex.Peek();
        if (next.Kind != JsTokenKind.Identifier || !next.TextEquals("using") || next.ContainsEscape
            || next.PrecededByLineTerminator)
        {
            return false;
        }

        var src = _lex.Source;
        var i = SkipUsingTrivia(src, next.End.Offset, allowLineTerminator: false);
        if (i < 0 || i >= src.Length)
        {
            return false;
        }

        var c = src[i];
        if (!(char.IsLetter(c) || c is '$' or '_' or '\\' || char.IsSurrogate(c)))
        {
            return false;
        }

        var j = i;
        while (j < src.Length && (char.IsLetterOrDigit(src[j]) || src[j] is '$' or '_'))
        {
            j++;
        }

        var word = src[i..j];
        return !word.SequenceEqual("in") && !word.SequenceEqual("instanceof");
    }

    /// <summary>Skip white space and comments from <paramref name="i"/>.
    /// Returns -1 when a line terminator is met and not allowed.</summary>
    private static int SkipUsingTrivia(ReadOnlySpan<char> src, int i, bool allowLineTerminator)
    {
        while (i < src.Length)
        {
            var c = src[i];
            if (c is '\n' or '\r' or '\u2028' or '\u2029')
            {
                if (!allowLineTerminator)
                {
                    return -1;
                }

                i++;
            }
            else if (c is ' ' or '\t' or '\v' or '\f' or '\u00A0' or '\uFEFF' || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.SpaceSeparator)
            {
                i++;
            }
            else if (c == '/' && i + 1 < src.Length && src[i + 1] == '*')
            {
                var end = src[(i + 2)..].IndexOf("*/");
                if (end < 0)
                {
                    return -1;
                }

                var comment = src.Slice(i + 2, end);
                if (!allowLineTerminator && comment.IndexOfAny("\n\r\u2028\u2029") >= 0)
                {
                    return -1;
                }

                i += end + 4;
            }
            else if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
            {
                if (!allowLineTerminator)
                {
                    return -1;
                }

                while (i < src.Length && src[i] is not ('\n' or '\r' or '\u2028' or '\u2029'))
                {
                    i++;
                }
            }
            else
            {
                break;
            }
        }
        return i;
    }

    /// <summary>Parse a <c>using</c> or <c>await using</c> declaration
    /// statement and return it with its resources added to the enclosing
    /// scope. The current token is <c>using</c> or <c>await</c>.</summary>
    private VariableDeclaration ParseUsingDeclaration(bool isAwait)
    {
        var start = _current.Start;
        CheckAwaitUsingContext(isAwait, start);
        if (isAwait)
        {
            Advance(); // await
        }

        // ParseVar consumes `using`, requires every initializer and applies the
        // const binding rules.
        var decl = ParseVar("const") with { Start = start };
        CheckUsingBindings(decl);
        return AddResources(decl, isAwait);
    }

    /// <summary>§15.7.1 — a class static block may not contain <c>await</c>.</summary>
    private readonly void CheckAwaitUsingContext(bool isAwait, JsPosition start)
    {
        if (isAwait && _inStaticBlock)
        {
            throw new JsParseException("'await using' may not appear in a class static block", start);
        }
    }

    private readonly void CheckUsingBindings(VariableDeclaration decl)
    {
        foreach (var d in decl.Declarations)
        {
            // §14.3.1 — a using BindingList holds BindingIdentifiers only.
            if (d.Id is not Identifier id)
            {
                throw new JsParseException("a using declaration may not have a binding pattern", d.Id.Start);
            }

            // §15.7.1 — `await` is reserved in a class static block.
            if (_inStaticBlock && id.Name == "await")
            {
                throw new JsParseException("'await' may not be used as a binding identifier here", id.Start);
            }
        }
    }

    /// <summary>True for a declaration that <see cref="AddResources"/> made.</summary>
    private static bool IsUsing(Statement s, out bool isAwait)
    {
        if (s is VariableDeclaration { Declarations: [_, { Init: CallExpression { Callee: DisposeOperation { Op: DisposeOp.Add }, Arguments: [_, _, BooleanLiteral flag] } }, ..] })
        {
            isAwait = flag.Value;
            return true;
        }

        isAwait = false;
        return false;
    }

    /// <summary>§14.12.1, §16.1.1 — a <c>using</c> declaration may not be a
    /// direct child of a case clause or of a Script (or eval) body.</summary>
    private static void RejectUsingIn(IReadOnlyList<Statement> body, string where)
    {
        foreach (var s in body)
        {
            if (IsUsing(s, out _))
            {
                throw new JsParseException($"a using declaration may not appear {where}", s.Start);
            }
        }
    }

    /// <summary>The statements of a lowered statement list, with the using
    /// scope's own block opened, for early errors that compare a list's
    /// LexicallyDeclaredNames with other names.</summary>
    private static IEnumerable<Statement> OpenUsingScope(IReadOnlyList<Statement> body)
    {
        foreach (var s in body)
        {
            if (s is TryStatement { IsUsingScope: true } ts)
            {
                foreach (var inner in ts.Block.Body)
                {
                    yield return inner;
                }
            }
            else
            {
                yield return s;
            }
        }
    }

    /// <summary>Lower the <c>using</c> declarations of a Block, FunctionBody or
    /// class static block. Leading directives stay outside the new scope.
    /// Returns <paramref name="body"/> when it has no <c>using</c> declaration.</summary>
    private static List<Statement> LowerUsingScope(List<Statement> body)
    {
        if (!HasUsing(body, out var isAsync))
        {
            return body;
        }

        var prologue = 0;
        while (prologue < body.Count
            && body[prologue] is ExpressionStatement { Expression: StringLiteral { IsParenthesized: false } })
        {
            prologue++;
        }

        var outer = body.GetRange(0, prologue);
        outer.AddRange(WrapInScope(body.GetRange(prologue, body.Count - prologue), isAsync, body[0].Start, body[^1].End));
        return outer;
    }

    /// <summary>Lower the <c>using</c> declarations of a Module body. Module
    /// items stay at the top level so the compiler sees every import, export
    /// and binding there: the scope prelude goes first and the try statement,
    /// with an empty block, goes last. The compiler emits the items before it
    /// as its block.</summary>
    private static List<Statement> LowerUsingModule(List<Statement> body)
    {
        if (!HasUsing(body, out var isAsync))
        {
            return body;
        }

        var scope = WrapInScope([], isAsync, body[0].Start, body[^1].End);
        var lowered = new List<Statement>(body.Count + 3) { scope[0], scope[1] };
        lowered.AddRange(body);
        lowered.Add(scope[2]);
        return lowered;
    }

    private static bool HasUsing(List<Statement> body, out bool isAsync)
    {
        var any = false;
        isAsync = false;
        foreach (var s in body)
        {
            if (IsUsing(s, out var a))
            {
                any = true;
                isAsync |= a;
            }
        }

        return any;
    }

    /// <summary><c>const x = e</c> becomes <c>const x = e, %uN = Add(%scope, x, async)</c>
    /// for each binding, so a resource is on the stack before the next
    /// initializer runs and <c>x</c> keeps its function name inference.</summary>
    private static VariableDeclaration AddResources(VariableDeclaration vd, bool isAwait)
    {
        var decls = new List<VariableDeclarator>(vd.Declarations.Count * 2);
        foreach (var d in vd.Declarations)
        {
            decls.Add(d);
            decls.Add(AddResource(d, isAwait));
        }

        return new VariableDeclaration("const", decls, vd.Start, vd.End);
    }

    private static VariableDeclarator AddResource(VariableDeclarator d, bool isAwait)
    {
        var (p, q) = (d.Start, d.End);
        var add = Call(DisposeOp.Add, p, q, Id(ScopeName, p, q), Id(((Identifier)d.Id).Name, p, q),
            new BooleanLiteral(isAwait, p, q));
        // The source offset keeps the hidden name unique in its block.
        return new VariableDeclarator(Id("%u" + d.Start.Offset, p, q), add, p, q);
    }

    /// <summary>The scope prelude and the try statement that disposes the
    /// scope's resources on every completion of <paramref name="inner"/>.</summary>
    private static Statement[] WrapInScope(List<Statement> inner, bool isAsync, JsPosition p, JsPosition q)
    {
        var prelude1 = new VariableDeclaration("const",
            [new VariableDeclarator(Id(ScopeName, p, q), Call(DisposeOp.NewScope, p, q), p, q)], p, q);
        var prelude2 = new VariableDeclaration("let",
        [
            new VariableDeclarator(Id("%h", p, q), new BooleanLiteral(false, p, q), p, q),
            new VariableDeclarator(Id("%v", p, q), null, p, q),
        ], p, q);
        var handler = new CatchClause(Id("%e", p, q), new BlockStatement(
        [
            Assign("%h", new BooleanLiteral(true, p, q), p, q),
            Assign("%v", Id("%e", p, q), p, q),
        ], p, q), p, q);
        Statement fin = isAsync ? DisposeAsyncLoop(p, q) : new ExpressionStatement(
            Call(DisposeOp.Dispose, p, q, Id(ScopeName, p, q), Id("%h", p, q), Id("%v", p, q)), p, q);
        var ts = new TryStatement(new BlockStatement(inner, p, q), handler, new BlockStatement([fin], p, q), p, q)
        {
            IsUsingScope = true,
        };
        return [prelude1, prelude2, ts];
    }

    /// <summary><c>for (;;) { const %r = Next(%scope, %h, %v); if (%r === %scope) break;
    /// try { await %r; } catch (%x) { Reject(%scope, %x); } }</c>: each Await
    /// of DisposeResources is an <c>await</c> here.</summary>
    private static ForStatement DisposeAsyncLoop(JsPosition p, JsPosition q)
    {
        var next = new VariableDeclaration("const", [new VariableDeclarator(Id("%r", p, q),
            Call(DisposeOp.DisposeAsyncNext, p, q, Id(ScopeName, p, q), Id("%h", p, q), Id("%v", p, q)), p, q)], p, q);
        var done = new IfStatement(
            new BinaryExpression(JsTokenKind.EqEqEq, Id("%r", p, q), Id(ScopeName, p, q), p, q),
            new BreakStatement(null, p, q), null, p, q);
        var wait = new TryStatement(
            new BlockStatement([new ExpressionStatement(new AwaitExpression(Id("%r", p, q), p, q), p, q)], p, q),
            new CatchClause(Id("%x", p, q), new BlockStatement([new ExpressionStatement(
                Call(DisposeOp.DisposeAsyncReject, p, q, Id(ScopeName, p, q), Id("%x", p, q)), p, q)], p, q), p, q),
            null, p, q);
        return new ForStatement(null, null, null, new BlockStatement([next, done, wait], p, q), p, q);
    }

    /// <summary><c>for (using x of it) body</c> becomes
    /// <c>for (const x of it) { scope; try { Add(…x…); body } … }</c>, one
    /// scope per iteration.</summary>
    private static ForOfStatement LowerUsingForOf(ForOfStatement fo, bool isAwait)
    {
        var d = ((VariableDeclaration)fo.Left).Declarations[0];
        var (p, q) = (fo.Body.Start, fo.Body.End);
        var add = new VariableDeclaration("const", [AddResource(d, isAwait)], p, q);
        return fo with { Body = new BlockStatement(WrapInScope([add, fo.Body], isAwait, p, q), p, q) };
    }

    /// <summary><c>for (using x = e; …) body</c> becomes
    /// <c>{ scope; try { for (const x = e, %uN = Add(…); …) body } … }</c>:
    /// the resources are disposed when the whole loop ends.</summary>
    private static BlockStatement LowerUsingFor(ForStatement fs, bool isAwait)
    {
        var (p, q) = (fs.Start, fs.End);
        var loop = fs with { Init = AddResources((VariableDeclaration)fs.Init!, isAwait) };
        return new BlockStatement(WrapInScope([loop], isAwait, p, q), p, q);
    }

    /// <summary>A label on <c>for (using …; …)</c> names the loop, not the
    /// block that holds its scope, so <c>continue label</c> still reaches it.
    /// An inner label has already moved onto the loop.
    /// Returns null when <paramref name="body"/> is not such a block.</summary>
    private static BlockStatement? LabelUsingFor(string label, Statement body, JsPosition start)
    {
        if (body is not BlockStatement { Body: [_, _, TryStatement { IsUsingScope: true, Block.Body: [var loop] } ts] } block
            || Unlabel(loop) is not ForStatement { Init: VariableDeclaration init } || !IsUsing(init, out _))
        {
            return null;
        }

        var labeled = new LabeledStatement(label, loop, start, loop.End);
        return block with { Body = [block.Body[0], block.Body[1], ts with { Block = ts.Block with { Body = [labeled] } }] };
    }

    /// <summary>In a <c>for</c> head: is the current token the start of a
    /// <c>using</c> or <c>await using</c> ForDeclaration?
    /// §14.7.5 — <c>for (using of …</c> is never one, except in the
    /// three-part form <c>for (using of = e; …)</c>.</summary>
    private bool IsUsingForHead(out bool isAwait)
    {
        isAwait = false;
        if (IsAwaitUsingDeclarationStart())
        {
            isAwait = true;
            return true;
        }

        if (!IsUsingDeclarationStart())
        {
            return false;
        }

        ref readonly var next = ref _lex.Peek();
        if (next.Kind == JsTokenKind.Identifier && next.TextEquals("of") && !next.ContainsEscape)
        {
            var src = _lex.Source;
            var i = SkipUsingTrivia(src, next.End.Offset, allowLineTerminator: true);
            return i >= 0 && i < src.Length && src[i] == '='
                && (i + 1 >= src.Length || src[i + 1] is not ('=' or '>'));
        }

        return true;
    }

    /// <summary>Parse the ForDeclaration of a <c>using</c> head, without its
    /// resources. The current token is <c>using</c> or <c>await</c>.</summary>
    private VariableDeclaration ParseUsingForHead(bool isAwait)
    {
        var start = _current.Start;
        CheckAwaitUsingContext(isAwait, start);
        if (isAwait)
        {
            Advance(); // await
        }

        var decl = ParseVarHeadless("const") with { Start = start };
        CheckUsingBindings(decl);
        return decl;
    }

    private static Identifier Id(string name, JsPosition p, JsPosition q) => new(name, p, q);

    private static CallExpression Call(DisposeOp op, JsPosition p, JsPosition q, params Expression[] args)
        => new(new DisposeOperation(op, p, q), args, false, p, q);

    private static ExpressionStatement Assign(string name, Expression value, JsPosition p, JsPosition q)
        => new(new AssignmentExpression(JsTokenKind.Eq, Id(name, p, q), value, p, q), p, q);
}
